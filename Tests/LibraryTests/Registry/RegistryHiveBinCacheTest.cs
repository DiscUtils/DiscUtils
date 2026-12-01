//
// Copyright (c) 2026, DiscUtils contributors
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DiscUtils.Registry;

namespace LibraryTests.Registry;

/// <summary>
/// Invariants of the cached hive bins: a long-lived <see cref="RegistryHive"/> must behave exactly like hive instances
/// that start with an empty cache, also after failed writes, on read-only streams, after disposal and on malformed bin
/// headers.
/// </summary>
public class RegistryHiveBinCacheTest
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void LongLivedInstanceMatchesFreshInstancesAndModel(int seed)
    {
        var workload = RegistryWorkload.Generate(seed, operations: 1500);

        // A: one instance for the whole workload (cache populated throughout).
        var streamA = new MemoryStream();
        using (var hiveA = RegistryHive.Create(streamA))
        {
            workload.ApplyTo(hiveA);
            Assert.Empty(hiveA.FindCacheInconsistencies());
            Assert.Equal(workload.ExpectedExport(), RegistryWorkload.Export(hiveA));
        }

        // B: the same operations, re-opening the hive (empty cache, free-cell lists parsed from the stream) every 40.
        var streamB = new MemoryStream();
        RegistryHive.Create(streamB).Dispose();
        foreach (var chunk in workload.Chunks(40))
        {
            using var hiveB = new RegistryHive(streamB);
            chunk.ApplyTo(hiveB);
        }

        using (var hiveB = new RegistryHive(streamB))
        {
            Assert.Equal(workload.ExpectedExport(), RegistryWorkload.Export(hiveB));
        }

        // Same allocation decisions: every cell at the same offset with the same size (timestamps may differ).
        Assert.Equal(RegistryWorkload.CellLayout(streamB.ToArray()), RegistryWorkload.CellLayout(streamA.ToArray()));
    }

    [Fact]
    public void FailedWritesOnReadOnlyStreamLeaveCacheMatchingStream()
    {
        var bytes = RegistryWorkload.BuildHive(seed: 7, operations: 300);

        using var hive = new RegistryHive(new MemoryStream(bytes, writable: false));
        var before = RegistryWorkload.Export(hive);
        var key = hive.Root.OpenSubKey(RegistryWorkload.RootKeyName);
        var existing = key.GetValueNames().First();

        Assert.Throws<NotSupportedException>(() => key.SetValue("new value", new byte[100], RegistryValueType.Binary));
        Assert.Throws<NotSupportedException>(() => key.SetValue(existing, new byte[5000], RegistryValueType.Binary));
        Assert.Throws<NotSupportedException>(() => key.CreateSubKey("new key"));
        Assert.Throws<NotSupportedException>(() => key.DeleteValue(existing));

        Assert.Empty(hive.FindCacheInconsistencies());
        Assert.Equal(before, RegistryWorkload.Export(hive));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedStreamWritesNeverLeaveCacheDifferentFromStream(bool partialWrite)
    {
        var bytes = RegistryWorkload.BuildHive(seed: 11, operations: 400);

        // Fail each write of the script in turn, until the script no longer reaches the failing write.
        for (var failingWrite = 1; ; failingWrite++)
        {
            var underlying = new MemoryStream();
            underlying.Write(bytes, 0, bytes.Length);
            var stream = new FaultInjectingStream(underlying) { FailingWrite = failingWrite, WritePartially = partialWrite };

            using var hive = new RegistryHive(stream);
            var key = hive.Root.OpenSubKey(RegistryWorkload.RootKeyName);
            var names = key.GetValueNames().ToArray();
            var subKeys = key.GetSubKeyNames().ToArray();

            // A caller that catches the failure and carries on using the same instance. After a failure the hive may be
            // inconsistent (operations aren't atomic, and a partial write can leave a torn cell), so later operations
            // may fail in other ways too; what matters is that the cache never differs from the stream.
            var log = new List<string>();
            Attempt("set new", () => key.SetValue("added", new byte[6000], RegistryValueType.Binary));
            Attempt("grow", () => key.SetValue(names[0], new byte[3000], RegistryValueType.Binary));
            Attempt("create key", () => key.CreateSubKey("created"));
            Attempt("delete value", () => key.DeleteValue(names[1]));
            Attempt("shrink", () => key.SetValue(names[2], new byte[8], RegistryValueType.Binary));
            Attempt("delete tree", () => key.DeleteSubKeyTree(subKeys[0]));
            Attempt("set later", () => key.SetValue("added later", new byte[200], RegistryValueType.Binary));

            var inconsistencies = hive.FindCacheInconsistencies().ToList();
            Assert.True(inconsistencies.Count == 0, $"Write {failingWrite}: {string.Join("; ", log)} => {string.Join("; ", inconsistencies)}");

            // Whatever state the failure left the hive in (the operation isn't atomic), this instance must present
            // exactly what a fresh instance reads from the same bytes. (Read-only: a torn hive header leaves the hive
            // "dirty", which a writable instance refuses to open without transaction logs.)
            using var fresh = new RegistryHive(new MemoryStream(underlying.ToArray(), writable: false));
            Assert.Equal(ExportOrError(fresh), ExportOrError(hive));

            if (!stream.WriteFailed)
            {
                Assert.True(failingWrite > 20, $"The script only performed {failingWrite - 1} writes");
                break;
            }

            void Attempt(string step, Action action)
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    log.Add($"{step}: {ex.GetType().Name}");
                }
            }
        }
    }

    [Fact]
    public void DisposedHiveFailsConsistentlyWhetherOrNotBinIsCached()
    {
        var bytes = RegistryWorkload.BuildHive(seed: 3, operations: 300);
        var hive = new RegistryHive(new MemoryStream(bytes));
        var key = hive.Root.OpenSubKey(RegistryWorkload.RootKeyName);
        var valueName = key.GetValueNames().First();
        Assert.NotNull(key.GetValue(valueName)); // bins of this key and value are now cached

        hive.Dispose();

        Assert.Throws<ObjectDisposedException>(() => hive.Root);
        Assert.Throws<ObjectDisposedException>(() => key.GetValue(valueName));
        Assert.Throws<ObjectDisposedException>(() => key.GetSubKeyNames().Select(name => key.OpenSubKey(name).GetValueNames().ToArray()).ToArray());
        Assert.Empty(hive.FindCacheInconsistencies()); // cache released
    }

    [Fact]
    public void BinarySearchFindsSameBinAsLinearScan()
    {
        var bytes = RegistryWorkload.BuildHive(seed: 5, operations: 1200);
        using var hive = new RegistryHive(new MemoryStream(bytes));
        Assert.True(hive.BinsOrdered);
        Assert.True(hive.Bins.Count > 8, "Need several bins");

        var end = hive.Bins[^1].FileOffset + hive.Bins[^1].BinSize;
        foreach (var bin in hive.Bins)
        {
            foreach (var index in new[] { bin.FileOffset - 1, bin.FileOffset, bin.FileOffset + 1, bin.FileOffset + 0x20, bin.FileOffset + bin.BinSize - 1, bin.FileOffset + bin.BinSize })
            {
                Assert.Equal(LinearFindBinIndex(hive.Bins, index), hive.FindBinIndex(index));
            }
        }

        for (var index = -8; index <= end + 8; index += 8)
        {
            Assert.Equal(LinearFindBinIndex(hive.Bins, index), hive.FindBinIndex(index));
        }
    }

    [Fact]
    public void OutOfOrderBinOffsetsFallBackToLinearScan()
    {
        var bytes = RegistryWorkload.BuildHive(seed: 5, operations: 1200);
        var binOffsets = RegistryWorkload.BinOffsets(bytes);
        Assert.True(binOffsets.Count > 3);

        // Corrupt the third bin's FileOffset field so it no longer follows the second bin.
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x1000 + binOffsets[2] + 4), binOffsets[1]);

        using var hive = new RegistryHive(new MemoryStream(bytes));
        Assert.False(hive.BinsOrdered);
        for (var index = -8; index <= binOffsets[^1] + 0x2000; index += 8)
        {
            Assert.Equal(LinearFindBinIndex(hive.Bins, index), hive.FindBinIndex(index));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4096)]
    public void NonPositiveBinSizeIsReportedAsCorrupt(int binSize)
    {
        var bytes = RegistryWorkload.BuildHive(seed: 5, operations: 600);
        var binOffsets = RegistryWorkload.BinOffsets(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x1000 + binOffsets[1] + 8), binSize);

        // A size of 0 used to make the constructor loop forever.
        Assert.IsType<RegistryCorruptException>(CompletesWithin(() => new RegistryHive(new MemoryStream(bytes)), "Opening the hive"));
    }

    [Fact]
    public void ZeroSizeCellIsReportedAsCorrupt()
    {
        var bytes = RegistryWorkload.BuildHive(seed: 5, operations: 600);
        var binOffsets = RegistryWorkload.BinOffsets(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x1000 + binOffsets[1] + 0x20), 0);

        // A large allocation looks at every bin. Parsing the corrupt one used to loop forever.
        var stream = new MemoryStream();
        stream.Write(bytes, 0, bytes.Length);
        using var hive = new RegistryHive(stream);
        Assert.IsType<RegistryCorruptException>(CompletesWithin(() => hive.AllocateRawCell(10000), "The allocation"));
    }

    /// <summary>
    /// Runs <paramref name="action"/> on its own thread (not a thread pool work item, which can queue behind other
    /// tests' work on a busy CI runner) and returns what it threw. A generous limit: this only guards against hangs.
    /// </summary>
    private static Exception? CompletesWithin(Func<object> action, string what)
    {
        Exception? thrown = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), $"{what} did not complete (hang)");
        return thrown;
    }

    /// <summary>The bin lookup rule as originally implemented (TakeWhile / FirstOrDefault over all bins).</summary>
    private static int LinearFindBinIndex(IReadOnlyList<BinHeader> bins, int index)
    {
        if (index < 0)
        {
            return -1;
        }

        for (var i = 0; i < bins.Count && bins[i].FileOffset <= index; i++)
        {
            if (bins[i].FileOffset + bins[i].BinSize >= index)
            {
                return i;
            }
        }

        return -1;
    }

    private static string ExportOrError(RegistryHive hive)
    {
        try
        {
            return RegistryWorkload.Export(hive);
        }
        catch (Exception ex)
        {
            return $"<{ex.GetType().Name}>";
        }
    }
}

/// <summary>
/// A seeded, reproducible sequence of registry operations through the public API (create keys, set values of varied
/// sizes - growing and shrinking existing ones, which relocates cells - delete values and subtrees), together with the
/// key/value content it should produce.
/// </summary>
internal sealed class RegistryWorkload
{
    public const string RootKeyName = "Workload";

    private readonly List<Action<RegistryKey>> _operations;
    private readonly SortedDictionary<string, SortedDictionary<string, byte[]>> _expected;

    private RegistryWorkload(List<Action<RegistryKey>> operations, SortedDictionary<string, SortedDictionary<string, byte[]>> expected)
    {
        _operations = operations;
        _expected = expected;
    }

    public static RegistryWorkload Generate(int seed, int operations)
    {
        var random = new Random(seed);
        var ops = new List<Action<RegistryKey>>();
        var model = new SortedDictionary<string, SortedDictionary<string, byte[]>>(StringComparer.OrdinalIgnoreCase) { [""] = new(StringComparer.OrdinalIgnoreCase) };

        for (var op = 0; op < operations; op++)
        {
            var keys = model.Keys.ToList();
            var roll = random.Next(100);
            if (roll < 15 || keys.Count < 2)
            {
                var parent = keys[random.Next(keys.Count)];
                var path = parent.Length == 0 ? $"K{op}" : $@"{parent}\K{op}";
                model[path] = new(StringComparer.OrdinalIgnoreCase);
                ops.Add(root => root.CreateSubKey(path));
            }
            else if (roll < 70)
            {
                var path = keys[random.Next(keys.Count)];
                var values = model[path];
                var name = values.Count > 0 && random.Next(3) == 0 ? values.Keys.ElementAt(random.Next(values.Count)) : $"V{op}";
                var data = new byte[random.Next(10) == 0 ? random.Next(2000, 9000) : random.Next(1, 300)];
                random.NextBytes(data);
                values[name] = data;
                ops.Add(root => Open(root, path).SetValue(name, data, RegistryValueType.Binary));
            }
            else if (roll < 88)
            {
                var path = keys[random.Next(keys.Count)];
                var values = model[path];
                if (values.Count == 0)
                {
                    continue;
                }

                var name = values.Keys.ElementAt(random.Next(values.Count));
                values.Remove(name);
                ops.Add(root => Open(root, path).DeleteValue(name));
            }
            else
            {
                var path = keys[random.Next(keys.Count)];
                if (path.Length == 0)
                {
                    continue;
                }

                foreach (var removed in model.Keys.Where(k => k.Equals(path, StringComparison.OrdinalIgnoreCase) || k.StartsWith(path + @"\", StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    model.Remove(removed);
                }

                var slash = path.LastIndexOf('\\');
                var parentPath = slash < 0 ? "" : path[..slash];
                var child = path[(slash + 1)..];
                ops.Add(root => Open(root, parentPath).DeleteSubKeyTree(child));
            }
        }

        return new RegistryWorkload(ops, model);
    }

    public static byte[] BuildHive(int seed, int operations)
    {
        var stream = new MemoryStream();
        using (var hive = RegistryHive.Create(stream))
        {
            Generate(seed, operations).ApplyTo(hive);
        }

        return stream.ToArray();
    }

    public void ApplyTo(RegistryHive hive)
    {
        var root = hive.Root.OpenSubKey(RootKeyName) ?? hive.Root.CreateSubKey(RootKeyName);
        foreach (var operation in _operations)
        {
            operation(root);
        }
    }

    public IEnumerable<RegistryWorkload> Chunks(int size)
    {
        for (var i = 0; i < _operations.Count; i += size)
        {
            yield return new RegistryWorkload(_operations.Skip(i).Take(size).ToList(), _expected);
        }
    }

    public string ExpectedExport()
    {
        var lines = new List<string>();
        foreach (var key in _expected)
        {
            lines.Add($"K {key.Key}");
            lines.AddRange(key.Value.Select(value => $"V {key.Key} : {value.Key} = {Convert.ToBase64String(value.Value)}"));
        }

        lines.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join("\n", lines);
    }

    /// <summary>Every key and value under <see cref="RootKeyName"/>, in the format of <see cref="ExpectedExport"/>.</summary>
    public static string Export(RegistryHive hive)
    {
        var lines = new List<string>();
        void Walk(RegistryKey key, string path)
        {
            lines.Add($"K {path}");
            foreach (var name in key.GetValueNames())
            {
                lines.Add($"V {path} : {name} = {Convert.ToBase64String((byte[])key.GetValue(name))}");
            }

            foreach (var child in key.GetSubKeyNames())
            {
                Walk(key.OpenSubKey(child), path.Length == 0 ? child : $@"{path}\{child}");
            }
        }

        Walk(hive.Root.OpenSubKey(RootKeyName), "");
        lines.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join("\n", lines);
    }

    /// <summary>The offset and size field of every cell in every bin, read directly from the hive bytes.</summary>
    public static string CellLayout(byte[] hive)
    {
        var cells = new List<string>();
        foreach (var binOffset in BinOffsets(hive))
        {
            var binStart = 0x1000 + binOffset;
            var binSize = BinaryPrimitives.ReadInt32LittleEndian(hive.AsSpan(binStart + 8));
            for (var pos = 0x20; pos < binSize;)
            {
                var size = BinaryPrimitives.ReadInt32LittleEndian(hive.AsSpan(binStart + pos));
                cells.Add($"{binOffset + pos:X}:{size}");
                if (size == 0)
                {
                    break;
                }

                pos += Math.Abs(size);
            }
        }

        return string.Join(" ", cells);
    }

    /// <summary>Offsets (relative to the start of the hive bins data) of all bins, following the bin sizes.</summary>
    public static List<int> BinOffsets(byte[] hive)
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(hive.AsSpan(0x28));
        var offsets = new List<int>();
        for (var pos = 0; pos < length; pos += BinaryPrimitives.ReadInt32LittleEndian(hive.AsSpan(0x1000 + pos + 8)))
        {
            offsets.Add(pos);
        }

        return offsets;
    }

    private static RegistryKey Open(RegistryKey root, string path) => path.Length == 0 ? root : root.OpenSubKey(path);
}

/// <summary>
/// Stream wrapper whose <see cref="FailingWrite"/>-th write throws an <see cref="IOException"/>, optionally after
/// writing the first half of the data. Later writes succeed again.
/// </summary>
internal sealed class FaultInjectingStream : Stream
{
    private readonly Stream _inner;
    private int _writes;

    public FaultInjectingStream(Stream inner)
    {
        _inner = inner;
    }

    public int FailingWrite { get; init; }

    public bool WritePartially { get; init; }

    public bool WriteFailed { get; private set; }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override void Flush() => _inner.Flush();

    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

    public override void SetLength(long value) => _inner.SetLength(value);

    // Only the array overload is overridden: Stream.Write(ReadOnlySpan<byte>) isn't virtual on .NET Framework, and on
    // .NET its base implementation forwards to this overload, so every write still comes through here.
    public override void Write(byte[] buffer, int offset, int count)
    {
        if (++_writes == FailingWrite)
        {
            WriteFailed = true;
            if (WritePartially)
            {
                _inner.Write(buffer, offset, count / 2);
            }

            throw new IOException($"Injected failure of write {_writes}");
        }

        _inner.Write(buffer, offset, count);
    }

    public override void WriteByte(byte value) => Write([value], 0, 1);
}
