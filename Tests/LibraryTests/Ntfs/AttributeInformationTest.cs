using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class AttributeInformationTest
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InfoObjectsReportDistinctFileAndDirectoryTimes(bool fromDirectory)
    {
        using var image = new SparseMemoryStream();
        var creation = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        var access = creation.AddDays(11);
        var write = creation.AddDays(23);

        void Verify(NtfsFileSystem fs)
        {
            fs.NtfsOptions.FileLengthFromDirectoryEntries = fromDirectory;
            DiscFileSystemInfo[] info = { fs.GetFileInfo("file"), fs.GetFileSystemInfo("file"),
                fs.GetFileInfo("file:alt"), fs.GetFileSystemInfo("file:alt:$DATA"),
                fs.GetDirectoryInfo("dir"), fs.GetFileSystemInfo("dir") };
            foreach (var item in info)
            {
                Assert.Equal(creation, item.CreationTimeUtc);
                Assert.Equal(access, item.LastAccessTimeUtc);
                Assert.Equal(write, item.LastWriteTimeUtc);
            }
        }

        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.CreateDirectory("dir");
            fs.WriteAllBytes("file", new byte[] { 1 });
            fs.WriteAllBytes("file:alt", new byte[] { 2, 3 });
            foreach (string path in new[] { "dir", "file" })
            {
                var info = fs.GetFileStandardInformation(path);
                info.CreationTime = creation;
                info.LastAccessTime = access;
                info.LastWriteTime = write;
                fs.SetFileStandardInformation(path, info);
            }
            Verify(fs);
        }
        using var cold = new NtfsFileSystem(image);
        Verify(cold);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TypedAllocationPathsSelectTheRequestedAttribute(bool namedResident)
    {
        using var image = new MemoryStream();
        byte[] unnamed = new byte[namedResident ? 8192 : 32];
        byte[] named = new byte[namedResident ? 32 : 8192];
        new Random(23).NextBytes(unnamed);
        new Random(37).NextBytes(named);
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("file", unnamed);
            fs.WriteAllBytes("file:alt", named);
        }

        using var cold = new NtfsFileSystem(image);
        byte[] disk = image.ToArray();
        void Check(string path, byte[] contents, bool resident)
        {
            // Locate a known payload on disk independently of all mapping APIs.
            int offset = disk.AsSpan().IndexOf(contents.AsSpan(0, 12));
            Assert.True(offset >= 0);
            using var stream = cold.OpenFile(path, FileMode.Open, FileAccess.Read);
            Assert.Equal((long?)offset, stream.GetPositionInBaseStream(image, 0));
            Assert.Equal(new[] { new StreamExtent(0, contents.Length) }, stream.Extents);
            Assert.Equal(new[] { new StreamExtent(offset, contents.Length) }, cold.PathToExtents(path));
            long count = resident ? 0 : contents.Length / cold.ClusterSize;
            Assert.Equal(count, cold.GetAllocatedClustersCount(path));
            if (resident)
                Assert.Empty(cold.PathToClusters(path));
            else
                Assert.Equal(new Range<long, long>(offset / cold.ClusterSize, count), Assert.Single(cold.PathToClusters(path)));
        }
        Check("file", unnamed, !namedResident);
        Check("file::$DATA", unnamed, !namedResident);
        Check("file:alt", named, namedResident);
        Check("file:alt:$DATA", named, namedResident);

        const string metadata = "file::$STANDARD_INFORMATION";
        var times = cold.GetFileStandardInformation("file");
        var extent = Assert.Single(cold.PathToExtents(metadata));
        Assert.Equal(times.CreationTime.ToFileTimeUtc(), EndianUtilities.ToInt64LittleEndian(disk, (int)extent.Start));
        Assert.Equal(cold.GetFileLength(metadata), extent.Length);
        Assert.Empty(cold.PathToClusters(metadata));
        Assert.Equal(0, cold.GetAllocatedClustersCount(metadata));
        foreach (var missing in new[] { "file:missing:$DATA", "file:alt:$EA", "file:alt:$UNKNOWN" })
        {
            Assert.Throws<FileNotFoundException>(() => cold.PathToClusters(missing).ToArray());
            Assert.Throws<FileNotFoundException>(() => cold.PathToExtents(missing).ToArray());
            Assert.Throws<FileNotFoundException>(() => cold.GetAllocatedClustersCount(missing));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task EmptyWritesPreserveResidencyAndAllocation(int operation)
    {
        using var image = new SparseMemoryStream();
        var resident = new byte[] { 1, 2, 3 };
        var nonresident = Enumerable.Repeat((byte)79, 8192).ToArray();
        var paths = new[] { "file", "file:small", "file:large" };
        async Task WriteEmpty(SparseStream stream)
        {
            switch (operation)
            {
                case 0: stream.Write(Array.Empty<byte>(), 0, 0); break;
                case 1: stream.Write(ReadOnlySpan<byte>.Empty); break;
                case 2: await stream.WriteAsync(Array.Empty<byte>(), 0, 0, CancellationToken.None); break;
                case 3: await stream.WriteAsync(ReadOnlyMemory<byte>.Empty); break;
                case 4: stream.Clear(0); break;
            }
        }
        void Verify(NtfsFileSystem fs, string path)
        {
            var data = path == "file:large" ? nonresident : resident;
            var attr = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference)
                .GetAttribute(AttributeType.Data, path.Split(':').ElementAtOrDefault(1));
            Assert.Equal(data.Length == nonresident.Length, attr.IsNonResident);
            Assert.Equal(data.Length, fs.GetFileLength(path));
            Assert.Equal(data.Length / fs.ClusterSize, fs.GetAllocatedClustersCount(path));
            Assert.Equal(data, fs.ReadAllBytes(path));
        }

        using (var fs = NtfsTestVolume.Format(image))
        {
            foreach (var path in paths)
                fs.WriteAllBytes(path, path == "file:large" ? nonresident : resident);
            foreach (var path in paths)
            {
                using var handle = fs.OpenFile(path, FileMode.Open);
                foreach (long position in new[] { 1L, 40000L })
                {
                    handle.Position = position;
                    await WriteEmpty(handle);
                    Assert.Equal(position, handle.Position);
                    Assert.Equal(path == "file:large" ? nonresident.Length : resident.Length, handle.Length);
                }
                // NtfsFileStream forwards async arrays to its memory overload.
                // Exercise the underlying attribute stream's array overload directly as well.
                if (operation == 2)
                {
                    var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
                    using var inner = file.OpenStream(AttributeType.Data, path.Split(':').ElementAtOrDefault(1), FileAccess.Write);
                    inner.Position = 40000;
                    await WriteEmpty(inner);
                }
                using var readOnly = fs.OpenFile(path, FileMode.Open, FileAccess.Read);
                readOnly.Position = 40000;
                await Assert.ThrowsAsync<IOException>(() => WriteEmpty(readOnly));
                Verify(fs, path);
            }
        }
        using var cold = new NtfsFileSystem(image);
        foreach (var path in paths)
            Verify(cold, path);
    }
}
