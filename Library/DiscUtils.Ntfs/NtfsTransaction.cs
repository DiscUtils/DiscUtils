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
using System.Threading;

namespace DiscUtils.Ntfs;

// A logical operation shares its MFT change timestamp with nested work on this mount.
internal sealed class NtfsTransaction
{
    private static readonly AsyncLocal<NtfsTransaction> Ambient = new();

    private readonly object _mountId;

    private NtfsTransaction(object mountId)
    {
        _mountId = mountId;
        Timestamp = DateTime.UtcNow;
    }

    public DateTime Timestamp { get; }

    public static NtfsTransaction CurrentFor(INtfsContext context)
    {
        var current = Ambient.Value;
        return current?._mountId == context.MountId ? current : null;
    }

    public static Scope Begin(INtfsContext context)
    {
        var previous = Ambient.Value;
        if (previous?._mountId == context.MountId)
        {
            return default;
        }

        var current = new NtfsTransaction(context.MountId);
        Ambient.Value = current;
        return new Scope(current, previous);
    }

    // Only the scope that installed a binding restores it. Keep tokens in their
    // lexical using statement. A nested same-mount (or default) token owns nothing.
    internal readonly struct Scope(NtfsTransaction installed, NtfsTransaction previous) : IDisposable
    {
        public void Dispose()
        {
            if (installed == null)
            {
                return;
            }

            if (Ambient.Value != installed)
            {
                throw new InvalidOperationException("NTFS operation scopes must be disposed in order.");
            }

            Ambient.Value = previous;
        }
    }
}
