using System;
using DiscUtils.Streams;

namespace LibraryTests.Streams;

public class NumberRangeTest
{
    [Fact]
    public void IntAndLongOperationsUseTheirNativeWidth()
    {
        Verify<int>();
        Verify<long>();
        Assert.Equal(int.MinValue, Numbers<int>.Add(int.MaxValue, 1));
        Assert.Equal(long.MinValue, Numbers<long>.Add(long.MaxValue, 1));
        Assert.Equal(0, Numbers<int>.ConvertLong(1L << 32));
        Assert.Equal(1L << 32, Numbers<long>.ConvertLong(1L << 32));
    }

    private static void Verify<T>() where T : struct, IEquatable<T>, IComparable<T>
    {
        T N(int value) => Numbers<T>.ConvertInt(value);
        Assert.Equal(N(0), Numbers<T>.Zero);
        Assert.Equal(N(1), Numbers<T>.One);
        Assert.Equal(N(10), Numbers<T>.Add(N(7), N(3)));
        Assert.Equal(N(4), Numbers<T>.Subtract(N(7), N(3)));
        Assert.Equal(N(21), Numbers<T>.Multiply(N(7), N(3)));
        Assert.Equal(N(-2), Numbers<T>.Divide(N(-7), N(3)));
        Assert.Equal(N(9), Numbers<T>.RoundUp(N(7), N(3)));
        Assert.Equal(N(6), Numbers<T>.RoundDown(N(7), N(3)));
        Assert.Equal(N(3), Numbers<T>.Ceil(N(7), N(3)));
        Assert.True(Numbers<T>.GreaterThan(N(7), N(3)));
        Assert.True(Numbers<T>.LessThan(N(3), N(7)));
        Assert.True(Numbers<T>.GreaterThanOrEqual(N(3), N(3)));
        Assert.True(Numbers<T>.LessThanOrEqual(N(3), N(3)));
        Assert.True(Numbers<T>.Equal(N(3), N(3)));
        Assert.True(Numbers<T>.NotEqual(N(7), N(3)));
    }

    [Fact]
    public void ChunkedMergesCoveredChunksAndSkipsEmptyRanges()
    {
        VerifyChunked<int>();
        VerifyChunked<long>();
    }

    private static void VerifyChunked<T>() where T : struct, IEquatable<T>, IComparable<T>
    {
        Range<T, T> R(int start, int count) => new(Numbers<T>.ConvertInt(start), Numbers<T>.ConvertInt(count));
        var chunkSize = Numbers<T>.ConvertInt(4);
        Assert.Empty(Range<T, T>.Chunked(Array.Empty<Range<T, T>>(), chunkSize));
        Assert.Empty(Range<T, T>.Chunked(new[] { R(7, 0) }, chunkSize));
        Assert.Equal(new[] { R(8, 12), R(24, 4) },
            Range<T, T>.Chunked(new[] { R(9, 8), R(10, 1), R(18, 2), R(25, 1) }, chunkSize));

        // The aligned ranges [64, 68) and [68, 72) touch. Empty ranges cannot bridge the gap to [80, 84).
        Assert.Equal(new[] { R(64, 8), R(80, 4) }, Range<T, T>.Chunked(new[]
        {
            R(1, 0), R(65, 1), R(69, 3), R(72, 0), R(78, 0), R(80, 4), R(84, 0)
        }, chunkSize));
    }
}
