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

using DiscUtils.Streams;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DiscUtils.Ntfs;

internal class ClusterBitmap : IDisposable
{
    private readonly File _file;
    private bool _fragmentedDiskMode;

    private long _nextDataCluster;

    private long? _usedClusters;

    public ClusterBitmap(File file)
    {
        _file = file;
        Bitmap = new Bitmap(
            _file.OpenStream(AttributeType.Data, null, FileAccess.ReadWrite),
            MathUtilities.Ceil(file.Context.BiosParameterBlock.TotalSectors64,
                file.Context.BiosParameterBlock.SectorsPerCluster));
    }

    // Only whole clusters before the backup boot sector belong to this volume.
    internal long TotalClusters => Math.Min(
        _file.Context.BiosParameterBlock.TotalSectors64 / _file.Context.BiosParameterBlock.SectorsPerCluster,
        _file.Context.RawStream.Length / _file.Context.BiosParameterBlock.BytesPerCluster);

    internal Bitmap Bitmap { get; private set; }

    public long GetUsedClustersCount()
    {
        if (_usedClusters is null)
        {
            long usedClusters = 0;
            long processed = 0;

            var clusters = TotalClusters;
            var bytes = Math.Min(Bitmap.Size, MathUtilities.Ceil(clusters, 8));
            var bufferSize = (int)Math.Min(4 * Sizes.OneMiB, bytes);
            var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            try
            {
                while (processed < bytes)
                {
                    var count = Bitmap.GetBytes(processed, buffer, 0, (int)Math.Min(bufferSize, bytes - processed));
                    if (count == 0)
                    {
                        throw new EndOfStreamException("Unexpected end of cluster bitmap");
                    }

                    if (processed + count == clusters / 8 + 1 && clusters % 8 != 0)
                    {
                        buffer[count - 1] &= (byte)((1 << (int)(clusters % 8)) - 1);
                    }

                    usedClusters += BitCounter.Count(buffer, 0, count);
                    processed += count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            _usedClusters = usedClusters;
        }

        return _usedClusters.Value;
    }

    public void Dispose()
    {
        if (Bitmap != null)
        {
            Bitmap.Dispose();
            Bitmap = null;
        }
    }

    /// <summary>
    /// Allocates clusters from the disk.
    /// </summary>
    /// <param name="count">The number of clusters to allocate.</param>
    /// <param name="proposedStart">The proposed start cluster (or -1).</param>
    /// <param name="isMft"><c>true</c> if this attribute is the $MFT\$DATA attribute.</param>
    /// <param name="currentAllocation">The number of clusters currently allocated to the file,
    /// before this allocation.</param>
    /// <returns>The list of cluster allocations.</returns>
    public List<Range<long, long>> AllocateClusters(long count, long proposedStart, bool isMft, long currentAllocation)
    {
        var result = new List<Range<long, long>>();

        long numFound;
        try
        {
            numFound = FindAllocation(count, proposedStart, isMft, currentAllocation, result);
            if (numFound < count)
            {
                throw new IOException("Out of disk space");
            }
        }
        catch
        {
            FreeClusters(result);
            throw;
        }

        // If we found more than two clusters, or we have a fragmented result,
        // then switch out of trying to allocate contiguous ranges.  Similarly,
        // switch back if we found a reasonable quantity in a single span.
        if ((numFound > 4 && result.Count == 1) || result.Count > 1)
        {
            _fragmentedDiskMode = numFound / result.Count < 4;
        }

        return result;
    }

    private long FindAllocation(long count, long proposedStart, bool isMft, long currentAllocation,
        List<Range<long, long>> result)
    {
        long numFound = 0;

        var totalClusters = TotalClusters;

        if (isMft)
        {
            // First, try to extend the existing cluster run (if available)
            if (proposedStart >= 0)
            {
                numFound += ExtendRun(count - numFound, result, proposedStart, totalClusters);
            }

            // The MFT grows sequentially across the disk
            if (numFound < count && !_fragmentedDiskMode)
            {
                numFound += FindClusters(count - numFound, result, 0, totalClusters, isMft, true, 0);
            }

            if (numFound < count)
            {
                numFound += FindClusters(count - numFound, result, 0, totalClusters, isMft, false, 0);
            }
        }
        else
        {
            // First, try to extend the existing cluster run (if available)
            if (proposedStart >= 0)
            {
                numFound += ExtendRun(count - numFound, result, proposedStart, totalClusters);
            }

            // Try to find a contiguous range
            if (numFound < count && !_fragmentedDiskMode)
            {
                numFound += FindClusters(count - numFound, result, totalClusters / 8, totalClusters, isMft, true,
                    currentAllocation / 4);
            }

            if (numFound < count)
            {
                numFound += FindClusters(count - numFound, result, totalClusters / 8, totalClusters, isMft, false, 0);
            }

            if (numFound < count)
            {
                numFound += FindClusters(count - numFound, result, totalClusters / 16, totalClusters / 8, isMft, false, 0);
            }

            if (numFound < count)
            {
                numFound += FindClusters(count - numFound, result, totalClusters / 32, totalClusters / 16, isMft, false,
                    0);
            }

            if (numFound < count)
            {
                numFound += FindClusters(count - numFound, result, 0, totalClusters / 32, isMft, false, 0);
            }
        }

        return numFound;
    }

    /// <summary>
    /// Allocates clusters from the disk.
    /// </summary>
    /// <param name="count">The number of clusters to allocate.</param>
    /// <param name="proposedStart">The proposed start cluster (or -1).</param>
    /// <param name="isMft"><c>true</c> if this attribute is the $MFT\$DATA attribute.</param>
    /// <param name="currentAllocation">The clusters already allocated before this request.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>The list of cluster allocations.</returns>
    public async ValueTask<List<Range<long, long>>> AllocateClustersAsync(long count, long proposedStart, bool isMft, long currentAllocation, CancellationToken cancellationToken)
    {
        var result = new List<Range<long, long>>();

        long numFound;
        try
        {
            numFound = await FindAllocationAsync(count, proposedStart, isMft, currentAllocation, result, cancellationToken).ConfigureAwait(false);
            if (numFound < count)
            {
                throw new IOException("Out of disk space");
            }
        }
        catch
        {
            await FreeClustersAsync(result, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        // If we found more than two clusters, or we have a fragmented result,
        // then switch out of trying to allocate contiguous ranges.  Similarly,
        // switch back if we found a reasonable quantity in a single span.
        if ((numFound > 4 && result.Count == 1) || result.Count > 1)
        {
            _fragmentedDiskMode = numFound / result.Count < 4;
        }

        return result;
    }

    private async ValueTask<long> FindAllocationAsync(long count, long proposedStart, bool isMft, long currentAllocation,
        List<Range<long, long>> result, CancellationToken cancellationToken)
    {
        long numFound = 0;

        var totalClusters = TotalClusters;

        if (isMft)
        {
            // First, try to extend the existing cluster run (if available)
            if (proposedStart >= 0)
            {
                numFound += await ExtendRunAsync(count - numFound, result, proposedStart, totalClusters, cancellationToken).ConfigureAwait(false);
            }

            // The MFT grows sequentially across the disk
            if (numFound < count && !_fragmentedDiskMode)
            {
                numFound += await FindClustersAsync(count - numFound, result, 0, totalClusters, isMft, true, 0, cancellationToken).ConfigureAwait(false);
            }

            if (numFound < count)
            {
                numFound += await FindClustersAsync(count - numFound, result, 0, totalClusters, isMft, false, 0, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            // First, try to extend the existing cluster run (if available)
            if (proposedStart >= 0)
            {
                numFound += await ExtendRunAsync(count - numFound, result, proposedStart, totalClusters, cancellationToken).ConfigureAwait(false);
            }

            // Try to find a contiguous range
            if (numFound < count && !_fragmentedDiskMode)
            {
                numFound += await FindClustersAsync(count - numFound, result, totalClusters / 8, totalClusters, isMft, true,
                    currentAllocation / 4, cancellationToken).ConfigureAwait(false);
            }

            if (numFound < count)
            {
                numFound += await FindClustersAsync(count - numFound, result, totalClusters / 8, totalClusters, isMft, false, 0, cancellationToken).ConfigureAwait(false);
            }

            if (numFound < count)
            {
                numFound += await FindClustersAsync(count - numFound, result, totalClusters / 16, totalClusters / 8, isMft, false, 0, cancellationToken).ConfigureAwait(false);
            }

            if (numFound < count)
            {
                numFound += await FindClustersAsync(count - numFound, result, totalClusters / 32, totalClusters / 16, isMft, false,
                    0, cancellationToken).ConfigureAwait(false);
            }

            if (numFound < count)
            {
                numFound += await FindClustersAsync(count - numFound, result, 0, totalClusters / 32, isMft, false, 0, cancellationToken).ConfigureAwait(false);
            }
        }

        return numFound;
    }

    internal void MarkAllocated(long first, long count)
    {
        Bitmap.MarkPresentRange(first, count);

        _usedClusters += count;
    }

    private async ValueTask MarkAllocatedAsync(long first, long count, CancellationToken cancellationToken)
    {
        await Bitmap.MarkPresentRangeAsync(first, count, cancellationToken).ConfigureAwait(false);
        _usedClusters += count;
    }

    internal void FreeClusters(IEnumerable<Range<long, long>> runs)
    {
        foreach (var run in runs)
        {
            Bitmap.MarkAbsentRange(run.Offset, run.Count);

            _usedClusters -= run.Count;
        }
    }

    internal async ValueTask FreeClustersAsync(IEnumerable<Range<long, long>> runs, CancellationToken cancellationToken)
    {
        foreach (var run in runs)
        {
            await Bitmap.MarkAbsentRangeAsync(run.Offset, run.Count, cancellationToken).ConfigureAwait(false);

            _usedClusters -= run.Count;
        }
    }

    internal void FreeClusters(Range<long, long> run)
    {
        Bitmap.MarkAbsentRange(run.Offset, run.Count);

        _usedClusters -= run.Count;
    }

    internal async ValueTask FreeClustersAsync(Range<long, long> run, CancellationToken cancellationToken)
    {
        await Bitmap.MarkAbsentRangeAsync(run.Offset, run.Count, cancellationToken).ConfigureAwait(false);

        _usedClusters -= run.Count;
    }

    /// <summary>
    /// Sets the total number of clusters managed in the volume.
    /// </summary>
    /// <param name="numClusters">Total number of clusters in the volume.</param>
    /// <remarks>
    /// Any clusters represented in the bitmap beyond the total number in the volume are marked as in-use.
    /// </remarks>
    internal void SetTotalClusters(long numClusters)
    {
        var actualClusters = Bitmap.SetTotalEntries(numClusters);
        if (actualClusters != numClusters)
        {
            _usedClusters = null;

            Bitmap.MarkPresentRange(numClusters, actualClusters - numClusters);
        }
    }

    private long ExtendRun(long count, List<Range<long, long>> result, long start, long end)
    {
        var focusCluster = start;
        while (focusCluster < end && focusCluster - start < count && !Bitmap.IsPresent(focusCluster))
        {
            ++focusCluster;
        }

        var numFound = focusCluster - start;

        if (numFound > 0)
        {
            MarkAllocated(start, numFound);

            result.Add(new Range<long, long>(start, numFound));
        }

        return numFound;
    }

    private async ValueTask<long> ExtendRunAsync(long count, List<Range<long, long>> result, long start, long end, CancellationToken cancellationToken)
    {
        var focusCluster = start;
        while (focusCluster < end && focusCluster - start < count && !Bitmap.IsPresent(focusCluster))
        {
            ++focusCluster;
        }

        var numFound = focusCluster - start;

        if (numFound > 0)
        {
            await MarkAllocatedAsync(start, numFound, cancellationToken).ConfigureAwait(false);

            result.Add(new Range<long, long>(start, numFound));
        }

        return numFound;
    }

    /// <summary>
    /// Finds one or more free clusters in a range.
    /// </summary>
    /// <param name="count">The number of clusters required.</param>
    /// <param name="result">The list of clusters found (i.e. out param).</param>
    /// <param name="start">The first cluster in the range to look at.</param>
    /// <param name="end">The last cluster in the range to look at (exclusive).</param>
    /// <param name="isMft">Indicates if the clusters are for the MFT.</param>
    /// <param name="contiguous">Indicates if contiguous clusters are required.</param>
    /// <param name="headroom">Indicates how many clusters to skip before next allocation, to prevent fragmentation.</param>
    /// <returns>The number of clusters found in the range.</returns>
    private long FindClusters(long count, List<Range<long, long>> result, long start, long end, bool isMft,
                              bool contiguous, long headroom)
    {
        long numFound = 0;

        long focusCluster;
        if (isMft)
        {
            focusCluster = start;
        }
        else
        {
            if (_nextDataCluster < start || _nextDataCluster >= end)
            {
                _nextDataCluster = start;
            }

            focusCluster = _nextDataCluster;
        }

        long numInspected = 0;
        while (numFound < count && focusCluster >= start && numInspected < end - start)
        {
            if (!Bitmap.IsPresent(focusCluster))
            {
                // Start of a run...
                var runStart = focusCluster;
                ++focusCluster;

                while (focusCluster < end && focusCluster - runStart < count - numFound && !Bitmap.IsPresent(focusCluster))
                {
                    ++focusCluster;
                    ++numInspected;
                }

                if (!contiguous || focusCluster - runStart == count - numFound)
                {
                    MarkAllocated(runStart, focusCluster - runStart);

                    result.Add(new Range<long, long>(runStart, focusCluster - runStart));
                    numFound += focusCluster - runStart;
                }
            }
            else
            {
                ++focusCluster;
            }

            ++numInspected;

            if (focusCluster >= end)
            {
                focusCluster = start;
            }
        }

        if (!isMft)
        {
            _nextDataCluster = focusCluster + headroom;
        }

        return numFound;
    }

    /// <summary>
    /// Finds one or more free clusters in a range.
    /// </summary>
    /// <param name="count">The number of clusters required.</param>
    /// <param name="result">The list of clusters found (i.e. out param).</param>
    /// <param name="start">The first cluster in the range to look at.</param>
    /// <param name="end">The last cluster in the range to look at (exclusive).</param>
    /// <param name="isMft">Indicates if the clusters are for the MFT.</param>
    /// <param name="contiguous">Indicates if contiguous clusters are required.</param>
    /// <param name="headroom">Indicates how many clusters to skip before next allocation, to prevent fragmentation.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>The number of clusters found in the range.</returns>
    private async ValueTask<long> FindClustersAsync(long count, List<Range<long, long>> result, long start, long end, bool isMft,
                              bool contiguous, long headroom, CancellationToken cancellationToken)
    {
        long numFound = 0;

        long focusCluster;
        if (isMft)
        {
            focusCluster = start;
        }
        else
        {
            if (_nextDataCluster < start || _nextDataCluster >= end)
            {
                _nextDataCluster = start;
            }

            focusCluster = _nextDataCluster;
        }

        long numInspected = 0;
        while (numFound < count && focusCluster >= start && numInspected < end - start)
        {
            if (!Bitmap.IsPresent(focusCluster))
            {
                // Start of a run...
                var runStart = focusCluster;
                ++focusCluster;

                while (focusCluster < end && focusCluster - runStart < count - numFound && !Bitmap.IsPresent(focusCluster))
                {
                    ++focusCluster;
                    ++numInspected;
                }

                if (!contiguous || focusCluster - runStart == count - numFound)
                {
                    await MarkAllocatedAsync(runStart, focusCluster - runStart, cancellationToken).ConfigureAwait(false);

                    result.Add(new Range<long, long>(runStart, focusCluster - runStart));
                    numFound += focusCluster - runStart;
                }
            }
            else
            {
                ++focusCluster;
            }

            ++numInspected;

            if (focusCluster >= end)
            {
                focusCluster = start;
            }
        }

        if (!isMft)
        {
            _nextDataCluster = focusCluster + headroom;
        }

        return numFound;
    }
}
