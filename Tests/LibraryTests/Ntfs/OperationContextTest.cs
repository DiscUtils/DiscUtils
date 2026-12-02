using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class OperationContextTest
{
    [Fact]
    public void ScopesFollowTheCurrentlyActiveMount()
    {
        var a = new NtfsContext();
        var b = new NtfsContext();
        Assert.Null(NtfsTransaction.CurrentFor(a));
        NtfsTransaction first;
        using (NtfsTransaction.Begin(a))
        {
            first = NtfsTransaction.CurrentFor(a);
            Assert.NotNull(first);
            using (NtfsTransaction.Begin(a))
                Assert.Same(first, NtfsTransaction.CurrentFor(a));

            Assert.Throws<IOException>(void () =>
            {
                using var scopeB = NtfsTransaction.Begin(b);
                var middle = NtfsTransaction.CurrentFor(b);
                Assert.NotNull(middle);
                Assert.NotSame(first, middle);
                Assert.Null(NtfsTransaction.CurrentFor(a));
                using (NtfsTransaction.Begin(a))
                {
                    Assert.NotNull(NtfsTransaction.CurrentFor(a));
                    Assert.NotSame(first, NtfsTransaction.CurrentFor(a));
                    Assert.Null(NtfsTransaction.CurrentFor(b));
                }
                Assert.Same(middle, NtfsTransaction.CurrentFor(b));
                throw new IOException();
            });
            Assert.Same(first, NtfsTransaction.CurrentFor(a));
        }
        Assert.Null(NtfsTransaction.CurrentFor(a));
        using (NtfsTransaction.Begin(a))
            Assert.NotSame(first, NtfsTransaction.CurrentFor(a));
    }

    [Fact]
    public async Task ChildrenRetainImmutableInheritedStateAfterParentExit()
    {
        var a = new NtfsContext();
        var b = new NtfsContext();
        var release = new TaskCompletionSource<bool>();
        NtfsTransaction parent;
        DateTime timestamp;
        async Task<NtfsTransaction> Child()
        {
            await release.Task.ConfigureAwait(false);
            Assert.Same(parent, NtfsTransaction.CurrentFor(a));
            Assert.Equal(timestamp, parent.Timestamp);
            NtfsTransaction child;
            using (NtfsTransaction.Begin(b))
            {
                child = NtfsTransaction.CurrentFor(b);
                Assert.NotNull(child);
                Assert.Null(NtfsTransaction.CurrentFor(a));
                await Task.Yield();
                Assert.Same(child, NtfsTransaction.CurrentFor(b));
            }
            Assert.Same(parent, NtfsTransaction.CurrentFor(a));
            return child;
        }

        Task<NtfsTransaction>[] children;
        using (NtfsTransaction.Begin(a))
        {
            parent = NtfsTransaction.CurrentFor(a);
            timestamp = parent.Timestamp;
            children = [Task.Run(Child), Task.Run(Child)];
        }
        using (NtfsTransaction.Begin(a))
        {
            var next = NtfsTransaction.CurrentFor(a);
            Assert.NotSame(parent, next);
            release.SetResult(true);
            var results = await Task.WhenAll(children);
            Assert.NotSame(results[0], results[1]);
            Assert.Same(next, NtfsTransaction.CurrentFor(a));
        }
        Assert.Null(NtfsTransaction.CurrentFor(a));
    }

    [Fact]
    public void ForeignMountCannotStampFileOrFilename()
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("file", [1]);
        var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
        var original = new DateTime(2001, 3, 5, 0, 0, 0, DateTimeKind.Utc);
        var si = file.StandardInformation;
        si.MftChangedTime = original;
        file.GetStream(AttributeType.StandardInformation, null)!.Value.SetContent(si);
        file.MarkMftRecordDirty();

        using (NtfsTransaction.Begin(new NtfsContext()))
        {
            Assert.Null(NtfsTransaction.CurrentFor(file.Context));
            Assert.Equal(original, file.GetFileNameRecord("file", freshened: true).MftChangedTime);
            file.UpdateRecordInMft();
        }
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(original, copy.GetFileStandardInformation("file").ChangeTime);
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("early failure")]
    [InlineData("success")]
    [InlineData("late failure")]
    [InlineData("cancel")]
    public Task FileWriteKeepsItsOwnScope(string outcome)
        // The issuing thread is dedicated, so a pool continuation cannot accidentally
        // resume on it and hide a thread-static implementation.
        => Task.Factory.StartNew(() => ExerciseWrite(outcome), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    private static async Task ExerciseWrite(string outcome)
    {
        using var imageA = new MemoryStream();
        using var imageB = new MemoryStream();
        using var a = NtfsTestVolume.Format(imageA);
        using var b = NtfsTestVolume.Format(imageB);
        a.WriteAllBytes("file", [1]);
        b.WriteAllBytes("file", [2]);
        var mountA = a.GetFile(a.GetDirectoryEntry("file")!.Value.Reference).Context;
        var mountB = b.GetFile(b.GetDirectoryEntry("file")!.Value.Reference).Context;
        int issuer = Environment.CurrentManagedThreadId;
        var release = new TaskCompletionSource<bool>();
        using var source = new CancellationTokenSource();
        NtfsTransaction? operation = null;

        async Task Observe(CancellationToken token)
        {
            Assert.Equal(source.Token, token);
            operation = NtfsTransaction.CurrentFor(mountA);
            Assert.NotNull(operation);
            if (outcome == "early failure")
                throw new IOException();
            if (outcome == "inline")
                return;

            await release.Task.ConfigureAwait(false);
            Assert.NotEqual(issuer, Environment.CurrentManagedThreadId);
            Assert.Same(operation, NtfsTransaction.CurrentFor(mountA));
            using (NtfsTransaction.Begin(mountA))
                Assert.Same(operation, NtfsTransaction.CurrentFor(mountA));
            if (outcome == "late failure")
                throw new IOException();
            token.ThrowIfCancellationRequested();
        }

        using var stream = NtfsTestVolume.WrapFile(a, "file", data => new ObservedWriteStream(data, Observe));
        var pending = stream.WriteAsync(new byte[] { 9 }.AsMemory(), source.Token).AsTask();
        Assert.NotNull(operation);
        Assert.Null(NtfsTransaction.CurrentFor(mountA));
        if (outcome is "inline" or "early failure")
        {
            Assert.True(pending.IsCompleted);
        }
        else
        {
            Assert.False(pending.IsCompleted);
            using (NtfsTransaction.Begin(mountA))
                Assert.NotSame(operation, NtfsTransaction.CurrentFor(mountA));

            using (NtfsTransaction.Begin(mountB))
            {
                var other = NtfsTransaction.CurrentFor(mountB);
                Assert.NotSame(operation, other);
                using var handle = b.OpenFile("file", FileMode.Open);
                handle.Flush();
                using var copy = NtfsTestVolume.RemountReadOnly(imageB);
                Assert.Equal(other.Timestamp, copy.GetFileStandardInformation("file").ChangeTime);
                Assert.Equal(other.Timestamp, copy.GetDirectoryEntry("file")!.Value.Details.MftChangedTime);
            }
            Assert.Null(NtfsTransaction.CurrentFor(mountB));
            if (outcome == "cancel")
                source.Cancel();

            await Task.Factory.StartNew(() =>
            {
                Assert.Null(NtfsTransaction.CurrentFor(mountA));
                using (NtfsTransaction.Begin(mountB))
                {
                    var worker = NtfsTransaction.CurrentFor(mountB);
                    release.SetResult(true);
                    Assert.Same(worker, NtfsTransaction.CurrentFor(mountB));
                }
                Assert.Null(NtfsTransaction.CurrentFor(mountB));
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        if (outcome == "cancel")
        {
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(source.Token, ex.CancellationToken);
        }
        else if (outcome.EndsWith("failure", StringComparison.Ordinal))
            await Assert.ThrowsAsync<IOException>(() => pending);
        else
            await pending;
        Assert.Null(NtfsTransaction.CurrentFor(mountA));
    }

    private sealed class ObservedWriteStream(SparseStream data, Func<CancellationToken, Task> observe)
        : WrappingMappedStream<SparseStream>(data, Ownership.Dispose, null)
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token)
        {
            await observe(token).ConfigureAwait(false);
            await WrappedStream.WriteAsync(buffer, token).ConfigureAwait(false);
        }
    }

    [Theory]
    [InlineData(0, "a,b")]
    [InlineData(1, "a/x.dat,b/y.dat")]
    [InlineData(2, "a,b,z")]
    [InlineData(3, "a")]
    [InlineData(4, "a,a/x.dat,b,b/y.dat,z")]
    public async Task EnumerationLeavesTheConsumersScopeAlone(int api, string expected)
    {
        using var image = new SparseMemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.CreateDirectory("a");
        fs.CreateDirectory("b");
        fs.WriteAllBytes("a/x.dat", [1]);
        fs.WriteAllBytes("b/y.dat", [2]);
        fs.WriteAllBytes("z", [3]);
        var mount = fs.GetFile(fs.GetDirectoryEntry("z")!.Value.Reference).Context;
        var caller = new NtfsContext();
        IEnumerable<string> Enumerate(string path) => api switch
        {
            0 => fs.GetDirectories(path, "*", SearchOption.AllDirectories),
            1 => fs.GetFiles(path, "*.dat", SearchOption.AllDirectories),
            2 => fs.GetFileSystemEntries(path),
            3 => fs.GetFileSystemEntries(path, "a*"),
            _ => fs.GetFileSystemEntries(path, "*", SearchOption.AllDirectories)
        };

        using var scope = NtfsTransaction.Begin(caller);
        var original = NtfsTransaction.CurrentFor(caller);
        var actual = new List<string>();
        using (var all = Enumerate("").GetEnumerator())
        {
            while (all.MoveNext())
            {
                Assert.Null(NtfsTransaction.CurrentFor(mount));
                Assert.Same(original, NtfsTransaction.CurrentFor(caller));
                actual.Add(all.Current.Replace('\\', '/'));
            }
        }
        Assert.Equal(expected.Split(','), actual);

        using var partial = Enumerate("").GetEnumerator();
        Assert.True(partial.MoveNext());
        await Task.Run(() =>
        {
            using var child = NtfsTransaction.Begin(mount);
            var independent = NtfsTransaction.CurrentFor(mount);
            partial.MoveNext();
            partial.Dispose();
            Assert.Same(independent, NtfsTransaction.CurrentFor(mount));
        });
        Assert.Same(original, NtfsTransaction.CurrentFor(caller));

        using var missing = Enumerate("missing").GetEnumerator();
        Assert.Throws<DirectoryNotFoundException>(() => missing.MoveNext());
        Assert.Same(original, NtfsTransaction.CurrentFor(caller));
    }
}
