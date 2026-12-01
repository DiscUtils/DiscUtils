using System;
using System.IO;
using System.Linq;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class LargeClusterTest
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 8)]
    public void DirectoryIndexBlocksCanBeReleasedAndReused(bool largeClusters, int units)
    {
        using Stream image = largeClusters ? Journal.NtfsJournalWindowsSampleTest.LoadVolume("s64k") : new SparseMemoryStream();
        if (largeClusters)
        {
            Assert.Equal(NtfsJournalStatus.NeedsReplay, NtfsJournal.Analyze(image).Status);
            Assert.True(NtfsJournal.Replay(image).Replayed);
            Assert.Equal(NtfsJournalStatus.Clean, NtfsJournal.Analyze(image).Status);
        }

        string Name(int i) => $"idx/f{i:D4}";
        int[] ActiveBlocks(NtfsFileSystem fs)
        {
            var dir = fs.GetDirectory(fs.GetDirectoryEntry("idx")!.Value.Reference);
            var root = dir.GetStream(AttributeType.IndexRoot, "$I30")!.Value.GetContent<IndexRoot>();
            var bpb = dir.Context.BiosParameterBlock;
            Assert.Equal(largeClusters ? -12 : 1, unchecked((sbyte)bpb.RawIndexBufferSize));
            Assert.Equal(4096, bpb.IndexBufferSize);
            Assert.Equal((uint)bpb.IndexBufferSize, root.IndexAllocationSize);
            Assert.Equal(units, root.RawClustersPerIndexRecord);
            using var bits = dir.OpenStream(AttributeType.Bitmap, "$I30", FileAccess.Read);
            var bitmap = new byte[bits.Length];
            bits.ReadExactly(bitmap.AsSpan());
            var active = Enumerable.Range(0, bitmap.Length * 8).Where(i => (bitmap[i / 8] & 1 << (i % 8)) != 0).ToArray();
            using var blocks = dir.OpenStream(AttributeType.IndexAllocation, "$I30", FileAccess.Read);
            var header = new byte[24];
            foreach (int blockIndex in active)
            {
                blocks.Position = (long)blockIndex * root.IndexAllocationSize;
                blocks.ReadExactly(header.AsSpan());
                Assert.Equal("INDX"u8.ToArray(), header.Take(4));
                Assert.Equal((long)blockIndex * units, EndianUtilities.ToInt64LittleEndian(header, 16));
            }
            return active;
        }

        int[] initial, retained;
        using (var fs = largeClusters ? new NtfsFileSystem(image) : NtfsTestVolume.Format(image))
        {
            fs.CreateDirectory("idx");
            for (int i = 0; i < 180; i++)
                fs.OpenFile(Name(i), FileMode.CreateNew).Dispose();
            initial = ActiveBlocks(fs);
            Assert.True(initial.Length > 2);
        }
        using (var fs = new NtfsFileSystem(image))
        {
            Assert.Equal(180, fs.GetFiles("idx").Count());
            for (int i = 0; i < 160; i++)
                fs.DeleteFile(Name(i));
            retained = ActiveBlocks(fs);
            Assert.True(retained.Length < initial.Length);
            for (int i = 180; i < 340; i++)
                fs.OpenFile(Name(i), FileMode.CreateNew).Dispose();
        }
        using var cold = new NtfsFileSystem(image);
        Assert.NotEmpty(ActiveBlocks(cold).Intersect(initial.Except(retained)));
        Assert.Equal(180, cold.GetFiles("idx").Count());
        Assert.False(cold.FileExists(Name(159)));
        Assert.All(Enumerable.Range(160, 180), i => Assert.True(cold.FileExists(Name(i))));
    }
}
