using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;

namespace WinDFIR.UI;

/// <summary>
/// Live Sigma: every event the live session indexes is scanned as it arrives (Core <see cref="LiveSigmaMonitor"/>);
/// detections go back through the normal event path. This is only UI glue: starting, feeding, status line.
/// </summary>
public partial class MainWindow
{
    private LiveSigmaMonitor? _liveSigma;
    /// <summary>When this run's providers were set up; events collected before it were restored from the last session.</summary>
    private DateTime _liveSessionStartUtc = DateTime.UtcNow;
    private long _liveSigmaHighOrAbove;
    private int _liveSigmaRefreshPending;

    /// <summary>Starts the monitor; the built-in rules load on its worker while early events wait in its queue.</summary>
    private void StartLiveSigma()
    {
        var monitor = new LiveSigmaMonitor();
        monitor.DetectionsFound += OnLiveSigmaDetections;
        monitor.Start(() => SigmaRuleSet.Load(includeBuiltIn: true));
        _liveSigma = monitor;
    }

    /// <summary>Called on the monitor's worker thread.</summary>
    private void OnLiveSigmaDetections(IReadOnlyList<ActivityEvent> detections)
    {
        foreach (var detection in detections)
        {
            if (IsHighOrAbove(detection))
                Interlocked.Increment(ref _liveSigmaHighOrAbove);
            OnEventProduced(this, detection);
        }
        Interlocked.Exchange(ref _liveSigmaRefreshPending, 1);
    }

    private static bool IsHighOrAbove(ActivityEvent detection) =>
        detection.Fields.TryGetValue(SigmaScanner.FieldRuleLevel, out var level)
        && Enum.TryParse<SigmaLevel>(level?.ToString(), ignoreCase: true, out var parsed)
        && parsed >= SigmaLevel.High;

    /// <summary>Status line and a Detections refresh when new live detections arrived (called once a second).</summary>
    private void UpdateLiveSigmaStatus()
    {
        if (_liveSigma is null || LiveSigmaTextBlock is null)
            return;

        var stats = _liveSigma.Stats;
        LiveSigmaTextBlock.Text = FormatLiveSigmaStatus(stats, Interlocked.Read(ref _liveSigmaHighOrAbove));
        LiveSigmaTextBlock.ToolTip = stats.RulesLoaded
            ? $"Event-log records are matched against {stats.EventLogRules:N0} rules as they arrive. New processes are matched "
              + $"against {stats.ProcessRules:N0} process-creation rules; {stats.ProcessRulesSkipped:N0} are skipped because they "
              + "read fields the live process view does not record. Processes shorter than the 5-second poll are not seen. "
              + "See LIMITATIONS section 27c."
            : null;

        if (Interlocked.Exchange(ref _liveSigmaRefreshPending, 0) == 1 && _snapshotIndex is null
            && DynamicTabControl?.SelectedItem == DetectionsTab)
            DetectionsViewControl?.Refresh();
    }

    internal static string FormatLiveSigmaStatus(LiveSigmaStats stats, long highOrAbove)
    {
        if (stats.Stopped)
            return "Live Sigma: stopped (" + WinDFIR.Core.TextSanitizer.ForDisplay(stats.Error, 200) + ")";
        if (!stats.RulesLoaded)
            return "Live Sigma: loading rules...";
        var text = string.Create(CultureInfo.InvariantCulture,
            $"Live Sigma: {stats.Detections:N0} detection(s), {highOrAbove:N0} high or critical · {stats.EventsScanned:N0} events scanned");
        if (stats.EventsDropped > 0)
            text += string.Create(CultureInfo.InvariantCulture, $" · {stats.EventsDropped:N0} not scanned (queue full)");
        if (stats.EventsFailed > 0)
            text += string.Create(CultureInfo.InvariantCulture, $" · {stats.EventsFailed:N0} failed to scan");
        return text;
    }

    private void StopLiveSigma()
    {
        var monitor = Interlocked.Exchange(ref _liveSigma, null);
        if (monitor is null)
            return;
        monitor.DetectionsFound -= OnLiveSigmaDetections;
        monitor.Dispose();
    }
}
