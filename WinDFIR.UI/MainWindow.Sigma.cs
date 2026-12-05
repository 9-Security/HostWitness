using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Normalization;

namespace WinDFIR.UI;

/// <summary>Sigma detection scan (Advanced menu). Engine and summaries live in Core; this is only UI glue.</summary>
public partial class MainWindow
{
    /// <summary>Manifest entry of the last scan of the live index, written into the next export.</summary>
    private Dictionary<string, object?>? _lastSigmaManifest;

    private async void SigmaScanMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isLongOpRunning)
            return;

        var choice = MessageBox.Show(
            "Scan event-log events in the " + (_snapshotIndex is null ? "live session" : "open snapshot") +
            " with the built-in SigmaHQ rules.\n\nAlso load rules from a folder of your own?\n\n" +
            "Yes = choose a rules folder   No = built-in rules only",
            "Sigma Detection Scan", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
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
            var (ruleSet, result) = await Task.Run(() =>
            {
                var rules = SigmaRuleSet.Load(includeBuiltIn: true, folders);
                return (rules, SigmaDetectionService.ScanIndex(target, new SigmaScanner(rules)));
            });

            AddSigmaDetections(result.Detections);
            if (_snapshotIndex is null)
                _lastSigmaManifest = SigmaDetectionService.BuildManifestEntry(ruleSet, result);

            Mouse.OverrideCursor = null;
            MessageBox.Show(
                SigmaDetectionService.FormatSummary(ruleSet, result) +
                (result.Detections.Count > 0 ? "\n\nDetections are in the Timeline under Category = Detection." : ""),
                "Sigma Detection Scan", MessageBoxButton.OK,
                result.Detections.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            LogToAppLog("Sigma scan failed", ex);
            MessageBox.Show($"Sigma scan failed: {ex.Message}", "Sigma Detection Scan", MessageBoxButton.OK, MessageBoxImage.Error);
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
            TimelineViewControl?.SetSnapshotIndex(rebuilt);
        }

        TimelineViewControl?.Refresh();
    }
}
