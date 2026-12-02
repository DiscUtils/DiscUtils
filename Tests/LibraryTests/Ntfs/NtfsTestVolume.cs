using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

internal static class NtfsTestVolume
{
    public static NtfsFileSystem Format(Stream image)
    {
        var geometry = Geometry.FromCapacity(16L * 1024 * 1024);
        return NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong);
    }

    public static NtfsFileSystem RemountReadOnly(MemoryStream image)
        => new(new MemoryStream(image.ToArray(), writable: false));

    public static NtfsFileStream WrapFile(NtfsFileSystem fs, string path, Func<SparseStream, SparseStream> wrap)
    {
        var entry = fs.GetDirectoryEntry(path)!.Value;
        var file = fs.GetFile(entry.Reference);
        var data = file.OpenStream(AttributeType.Data, null, FileAccess.ReadWrite);
        return new NtfsFileStream(entry, file, wrap(data));
    }

    // Keep an entry stream open to persist changes made directly to its attribute buffer.
    public static SparseStream OpenData(NtfsFileSystem fs, string path, out IBuffer buffer)
    {
        var entry = fs.GetMasterFileTable()[fs.GetFileId(path) & 0x0000ffffffffffffL];
        var data = entry.EnumerateAttributes(AttributeType.Data).Single(a => string.IsNullOrEmpty(a.Name));
        buffer = entry.GetRawBuffer(data);
        return entry.Open(data, FileAccess.ReadWrite);
    }
}
