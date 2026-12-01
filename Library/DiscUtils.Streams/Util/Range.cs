//
// Copyright (c) 2008-2011, Kenneth Bell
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

using DiscUtils.Streams.Compatibility;
using System;
using System.Collections.Generic;

namespace DiscUtils.Streams;

/// <summary>
/// Represents a range of values.
/// </summary>
/// <typeparam name="TOffset">The type of the offset element.</typeparam>
/// <typeparam name="TCount">The type of the size element.</typeparam>
public readonly struct Range<TOffset, TCount> : IEquatable<Range<TOffset, TCount>>
    where TOffset : IEquatable<TOffset>
    where TCount : IEquatable<TCount>
{
    /// <summary>
    /// Initializes a new instance of the Range class.
    /// </summary>
    /// <param name="offset">The offset (i.e. start) of the range.</param>
    /// <param name="count">The size of the range.</param>
    public Range(TOffset offset, TCount count)
    {
        Offset = offset;
        Count = count;
    }

    /// <summary>
    /// Gets the size of the range.
    /// </summary>
    public TCount Count { get; }

    /// <summary>
    /// Gets the offset (i.e. start) of the range.
    /// </summary>
    public TOffset Offset { get; }

    #region IEquatable<Range<TOffset,TCount>> Members

    /// <summary>
    /// Compares this range to another.
    /// </summary>
    /// <param name="other">The range to compare.</param>
    /// <returns><c>true</c> if the ranges are equivalent, else <c>false</c>.</returns>
    public bool Equals(Range<TOffset, TCount> other) => Offset.Equals(other.Offset) && Count.Equals(other.Count);

    public override bool Equals(object? obj) => obj is Range<TOffset, TCount> other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Offset, Count);

    public static bool operator ==(Range<TOffset, TCount> a, Range<TOffset, TCount> b) => a.Equals(b);

    public static bool operator !=(Range<TOffset, TCount> a, Range<TOffset, TCount> b) => !a.Equals(b);

    #endregion

    /// <summary>
    /// Enumerates contiguous runs of chunks covered by the input ranges.
    /// </summary>
    /// <typeparam name="T">The offset and count type, either <see cref="int"/> or <see cref="long"/>.</typeparam>
    /// <param name="ranges">Ranges with nonnegative offsets and counts, ordered by nondecreasing offset.</param>
    /// <param name="chunkSize">Positive number of offset units per chunk. Chunk boundaries are multiples of this value.</param>
    /// <returns>Aligned ranges in ascending order. Empty input yields an empty sequence.</returns>
    /// <remarks>
    /// The input is enumerated lazily. Zero-length ranges are ignored. Each nonempty range's start is rounded
    /// down and its exclusive end is rounded up to a chunk boundary. Adjacent or overlapping aligned ranges
    /// form a single output range. Range ends and intermediate rounding calculations must fit in <typeparamref name="T"/>.
    /// </remarks>
    public static IEnumerable<Range<T, T>> Chunked<T>(IEnumerable<Range<T, T>> ranges, T chunkSize)
        where T : struct, IEquatable<T>, IComparable<T>
    {
        T? chunkStart = null;
        var chunkEnd = Numbers<T>.Zero;
        foreach (var range in ranges)
        {
            if (Numbers<T>.Equal(range.Count, Numbers<T>.Zero))
                continue;

            var start = Numbers<T>.RoundDown(range.Offset, chunkSize);
            var end = Numbers<T>.RoundUp(Numbers<T>.Add(range.Offset, range.Count), chunkSize);
            if (!chunkStart.HasValue || Numbers<T>.GreaterThan(start, chunkEnd))
            {
                if (chunkStart.HasValue)
                    yield return new Range<T, T>(chunkStart.Value, Numbers<T>.Subtract(chunkEnd, chunkStart.Value));
                chunkStart = start;
                chunkEnd = end;
            }
            else if (Numbers<T>.GreaterThan(end, chunkEnd))
            {
                chunkEnd = end;
            }
        }

        if (chunkStart.HasValue)
            yield return new Range<T, T>(chunkStart.Value, Numbers<T>.Subtract(chunkEnd, chunkStart.Value));
    }

    /// <summary>
    /// Returns a string representation of the extent as [start:+length].
    /// </summary>
    /// <returns>The string representation.</returns>
    public override string ToString() => $"[{Offset}:+{Count}]";
}