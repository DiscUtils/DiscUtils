using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class MftAttributeTest
{
    [Fact]
    public void SplitExtentHasOneOwnerAndOneListEntry()
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        Range<long, long>[] mappings;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int cluster = (int)fs.ClusterSize;
            expected = new byte[1600 * cluster];
            using (var stream = fs.OpenFile("file", FileMode.Create))
            {
                fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
                void Fragment(int start, int end)
                {
                    for (int i = start; i < end; i += 2)
                    {
                        expected[i * cluster] = (byte)(1 + i % 251);
                        stream.Position = i * cluster;
                        stream.Write(expected, i * cluster, cluster);
                    }
                    stream.Flush();
                }
                Fragment(0, 1000);

                // Leave room in two existing extent records, then grow the last extent.
                var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
                var extents = file.GetAttribute(AttributeType.Data, null).Records;
                Assert.True(extents.Count >= 3);
                foreach (var extent in extents.Take(2))
                {
                    int pos = (int)extent.StartVcn * cluster;
                    stream.Position = pos;
                    stream.Clear(120 * cluster);
                    Array.Clear(expected, pos, 120 * cluster);
                }
                stream.Flush();
                // Flush in small batches to split off a tail that fits either record.
                for (int i = 1000; i < 1600; i += 20)
                    Fragment(i, i + 20);
                stream.SetLength(expected.Length);
            }
            mappings = fs.PathToClusters("file").ToArray();
        }
        using var cold = new NtfsFileSystem(image);
        var owner = cold.GetFile(cold.GetDirectoryEntry("file")!.Value.Reference);
        var list = owner.GetStream(AttributeType.AttributeList, null)!.Value.GetContent<AttributeList>();
        var records = owner.Context.Mft.Records.Where(r => r.Reference == owner.MftReference || r.BaseFile == owner.MftReference);
        var physical = records.SelectMany(r => r.Attributes.Where(a => a.AttributeType == AttributeType.Data)
            .Select(a => (a.StartVcn, r.Reference, a.AttributeId))).OrderBy(a => a.StartVcn).ToArray();
        Assert.Equal(list.Where(a => a.Type == AttributeType.Data)
            .Select(a => ((long)a.StartVcn, a.BaseFileReference, a.AttributeId)), physical);
        Assert.Equal(physical.Length, physical.Select(a => a.StartVcn).Distinct().Count());
        Assert.Equal(mappings, cold.PathToClusters("file"));
        Assert.Equal(expected, cold.ReadAllBytes("file"));
        using var report = new StringWriter();
        Assert.True(new NtfsFileSystemChecker(image).Check(report, ReportLevels.Errors), report.ToString());
        cold.DeleteFile("file");
        Assert.All(mappings, r => Assert.False(cold.IsClusterInUse(r.Offset)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(600)]
    public void DeleteNamedDataPersistsAndReleasesOnlyItsAllocation(int blocks)
    {
        using var image = new SparseMemoryStream();
        long[] clusters;
        long id;
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("file", new byte[] { 13 });
            fs.WriteAllBytes("file:keep", new byte[] { 17 });
            fs.CreateHardLink("file", "link");
            id = fs.GetFileId("file");
            var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
            using (var stream = fs.OpenFile("file:drop", FileMode.Create))
            {
                if (blocks > 1)
                    file.GetAttribute(AttributeType.Data, "drop").Flags |= AttributeFlags.Sparse;
                stream.WriteByte(9);
                var block = new byte[fs.ClusterSize];
                for (int i = 0; i < blocks; i++)
                {
                    stream.Position = 2L * i * block.Length;
                    stream.Write(block, 0, block.Length);
                }
            }

            var data = file.GetAttribute(AttributeType.Data, "drop");
            Assert.Equal(blocks != 0, data.IsNonResident);
            if (blocks > 1)
                Assert.True(data.Records.Count > 1);
            clusters = fs.PathToClusters("file:drop").SelectMany(r =>
                Enumerable.Range(0, (int)r.Count).Select(i => r.Offset + i)).ToArray();
        }
        void Verify(NtfsFileSystem fs)
        {
            Assert.Equal(new[] { "keep" }, fs.GetAlternateDataStreams("file"));
            Assert.Throws<FileNotFoundException>(() => fs.OpenFile("link:drop:$DATA", FileMode.Open));
            Assert.Equal(id, fs.GetFileId("link"));
            Assert.Equal(2, fs.GetHardLinkCount("file"));
            Assert.Equal(new byte[] { 17 }, fs.ReadAllBytes("link:keep"));
            Assert.Equal(new byte[] { 13 }, fs.ReadAllBytes("file"));
            Assert.All(clusters, c => Assert.False(fs.IsClusterInUse(c)));
        }
        using (var fs = new NtfsFileSystem(image))
        {
            fs.DeleteFile("link:drop:$DATA");
            // Remount before any other file access could cause a metadata flush.
            Assert.DoesNotContain("drop", fs.GetAlternateDataStreams("file"));
            Assert.All(clusters, c => Assert.False(fs.IsClusterInUse(c)));
        }
        using var reopened = new NtfsFileSystem(image);
        Verify(reopened);
        using var report = new StringWriter();
        Assert.True(new NtfsFileSystemChecker(image).Check(report, ReportLevels.Errors), report.ToString());
    }

    [Theory]
    [InlineData(6, false, 64)]  // The volume-based limit is below the minimum batch.
    [InlineData(8, false, 64)]
    [InlineData(9, false, 128)] // The volume-based limit falls between two whole batches.
    [InlineData(32, false, 128)]
    [InlineData(32, true, 64)]
    public void MftGrowthUsesVolumeCapacityAndFreeSpace(int volumeMiB, bool nearlyFull, int expectedGrowth)
    {
        using var image = new SparseMemoryStream();
        var geometry = Geometry.FromCapacity(volumeMiB * 1024L * 1024);
        long end;
        using (var fs = NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong))
        {
            var mft = fs.GetFile(0).Context.Mft;
            long Records() => mft.DataAttribute.Length / mft.RecordSize;
            int next = 0;
            while (Records() < 576)
                fs.OpenFile($"f{next++}", FileMode.CreateNew).Dispose();
            Assert.Equal(576, Records());

            if (nearlyFull)
            {
                using var filler = fs.OpenFile("filler", FileMode.CreateNew);
                filler.SetLength(fs.AvailableSpace - 96 * mft.RecordSize);
            }
            while (Records() == 576)
                fs.OpenFile($"f{next++}", FileMode.CreateNew).Dispose();
            end = Records();
            Assert.Equal(576 + expectedGrowth, end);
        }
        using var reopened = new NtfsFileSystem(image);
        var table = reopened.GetFile(0).Context.Mft;
        Assert.Equal(end * table.RecordSize, table.DataAttribute.Length);
    }
}
