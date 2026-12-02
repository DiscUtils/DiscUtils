using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class AsyncFlushTest
{
    private static readonly DateTime Earlier = new(2001, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("resident", false)]
    [InlineData("resident", true)]
    [InlineData("nonresident", false)]
    [InlineData("nonresident", true)]
    [InlineData("named", false)]
    [InlineData("named", true)]
    [InlineData("sparse", false)]
    [InlineData("sparse", true)]
    [InlineData("compressed", false)]
    [InlineData("compressed", true)]
    public async Task PublishesDataAndOpeningNameBeforeClose(string layout, bool asyncFlush)
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        int cluster = (int)fs.ClusterSize;
        using (fs.OpenFile("file", FileMode.CreateNew, FileAccess.ReadWrite,
            new NewFileOptions(layout == "compressed", false, null))) { }
        var path = "file";
        if (layout == "named")
        {
            fs.WriteAllBytes("file", new byte[13]);
            path = "file:alternate";
            fs.OpenFile(path, FileMode.CreateNew).Dispose();
        }
        if (layout == "sparse")
            fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
        fs.SetLastWriteTimeUtc("file", Earlier);
        var creation = fs.GetCreationTimeUtc("file");
        using var handle = fs.OpenFile(path, FileMode.Open);
        int offset = layout == "sparse" ? cluster : 0;
        int written = layout switch
        {
            "nonresident" => 2 * cluster,
            "sparse" => cluster,
            "compressed" => 16 * cluster,
            _ => 37
        };
        int initialized = offset + written;
        int length = layout switch
        {
            "nonresident" => initialized + cluster,
            "sparse" => 16 * cluster,
            _ => initialized
        };
        var expected = new byte[length];
        var payload = Enumerable.Repeat((byte)41, written).ToArray();
        payload.CopyTo(expected, offset);
        handle.Position = offset;
        handle.Write(payload, 0, payload.Length);
        handle.SetLength(length);

        var mount = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference).Context;
        DateTime changeTime;
        using (NtfsTransaction.Begin(mount))
        {
            changeTime = NtfsTransaction.CurrentFor(mount).Timestamp;
            if (asyncFlush)
                await handle.FlushAsync();
            else
                handle.Flush();
        }
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        var entry = copy.GetDirectoryEntry("file")!.Value;
        var file = copy.GetFile(entry.Reference);
        var attr = file.GetAttribute(AttributeType.Data, layout == "named" ? "alternate" : null);
        long allocated = layout is "resident" or "named" ? 40 : length;
        Assert.Equal(length, attr.Length);
        Assert.Equal(initialized, attr.PrimaryRecord.InitializedDataLength);
        Assert.Equal(allocated, attr.PrimaryRecord.AllocatedLength);
        if (layout is "sparse" or "compressed")
        {
            Assert.Equal(cluster, attr.CompressedDataSize);
            Assert.Equal(1, copy.GetAllocatedClustersCount(path));
        }
        Assert.Equal(expected, copy.ReadAllBytes(path));
        long unnamedLength = layout == "named" ? 13 : length;
        long unnamedAllocated = layout == "named" ? 16 : allocated;
        foreach (bool useDirectory in new[] { false, true })
        {
            copy.NtfsOptions.FileLengthFromDirectoryEntries = useDirectory;
            Assert.Equal(unnamedLength, copy.GetFileLength("file"));
            Assert.Equal(length, copy.GetFileLength(path));
        }
        var si = file.StandardInformation;
        Assert.Equal(creation, si.CreationTime);
        Assert.NotEqual(Earlier, si.ModificationTime);
        Assert.Equal(si.ModificationTime, si.LastAccessTime);
        Assert.Equal(changeTime, si.MftChangedTime);
        foreach (var name in new[] { file.GetFileNameRecord("file", freshened: false), entry.Details })
        {
            Assert.Equal((ulong)unnamedLength, name.RealSize);
            Assert.Equal((ulong)unnamedAllocated, name.AllocatedSize);
            Assert.Equal(si.CreationTime, name.CreationTime);
            Assert.Equal(si.LastAccessTime, name.LastAccessTime);
            Assert.Equal(si.ModificationTime, name.ModificationTime);
            Assert.Equal(changeTime, name.MftChangedTime);
        }
    }

    [Fact]
    public async Task UpdatesOnlyTheOpeningHardLink()
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("first", [1, 2]);
        fs.CreateHardLink("first", "second");
        using var handle = fs.OpenFile("second", FileMode.Open);
        handle.SetLength(7);
        await handle.FlushAsync();
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        copy.NtfsOptions.FileLengthFromDirectoryEntries = true;
        Assert.Equal(2, copy.GetFileLength("first"));
        Assert.Equal(7, copy.GetFileLength("second"));
        copy.NtfsOptions.FileLengthFromDirectoryEntries = false;
        Assert.Equal(7, copy.GetFileLength("first"));
        var file = copy.GetFile(copy.GetDirectoryEntry("second")!.Value.Reference);
        Assert.Equal(7UL, file.GetFileNameRecord("second", false).RealSize);
        Assert.Equal(2UL, file.GetFileNameRecord("first", false).RealSize);
    }

    [Theory]
    [InlineData(FileAccess.Read)]
    [InlineData(FileAccess.ReadWrite)]
    public async Task CleanFlushRefreshesAccessAndChangeTime(FileAccess access)
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("file", [1]);
        using var handle = fs.OpenFile("file", FileMode.Open, access);
        if (handle.CanWrite)
            handle.WriteByte(3);
        await handle.FlushAsync();

        fs.SetLastWriteTimeUtc("file", Earlier);
        fs.SetLastAccessTimeUtc("file", Earlier);
        var mount = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference).Context;
        using var scope = NtfsTransaction.Begin(mount);
        await handle.FlushAsync();
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        var si = copy.GetFileStandardInformation("file");
        Assert.Equal(Earlier, si.LastWriteTime);
        Assert.NotEqual(Earlier, si.LastAccessTime);
        Assert.Equal(NtfsTransaction.CurrentFor(mount).Timestamp, si.ChangeTime);
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("pending")]
    [InlineData("pre-cancel")]
    [InlineData("cancel pending")]
    [InlineData("fault")]
    [InlineData("late cancel")]
    public async Task InnerFlushControlsPublication(string outcome)
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("file", [1]);
        fs.SetLastWriteTimeUtc("file", Earlier);
        var mount = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference).Context;
        using var source = new CancellationTokenSource();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        NtfsTransaction? operation = null;
        var expectedToken = source.Token;
        int calls = 0;
        Task InnerFlush(CancellationToken token)
        {
            calls++;
            Assert.Equal(expectedToken, token);
            operation = NtfsTransaction.CurrentFor(mount);
            Assert.NotNull(operation);
            if (outcome == "pre-cancel" || calls > 1)
            {
                Assert.False(token.IsCancellationRequested);
                return Task.CompletedTask;
            }
            if (outcome == "late cancel")
            {
                // Complete the inner task, then cancel before the wrapper can publish.
                gate.SetResult(true);
                source.Cancel();
                return gate.Task;
            }
            return outcome == "inline" ? Task.CompletedTask : WaitForRelease(token);
        }
        async Task WaitForRelease(CancellationToken token)
        {
            await gate.Task.ConfigureAwait(false);
            if (outcome == "cancel pending")
                token.ThrowIfCancellationRequested();
        }
        using var handle = NtfsTestVolume.WrapFile(fs, "file", data => new ControlledFlushStream(data, InnerFlush));
        handle.Position = 1;
        handle.WriteByte(2);
        var before = image.ToArray();
        if (outcome == "pre-cancel")
            source.Cancel();
        var flush = handle.FlushAsync(source.Token);
        Assert.Null(NtfsTransaction.CurrentFor(mount));
        if (outcome is "inline" or "late cancel")
            Assert.True(flush.IsCompleted);
        else if (outcome == "pre-cancel")
            Assert.Equal(0, calls);
        else
        {
            Assert.Equal(1, calls);
            Assert.False(flush.IsCompleted);
            Assert.True(before.AsSpan().SequenceEqual(image.ToArray()));
            switch (outcome)
            {
                case "fault":
                    gate.SetException(new IOException("inner flush"));
                    break;
                case "cancel pending":
                    source.Cancel();
                    gate.SetResult(true);
                    break;
                default:
                    gate.SetResult(true);
                    break;
            }
        }
        if (outcome is "pre-cancel" or "cancel pending" or "fault")
        {
            if (outcome == "fault")
                await Assert.ThrowsAsync<IOException>(() => flush);
            else
            {
                var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flush);
                Assert.Equal(source.Token, exception.CancellationToken);
                Assert.True(flush.IsCanceled);
            }
            Assert.True(before.AsSpan().SequenceEqual(image.ToArray()));
            Assert.Null(NtfsTransaction.CurrentFor(mount));
            using var retry = new CancellationTokenSource();
            expectedToken = retry.Token;
            await handle.FlushAsync(retry.Token);
        }
        else
            await flush;

        Assert.Equal(outcome is "cancel pending" or "fault" ? 2 : 1, calls);
        Assert.Null(NtfsTransaction.CurrentFor(mount));
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(new byte[] { 1, 2 }, copy.ReadAllBytes("file"));
        var si = copy.GetFileStandardInformation("file");
        Assert.NotEqual(Earlier, si.LastWriteTime);
        Assert.Equal(operation!.Timestamp, si.ChangeTime);
        Assert.Equal(operation.Timestamp, copy.GetDirectoryEntry("file")!.Value.Details.MftChangedTime);
    }

    private sealed class ControlledFlushStream(SparseStream data, Func<CancellationToken, Task> flush)
        : WrappingMappedStream<SparseStream>(data, Ownership.Dispose, null)
    {
        public override Task FlushAsync(CancellationToken token) => flush(token);

        public override void Flush() => throw new InvalidOperationException("Expected an asynchronous inner flush");
    }

    [Fact]
    public async Task DisposedHandleChecksOpenBeforeCancellation()
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        var handle = fs.OpenFile("file", FileMode.Create);
        handle.Dispose();
        var mount = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference).Context;
        Assert.Throws<ObjectDisposedException>(() => handle.Flush());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => handle.FlushAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => handle.FlushAsync(new CancellationToken(true)));
        Assert.Null(NtfsTransaction.CurrentFor(mount));
    }

    [Theory]
    [InlineData("first")]
    [InlineData("parent")]
    [InlineData("child")]
    public async Task RetriesARejectedMetadataWrite(string target)
    {
        using var image = new MemoryStream();
        using var disk = new RejectWriteStream(image);
        using var fs = NtfsTestVolume.Format(disk);
        fs.CreateDirectory("parent");
        // Put the child in a different MFT cluster from its parent.
        for (int i = 0; i < 8; ++i)
            fs.OpenFile("pad" + i, FileMode.CreateNew).Dispose();
        const string path = "parent/file";
        fs.WriteAllBytes(path, [1]);
        using var handle = fs.OpenFile(path, FileMode.Open);
        var child = fs.GetFile(fs.GetDirectoryEntry(path)!.Value.Reference);
        var parent = fs.GetFile(fs.GetDirectoryEntry("parent")!.Value.Reference);
        var mft = child.Context.Mft;
        long Address(DiscUtils.Ntfs.File file) =>
            mft.DataAttribute.OffsetToAbsolutePos(mft.GetRecordOffset(file.MftReference));
        Assert.NotEqual(Address(child) / fs.ClusterSize, Address(parent) / fs.ClusterSize);
        handle.Position = 1;
        handle.WriteByte(7);
        disk.RejectAt = target == "first" ? -1 : Address(target == "parent" ? parent : child);
        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => handle.FlushAsync());
            Assert.Equal("Rejected metadata write", failure.Message);
            Assert.Null(disk.RejectAt);
        }
        finally
        {
            // A missing flush write should fail its assertion before Dispose writes.
            disk.RejectAt = null;
        }
        Assert.Null(NtfsTransaction.CurrentFor(child.Context));

        // A dirty retry must call Modified again, even if the first attempt already
        // edited the in-memory SI before its record write failed.
        var si = child.StandardInformation;
        si.ModificationTime = Earlier;
        child.GetStream(AttributeType.StandardInformation, null)!.Value.SetContent(si);
        await handle.FlushAsync();
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(new byte[] { 1, 7 }, copy.ReadAllBytes(path));
        Assert.NotEqual(Earlier, copy.GetFileStandardInformation(path).LastWriteTime);
        Assert.Equal(2UL, copy.GetDirectoryEntry(path)!.Value.Details.RealSize);
    }

    private sealed class RejectWriteStream(MemoryStream image)
        : WrappingMappedStream<MemoryStream>(image, Ownership.None, null)
    {
        public long? RejectAt { get; set; }

        private void CheckWrite(int count)
        {
            if (RejectAt is long offset && (offset < 0 || (Position <= offset && offset < Position + count)))
            {
                RejectAt = null;
                throw new IOException("Rejected metadata write");
            }
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            CheckWrite(buffer.Length);
            base.Write(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            CheckWrite(count);
            base.Write(buffer, offset, count);
        }
    }
}
