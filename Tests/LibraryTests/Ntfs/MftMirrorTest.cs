using System;
using System.IO;
using System.Linq;
using DiscUtils.Core.WindowsSecurity.AccessControl;
using DiscUtils.Ntfs;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;

namespace LibraryTests.Ntfs;

public class MftMirrorTest
{
    [Theory]
    [InlineData(512, 1024, 4)]
    [InlineData(4096, 4096, 4)]
    [InlineData(4096, 1024, 4)]
    [InlineData(8192, 1024, 8)]
    [InlineData(65536, 1024, 16)]
    public void WholeRecordGeometry(int cluster, int record, int count) =>
        Assert.Equal(count, MasterFileTable.GetMirrorRecordCount(cluster, record));

    private static byte[] ReadAt(Stream volume, long position, long length)
    {
        volume.Position = position;
        var bytes = new byte[checked((int)length)];
        volume.ReadExactly(bytes, 0, bytes.Length);
        return bytes;
    }

    [Theory]
    [InlineData(65536, 65536, 15, true)]
    [InlineData(65536, 65536, 16, false)]
    [InlineData(5632, 5632, 4, true)]
    [InlineData(5632, 5632, 5, false)]
    [InlineData(65536, 5632, 4, true)]
    [InlineData(65536, 5632, 5, false)]
    [InlineData(65536, 512, 0, false)]
    public void WriteChangesOnlyOneCompleteEligibleSlot(int logical, int initialized, int slot, bool eligible)
    {
        using var image = Journal.NtfsJournalWindowsSampleTest.LoadVolume("s64k");
        Assert.True(NtfsJournal.Replay(image).Replayed);
        using var fs = new NtfsFileSystem(image);
        var context = fs.GetFile(0).Context;
        var mft = context.Mft;
        var bpb = context.BiosParameterBlock;
        var data = (NonResidentAttributeRecord)mft.GetRecord(1, false).GetAttribute(AttributeType.Data);
        data.DataLength = logical;
        data.InitializedDataLength = initialized;
        long mirror = bpb.MftMirrorCluster * fs.ClusterSize;
        var expected = ReadAt(image, mirror, fs.ClusterSize);
        var primaryPosition = bpb.MftCluster * fs.ClusterSize + slot * mft.RecordSize;
        var original = ReadAt(image, primaryPosition, mft.RecordSize);
        // Inspect even an unused slot without asking the allocator for a new file.
        var record = mft.GetRecord(slot, false, true);
        record.HardLinkCount++;
        var usa = record.UpdateSequenceNumber;
        mft.WriteRecord(record);
        Assert.Equal(usa + 1, (int)record.UpdateSequenceNumber);
        var primary = ReadAt(image, primaryPosition, mft.RecordSize);
        Assert.False(original.SequenceEqual(primary));
        if (eligible)
        {
            primary.CopyTo(expected, slot * mft.RecordSize);
        }
        Assert.Equal(expected, ReadAt(image, mirror, expected.Length));
        Assert.Equal(logical, data.DataLength);
        Assert.Equal(initialized, data.InitializedDataLength);
        Assert.Equal(fs.ClusterSize, data.AllocatedLength);
    }

    [Fact]
    public void FourRecordMirrorCanSpanMultipleClusters()
    {
        using var image = Journal.NtfsJournalWindowsSampleTest.LoadVolume("s512");
        Assert.True(NtfsJournal.Replay(image).Replayed);
        using var fs = new NtfsFileSystem(image);
        var context = fs.GetFile(0).Context;
        var geo = context.BiosParameterBlock;
        var size = geo.MftRecordSize;
        Assert.True(size > fs.ClusterSize);
        long mirror = geo.MftMirrorCluster * fs.ClusterSize;
        var expected = ReadAt(image, mirror, 4 * size);
        fs.VolumeLabel = "F19";
        var primary = ReadAt(image, geo.MftCluster * fs.ClusterSize + 3 * size, size);
        Assert.False(expected.AsSpan(3 * size).SequenceEqual(primary));
        primary.CopyTo(expected, 3 * size);
        Assert.Equal(expected, ReadAt(image, mirror, expected.Length));

        // The last sector of the record belongs to a different allocation bit.
        context.ClusterBitmap.Bitmap.MarkAbsent(geo.MftMirrorCluster + (4 * size - 1) / fs.ClusterSize);
        Assert.Throws<IOException>(() => context.Mft.WriteRecord(context.Mft.GetRecord(3, false)));
        Assert.Equal(primary, ReadAt(image, geo.MftCluster * fs.ClusterSize + 3 * size, size));
        Assert.Equal(expected, ReadAt(image, mirror, expected.Length));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unused")]
    [InlineData("sparse")]
    [InlineData("overlap")]
    [InlineData("bitmap-overlap")]
    [InlineData("bpb")]
    [InlineData("primary-bpb")]
    [InlineData("last-vcn")]
    [InlineData("truncated-run")]
    [InlineData("outside")]
    [InlineData("length")]
    [InlineData("free")]
    public void UnqualifiedDestinationRejectsWriteBeforePrimarySerialization(string fault)
    {
        using var image = new SparseMemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        var context = fs.GetFile(0).Context;
        var bpb = context.BiosParameterBlock;
        var mft = context.Mft;
        var record = mft.GetRecord(3, false);
        var baseFile = mft.GetRecord(1, false);
        var data = (NonResidentAttributeRecord)baseFile.GetAttribute(AttributeType.Data);
        long mirrorPosition = bpb.MftMirrorCluster * fs.ClusterSize;
        long primaryPosition = bpb.MftCluster * fs.ClusterSize;
        var run = data.DataRuns.Single();
        switch (fault)
        {
            case "missing": baseFile.RemoveAttribute(data.AttributeId); break;
            case "unused": baseFile.Flags &= ~FileRecordFlags.InUse; break;
            case "sparse": data.DataRuns[0] = new DataRun(0, 1, true); break;
            case "overlap": run.RunOffset = bpb.MftMirrorCluster = bpb.MftCluster; break;
            case "bitmap-overlap":
                var bitmap = (NonResidentAttributeRecord)mft.GetRecord(0, false).GetAttribute(AttributeType.Bitmap);
                run.RunOffset = bpb.MftMirrorCluster = bitmap.DataRuns[0].RunOffset;
                break;
            case "primary-bpb": bpb.MftCluster = bpb.MftMirrorCluster; break;
            case "bpb": run.RunOffset++; break;
            case "last-vcn": data.LastVcn++; break;
            case "truncated-run": data.DataRuns.Clear(); break;
            case "outside": run.RunOffset = bpb.MftMirrorCluster = image.Length / fs.ClusterSize; break;
            case "length": data.InitializedDataLength = data.DataLength + 1; break;
            case "free": context.ClusterBitmap.Bitmap.MarkAbsent(bpb.MftMirrorCluster); break;
        }
        var primary = ReadAt(image, primaryPosition, 4 * mft.RecordSize);
        var mirror = ReadAt(image, mirrorPosition, 4 * mft.RecordSize);
        var usa = record.UpdateSequenceNumber;
        Assert.Throws<IOException>(() => mft.WriteRecord(record));
        Assert.Equal(usa, record.UpdateSequenceNumber);
        Assert.Equal(primary, ReadAt(image, primaryPosition, primary.Length));
        Assert.Equal(mirror, ReadAt(image, mirrorPosition, mirror.Length));
    }

    // Synthetic layouts exercise the DiscUtils writer contract on an established volume.
    [Theory]
    [InlineData(3, false)]
    [InlineData(5, true)]
    public void MissingMirrorFileIsCheckedOnlyForNominallyEligibleWrites(int slot, bool succeeds)
    {
        using var image = Journal.NtfsJournalWindowsSampleTest.LoadVolume("s512");
        Assert.True(NtfsJournal.Replay(image).Replayed);
        long primary, mirror;
        int size;
        using (var fs = new NtfsFileSystem(image))
        {
            var bpb = fs.GetFile(0).Context.BiosParameterBlock;
            size = bpb.MftRecordSize;
            primary = bpb.MftCluster * fs.ClusterSize;
            mirror = bpb.MftMirrorCluster * fs.ClusterSize;
        }
        // Remove the complete primary FILE 1, then reopen with cold record and block caches.
        image.Position = primary + size;
        image.Write(new byte[size], 0, size);
        using var cold = new NtfsFileSystem(image);
        var mft = cold.GetFile(0).Context.Mft;
        var target = mft.GetRecord(slot, false);
        var before = ReadAt(image, primary + slot * size, size);
        var mirrored = ReadAt(image, mirror, 4 * size);
        var usa = target.UpdateSequenceNumber;
        target.HardLinkCount++;
        if (succeeds)
        {
            mft.WriteRecord(target);
            Assert.Equal(usa + 1, (int)target.UpdateSequenceNumber);
            Assert.False(before.SequenceEqual(ReadAt(image, primary + slot * size, size)));
        }
        else
        {
            Assert.Throws<IOException>(() => mft.WriteRecord(target));
            Assert.Equal(usa, target.UpdateSequenceNumber);
            Assert.Equal(before, ReadAt(image, primary + slot * size, size));
        }
        Assert.Equal(mirrored, ReadAt(image, mirror, mirrored.Length));
    }

    [Theory]
    [InlineData("adjacent")]
    [InlineData("fragmented")]
    [InlineData("attribute-list")]
    public void QualifyEncodedMirrorLayoutBeforeWriting(string layout)
    {
        using var image = Journal.NtfsJournalWindowsSampleTest.LoadVolume("s512");
        Assert.True(NtfsJournal.Replay(image).Replayed);
        long primary, mirror;
        int size;
        using (var fs = new NtfsFileSystem(image))
        {
            var context = fs.GetFile(0).Context;
            var bpb = context.BiosParameterBlock;
            var file = context.Mft.GetRecord(1, false);
            var data = (NonResidentAttributeRecord)file.GetAttribute(AttributeType.Data);
            long cluster = fs.ClusterSize;
            size = context.Mft.RecordSize;
            primary = bpb.MftCluster * cluster;
            mirror = bpb.MftMirrorCluster * cluster;
            var start = data.DataRuns.Single().RunOffset;
            Assert.Equal(bpb.MftMirrorCluster, start);
            Assert.Equal(8, data.DataRuns[0].RunLength);
            if (layout == "attribute-list")
            {
                var list = new AttributeList();
                foreach (var attribute in file.Attributes)
                    list.Add(AttributeListRecord.FromAttribute(attribute, file.Reference));
                var bytes = new byte[list.Size];
                list.WriteTo(bytes);
                var id = file.CreateAttribute(AttributeType.AttributeList, null, false, AttributeFlags.None);
                ((ResidentAttributeRecord)file.GetAttribute(id)).DataBuffer.Write(0, bytes, 0, bytes.Length);
            }
            else
            {
                long last = start + 5;
                if (layout == "fragmented")
                {
                    var tail = ReadAt(image, last * cluster, 3 * cluster);
                    var moved = context.ClusterBitmap.AllocateClusters(3, -1, false, 0).Single();
                    Assert.Equal(3, moved.Count);
                    Assert.NotEqual(last, moved.Offset);
                    context.ClusterBitmap.Bitmap.MarkAbsentRange(last, 3);
                    last = moved.Offset;
                    image.Position = last * cluster;
                    image.Write(tail, 0, tail.Length);
                }
                data.DataRuns.Clear();
                data.DataRuns.Add(new DataRun(start, 2, false));
                data.DataRuns.Add(new DataRun(2, 3, false));
                data.DataRuns.Add(new DataRun(last - (start + 2), 3, false));
            }
            // Persist real mapping pairs/list entries and discard the construction-time caches.
            var encoded = new byte[size];
            file.ToBytes(encoded);
            image.Position = primary + size;
            image.Write(encoded, 0, size);
            image.Position = mirror + size;
            image.Write(encoded, 0, size);
        }

        using var cold = new NtfsFileSystem(image);
        var mft = cold.GetFile(0).Context.Mft;
        var target = mft.GetRecord(3, false);
        using var stream = cold.GetFile(MasterFileTable.MftMirrorIndex).OpenStream(AttributeType.Data, null, FileAccess.Read);
        var expected = ReadAt(stream, 0, stream.Length);
        var header = ReadAt(image, primary + size, size);
        using var bitmap = cold.GetFile(MasterFileTable.BitmapIndex).OpenStream(AttributeType.Data, null, FileAccess.Read);
        var allocation = ReadAt(bitmap, 0, bitmap.Length);
        var before = ReadAt(image, primary + 3 * size, size);
        var usa = target.UpdateSequenceNumber;
        target.HardLinkCount++;
        if (layout == "adjacent")
        {
            mft.WriteRecord(target);
            var changed = ReadAt(image, primary + 3 * size, size);
            Assert.False(before.SequenceEqual(changed));
            Assert.Equal(usa + 1, (int)target.UpdateSequenceNumber);
            changed.CopyTo(expected, 3 * size);
        }
        else
        {
            var error = Assert.Throws<IOException>(() => mft.WriteRecord(target));
            Assert.Contains("unsupported", error.Message);
            Assert.Equal(usa, target.UpdateSequenceNumber);
            Assert.Equal(before, ReadAt(image, primary + 3 * size, size));
        }
        Assert.Equal(header, ReadAt(image, primary + size, size));
        Assert.Equal(allocation, ReadAt(bitmap, 0, bitmap.Length));
        Assert.Equal(expected, ReadAt(stream, 0, stream.Length));
    }

    // Small native fixture is in the source tree. Root and $Secure must actually change.
    [Fact]
    public void RootAndSecurityUpdatesPersistIdenticalRecords()
    {
        using var image = Journal.NtfsJournalWindowsSampleTest.LoadVolume("s64k");
        Assert.True(NtfsJournal.Replay(image).Replayed);
        var stamp = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        var acl = new RawSecurityDescriptor("O:BAG:BAD:(A;;FA;;;S-1-5-21-1708537768-746137067-1060284298-12345)");
        byte[] before, mirrorBefore;
        using (var fs = new NtfsFileSystem(image))
        {
            using (fs.OpenFile("mirror-acl", FileMode.CreateNew)) { }
            var bpb = fs.GetFile(0).Context.BiosParameterBlock;
            before = ReadAt(image, bpb.MftCluster * fs.ClusterSize, fs.ClusterSize);
            mirrorBefore = ReadAt(image, bpb.MftMirrorCluster * fs.ClusterSize, fs.ClusterSize);
            fs.SetSecurity("mirror-acl", acl);
            fs.SetLastWriteTimeUtc("", stamp);
        }
        using var cold = new NtfsFileSystem(image);
        Assert.Equal(stamp, cold.GetLastWriteTimeUtc(""));
        Assert.Equal(acl.GetSddlForm(AccessControlSections.All), cold.GetSecurity("mirror-acl").GetSddlForm(AccessControlSections.All));
        var geo = cold.GetFile(0).Context.BiosParameterBlock;
        var after = ReadAt(image, geo.MftCluster * cold.ClusterSize, cold.ClusterSize);
        var mirrored = ReadAt(image, geo.MftMirrorCluster * cold.ClusterSize, cold.ClusterSize);
        long StoredSdsLength(byte[] prefix)
        {
            var secure = new FileRecord(cold.SectorSize);
            secure.FromBytes(prefix.AsSpan(9 * geo.MftRecordSize, geo.MftRecordSize).ToArray());
            return secure.GetAttribute(AttributeType.Data, "$SDS").DataLength;
        }
        Assert.True(StoredSdsLength(after) > StoredSdsLength(before));
        foreach (int i in new[] { 5, 9 })
        {
            int offset = i * geo.MftRecordSize;
            Assert.False(before.AsSpan(offset, geo.MftRecordSize).SequenceEqual(after.AsSpan(offset, geo.MftRecordSize)));
        }
        AssertMirrorContents(before, after, mirrorBefore, mirrored, geo.MftRecordSize);
    }

    private static void AssertMirrorContents(byte[] before, byte[] after, byte[] mirrorBefore, byte[] mirrored, int recordSize)
    {
        for (int i = 0; i < mirrored.Length / recordSize; i++)
        {
            var offset = i * recordSize;
            var primary = after.AsSpan(offset, recordSize);
            var changed = !primary.SequenceEqual(before.AsSpan(offset, recordSize));
            var expected = changed && i < 16 ? primary : mirrorBefore.AsSpan(offset, recordSize);
            Assert.True(expected.SequenceEqual(mirrored.AsSpan(offset, recordSize)), $"Mirror FILE {i}");
        }
    }

    private sealed class NativeMirrorTheoryAttribute : TheoryAttribute
    {
        public NativeMirrorTheoryAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISCUTILS_DATASET")))
                Skip = "Set DISCUTILS_DATASET to the Test-Fixtures dataset directory.";
        }
    }

    [NativeMirrorTheory]
    [InlineData("30-seed-c95bfcc2cb5746aaab5a90d3cc0953ab", 38)]
    [InlineData("20-security-d1f5eff52c9e43549e001e1e46ed71dc", 39)]
    public void NativeHighRecordsRemainOutsideMirror(string stage, int slot)
    {
        var path = Path.Combine(Environment.GetEnvironmentVariable("DISCUTILS_DATASET")!, "ntfs", "mft-mirror",
            "windows-server-2025", "512e-64k", $"win-build26100-512e-64k-{stage}.vhdx");
        using var source = System.IO.File.OpenRead(path);
        using var overlay = new SnapshotStream(source, Ownership.None);
        overlay.Snapshot();
        using var disk = new DiscUtils.Vhdx.Disk(overlay, Ownership.None);
        using var image = disk.Partitions!.Partitions.Single(p =>
        {
            using var stream = p.Open();
            return NtfsFileSystem.Detect(stream);
        }).Open();
        using var fs = new NtfsFileSystem(image);
        var context = fs.GetFile(0).Context;
        var geo = context.BiosParameterBlock;
        var mft = context.Mft;
        long mirror = geo.MftMirrorCluster * fs.ClusterSize;
        long primary = geo.MftCluster * fs.ClusterSize;
        var expected = ReadAt(image, mirror, fs.ClusterSize);
        var before = ReadAt(image, primary, fs.ClusterSize);
        if (slot == 38)
        {
            const string target = "f19-target.bin";
            var id = fs.GetFileId(target);
            Assert.Equal(slot, id & 0x0000ffffffffffffL);
            Assert.Equal(new byte[] { 0x11, 0x22, 0x33 }, fs.ReadAllBytes(target));
            using (var file = fs.OpenFile(target, FileMode.Open, FileAccess.Write))
                file.Write(new byte[] { 0xaa, 0xbb, 0xcc }, 0, 3);
            Assert.Equal(id, fs.GetFileId(target));
            Assert.Equal(new byte[] { 0xaa, 0xbb, 0xcc }, fs.ReadAllBytes(target));
        }
        else
        {
            var extension = mft.GetRecord(slot, false);
            Assert.Equal(mft.GetRecord(9, false).Reference, extension.BaseFile);
            // A split in the security-ID index changes its resident allocation bitmap in FILE 39.
            byte[] ReadIndexBitmap()
            {
                var stored = new FileRecord(fs.SectorSize);
                stored.FromBytes(ReadAt(image, primary + slot * mft.RecordSize, mft.RecordSize));
                var bits = (ResidentAttributeRecord)stored.GetAttribute(AttributeType.Bitmap, "$SII");
                var value = new byte[bits.DataLength];
                Assert.Equal(value.Length, bits.DataBuffer.Read(0, value, 0, value.Length));
                return value;
            }
            var bitsBefore = ReadIndexBitmap();
            for (int i = 0; i < 192 && ReadIndexBitmap().SequenceEqual(bitsBefore); i++)
            {
                fs.SetSecurity("f19-acl.bin", new RawSecurityDescriptor($"O:BAG:BAD:(A;;FA;;;S-1-5-21-1708537768-746137067-1060284298-{50000 + i})"));
            }
            Assert.False(bitsBefore.SequenceEqual(ReadIndexBitmap()));
        }
        var after = ReadAt(image, primary, fs.ClusterSize);
        var offset = slot * mft.RecordSize;
        Assert.False(before.AsSpan(offset, mft.RecordSize).SequenceEqual(after.AsSpan(offset, mft.RecordSize)));
        AssertMirrorContents(before, after, expected, ReadAt(image, mirror, expected.Length), mft.RecordSize);
    }
}
