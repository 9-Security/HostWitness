using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using WinDFIR.Core;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Analysis;
using WinDFIR.Core.Index;
using WinDFIR.Core.Normalization;
using WinDFIR.Core.Snapshot;
using WinDFIR.Core.Repository;
using WinDFIR.Core.Settings;
using WinDFIR.Providers;
using WinDFIR.UI.Services;
using WinDFIR.UI.ViewModels;
using WinDFIR.UI.Views;

namespace WinDFIR.UI;

/// <summary>Live collection: provider startup, the event pipeline into the index and the UI queue, index trimming and the status bar.</summary>
public partial class MainWindow
{
    /// <summary>Event handler for providers outside the live session (File ▸ Load runs).</summary>
    private void OnEventProduced(object? sender, ActivityEvent activityEvent) =>
        AcceptEvent(ActivityEventNormalizer.Normalize(activityEvent));

    /// <summary>Adds a normalized event to the index and queues it for the UI (called on provider threads).</summary>
    private void AcceptEvent(ActivityEvent normalizedEvent)
    {
        // Add to index
        _index.AddEvent(normalizedEvent);
        _liveSigma?.Post(normalizedEvent);

        var newCount = Interlocked.Increment(ref _uiEventCount);
        if (newCount > MaxUiEvents)
        {
            Interlocked.Decrement(ref _uiEventCount);
            Interlocked.Increment(ref _uiDroppedEvents);
            return;
        }

        _pendingUiEvents.Enqueue(normalizedEvent);
        if (Interlocked.Exchange(ref _uiFlushScheduled, 1) == 0)
        {
            Dispatcher.BeginInvoke(new Action(FlushUiEvents));
        }
    }

    private void FlushUiEvents()
    {
        try
        {
            var processedThisFlush = 0;
            while (processedThisFlush < MaxUiEventsPerFlushIteration && _pendingUiEvents.TryDequeue(out var evt))
            {
                processedThisFlush++;
                Interlocked.Decrement(ref _uiEventCount);

                if (evt.Category == "Browser" && BrowsingHistoryViewControl != null)
                {
                    var nowBrowserUtc = DateTime.UtcNow;
                    if ((nowBrowserUtc - _lastBrowserRefreshUtc).TotalMilliseconds >= 1000)
                    {
                        _lastBrowserRefreshUtc = nowBrowserUtc;
                        BrowsingHistoryViewControl.Refresh();
                    }
                }

                if (DynamicTabControl?.SelectedItem == LiveStreamTab &&
                    LiveStreamViewControl != null &&
                    _isCollecting &&
                    !_isLiveStreamPaused &&
                    !LiveStreamViewControl.IsPaused)
                {
                    LiveStreamViewControl.AddEvent(evt);
                }
            }

            var nowUtc = DateTime.UtcNow;
            if ((nowUtc - _lastRefreshUtc).TotalMilliseconds >= 1000)
            {
                _lastRefreshUtc = nowUtc;
                ReportIndexEvictions(nowUtc);
                TrimIndexQueuesIfNeeded(nowUtc);
                UpdateIndexStatus(nowUtc);
                if (_showStatusBarDiagnostics)
                {
                    UpdateProcessCacheStatus(nowUtc);
                    UpdateEtwThrottleStatus(nowUtc);
                    UpdateUiBackpressureStatus(nowUtc);
                }
                UpdateCollectionWarnings();
                UpdateLiveSigmaStatus();
                if (!_isDynamicPaused && DynamicTabControl?.SelectedItem == TimelineTab && TimelineViewControl != null)
                    TimelineViewControl.Refresh();
                if (!_isDynamicPaused && DynamicTabControl?.SelectedItem == ProcessTab && ProcessViewControl != null)
                    ProcessViewControl.Refresh();
                if (!_isDynamicPaused && DynamicTabControl?.SelectedItem == LiveTcpTab && LiveTcpViewControl != null)
                    LiveTcpViewControl.Refresh();
                if (StaticTabControl?.SelectedItem == RecentFilesTab && RecentFilesViewControl != null)
                    RecentFilesViewControl.Refresh();
                if (StaticTabControl?.SelectedItem == PrefetchTab && PrefetchViewControl != null)
                    PrefetchViewControl.Refresh();
                if (StaticTabControl?.SelectedItem == AmcacheTab && AmcacheViewControl != null)
                    AmcacheViewControl.Refresh();
                if (StaticTabControl?.SelectedItem == AutorunTab && AutorunViewControl != null)
                    AutorunViewControl.Refresh();
                if (StaticTabControl?.SelectedItem == EventLogTab && EventLogViewControl != null)
                    EventLogViewControl.Refresh();
                if (StaticTabControl?.SelectedItem == NetworkTab && NetworkViewControl != null)
                    NetworkViewControl.Refresh();
                if (StaticTabControl?.SelectedItem == BrowsingHistoryTab && BrowsingHistoryViewControl != null)
                    BrowsingHistoryViewControl.Refresh();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _uiFlushScheduled, 0);
            if (ShouldScheduleAnotherUiFlush(!_pendingUiEvents.IsEmpty) &&
                Interlocked.Exchange(ref _uiFlushScheduled, 1) == 0)
            {
                Dispatcher.BeginInvoke(new Action(FlushUiEvents));
            }
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // Determine which view's Start button was clicked
            bool isLiveStream = sender == LiveStreamStartButton;
            
            // Update all buttons to reflect collecting state
            TimelineStartButton.IsEnabled = true;
            ProcessStartButton.IsEnabled = true;
            LiveStreamStartButton.IsEnabled = true;
            LiveTcpStartButton.IsEnabled = true;

            await StartProvidersAsync();

            if (isLiveStream)
            {
                _isLiveStreamPaused = !_isLiveStreamPaused;
                UpdatePlayPauseButtonIcon(LiveStreamStartButton, _isLiveStreamPaused);

                if (LiveStreamViewControl != null)
                {
                    if (_isLiveStreamPaused)
                        LiveStreamViewControl.Pause();
                    else
                        LiveStreamViewControl.Resume();
                }
            }
            else
            {
                _isDynamicPaused = !_isDynamicPaused;
                UpdatePlayPauseButtonIcon(TimelineStartButton, _isDynamicPaused);
                UpdatePlayPauseButtonIcon(ProcessStartButton, _isDynamicPaused);
                UpdatePlayPauseButtonIcon(LiveTcpStartButton, _isDynamicPaused);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Error starting providers: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            
            // Reset all buttons on error
            TimelineStartButton.IsEnabled = true;
            ProcessStartButton.IsEnabled = true;
            LiveStreamStartButton.IsEnabled = true;
            LiveTcpStartButton.IsEnabled = true;
            
            _isCollecting = false;
            _isDynamicPaused = true;
            _isLiveStreamPaused = true;
            UpdatePlayPauseButtonIcon(TimelineStartButton, true);
            UpdatePlayPauseButtonIcon(ProcessStartButton, true);
            UpdatePlayPauseButtonIcon(LiveStreamStartButton, true);
            UpdatePlayPauseButtonIcon(LiveTcpStartButton, true);
        }
    }

    private async Task StartProvidersAsync()
    {
        if (_isCollecting)
        {
            return;
        }

        try
        {
            _isCollecting = true;
            _ = CollectionWarnings.SnapshotAndClear(); // clear previous run warnings
            await _providerSession.StartAsync();

            // Refresh static views after providers start
            Dispatcher.Invoke(() =>
            {
                StaticProcessViewControl?.Refresh();
                RecentFilesViewControl?.Refresh();
                PrefetchViewControl?.Refresh();
                AmcacheViewControl?.Refresh();
                AutorunViewControl?.Refresh();
                EventLogViewControl?.Refresh();
                NetworkViewControl?.Refresh();
                BrowsingHistoryViewControl?.Refresh();
            });
        }
        catch (ProviderStartException ex)
        {
            LogToAppLog("Provider start failed", ex.StartException);
            LogProviderLifecycleExceptions("Provider rollback failed", ex.StopExceptions);

            var message = $"Error starting providers: {ex.StartException.Message}";
            if (ex.StopExceptions.Count > 0)
                message += "\n\nOne or more providers also failed to stop during rollback. See the application log for details.";

            MessageBox.Show(message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);

            _isCollecting = false;
        }
    }

    // EventsDataGrid_SelectionChanged removed - using TimelineView instead

    private void UpdatePlayPauseButtonIcon(Button button, bool isPaused)
    {
        if (button?.Content is System.Windows.Shapes.Path path)
        {
            if (isPaused)
            {
                // Show play icon (triangle) when paused
                path.Data = Geometry.Parse("M8,4 L8,20 L21,12 Z");
                path.Fill = Brushes.Green;
                path.Stroke = null;
                path.StrokeThickness = 0;
                button.ToolTip = "Play";
            }
            else
            {
                // Show pause icon (two vertical lines) when playing
                path.Data = Geometry.Parse("M7,4 L7,20 M19,4 L19,20");
                path.Fill = null;
                path.Stroke = Brushes.Red;
                path.StrokeThickness = 4;
                path.StrokeStartLineCap = PenLineCap.Round;
                path.StrokeEndLineCap = PenLineCap.Round;
                button.ToolTip = "Pause";
            }
        }
    }

    private void TrimIndexQueuesIfNeeded(DateTime nowUtc)
    {
        if (_index is not InMemoryActivityIndex memoryIndex)
            return;
        if (memoryIndex.EvictedEvents == 0)
            return;
        // On first eviction, trim immediately to reclaim memory (OOM mitigation)
        if (_lastIndexTrimUtc == DateTime.MinValue)
        {
            _lastIndexTrimUtc = nowUtc;
            memoryIndex.TrimAllQueues();
            return;
        }
        if ((nowUtc - _lastIndexTrimUtc).TotalMinutes < 2)
            return;
        _lastIndexTrimUtc = nowUtc;
        memoryIndex.TrimAllQueues();
    }

    private void ReportIndexEvictions(DateTime nowUtc)
    {
        if (_index is not InMemoryActivityIndex memoryIndex)
            return;

        var evicted = memoryIndex.EvictedEvents;
        if (evicted <= _lastEvictedReported)
            return;

        if ((nowUtc - _lastEvictedReportUtc).TotalSeconds < 5)
            return;

        var delta = evicted - _lastEvictedReported;
        _lastEvictedReported = evicted;
        _lastEvictedReportUtc = nowUtc;

        var evt = new ActivityEvent
        {
            Category = "System",
            Action = "Query",
            Timestamp = nowUtc,
            Summary = $"Index evicted {delta} events (total {evicted})",
            Evidence = new List<EvidenceRef>
            {
                new EvidenceRef("Index", "InMemoryActivityIndex", null, nowUtc)
            },
            Fields = new Dictionary<string, object>
            {
                ["EvictedDelta"] = delta,
                ["EvictedTotal"] = evicted,
                ["EventCount"] = memoryIndex.EventCount,
                ["MaxEvents"] = memoryIndex.MaxEventCapacity
            },
            Confidence = "Low"
        };

        OnEventProduced(this, evt);
    }

    private static readonly System.Windows.Media.Brush RedWarningBrush = CreateFrozenBrush("#C62828");
    private static readonly System.Windows.Media.Brush AmberWarningBrush = CreateFrozenBrush("#E68A00");
    private static System.Windows.Media.Brush CreateFrozenBrush(string hex)
    {
        var brush = (System.Windows.Media.SolidColorBrush)new System.Windows.Media.BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private void UpdateIndexStatus(DateTime nowUtc)

    {

        if (IndexStatusTextBlock == null || _index is not InMemoryActivityIndex memoryIndex)

            return;

        // Live-session completeness (RAG). This is a trust warning, not a diagnostic, so it is always shown
        // when data is actually being lost — independent of the status-bar diagnostics toggle.
        var status = LiveCollectionAssessor.Assess(
            memoryIndex.EventCount,
            memoryIndex.MaxEventCapacity,
            memoryIndex.EvictedEvents,
            Interlocked.Read(ref _uiDroppedEvents));

        if (!status.ShouldWarn)
        {
            IndexStatusTextBlock.Visibility = Visibility.Collapsed;
            IndexStatusTextBlock.Text = "";
            IndexStatusTextBlock.ToolTip = null;
            return;
        }

        IndexStatusTextBlock.Visibility = Visibility.Visible;
        IndexStatusTextBlock.Text = status.Headline;
        IndexStatusTextBlock.ToolTip = status.Detail;
        IndexStatusTextBlock.FontWeight = FontWeights.Bold;
        IndexStatusTextBlock.Foreground = status.Level == CollectionCompletenessLevel.Red
            ? RedWarningBrush
            : AmberWarningBrush;
    }

    private void UpdateCollectionWarnings()
    {
        if (CollectionWarningsTextBlock == null)
            return;
        var drained = CollectionWarnings.Drain(out var suppressed);
        _sessionWarnings.AddRange(drained, suppressed); // kept for the next export (manifest collectionWarnings)
        var messages = suppressed > 0 ? drained.Append(CollectionWarnings.OverflowLine(suppressed)).ToArray() : drained;
        if (messages.Length == 0)
        {
            CollectionWarningsTextBlock.Visibility = Visibility.Collapsed;
            CollectionWarningsTextBlock.Text = "";
            return;
        }
        CollectionWarningsTextBlock.Visibility = Visibility.Visible;
        var text = "File access warnings: " + string.Join("; ", messages.Take(5));
        if (messages.Length > 5)
            text += $" (+{messages.Length - 5} more)";
        CollectionWarningsTextBlock.Text = text;
        CollectionWarningsTextBlock.ToolTip = "Some artifacts could not be read (locked or access denied). Use Admin + VSS for offline analysis. See LIMITATIONS section 1.";
    }

    private void UpdateProcessCacheStatus(DateTime nowUtc)
    {
        if (CacheStatusTextBlock == null)
            return;

        if ((nowUtc - _lastCacheStatusUtc).TotalSeconds < 5)
            return;

        _lastCacheStatusUtc = nowUtc;

        var stats = _providers
            .OfType<IProcessCreateCacheStatsProvider>()
            .Select(provider => provider.GetProcessCreateCacheStats())
            .ToList();

        if (stats.Count == 0)
        {
            CacheStatusTextBlock.Text = "PID Cache: -";
            return;
        }

        var parts = stats.Select(s =>
            $"{s.ProviderName}: {s.TotalEntries} (P {s.ProvisionalEntries}) / {s.MaxEntries}");
        CacheStatusTextBlock.Text = $"PID Cache: {string.Join(" | ", parts)}";
    }

    private void UpdateEtwThrottleStatus(DateTime nowUtc)
    {
        if (EtwThrottleTextBlock == null)
            return;

        if ((nowUtc - _lastEtwThrottleStatusUtc).TotalSeconds < 5)
            return;

        _lastEtwThrottleStatusUtc = nowUtc;

        var provider = _providers.OfType<IEtwThrottleStatsProvider>().FirstOrDefault();
        if (provider == null)
        {
            EtwThrottleTextBlock.Text = "ETW Throttle: -";
            return;
        }

        var stats = provider.GetEtwThrottleStats();
        if (stats.LastReportedDrops.Count == 0 && stats.TotalDrops.Count == 0)
        {
            EtwThrottleTextBlock.Text = "ETW Throttle: none";
            EtwThrottleTextBlock.ToolTip = null;
            return;
        }

        var parts = stats.LastReportedDrops
            .OrderBy(kvp => kvp.Key)
            .Select(kvp => $"{kvp.Key} {kvp.Value}");
        EtwThrottleTextBlock.Text = stats.LastReportedDrops.Count > 0
            ? $"ETW Throttle (last): {string.Join(", ", parts)}"
            : "ETW Throttle: (drops earlier)";
        if (stats.TotalDrops.Count > 0)
        {
            var totalParts = stats.TotalDrops.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}");
            EtwThrottleTextBlock.ToolTip = "Total drops: " + string.Join(", ", totalParts)
                + ". High-frequency events may be lost. See LIMITATIONS section 10.";
        }
        else
            EtwThrottleTextBlock.ToolTip = null;
    }

    private void UpdateUiBackpressureStatus(DateTime nowUtc)
    {
        if (UiBackpressureTextBlock == null)
            return;
        if ((nowUtc - _lastUiQueueStatusUtc).TotalSeconds < 2)
            return;
        _lastUiQueueStatusUtc = nowUtc;

        var pending = Math.Max(0, Interlocked.Read(ref _uiEventCount));
        var droppedTotal = Math.Max(0, Interlocked.Read(ref _uiDroppedEvents));
        var droppedDelta = Math.Max(0, droppedTotal - _lastUiDroppedReported);
        _lastUiDroppedReported = droppedTotal;
        var fillPct = (int)(100.0 * Math.Min(pending, MaxUiEvents) / MaxUiEvents);

        UiBackpressureTextBlock.Text =
            $"UI Queue: {pending}/{MaxUiEvents} (~{fillPct}%), dropped total {droppedTotal}" +
            (droppedDelta > 0 ? $" (+{droppedDelta} recently)" : string.Empty);
        UiBackpressureTextBlock.ToolTip =
            "Backpressure protects responsiveness by dropping excess UI-queue events when producer rate exceeds render throughput.";
    }
}
