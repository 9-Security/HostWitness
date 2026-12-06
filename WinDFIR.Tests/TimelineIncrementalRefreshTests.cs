using System.Collections.Specialized;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Timeline;
using WinDFIR.UI.ViewModels;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>
/// The live Timeline applies only new and evicted events on each refresh; the result must always equal a timeline
/// rebuilt from scratch over the same index (rows, order, day breaks, gaps, legend counts, chart).
/// </summary>
public class TimelineIncrementalRefreshTests
{
    private static readonly DateTime T0 = new(2026, 12, 5, 21, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Categories = { "Process", "File", "Network", "Registry", "Logon", "Browser" };

    private static ActivityEvent Ev(int n, DateTime at, string? category = null, ProcessKey? process = null) => new()
    {
        Timestamp = at,
        Category = category ?? Categories[n % Categories.Length],
        Action = "Query",
        Evidence = new List<EvidenceRef>(),
        Summary = $"event {n}" + (n % 3 == 0 ? " needle" : ""),
        SubjectProcess = process
    };

    /// <summary>Rows, annotations, legend and chart of <paramref name="incremental"/> equal a fresh view's.</summary>
    private static void AssertSameAsFresh(TimelineViewModel incremental, IActivityIndex index, Action<TimelineViewModel>? configure = null)
    {
        var fresh = new TimelineViewModel(index);
        configure?.Invoke(fresh);
        fresh.Refresh();

        Assert.Equal(fresh.Rows.Count, incremental.Rows.Count);
        for (var i = 0; i < fresh.Rows.Count; i++)
        {
            var (a, b) = (fresh.Rows[i], incremental.Rows[i]);
            Assert.Equal(a.DisplayTime, b.DisplayTime);
            Assert.Equal(a.IsNewDay, b.IsNewDay);
            Assert.Equal(a.Gap, b.Gap);
            Assert.Equal(a.IsLongGap, b.IsLongGap);
        }
        // Same events (ties in time may be listed in either order).
        Assert.Equal(fresh.Rows.Select(r => r.Event.Summary).OrderBy(s => s), incremental.Rows.Select(r => r.Event.Summary).OrderBy(s => s));
        Assert.Equal(fresh.Events.Count, incremental.Events.Count);
        Assert.Equal(fresh.LegendItems.Select(l => l.Count), incremental.LegendItems.Select(l => l.Count));
        Assert.Equal(fresh.RangeSummary, incremental.RangeSummary);
        Assert.Equal(fresh.Histogram?.Buckets.Select(b => b.Total), incremental.Histogram?.Buckets.Select(b => b.Total));
        Assert.True(incremental.Rows.All(r => !r.IsRemoved));
    }

    /// <summary>Adds events in shuffled time order (live collection mixes fresh and historical records).</summary>
    private static void AddBatch(InMemoryActivityIndex index, Random random, int from, int count)
    {
        for (var n = from; n < from + count; n++)
            index.AddEvent(Ev(n, T0.AddMinutes(random.Next(-3 * 24 * 60, 3 * 24 * 60)).AddSeconds(random.Next(60))));
    }

    [Fact]
    public void LiveTicks_AreIncremental_AndMatchAFreshTimeline()
    {
        var random = new Random(7);
        var index = new InMemoryActivityIndex();
        AddBatch(index, random, 0, 500);
        var vm = new TimelineViewModel(index);
        vm.Refresh();

        for (var tick = 1; tick <= 5; tick++)
        {
            AddBatch(index, random, tick * 1000, 40);
            vm.Refresh();
            AssertSameAsFresh(vm, index);
        }
        Assert.Equal(1, vm.ClassificationScans); // the index was read in full once
        Assert.Equal(5, vm.IncrementalUpdates);
    }

    [Fact]
    public void Eviction_RemovesTheOldestEvents_LikeAFreshTimeline()
    {
        var random = new Random(11);
        var index = new InMemoryActivityIndex(maxEvents: 300);
        AddBatch(index, random, 0, 300);
        var vm = new TimelineViewModel(index);
        vm.Refresh();

        for (var tick = 1; tick <= 6; tick++)
        {
            AddBatch(index, random, tick * 1000, 120); // over capacity: the oldest events are evicted
            vm.Refresh();
            Assert.Equal(300, vm.Rows.Count);
            AssertSameAsFresh(vm, index);
        }
        Assert.True(index.EvictedEvents > 0);
        Assert.Equal(1, vm.ClassificationScans);
    }

    [Fact]
    public void Filters_HiddenGroups_AndTimeRange_ApplyToNewEventsToo()
    {
        var random = new Random(3);
        var index = new InMemoryActivityIndex(maxEvents: 400);
        AddBatch(index, random, 0, 300);
        void Configure(TimelineViewModel v)
        {
            v.FilterText = "needle";
            v.SetTimeRange(T0.ToLocalTime().AddDays(-1), T0.ToLocalTime().AddDays(1));
            v.LegendItems.First(l => l.Group == TimelineGroup.File).IsVisible = false;
        }
        var vm = new TimelineViewModel(index);
        Configure(vm);
        var scansAfterSetup = vm.ClassificationScans;

        for (var tick = 1; tick <= 4; tick++)
        {
            AddBatch(index, random, tick * 1000, 90);
            vm.Refresh();
            AssertSameAsFresh(vm, index, Configure);
        }
        Assert.Equal(scansAfterSetup, vm.ClassificationScans);
        Assert.All(vm.Rows, r => Assert.Contains("needle", r.Summary));
        Assert.DoesNotContain(vm.Rows, r => r.Group == TimelineGroup.File);
    }

    [Fact]
    public void ProcessDrillDown_FollowsNewEventsOfThatProcess()
    {
        var index = new InMemoryActivityIndex();
        var pid = new ProcessKey(1, 42, T0);
        var other = new ProcessKey(1, 7, T0);
        for (var n = 0; n < 50; n++)
            index.AddEvent(Ev(n, T0.AddMinutes(n), process: n % 2 == 0 ? pid : other));
        var vm = new TimelineViewModel(index);
        vm.ApplyProcessFilter(pid);
        Assert.Equal(25, vm.Rows.Count);

        for (var n = 50; n < 60; n++)
            index.AddEvent(Ev(n, T0.AddMinutes(-n), process: n % 2 == 0 ? pid : other));
        vm.Refresh();

        Assert.Equal(30, vm.Rows.Count);
        AssertSameAsFresh(vm, index, v => v.ApplyProcessFilter(pid));
    }

    [Fact]
    public void TickWithNothingNew_LeavesTheGridAlone()
    {
        var index = new InMemoryActivityIndex();
        index.AddEvent(Ev(1, T0));
        var vm = new TimelineViewModel(index);
        vm.Refresh();
        var row = vm.Rows[0];
        vm.SelectedEvent = row.Event;

        var resets = 0;
        vm.Rows.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };
        vm.Refresh();
        vm.Refresh();

        Assert.Equal(0, resets);
        Assert.Same(row, vm.Rows[0]);
        Assert.Same(row.Event, vm.SelectedEvent);
    }

    [Fact]
    public void SelectionSurvivesALiveTick()
    {
        var index = new InMemoryActivityIndex();
        for (var n = 0; n < 10; n++)
            index.AddEvent(Ev(n, T0.AddMinutes(n)));
        var vm = new TimelineViewModel(index);
        vm.Refresh();
        var selected = vm.Rows[4].Event;
        vm.SelectedEvent = selected;

        index.AddEvent(Ev(99, T0.AddMinutes(30)));
        vm.Refresh();

        Assert.Same(selected, vm.SelectedEvent);
        Assert.Equal(11, vm.Rows.Count);
    }

    [Fact]
    public void ClearedIndex_IsReadAgainInFull()
    {
        var index = new InMemoryActivityIndex();
        for (var n = 0; n < 10; n++)
            index.AddEvent(Ev(n, T0.AddMinutes(n)));
        var vm = new TimelineViewModel(index);
        vm.Refresh();

        index.Clear();
        index.AddEvent(Ev(100, T0));
        vm.Refresh();

        Assert.Single(vm.Rows);
        Assert.Equal(2, vm.ClassificationScans);
    }

    [Fact]
    public void ChangeFeed_ConcurrentAdds_AreAllSeenOnce_InIdOrder()
    {
        var index = new InMemoryActivityIndex();
        var seen = new List<IndexEntry>();
        long cursor = 0;
        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            for (var n = 0; n < 5_000; n++)
                index.AddEvent(Ev(w * 10_000 + n, T0));
        })).ToArray();
        while (!writers.All(t => t.IsCompleted))
        {
            var batch = index.GetEntriesAfter(cursor);
            if (batch.Count > 0)
                cursor = batch[^1].Id;
            seen.AddRange(batch);
        }
        seen.AddRange(index.GetEntriesAfter(cursor));

        Assert.Equal(20_000, seen.Count);
        Assert.Equal(20_000, seen.Select(e => e.Id).Distinct().Count());
        for (var i = 1; i < seen.Count; i++)
            Assert.True(seen[i].Id > seen[i - 1].Id);
    }

    [Fact]
    public void HistogramPercentileSelection_MatchesSorting()
    {
        var random = new Random(5);
        for (var round = 0; round < 50; round++)
        {
            var values = Enumerable.Range(0, random.Next(1, 400)).Select(_ => (long)random.Next(-50, 50)).ToArray();
            var sorted = values.OrderBy(v => v).ToArray();
            var k = random.Next(values.Length);
            Assert.Equal(sorted[k], TimelineHistogram.Select((long[])values.Clone(), k));
        }
        var ascending = Enumerable.Range(0, 100_000).Select(i => (long)i).ToArray(); // already sorted: stays linear
        Assert.Equal(99_500, TimelineHistogram.Select(ascending, 99_500));
    }
}
