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

using System;

namespace DiscUtils.Streams;

internal static class Numbers<T>
    where T : struct, IComparable<T>, IEquatable<T>
{
    public static readonly T Zero = default;
    public static readonly T One = ConvertInt(1);
    public static readonly Func<T, T, T> Add = Select(static (a, b) => a + b, static (a, b) => a + b);
    public static readonly Func<T, T, T> Subtract = Select(static (a, b) => a - b, static (a, b) => a - b);
    public static readonly Func<T, T, T> Multiply = Select(static (a, b) => a * b, static (a, b) => a * b);
    public static readonly Func<T, T, T> Divide = Select(static (a, b) => a / b, static (a, b) => a / b);
    public static readonly Func<T, T, T> RoundUp = Select(static (a, b) => (a + b - 1) / b * b, static (a, b) => (a + b - 1) / b * b);
    public static readonly Func<T, T, T> RoundDown = Select(static (a, b) => a / b * b, static (a, b) => a / b * b);
    public static readonly Func<T, T, T> Ceil = Select(static (a, b) => (a + b - 1) / b, static (a, b) => (a + b - 1) / b);

    private static Func<T, T, T> Select(Func<int, int, int> int32, Func<long, long, long> int64)
    {
        if (typeof(T) == typeof(int))
            return (Func<T, T, T>)(object)int32;
        if (typeof(T) == typeof(long))
            return (Func<T, T, T>)(object)int64;
        throw new NotSupportedException();
    }

    public static T ConvertLong(long value)
    {
        if (typeof(T) == typeof(int))
            return (T)(object)unchecked((int)value);
        if (typeof(T) == typeof(long))
            return (T)(object)value;
        throw new NotSupportedException();
    }

    public static T ConvertInt(int value) => ConvertLong(value);

    public static bool GreaterThan(T a, T b)
    {
        return a.CompareTo(b) > 0;
    }

    public static bool GreaterThanOrEqual(T a, T b)
    {
        return a.CompareTo(b) >= 0;
    }

    public static bool LessThan(T a, T b)
    {
        return a.CompareTo(b) < 0;
    }

    public static bool LessThanOrEqual(T a, T b)
    {
        return a.CompareTo(b) <= 0;
    }

    public static bool Equal(T a, T b)
    {
        return a.CompareTo(b) == 0;
    }

    public static bool NotEqual(T a, T b)
    {
        return a.CompareTo(b) != 0;
    }

}