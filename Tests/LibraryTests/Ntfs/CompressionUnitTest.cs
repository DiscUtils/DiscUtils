using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class CompressionUnitTest
{
    private static void CreateCompressed(NtfsFileSystem fs, int length)
    {
        using var stream = fs.OpenFile("file", FileMode.CreateNew, FileAccess.ReadWrite,
            new NewFileOptions(true, false, null));
        stream.SetLength(length);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(0, 4)]
    [InlineData(1, 4)]
    [InlineData(2, 4)]
    public async Task WritesCurrentUnit(int overload, int units)
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int unit = (int)fs.ClusterSize * 16;
            expected = Enumerable.Repeat((byte)41, unit * units).ToArray();
            if (units == 4)
            {
                var noise = new byte[unit];
                new Random(313).NextBytes(noise);
                noise.CopyTo(expected, unit);
                Array.Clear(expected, 2 * unit, unit);
                for (int i = 3 * unit; i < expected.Length; i++)
                    expected[i] = 92;
            }

            var source = new byte[expected.Length + 7];
            expected.CopyTo(source, 7);
            CreateCompressed(fs, expected.Length);
            using var stream = NtfsTestVolume.OpenData(fs, "file", out var buffer);
            switch (overload)
            {
                case 0: buffer.Write(0, source, 7, expected.Length); break;
                case 1: buffer.Write(0, source.AsSpan(7)); break;
                case 2: await buffer.WriteAsync(0, source.AsMemory(7), default); break;
            }
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
        Assert.Equal(units == 1 ? 1 : 18, reopened.GetAllocatedClustersCount("file"));
    }

    [Fact]
    public async Task ColdAsyncReadOfWindowsCompressedAttribute()
    {
        using var image = Journal.NtfsJournalWindowsSampleTest.LoadVolume("x4k-a");
        NtfsJournal.Replay(image);

        IBuffer GetWindowsData(NtfsFileSystem fs)
        {
            const string path = "w1/d015/f00183_xxxxxxxxxxxxxxxxxxxxx.dat";
            var entry = fs.GetMasterFileTable()[fs.GetFileId(path) & 0x0000ffffffffffffL];
            var data = entry.EnumerateAttributes(AttributeType.Data).Single(a => string.IsNullOrEmpty(a.Name));
            Assert.True((data.Flags & AttributeFlags.Compressed) != 0);
            return entry.GetRawBuffer(data);
        }

        byte[] expected;
        using (var fs = new NtfsFileSystem(image))
        {
            var data = GetWindowsData(fs);
            expected = new byte[data.Capacity];
            Assert.Equal(23566, expected.Length);
            Assert.Equal(expected.Length, data.Read(0, expected, 0, expected.Length));
        }

        using var reopened = new NtfsFileSystem(image);
        var cold = GetWindowsData(reopened);
        int offset = (int)reopened.ClusterSize + 1;
        var actual = new byte[expected.Length];
        Assert.Equal(actual.Length - offset, await cold.ReadAsync(offset, actual.AsMemory(offset), default));
        Assert.Equal(offset, await cold.ReadAsync(0, actual.AsMemory(0, offset), default));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CachedUnitReflectsDirectChanges(bool asyncIo, bool clear)
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int unit = (int)fs.ClusterSize * 16;
            expected = Enumerable.Repeat(clear ? (byte)0 : (byte)97, unit).ToArray();
            CreateCompressed(fs, unit);
            using var stream = NtfsTestVolume.OpenData(fs, "file", out var buffer);
            var original = Enumerable.Repeat((byte)42, unit).ToArray();
            buffer.Write(0, original, 0, unit);
            var actual = new byte[unit];
            Assert.Equal(unit, buffer.Read(0, actual, 0, unit));
            Assert.Equal(original, actual);

            if (clear && asyncIo)
                await buffer.ClearAsync(0, unit, default);
            else if (clear)
                buffer.Clear(0, unit);
            else if (asyncIo)
                await buffer.WriteAsync(0, expected, default);
            else
                buffer.Write(0, expected.AsSpan());

            Assert.Equal(unit, buffer.Read(0, actual, 0, unit));
            Assert.Equal(expected, actual);
            expected[7] = 123;
            buffer.Write(7, expected, 7, 1);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
    }

    [Fact]
    public void RemovedUnitIsColdAfterExpansion()
    {
        using var image = new SparseMemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        int unit = (int)fs.ClusterSize * 16;
        CreateCompressed(fs, 2 * unit);
        using var stream = NtfsTestVolume.OpenData(fs, "file", out var buffer);
        var data = Enumerable.Repeat((byte)84, 2 * unit).ToArray();
        buffer.Write(0, data, 0, data.Length);
        Assert.Equal(1, buffer.Read(unit, data, 0, 1));
        buffer.SetCapacity(unit);
        buffer.SetCapacity(unit * 2);
        // Inspect the unit directly, before the file stream masks uninitialized bytes.
        Assert.Equal(unit, buffer.Read(unit, data, 0, unit));
        Assert.Equal(new byte[unit], data.Take(unit));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ClearCrossesUnitBoundaries(bool asyncIo, bool partialEnds)
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int cluster = (int)fs.ClusterSize;
            int unit = cluster * 16;
            expected = Enumerable.Range(0, 4 * unit).Select(i => (byte)(21 + i / unit)).ToArray();
            CreateCompressed(fs, expected.Length);
            using var stream = NtfsTestVolume.OpenData(fs, "file", out var buffer);
            buffer.Write(0, expected, 0, expected.Length);

            var actual = new byte[expected.Length];
            Assert.Equal(1, buffer.Read(2 * unit, actual, 0, 1));
            int start = partialEnds ? cluster : unit;
            int count = expected.Length - 2 * start;
            if (asyncIo)
                await buffer.ClearAsync(start, count, default);
            else
                buffer.Clear(start, count);
            Array.Clear(expected, start, count);
            Assert.Equal(actual.Length, buffer.Read(0, actual, 0, actual.Length));
            Assert.Equal(expected, actual);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
        Assert.Equal(2, reopened.GetAllocatedClustersCount("file"));
    }

    [Theory]
    [InlineData("raw", false)]
    [InlineData("raw", true)]
    [InlineData("compressed", false)]
    [InlineData("compressed", true)]
    [InlineData("sparse", false)]
    [InlineData("sparse", true)]
    public void TruncateAndExpandRetainsUnitContents(string storage, bool boundary)
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        int retained;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int unit = (int)fs.ClusterSize * 16;
            expected = new byte[2 * unit];
            new Random(313).NextBytes(expected);
            if (storage != "raw")
            {
                for (int i = 0; i < unit; i++)
                    expected[i] = storage == "sparse" ? (byte)0 : (byte)45;
            }

            retained = boundary ? unit : unit / 2 - 7;
            CreateCompressed(fs, expected.Length);
            using var stream = fs.OpenFile("file", FileMode.Open);
            stream.Write(expected, 0, expected.Length);
            stream.SetLength(retained);
        }

        using (var fs = new NtfsFileSystem(image))
        {
            Assert.Equal(expected.Take(retained), fs.ReadAllBytes("file"));
            using var stream = fs.OpenFile("file", FileMode.Open);
            stream.SetLength(expected.Length);
            Array.Clear(expected, retained, expected.Length - retained);
            Assert.Equal(expected, fs.ReadAllBytes("file"));
            stream.Position = expected.Length - 1;
            stream.WriteByte(101);
            expected[expected.Length - 1] = 101;
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
    }

    [Fact]
    public void CompressedExtentsDescribeLogicalUnitsAndClipAtEof()
    {
        using var image = new SparseMemoryStream();
        int unit;
        void Verify(NtfsFileSystem fs, int unitSize)
        {
            using var stream = fs.OpenFile("file", FileMode.Open, FileAccess.Read);
            Assert.Equal(new[] { new StreamExtent(unitSize, unitSize), new StreamExtent(3L * unitSize, 17) }, stream.Extents);
            Assert.Equal(new[] { new StreamExtent(2L * unitSize - 5, 5), new StreamExtent(3L * unitSize, 9) },
                stream.GetExtentsInRange(2L * unitSize - 5, unitSize + 14));
            Assert.Equal(2, fs.GetAllocatedClustersCount("file"));
        }
        using (var fs = NtfsTestVolume.Format(image))
        {
            unit = (int)fs.ClusterSize * 16;
            CreateCompressed(fs, 3 * unit + 17);
            using (var stream = fs.OpenFile("file", FileMode.Open))
            {
                stream.Position = unit;
                stream.WriteByte(91);
                stream.Position = 3 * unit;
                stream.WriteByte(73);
            }
            Verify(fs, unit);
        }
        using var cold = new NtfsFileSystem(image);
        Verify(cold, unit);
    }
}
