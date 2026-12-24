using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using WinDFIR.Core.Detection.Hunts;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Normalization;

namespace WinDFIR.UI;

/// <summary>
/// Detection scan (Advanced menu): Sigma rules plus the built-in correlation hunts. Engines and summaries live in
/// Core; this is only UI glue.
/// </summary>
public partial class MainWindow
{
    /// <summary>Manifest entry of the last scan of the live index, written into the next export.</summary>
    private Dictionary<string, object?>? _lastSigmaManifest;

    /// <summary>Manifest entry of the last correlation hunt run on the live index.</summary>
    private Dictionary<string, object?>? _lastHuntManifest;

    private const string ScanTitle = "Detection Scan";

    private async void SigmaScanMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isLongOpRunning)
            return;

        var choice = MessageBox.Show(
            "Scan event-log events in the " + (_snapshotIndex is null ? "live session" : "open snapshot") +
            " with the built-in SigmaHQ rules, and run the correlation hunts (download-then-execute)." +
            "\n\nAlso load Sigma rules from a folder of your own?\n\n" +
            "Yes = choose a rules folder   No = built-in rules only",
            ScanTitle, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (choice == MessageBoxResult.Cancel)
            return;

        var folders = new List<string>();
        if (choice == MessageBoxResult.Yes)
        {
            var dialog = new OpenFolderDialog { Title = "Select a folder of Sigma rules (*.yml, searched recursively)" };
            if (dialog.ShowDialog(this) != true)
                return;
            folders.Add(dialog.FolderName);
        }

        _isLongOpRunning = true;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var target = _snapshotIndex ?? _index;
            var (ruleSet, result, hunts) = await Task.Run(() =>
            {
                var rules = SigmaRuleSet.Load(includeBuiltIn: true, folders);
                var scan = SigmaDetectionService.ScanIndex(target, new SigmaScanner(rules));
                return (rules, scan, HuntRunner.RunIndex(target));
            });

            var found = result.Detections.Concat(hunts.Detections).ToList();
            if (_snapshotIndex is null)
                _liveSigma?.MarkReported(result.Detections); // the live monitor must not raise these again
            AddSigmaDetections(found);
            if (_snapshotIndex is null)
            {
                _lastSigmaManifest = SigmaDetectionService.BuildManifestEntry(ruleSet, result);
                _lastHuntManifest = HuntRunner.BuildManifestEntry(hunts);
            }

            Mouse.OverrideCursor = null;
            MessageBox.Show(
                SigmaDetectionService.FormatSummary(ruleSet, result) + "\n\n" + HuntRunner.FormatSummary(hunts) +
                (found.Count > 0
                    ? "\n\nThe Detections tab groups them by rule, level and ATT&CK tag. They are also in the Timeline under Category = Detection."
                    : ""),
                ScanTitle, MessageBoxButton.OK,
                found.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            if (found.Count > 0 && DynamicTabControl != null)
                DynamicTabControl.SelectedItem = DetectionsTab;
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            LogToAppLog("Detection scan failed", ex);
            MessageBox.Show($"Detection scan failed: {ex.Message}", ScanTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            _isLongOpRunning = false;
        }
    }

    /// <summary>
    /// Live session: detections go through the normal event path. Snapshot: the snapshot index is read-only, so
    /// it is rebuilt with the detections appended (the snapshot folder on disk is not modified).
    /// </summary>
    private void AddSigmaDetections(IReadOnlyList<ActivityEvent> detections)
    {
        if (detections.Count == 0)
            return;

        if (_snapshotIndex is null)
        {
            foreach (var detection in detections)
                OnEventProduced(this, detection);
            UpdateSharedContent();
        }
        else
        {
            var existing = _snapshotIndex.GetEventsByTimeRange(DateTime.MinValue, DateTime.MaxValue);
            var rebuilt = new SnapshotActivityIndex(existing.Concat(detections.Select(ActivityEventNormalizer.Normalize)));
            _snapshotIndex = rebuilt;
            SetAnalysisIndex(rebuilt);
        }

        TimelineViewControl?.Refresh();
        DetectionsViewControl?.Refresh();
    }

    /// <summary>Detections view → Timeline, showing the detection's source event with surrounding activity.</summary>
    private void ShowDetectionSourceInTimeline(ActivityEvent sourceEvent)
    {
        if (DynamicTabControl != null)
            DynamicTabControl.SelectedItem = TimelineTab; // selection handler swaps the shared content area
        TimelineViewControl?.FocusEvent(sourceEvent, DetectionTimelineContext);
    }

    /// <summary>Activity shown on each side of a detection's source event when jumping to the Timeline.</summary>
    private static readonly TimeSpan DetectionTimelineContext = TimeSpan.FromMinutes(5);
}
