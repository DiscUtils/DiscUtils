using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class SparseAllocationTest
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ReleaseFromInsideHole(bool asyncIo, bool truncate)
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        long[] released;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int cluster = (int)fs.ClusterSize;
            expected = new byte[32 * cluster];
            using (var stream = fs.OpenFile("file", FileMode.Create))
            {
                fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
                var block = Enumerable.Repeat((byte)73, cluster).ToArray();
                foreach (int i in new[] { 0, 20, 23, 31 })
                {
                    block.CopyTo(expected, i * cluster);
                    stream.Position = i * cluster;
                    stream.Write(block, 0, block.Length);
                }
            }

            var allocated = fs.PathToClusters("file").SelectMany(run =>
                Enumerable.Range(0, (int)run.Count).Select(i => run.Offset + i)).ToArray();
            Assert.Equal(4, allocated.Length);
            released = allocated.Skip(1).Take(truncate ? 3 : 2).ToArray();

            using var handle = NtfsTestVolume.OpenData(fs, "file", out var buffer);
            if (truncate)
            {
                buffer.SetCapacity(16 * cluster);
                Array.Resize(ref expected, 16 * cluster);
            }
            else
            {
                Array.Clear(expected, 16 * cluster, 12 * cluster);
                if (asyncIo)
                    await buffer.ClearAsync(16 * cluster, 12 * cluster, default);
                else
                    buffer.Clear(16 * cluster, 12 * cluster);
            }
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
        Assert.Equal(truncate ? 1 : 2, reopened.GetAllocatedClustersCount("file"));
        Assert.All(released, cluster => Assert.False(reopened.IsClusterInUse(cluster)));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    public void TruncatePersistsRunAndSizeFields(bool compressed, int extra)
    {
        using var image = new SparseMemoryStream();
        int retained;
        byte[] expected;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int cluster = (int)fs.ClusterSize;
            retained = 19 * cluster + extra;
            expected = new byte[48 * cluster];
            using var stream = fs.OpenFile("file", FileMode.CreateNew, FileAccess.ReadWrite,
                new NewFileOptions(compressed, false, null));
            if (!compressed)
                fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
            var block = Enumerable.Repeat((byte)39, cluster).ToArray();
            foreach (int i in new[] { 0, 3, 18, 47 })
            {
                block.CopyTo(expected, i * cluster);
                stream.Position = i * cluster;
                stream.Write(block, 0, block.Length);
            }
            stream.SetLength(retained);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected.Take(retained), reopened.ReadAllBytes("file"));
        var file = reopened.GetFile(reopened.GetFileId("file") & 0x0000ffffffffffffL);
        var record = (NonResidentAttributeRecord)file.GetAttribute(AttributeType.Data, null).PrimaryRecord;
        Assert.Equal(31, record.LastVcn);
        Assert.Equal(32 * reopened.ClusterSize, record.AllocatedLength);
        Assert.Equal(retained, record.DataLength);
        Assert.Equal(retained, record.InitializedDataLength);
        Assert.Equal(record.DataRuns.Sum(r => r.RunLength), record.LastVcn + 1);
        Assert.Equal(reopened.GetAllocatedClustersCount("file") * reopened.ClusterSize, record.CompressedDataSize);
        using var report = new StringWriter();
        Assert.True(new NtfsFileSystemChecker(image).Check(report, ReportLevels.Errors), report.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TruncateAcrossAttributeExtents(bool keepSecondExtent)
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        using (var file = fs.OpenFile("file", FileMode.Create))
        {
            fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
            var block = Enumerable.Repeat((byte)51, (int)fs.ClusterSize).ToArray();
            for (int i = 0; i < 800; i += 2)
            {
                file.Position = i * fs.ClusterSize;
                file.Write(block, 0, block.Length);
            }
        }

        long retained;
        using (var fs = new NtfsFileSystem(image))
        {
            var attr = fs.GetFile(fs.GetFileId("file") & 0x0000ffffffffffffL).GetAttribute(AttributeType.Data, null);
            Assert.True(attr.Records.Count > 1);
            retained = (keepSecondExtent ? attr.Records[1].StartVcn + 8 : 20) * fs.ClusterSize - 1;
            using var handle = fs.OpenFile("file", FileMode.Open);
            handle.SetLength(retained);
        }

        using var reopened = new NtfsFileSystem(image);
        var data = reopened.GetFile(reopened.GetFileId("file") & 0x0000ffffffffffffL).GetAttribute(AttributeType.Data, null);
        Assert.Equal(keepSecondExtent ? 2 : 1, data.Records.Count);
        long end = 0;
        foreach (NonResidentAttributeRecord extent in data.Records)
        {
            Assert.Equal(end, extent.StartVcn);
            end += extent.DataRuns.Sum(run => run.RunLength);
            Assert.Equal(end - 1, extent.LastVcn);
        }
        Assert.Equal(end * reopened.ClusterSize, data.PrimaryRecord.AllocatedLength);
        Assert.Equal(reopened.GetAllocatedClustersCount("file") * reopened.ClusterSize, data.CompressedDataSize);
        var expected = new byte[retained];
        for (int i = 0; i < expected.Length; i++)
            expected[i] = i / reopened.ClusterSize % 2 == 0 ? (byte)51 : (byte)0;
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
    }

    [Fact]
    public void EmptyNonresidentAttributeCanGrowAgain()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("file", new byte[4 * fs.ClusterSize]);
            fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
            using var stream = NtfsTestVolume.OpenData(fs, "file", out var raw);
            raw.SetCapacity(0);
        }

        using (var fs = new NtfsFileSystem(image))
        {
            var data = fs.GetFile(fs.GetFileId("file") & 0x0000ffffffffffffL).GetAttribute(AttributeType.Data, null);
            var extent = Assert.IsType<NonResidentAttributeRecord>(Assert.Single(data.Records));
            Assert.Empty(extent.DataRuns);
            Assert.Equal(-1, extent.LastVcn);
            Assert.Equal(0, extent.CompressedDataSize);
            using var stream = fs.OpenFile("file", FileMode.Open);
            stream.Position = 8192;
            stream.WriteByte(6);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(new byte[8192].Concat(new byte[] { 6 }), reopened.ReadAllBytes("file"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllocateFirstClusterOfSecondaryExtent(bool asyncIo)
    {
        using var image = new SparseMemoryStream();
        int cluster, target;
        byte[] expected;
        NtfsAttribute Data(NtfsFileSystem fs) =>
            fs.GetFile(fs.GetFileId("file") & 0x0000ffffffffffffL).GetAttribute(AttributeType.Data, null);

        using (var fs = NtfsTestVolume.Format(image))
        using (var stream = fs.OpenFile("file", FileMode.Create))
        {
            cluster = (int)fs.ClusterSize;
            expected = new byte[800 * cluster];
            fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
            stream.SetLength(expected.Length);
            for (int vcn = 0; vcn < 800; vcn += 2)
            {
                int pos = vcn * cluster;
                expected[pos] = (byte)(1 + vcn % 251);
                stream.Position = pos;
                stream.Write(expected, pos, cluster);
            }
        }

        using (var fs = new NtfsFileSystem(image))
        using (var handle = fs.OpenFile("file", FileMode.Open))
        {
            var data = Data(fs);
            Assert.True(data.Records.Count > 1);
            target = (int)data.Records[1].StartVcn;
            handle.Position = target * cluster;
            handle.Clear(cluster);
            Array.Clear(expected, target * cluster, cluster);
        }

        long[] Mappings(NtfsAttribute data) => Enumerable.Range(0, 800)
            .Select(vcn => data.OffsetToAbsolutePos((long)vcn * cluster)).ToArray();
        long[] mappings;
        long stored;
        using (var fs = new NtfsFileSystem(image))
        using (var handle = fs.OpenFile("file", FileMode.Open))
        {
            var data = Data(fs);
            Assert.Equal(target, data.Records[1].StartVcn);
            mappings = Mappings(data);
            Assert.Equal(-1, mappings[target]);
            Assert.Equal(expected, fs.ReadAllBytes("file"));
            stored = data.CompressedDataSize;
            var bitmap = Enumerable.Range(0, (int)fs.TotalClusters).Select(i => fs.IsClusterInUse(i)).ToArray();
            int pos = target * cluster;
            for (int i = 0; i < cluster; i++)
                expected[pos + i] = (byte)(i % 251 + 1);
            if (asyncIo)
                await data.RawBuffer.WriteAsync(pos, expected.AsMemory(pos, cluster), default);
            else
                data.RawBuffer.Write(pos, expected, pos, cluster);

            mappings[target] = data.OffsetToAbsolutePos(pos);
            Assert.InRange(mappings[target], 0L, (fs.TotalClusters - 1) * cluster);
            int lcn = (int)(mappings[target] / cluster);
            Assert.False(bitmap[lcn]);
            Assert.True(fs.IsClusterInUse(lcn));
            Assert.Equal(mappings, Mappings(data));
            Assert.Equal(expected, fs.ReadAllBytes("file"));
            Assert.Equal(stored + cluster, data.CompressedDataSize);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(mappings, Mappings(Data(reopened)));
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
        Assert.Equal(stored + cluster, Data(reopened).CompressedDataSize);
        Assert.True(reopened.IsClusterInUse(mappings[target] / cluster));
        using var report = new StringWriter();
        Assert.True(new NtfsFileSystemChecker(image).Check(report, ReportLevels.Errors), report.ToString());
    }
}
