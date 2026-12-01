using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

/// <summary>
/// Setting the volume label of an NTFS volume (the <c>$VOLUME_NAME</c> attribute of <c>$Volume</c>).
/// </summary>
public class NtfsVolumeLabelTest
{
    private const string FilePath = @"dir\file.bin";

    private static readonly byte[] FileContent = Enumerable.Range(0, 10000).Select(i => (byte)(i * 7)).ToArray();

    private static MemoryStream FormatVolume(string label)
    {
        var volume = new MemoryStream();
        volume.SetLength(16 * 1024 * 1024);
        var geometry = Geometry.FromCapacity(volume.Length);
        using var ntfs = NtfsFileSystem.Format(volume, label, geometry, 0, geometry.TotalSectorsLong);
        return volume;
    }

    private static void WriteTestFile(NtfsFileSystem ntfs)
    {
        ntfs.CreateDirectory("dir");
        using var file = ntfs.OpenFile(FilePath, FileMode.CreateNew, FileAccess.ReadWrite);
        file.Write(FileContent, 0, FileContent.Length);
    }

    private static void AssertTestFileIntact(NtfsFileSystem ntfs)
    {
        using var file = ntfs.OpenFile(FilePath, FileMode.Open, FileAccess.Read);
        var content = new byte[file.Length];
        file.ReadExactly(content, 0, content.Length);
        Assert.Equal(FileContent, content);
    }

    private static void AssertVolumeConsistent(MemoryStream volume)
    {
        var report = new StringWriter();
        Assert.True(new NtfsFileSystemChecker(volume).Check(report, ReportLevels.Errors), report.ToString());

        // $Volume is one of the MFT records mirrored in $MFTMirr, and both copies must stay identical.
        var image = volume.ToArray();
        var clusterSize = EndianUtilities.ToUInt16LittleEndian(image, 0x0B) * image[0x0D];
        var clustersPerRecord = (sbyte)image[0x40];
        var recordSize = clustersPerRecord >= 0 ? clustersPerRecord * clusterSize : 1 << -clustersPerRecord;
        var recordOffset = MasterFileTable.VolumeIndex * recordSize;
        var mftRecord = image.AsSpan((int)(EndianUtilities.ToInt64LittleEndian(image, 0x30) * clusterSize + recordOffset), recordSize);
        var mirrorRecord = image.AsSpan((int)(EndianUtilities.ToInt64LittleEndian(image, 0x38) * clusterSize + recordOffset), recordSize);
        Assert.True(mftRecord.SequenceEqual(mirrorRecord), "$MFTMirr does not match $MFT for $Volume");
    }

    [Fact]
    public void SetLabel_LongerThenShorter_PersistsAndKeepsFiles()
    {
        using var volume = FormatVolume("Initial");

        const string longer = "A longer label, 32 characters ok";
        Assert.Equal(32, longer.Length);

        using (var ntfs = new NtfsFileSystem(volume))
        {
            Assert.Equal("Initial", ntfs.VolumeLabel);
            WriteTestFile(ntfs);

            ntfs.VolumeLabel = longer;
            Assert.Equal(longer, ntfs.VolumeLabel);
        }

        using (var ntfs = new NtfsFileSystem(volume))
        {
            Assert.Equal(longer, ntfs.VolumeLabel);

            ntfs.VolumeLabel = "Short";
            Assert.Equal("Short", ntfs.VolumeLabel);
        }

        using (var ntfs = new NtfsFileSystem(volume))
        {
            Assert.Equal("Short", ntfs.VolumeLabel);
            AssertTestFileIntact(ntfs);
        }

        AssertVolumeConsistent(volume);
    }

    [Fact]
    public void SetLabel_NonAscii_RoundTrips()
    {
        using var volume = FormatVolume("Initial");

        const string label = "Donn\u00e9es \u00e9t\u00e9 \u2603 \u65e5\u672c";

        using (var ntfs = new NtfsFileSystem(volume))
        {
            ntfs.VolumeLabel = label;
        }

        using (var ntfs = new NtfsFileSystem(volume))
        {
            Assert.Equal(label, ntfs.VolumeLabel);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void SetLabel_EmptyOrNull_ClearsLabel(string? newLabel)
    {
        using var volume = FormatVolume("Initial");

        using (var ntfs = new NtfsFileSystem(volume))
        {
            WriteTestFile(ntfs);

            ntfs.VolumeLabel = newLabel;

            // The $VOLUME_NAME attribute is kept with zero length (a missing attribute would read as null).
            Assert.Equal(string.Empty, ntfs.VolumeLabel);
        }

        using (var ntfs = new NtfsFileSystem(volume))
        {
            Assert.Equal(string.Empty, ntfs.VolumeLabel);
            AssertTestFileIntact(ntfs);

            ntfs.VolumeLabel = "Relabeled";
        }

        using (var ntfs = new NtfsFileSystem(volume))
        {
            Assert.Equal("Relabeled", ntfs.VolumeLabel);
        }

        AssertVolumeConsistent(volume);
    }

    [Fact]
    public void SetLabel_AttributeMissing_CreatesIt()
    {
        using var volume = FormatVolume("Initial");

        using (var ntfs = new NtfsFileSystem(volume))
        {
            var volumeFile = ntfs.GetFile(MasterFileTable.VolumeIndex);
            volumeFile.RemoveStream(Assert.NotNull(volumeFile.GetStream(AttributeType.VolumeName, null)));
            volumeFile.UpdateRecordInMft();
        }

        using (var ntfs = new NtfsFileSystem(volume))
        {
            Assert.Null(ntfs.VolumeLabel);

            ntfs.VolumeLabel = "Created";
            Assert.Equal("Created", ntfs.VolumeLabel);
        }

        using (var ntfs = new NtfsFileSystem(volume))
        {
            Assert.Equal("Created", ntfs.VolumeLabel);
        }

        AssertVolumeConsistent(volume);
    }

    [Fact]
    public void SetLabel_TooLong_Throws()
    {
        using var volume = FormatVolume("Initial");
        using var ntfs = new NtfsFileSystem(volume);
        var image = volume.ToArray();

        var ex = Assert.Throws<ArgumentException>(() => ntfs.VolumeLabel = new string('x', 33));
        Assert.Equal("value", ex.ParamName);

        Assert.Equal("Initial", ntfs.VolumeLabel);
        Assert.True(image.AsSpan().SequenceEqual(volume.ToArray()));
    }

    [Fact]
    public void SetLabel_ReadOnlyVolume_Throws()
    {
        using var writable = FormatVolume("Initial");
        var image = writable.ToArray();

        using var volume = new MemoryStream(image, writable: false);
        using var ntfs = new NtfsFileSystem(volume);
        Assert.False(ntfs.CanWrite);

        Assert.Throws<IOException>(() => ntfs.VolumeLabel = "Changed");

        Assert.Equal("Initial", ntfs.VolumeLabel);
        Assert.True(image.AsSpan().SequenceEqual(writable.ToArray()));
    }
}
