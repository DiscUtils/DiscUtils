using System.Collections.Generic;
using System.Linq;
using DiscUtils.Ntfs;

namespace LibraryTests.Ntfs;

public class CookedDataRunsTest
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CollapseOnlyAdjacentRunsWithinTheirOwningExtent(bool sparse, bool sameExtent)
    {
        var firstRun = new DataRun(sparse ? 0 : 100, 2, sparse);
        var secondRun = new DataRun(sparse ? 0 : sameExtent ? 2 : 102, 3, sparse);
        var first = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.Sparse,
            0, new List<DataRun> { firstRun });
        var second = new NonResidentAttributeRecord(AttributeType.Data, null, 1, AttributeFlags.Sparse,
            2, new List<DataRun> { secondRun });
        if (sameExtent)
            first.DataRuns.Add(secondRun);
        var runs = new CookedDataRuns(first.DataRuns, first);
        if (!sameExtent)
            runs.Append(second.DataRuns, second);
        runs.SplitRun(0, 1);
        runs.CollapseRuns();

        Assert.Equal(5, runs.NextVirtualCluster);
        Assert.Single(first.DataRuns);
        Assert.Equal(sameExtent ? 5 : 2, firstRun.RunLength);
        Assert.Equal(sameExtent ? 1 : 2, runs.Count);
        if (!sameExtent)
        {
            Assert.Same(secondRun, Assert.Single(second.DataRuns));
            Assert.Equal(sparse ? 0 : 102, secondRun.RunOffset);
        }
    }

    [Fact]
    public void StoredAndSparseRunsRemainDistinct()
    {
        var extent = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.Sparse,
            0, new List<DataRun> { new(100, 2, false), new(0, 4, true), new(8, 2, false) });
        var runs = new CookedDataRuns(extent.DataRuns, extent);
        runs.SplitRun(1, 4);
        runs.CollapseRuns();
        Assert.Equal(3, runs.Count);
        Assert.True(runs[1].IsSparse);
        Assert.Equal(4, runs[1].Length);
        Assert.Equal(108, runs[2].StartLcn);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AppendResetsTheLcnOnlyWhenChangingExtent(bool singleFirst)
    {
        var first = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.Sparse,
            0, new List<DataRun> { new(80, 1, false) });
        var second = new NonResidentAttributeRecord(AttributeType.Data, null, 1, AttributeFlags.Sparse,
            1, new List<DataRun> { new(100, 1, false), new(0, 1, true), new(-20, 1, false) });
        var runs = new CookedDataRuns(first.DataRuns, first);
        if (singleFirst)
            runs.Append(second.DataRuns[0], second);
        else
            runs.Append(second.DataRuns.Take(1), second);
        Assert.Equal(100, runs[1].StartLcn);
        runs.Append(second.DataRuns.Skip(1), second);
        Assert.Equal(new long[] { 80, 100, 100, 80 }, runs.AsReadOnly().Select(r => r.StartLcn));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void AllocateHolePreservesExtentOffsets(bool atStart, bool atEnd)
    {
        var first = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.Sparse,
            0, new List<DataRun> { new(80, 1, false) });
        var middle = new List<DataRun>();
        if (!atStart)
            middle.AddRange(new[] { new DataRun(120, 1, false), new DataRun(0, 1, true) });
        int index = 1 + middle.Count;
        middle.Add(new DataRun(0, 3, true));
        if (!atEnd)
            middle.AddRange(new[] { new DataRun(0, 1, true), new DataRun(atStart ? 140 : 20, 1, false) });
        var second = new NonResidentAttributeRecord(AttributeType.Data, null, 1, AttributeFlags.Sparse, 1, middle);
        var third = new NonResidentAttributeRecord(AttributeType.Data, null, 2, AttributeFlags.Sparse,
            second.LastVcn + 1, new List<DataRun> { new(0, 1, true), new(200, 1, false) });
        var runs = new CookedDataRuns(first.DataRuns, first);
        runs.Append(second.DataRuns, second);
        runs.Append(third.DataRuns, third);

        runs.MakeNonSparse(index, new[] { new DataRun(atStart ? 160 : 40, 1, false), new DataRun(-10, 2, false) });

        Assert.Equal(160, runs[index].StartLcn);
        Assert.Equal(150, runs[index + 1].StartLcn);
        if (!atEnd)
        {
            Assert.Equal(150, runs[index + 2].StartLcn);
            Assert.Equal(-10, runs[index + 3].DataRun.RunOffset);
        }
        Assert.Equal(0, runs[runs.Count - 2].StartLcn);
        Assert.Equal(200, third.DataRuns[1].RunOffset);

        // Write and decode each extent independently, as on a fresh mount.
        var decoded = new CookedDataRuns();
        foreach (var extent in new[] { first, second, third })
        {
            var bytes = new byte[extent.Size];
            extent.Write(bytes);
            var record = new NonResidentAttributeRecord(bytes, out _);
            decoded.Append(record.DataRuns, record);
        }
        Assert.Equal(runs.AsReadOnly().Select(r => (r.StartVcn, r.StartLcn, r.Length, r.IsSparse)),
            decoded.AsReadOnly().Select(r => (r.StartVcn, r.StartLcn, r.Length, r.IsSparse)));
    }
}
