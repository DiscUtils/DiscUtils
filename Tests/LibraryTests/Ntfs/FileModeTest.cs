using System;
using System.Collections.Generic;
using System.IO;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class FileModeTest
{
    public static IEnumerable<object[]> Cases()
    {
        foreach (FileMode mode in Enum.GetValues(typeof(FileMode)))
        {
            foreach (bool named in new[] { false, true })
            {
                yield return new object[] { mode, named, false, false };
                yield return new object[] { mode, named, true, true };
                if (named)
                    yield return new object[] { mode, true, true, false };
            }
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void OpenTargetsSelectedDataStream(FileMode mode, bool named, bool baseExists, bool targetExists)
    {
        using var image = new SparseMemoryStream();
        string path = named ? "file:stream" : "file";
        byte[] initial = { 1, 2, 3 };
        byte[] other = { 91, 92 };
        bool missing = !targetExists && mode is FileMode.Open or FileMode.Truncate;
        bool collision = targetExists && mode == FileMode.CreateNew;
        byte[] expected = initial;
        using (var fs = NtfsTestVolume.Format(image))
        {
            if (baseExists)
                fs.WriteAllBytes("file", named ? other : initial);
            if (named && targetExists)
                fs.WriteAllBytes(path, initial);

            if (missing)
                Assert.Throws<FileNotFoundException>(() => fs.OpenFile(path, mode));
            else if (collision)
                Assert.Throws<IOException>(() => fs.OpenFile(path, mode));
            else
            {
                using var stream = fs.OpenFile(path, mode, FileAccess.ReadWrite);
                bool retainsData = targetExists && mode != FileMode.Truncate && mode != FileMode.Create;
                Assert.Equal(retainsData ? initial.Length : 0, stream.Length);
                Assert.Equal(mode == FileMode.Append ? stream.Length : 0, stream.Position);
                stream.WriteByte(7);
                expected = !retainsData ? new byte[] { 7 } :
                    mode == FileMode.Append ? new byte[] { 1, 2, 3, 7 } : new byte[] { 7, 2, 3 };
            }
        }
        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(baseExists || !missing, reopened.FileExists("file"));
        if (!missing)
            Assert.Equal(expected, reopened.ReadAllBytes(path));
        else if (named && baseExists)
            Assert.DoesNotContain("stream", reopened.GetAlternateDataStreams("file"));
        if (named && (baseExists || !missing))
            Assert.Equal(baseExists ? other : Array.Empty<byte>(), reopened.ReadAllBytes("file"));
    }
}
