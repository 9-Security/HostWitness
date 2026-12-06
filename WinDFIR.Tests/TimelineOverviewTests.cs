using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Timeline;
using WinDFIR.UI.ViewModels;
using Xunit;
using static WinDFIR.Tests.DetectionGroupingTests;

namespace WinDFIR.Tests;

public class TimelineOverviewTests
{
    private static readonly DateTime T0 = new(2026, 12, 5, 21, 0, 0, DateTimeKind.Unspecified);

    private static ActivityEvent Ev(string category, DateTime at, string summary = "") => new()
    {
        Timestamp = at,
        Category = category,
        Action = "Query",
        Evidence = new List<EvidenceRef>(),
        Summary = summary.Length > 0 ? summary : $"{category} @ {at:O}"
    };

    [Theory]
    [InlineData("Process", TimelineGroup.Execution)]
    [InlineData("powershell", TimelineGroup.Execution)]
    [InlineData("ScheduledTask", TimelineGroup.Persistence)]
    [InlineData("File", TimelineGroup.File)]
    [InlineData("Antimalware", TimelineGroup.System)]
    [InlineData("Logon", TimelineGroup.Logon)]
    [InlineData("Anomaly", TimelineGroup.Anomaly)]
    [InlineData("SomethingNew", TimelineGroup.Other)]
    public void Classify_MapsCategories(string category, TimelineGroup expected) =>
        Assert.Equal(expected, TimelineGroups.Classify(Ev(category, T0)));

    [Fact]
    public void Classify_SigmaDetection_IsDetectionWhateverItsAction()
    {
        Assert.Equal(TimelineGroup.Detection, TimelineGroups.Classify(Detection("a", "high", "")));
    }

    [Fact]
    public void Build_Empty_ReturnsNull() =>
        Assert.Null(TimelineHistogram.Build(Array.Empty<(DateTime, TimelineGroup)>()));

    [Fact]
    public void Build_PicksNiceBucketSize_CountsPerGroup_MarkersOutsideTotal()
    {
        var points = new List<(DateTime, TimelineGroup)>
        {
            (T0, TimelineGroup.Execution),
            (T0.AddSeconds(30), TimelineGroup.File),
            (T0.AddSeconds(40), TimelineGroup.Detection),
            (T0.AddHours(2), TimelineGroup.Network)
        };

        var h = TimelineHistogram.Build(points, targetBuckets: 120)!;

        Assert.Equal(TimeSpan.FromMinutes(1), h.BucketSize); // 2 h / 120 → 1 min
        Assert.Equal(T0, h.Start);
        var first = h.Buckets[0];
        Assert.Equal(1, first.Counts[(int)TimelineGroup.Execution]);
        Assert.Equal(1, first.Counts[(int)TimelineGroup.File]);
        Assert.Equal(2, first.Total);
        Assert.Equal(1, first.Detections);
        Assert.Equal(1, h.Buckets[h.BucketIndexOf(T0.AddHours(2))].Counts[(int)TimelineGroup.Network]);
        Assert.Equal(4, h.Buckets.Sum(b => b.Total + b.Detections));
        Assert.False(h.IsTrimmed);
    }

    [Fact]
    public void Build_TrimsFarOutliers_AndCountsThem()
    {
        var points = Enumerable.Range(0, 1000).Select(i => (T0.AddSeconds(i * 30), TimelineGroup.File)).ToList();
        points.Add((new DateTime(1601, 1, 1), TimelineGroup.Other)); // FILETIME zero
        points.Add((new DateTime(2099, 1, 1), TimelineGroup.Other)); // clock skew

        var h = TimelineHistogram.Build(points)!;

        Assert.True(h.IsTrimmed);
        Assert.True(h.Start >= T0.AddDays(-1));
        Assert.True(h.End <= T0.AddDays(2));
        Assert.True(h.EarlierCount >= 1);
        Assert.True(h.LaterCount >= 1);
        Assert.Equal(points.Count, h.Buckets.Sum(b => b.Total) + h.EarlierCount + h.LaterCount);
    }

    [Fact]
    public void Build_WithDomain_ChartsThatSpan_AndCountsTheRestOutside()
    {
        var points = new List<(DateTime, TimelineGroup)>
        {
            (T0.AddDays(-3), TimelineGroup.File), (T0, TimelineGroup.File), (T0.AddMinutes(5), TimelineGroup.File), (T0.AddDays(2), TimelineGroup.File)
        };

        var h = TimelineHistogram.Build(points, domainStart: T0.AddMinutes(-10), domainEnd: T0.AddMinutes(20))!;

        Assert.True(h.Start >= T0.AddMinutes(-11) && h.End <= T0.AddMinutes(22));
        Assert.Equal(2, h.Buckets.Sum(b => b.Total));
        Assert.Equal(1, h.EarlierCount);
        Assert.Equal(1, h.LaterCount);
        Assert.False(h.IsTrimmed);
    }

    [Fact]
    public void Build_PointOnLastBoundary_IsCounted()
    {
        var points = new List<(DateTime, TimelineGroup)> { (T0, TimelineGroup.File), (T0.AddMinutes(60), TimelineGroup.File) };
        var h = TimelineHistogram.Build(points, targetBuckets: 60)!;
        Assert.Equal(2, h.Buckets.Sum(b => b.Total));
        Assert.Equal(0, h.LaterCount);
    }

    [Theory]
    [InlineData(0, "+0")]
    [InlineData(250, "+250ms")]
    [InlineData(12_000, "+12s")]
    [InlineData(185_000, "+3m 05s")]
    [InlineData(7_800_000, "+2h 10m")]
    [InlineData(273_600_000, "+3d 4h")]
    public void FormatGap_IsCompact(long milliseconds, string expected) =>
        Assert.Equal(expected, TimelineRow.FormatGap(TimeSpan.FromMilliseconds(milliseconds)));

    [Fact]
    public void Refresh_BuildsRowsLegendAndHistogram()
    {
        var events = new[]
        {
            Ev("Process", T0),
            Ev("File", T0.AddMinutes(2)),
            Ev("File", T0.AddHours(2)),          // quiet period before it (same day)
            Ev("Network", T0.AddDays(1))         // next day
        };
        var vm = new TimelineViewModel(new SnapshotActivityIndex(events));

        vm.Refresh();

        Assert.Equal(4, vm.Rows.Count);
        Assert.Equal(events.AsEnumerable().Reverse().Select(e => e.Summary), vm.Rows.Select(r => r.Summary)); // newest first
        Assert.True(vm.Rows[0].IsNewDay);                    // newest row of the later day
        Assert.True(vm.Rows[1].IsNewDay);                    // first row of the earlier day in the list
        Assert.False(vm.Rows[2].IsNewDay);
        Assert.True(vm.Rows[1].IsLongGap);                   // 2 h after the previous event
        Assert.Equal("+2m 00s", vm.Rows[2].GapText);
        Assert.Equal("", vm.Rows[3].GapText);                // oldest
        Assert.Equal(2, vm.LegendItems.Single(l => l.Group == TimelineGroup.File).Count);
        Assert.NotNull(vm.Histogram);
        Assert.Equal(4, vm.Histogram!.Buckets.Sum(b => b.Total));
        Assert.Equal(4, vm.Events.Count);
        Assert.Equal("4 of 4 events · all time", vm.RangeSummary);
    }

    [Fact]
    public void HidingALegendGroup_RemovesItsRowsAndBars_ButKeepsItsCount()
    {
        var vm = new TimelineViewModel(new SnapshotActivityIndex(new[] { Ev("Process", T0), Ev("File", T0.AddMinutes(1)) }));
        vm.Refresh();

        vm.LegendItems.Single(l => l.Group == TimelineGroup.File).IsVisible = false; // refreshes

        Assert.Single(vm.Rows);
        Assert.Equal(TimelineGroup.Execution, vm.Rows[0].Group);
        Assert.Equal(1, vm.Histogram!.Buckets.Sum(b => b.Total));
        Assert.Equal(1, vm.LegendItems.Single(l => l.Group == TimelineGroup.File).Count);

        vm.ShowAllGroups();
        Assert.Equal(2, vm.Rows.Count);
    }

    [Fact]
    public void TimeRange_LimitsRows_AndZoomsTheChartWithContext()
    {
        var vm = new TimelineViewModel(new SnapshotActivityIndex(new[] { Ev("File", T0), Ev("File", T0.AddHours(5)) }));

        vm.SetTimeRange(T0.AddHours(4), T0.AddHours(6));

        Assert.Single(vm.Rows);
        // The chart zooms to the range plus 25% context (30 min each side); the event at T0 is counted as earlier.
        Assert.Equal(1, vm.Histogram!.Buckets.Sum(b => b.Total));
        Assert.Equal(1, vm.Histogram.EarlierCount);
        Assert.True(vm.Histogram.Start <= T0.AddHours(3.5) && vm.Histogram.End >= T0.AddHours(6.5));
        Assert.StartsWith("1 of 2 events · 2026-12-06 01:00:00 → 2026-12-06 03:00:00", vm.RangeSummary);

        vm.ClearTimeRange();
        Assert.Equal(2, vm.Rows.Count);
    }

    [Fact]
    public void Selection_SurvivesRefresh_AndMirrorsToSelectedRow()
    {
        var target = Ev("File", T0);
        var vm = new TimelineViewModel(new SnapshotActivityIndex(new[] { target, Ev("File", T0.AddMinutes(1)) }));
        vm.Refresh();

        vm.SelectedRow = vm.Rows.Single(r => ReferenceEquals(r.Event, target));
        vm.Refresh();

        Assert.Same(target, vm.SelectedEvent);
        Assert.Same(target, vm.SelectedRow?.Event);
    }
}
