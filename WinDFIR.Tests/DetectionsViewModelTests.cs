using WinDFIR.Core.Detection;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.UI.ViewModels;
using Xunit;
using static WinDFIR.Tests.DetectionGroupingTests;
using static WinDFIR.Tests.SigmaEngineTests;

namespace WinDFIR.Tests;

public class DetectionsViewModelTests
{
    private const string Sysmon = "Microsoft-Windows-Sysmon/Operational";

    private static ActivityEvent WithAttribution(ActivityEvent detection)
    {
        detection.Fields[SigmaScanner.FieldRuleAuthor] = "Florian Roth";
        detection.Fields[SigmaScanner.FieldRuleUrl] = "https://github.com/SigmaHQ/sigma/blob/master/rules/x.yml";
        return detection;
    }

    [Fact]
    public async Task NoDetections_ShowsScanHint()
    {
        var vm = new DetectionsViewModel(new SnapshotActivityIndex(new[] { Event(Sysmon, 1) }));
        await vm.RefreshAsync();

        Assert.Empty(vm.Groups);
        Assert.Equal(DetectionsViewModel.NoDetectionsReason, vm.EmptyReason);
        Assert.Null(vm.SelectedDetection);
        Assert.Equal("", vm.SummaryText);
    }

    [Fact]
    public async Task Refresh_SelectsTopGroupAndNewestDetection_WithSourceAndAttribution()
    {
        var source = Event(Sysmon, 1); // RecordId 42, HOST1
        var high = WithAttribution(Detection("high-rule", "high", "attack.execution, attack.t1059.001"));
        var low = Detection("low-rule", "low", "", recordId: "7");
        var vm = new DetectionsViewModel(new SnapshotActivityIndex(new[] { source, high, low }));

        await vm.RefreshAsync();

        Assert.Equal(new[] { "high-rule", "low-rule" }, vm.Groups.Select(g => g.Key));
        Assert.Equal("high-rule", vm.SelectedGroup?.Key);
        Assert.Same(high, vm.SelectedDetection?.Event);
        Assert.Same(source, vm.SourceEvent);
        Assert.True(vm.HasSourceEvent);
        Assert.Contains("Florian Roth", vm.DetailsText);
        Assert.Contains("https://github.com/SigmaHQ/sigma/blob/master/rules/x.yml", vm.DetailsText);
        Assert.Contains("Execution", vm.DetailsText);
        Assert.Contains("T1059.001", vm.DetailsText);
        Assert.Equal("", vm.EmptyReason);
        Assert.Equal("2 detections · 2 rules · 1 host · 1 high, 1 low", vm.SummaryText);
    }

    [Fact]
    public async Task MissingSource_IsReportedInDetails()
    {
        var vm = new DetectionsViewModel(new SnapshotActivityIndex(new[] { Detection("a", "high", "") }));
        await vm.RefreshAsync();

        Assert.False(vm.HasSourceEvent);
        Assert.Contains("not in the current index", vm.DetailsText);
    }

    [Fact]
    public async Task Filters_NoMatch_ThenClear()
    {
        var vm = new DetectionsViewModel(new SnapshotActivityIndex(new[] { Detection("a", "low", "") }));
        await vm.RefreshAsync();

        vm.MinLevel = SigmaLevel.High;
        Assert.Empty(vm.Groups);
        Assert.Equal(DetectionsViewModel.NoMatchReason, vm.EmptyReason);
        Assert.Null(vm.SelectedDetection);

        vm.ClearFilters();
        Assert.Single(vm.Groups);
        Assert.Null(vm.MinLevel);
        Assert.NotNull(vm.SelectedDetection);
    }

    [Fact]
    public async Task ChangingGroupBy_KeepsSelectedDetection()
    {
        var first = Detection("a", "high", "attack.execution", recordId: "1");
        var second = Detection("a", "high", "attack.persistence", recordId: "2", at: new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var vm = new DetectionsViewModel(new SnapshotActivityIndex(new[] { first, second }));
        await vm.RefreshAsync();

        vm.SelectedDetection = vm.Detections.Single(r => r.RecordId == "2");
        vm.GroupBy = DetectionGroupBy.Tactic;

        // Execution sorts first in kill-chain order, but the selection follows the detection into Persistence.
        Assert.Equal("execution", vm.Groups[0].Key);
        Assert.Equal("persistence", vm.SelectedGroup?.Key);
        Assert.Same(second, vm.SelectedDetection?.Event);
    }

    [Fact]
    public async Task SetIndex_ReloadsFromNewIndex()
    {
        var vm = new DetectionsViewModel(new SnapshotActivityIndex(Array.Empty<ActivityEvent>()));
        await vm.RefreshAsync();
        Assert.Empty(vm.Groups);

        vm.SetIndex(new SnapshotActivityIndex(new[] { Detection("a", "medium", "") }));
        await vm.RefreshAsync();
        Assert.Single(vm.Groups);
    }

    [Fact]
    public void TimelineFocusEvent_ClearsFiltersSetsWindowAndSelectsTarget()
    {
        var target = Event(Sysmon, 1);
        var near = Event(Sysmon, 3) with { Timestamp = target.Timestamp.AddMinutes(2), Summary = "near" };
        var far = Event(Sysmon, 3) with { Timestamp = target.Timestamp.AddHours(3), Summary = "far" };
        var vm = new TimelineViewModel(new SnapshotActivityIndex(new[] { target, near, far }))
        {
            FilterText = "nothing matches this"
        };
        vm.ApplyProcessFilter(new ProcessKey(1UL, 1234u, DateTime.UtcNow));

        vm.FocusEvent(target, TimeSpan.FromMinutes(5));

        Assert.Equal("", vm.FilterText);
        Assert.False(vm.HasProcessFilter);
        // The range is in display time (local or UTC, per settings), like the grid and the date pickers.
        Assert.Equal(vm.ToDisplay(target.Timestamp).AddMinutes(-5), vm.StartTime);
        Assert.Equal(vm.ToDisplay(target.Timestamp).AddMinutes(5), vm.EndTime);
        Assert.Equal(2, vm.Events.Count);
        Assert.Same(target, vm.SelectedEvent);
    }

    [Fact]
    public void TimelineFocusEvent_ClampsAtDateTimeLimits()
    {
        // Unspecified kind: shown as-is in both display modes, so the clamp is what is tested.
        var early = Event(Sysmon, 1) with { Timestamp = DateTime.SpecifyKind(DateTime.MinValue.AddSeconds(1), DateTimeKind.Unspecified) };
        var vm = new TimelineViewModel(new SnapshotActivityIndex(new[] { early }));

        vm.FocusEvent(early, TimeSpan.FromMinutes(5));

        Assert.Equal(DateTime.MinValue, vm.StartTime);
        Assert.Same(early, vm.SelectedEvent);
    }
}
