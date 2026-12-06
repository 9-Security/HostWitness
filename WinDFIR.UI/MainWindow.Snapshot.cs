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

/// <summary>Snapshot open/close, SQLite export and load, Collection Trust, snapshot export (options, preflight gate) and case repository publish.</summary>
public partial class MainWindow
{
    private async void OpenSnapshotMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isLongOpRunning)
            return;
        _isLongOpRunning = true;
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "Select snapshot folder (choose timeline.json in the snapshot folder)",
                Filter = "timeline.json|timeline.json|All files (*.*)|*.*",
                FileName = "timeline.json",
                CheckFileExists = false
            };
            if (dialog.ShowDialog() != true)
                return;
            var folderPath = Path.GetDirectoryName(dialog.FileName);
            if (string.IsNullOrEmpty(folderPath))
                return;
            // Resolve the bundle once so the integrity check, the import and the trust assessment all
            // inspect the same directory (a parent folder's manifest must not vouch for a child bundle).
            folderPath = SnapshotBundleLocator.Resolve(folderPath) ?? folderPath;

            Mouse.OverrideCursor = Cursors.Wait;

            var integrityResult = await SnapshotIntegrityVerifier.VerifyFolderAsync(folderPath);
            Mouse.OverrideCursor = null;

            if (!ConfirmOpenSnapshotAfterIntegrityCheck(integrityResult))
                return;
            Mouse.OverrideCursor = Cursors.Wait;
            var index = await SnapshotImporter.LoadFromFolderAsync(folderPath);
            Mouse.OverrideCursor = null;
            if (index is SnapshotActivityIndex snapshot && snapshot.EventCount == 0)
            {
                MessageBox.Show("No events found in this snapshot.\n\nCheck that manifest.json and timeline.json are present and that the export completed without errors.", "Open Snapshot", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            // Assess before committing any UI state, so a failure cannot leave a loaded timeline without
            // its trust report.
            var trustReport = CollectionTrustAssessor.AssessFolder(folderPath, integrityResult.Status);

            _snapshotIndex = index;

            _snapshotPath = folderPath;

            TimelineViewControl?.SetSnapshotIndex(index);

            CloseSnapshotMenuItem.Visibility = Visibility.Visible;

            _lastTrustReport = trustReport;
            CollectionTrustMenuItem.Visibility = Visibility.Visible;
            _mainViewModel.SelectedDynamicTabIndex = 0;
            if (DynamicTabControl != null)
                DynamicTabControl.SelectedItem = TimelineTab;
            UpdateSharedContent();
            ShowCollectionTrust(_lastTrustReport);
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            var hint = ex is UnauthorizedAccessException or System.Security.SecurityException
                ? "\n\nCheck that the snapshot folder is readable and that required files are not blocked by permissions."
                : ex is IOException
                    ? "\n\nCheck that the snapshot files are not locked by another process and that the storage device is still available."
                    : "";

            MessageBox.Show($"Failed to open snapshot.\n\n{ex.Message}{hint}", "Open Snapshot", MessageBoxButton.OK, MessageBoxImage.Error);

        }

        finally
        {
            Mouse.OverrideCursor = null;
            _isLongOpRunning = false;
        }

    }

    private static bool ConfirmOpenSnapshotAfterIntegrityCheck(SnapshotIntegrityVerificationResult integrityResult)
    {
        if (integrityResult.Status == SnapshotIntegrityStatus.Verified)
            return true;

        var title = integrityResult.Status == SnapshotIntegrityStatus.Unverified
            ? "Snapshot Not Verified"
            : "Snapshot Integrity Failed";
        var intro = integrityResult.Status == SnapshotIntegrityStatus.Unverified
            ? "Snapshot integrity could not be verified."
            : "Snapshot integrity verification failed.";
        var issueLines = integrityResult.Issues.Count > 0
            ? string.Join("\n", integrityResult.Issues.Take(5))
            : "No details were reported.";
        var truncatedSuffix = integrityResult.Issues.Count > 5
            ? $"\n...and {integrityResult.Issues.Count - 5} more issue(s)."
            : string.Empty;

        var message = $"{intro}\n\n{issueLines}{truncatedSuffix}\n\nOpen snapshot anyway?";
        return MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    private async void ExportToSqliteMenuItem_Click(object sender, RoutedEventArgs e)

    {

        if (_isLongOpRunning)
            return;
        _isLongOpRunning = true;
        try
        {
            var effectiveIndex = _snapshotIndex ?? _index;
            var dialog = new SaveFileDialog
            {
                Title = "Export to SQLite",
                Filter = "SQLite database (*.db)|*.db|All files (*.*)|*.*",
                DefaultExt = "db",
                FileName = "timeline.db"
            };
            if (dialog.ShowDialog() != true) return;
            Mouse.OverrideCursor = Cursors.Wait;
            var count = await Task.Run(() => SqliteIndexPersistence.Export(effectiveIndex, dialog.FileName));
            Mouse.OverrideCursor = null;
            MessageBox.Show($"Exported {count} events to {dialog.FileName}", "Export to SQLite", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            LogToAppLog("Export to SQLite failed", ex);
            MessageBox.Show($"Export failed: {ex.Message}", "Export to SQLite", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            _isLongOpRunning = false;
        }

    }

    private async void OpenFromSqliteMenuItem_Click(object sender, RoutedEventArgs e)

    {

        if (_isLongOpRunning)
            return;
        _isLongOpRunning = true;
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "Open from SQLite",
                Filter = "SQLite database (*.db)|*.db|All files (*.*)|*.*",
                FileName = "timeline.db"
            };
            if (dialog.ShowDialog() != true) return;
            Mouse.OverrideCursor = Cursors.Wait;
            var dbPath = dialog.FileName;
            // One connection for the whole read. Paging by LoadEventsPage and advancing by the number of
            // events returned duplicated or skipped events when some rows failed to parse.
            var events = await Task.Run(() => SqliteIndexPersistence.LoadEvents(dbPath));
            if (events.Count == 0)
            {
                MessageBox.Show("No events found in this database or file is invalid.", "Open from SQLite", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var index = new SnapshotActivityIndex(events);
            _snapshotIndex = index;
            _snapshotPath = dialog.FileName;
            TimelineViewControl?.SetSnapshotIndex(index);
            CloseSnapshotMenuItem.Visibility = Visibility.Visible;
            _mainViewModel.SelectedDynamicTabIndex = 0;
            if (DynamicTabControl != null)
                DynamicTabControl.SelectedItem = TimelineTab;
            UpdateSharedContent();
            MessageBox.Show($"Loaded {events.Count} events from SQLite.", "Open from SQLite", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogToAppLog("Open from SQLite failed", ex);
            MessageBox.Show($"Load failed: {ex.Message}", "Open from SQLite", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            _isLongOpRunning = false;
        }
    }

    private void CrossSourceAnomaliesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var anomalies = new List<ActivityEvent>();
            anomalies.AddRange(CrossSourceServiceAnalyzer.Analyze(_index));
            anomalies.AddRange(CrossSourceTaskAnalyzer.Analyze(_index));
            anomalies.AddRange(CrossSourceRunKeyAnalyzer.Analyze(_index));
            foreach (var a in anomalies)
                OnEventProduced(this, a);

            UpdateSharedContent();
            TimelineViewControl?.Refresh();

            if (anomalies.Count == 0)
            {
                MessageBox.Show(
                    "No live-vs-offline discrepancies found (services and scheduled tasks compared). Note: a pair is only compared when both sources were collected — the offline SYSTEM/SOFTWARE hives need Administrator/VSS on a live host.",
                    "Cross-Source Anomalies", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(
                    $"{anomalies.Count} cross-source anomaly(ies) added to the timeline (Category=Anomaly).\n\nThese are advisory tripwires — a service present in the raw hive but missing from the live API can indicate hiding/tampering, but benign causes exist (disabled/removed services). Review each.",
                    "Cross-Source Anomalies", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            LogToAppLog("Cross-source anomaly analysis failed", ex);
            MessageBox.Show($"Analysis failed: {ex.Message}", "Cross-Source Anomalies", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
    private void CloseSnapshotMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _snapshotIndex = null;
        _snapshotPath = null;
        _lastTrustReport = null;
        TimelineViewControl?.SetSnapshotIndex(_index);
        CloseSnapshotMenuItem.Visibility = Visibility.Collapsed;
        CollectionTrustMenuItem.Visibility = Visibility.Collapsed;
        TimelineViewControl?.Refresh();
    }
    private void CollectionTrustMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_lastTrustReport == null)
        {
            if (string.IsNullOrEmpty(_snapshotPath))
            {
                MessageBox.Show("No snapshot is open.", "Collection Trust", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                _lastTrustReport = CollectionTrustAssessor.AssessFolder(_snapshotPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to assess collection trust.\n\n{ex.Message}", "Collection Trust", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }

        ShowCollectionTrust(_lastTrustReport);
    }

    private void ShowCollectionTrust(CollectionTrustReport? report)
    {
        if (report == null)
            return;

        try
        {
            var window = new CollectionTrustWindow(report) { Owner = this };
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ShowCollectionTrust failed: {ex.Message}");
        }
    }

    private SnapshotExportOptions? BuildSnapshotExportOptions(long? sourceEventCount = null, PreflightReport? preflightReport = null)
    {
        var etwProvider = _providers.OfType<IEtwThrottleStatsProvider>().FirstOrDefault();
        var etwStats = etwProvider?.GetEtwThrottleStats();
        var useVssSnapshots = _snapshotExporter is SnapshotExporter exporter && exporter.UseVssSnapshots;
        var extras = CollectionMetadataBuilder.BuildBaseManifestExtras(
            _runtimeSettings,
            executionContext: "ui_interactive",
            useVssSnapshots: useVssSnapshots,
            enabledProviders: _providers.Select(p => p.GetType().Name),
            preflightReport: preflightReport);
        extras["toolVersion"] = ToolVersionProvider.GetCurrentVersion(typeof(MainWindow));
        if (_lastSigmaManifest is not null)
            extras[WinDFIR.Core.Detection.Sigma.SigmaDetectionService.ManifestKey] = _lastSigmaManifest;
        if (_offlineLoads.Count > 0)
            extras[CollectionTrustAssessor.OfflineSourcesKey] = OfflineSourceManifest.Build(_offlineLoads);
        if (_index is InMemoryActivityIndex liveIndex)
            extras[CollectionTrustAssessor.IndexEvictedEventsKey] = liveIndex.EvictedEvents;
        // An export taken while the one-shot live event log read is still running is marked incomplete.
        var liveEventLog = _providers.OfType<EventLogProvider>().FirstOrDefault(p => !p.IsOfflineMode);
        if (liveEventLog is not null)
        {
            extras[CollectionTrustAssessor.EventLogChannelsKey] = EventLogProvider.BuildChannelManifest(liveEventLog.LiveChannelReads);
            extras[CollectionTrustAssessor.EventLogReadCompleteKey] = liveEventLog.LiveReadFinished;
        }

        if (etwStats != null && etwStats.TotalDrops.Count > 0)
            extras["etwTotalDrops"] = etwStats.TotalDrops;

        var uiDroppedTotal = Interlocked.Read(ref _uiDroppedEvents);
        extras["uiBackpressureDroppedTotal"] = uiDroppedTotal;
        extras["knownLimitations"] = new[]
        {
            "File locking: VSS snapshot used where possible; fallback to live path. Admin + VSS service required.",
            "Rootkit/API hooking: Results may be affected if raw registry/MFT parsing is not used; live API can be hooked.",
            "ETW throttling: High-frequency events may be dropped; see etwTotalDrops in this manifest if present.",
            "UI backpressure: when UI queue is saturated, excess UI-render events are dropped; see uiBackpressureDroppedTotal."
        };
        return new SnapshotExportOptions
        {
            ManifestExtras = extras,
            SourceEventCount = sourceEventCount,
            CollectionSummaryExtras = BuildSnapshotCollectionSummaryExtras(preflightReport, etwStats, uiDroppedTotal)
        };
    }

    private static IReadOnlyDictionary<string, object?> BuildSnapshotCollectionSummaryExtras(
        PreflightReport? preflightReport,
        EtwThrottleStats? etwStats,
        long uiDroppedTotal)
    {
        var extras = new Dictionary<string, object?>
        {
            ["uiBackpressureDroppedTotal"] = uiDroppedTotal
        };

        if (preflightReport != null)
        {
            extras["preflightWarningCount"] = preflightReport.Warnings.Length;
            extras["preflightErrorCount"] = preflightReport.Errors.Length;
        }

        // Always emit the total (even 0) so a reader can distinguish "0 drops" from "not recorded".
        extras["etwDroppedEventTotal"] = etwStats?.TotalDrops.Values.Sum(static value => (long)value) ?? 0L;

        return extras;
    }

    private PreflightReport BuildSnapshotPreflightReport(string outputDirectory)
    {
        var useVssSnapshots = _snapshotExporter is SnapshotExporter exporter && exporter.UseVssSnapshots;
        return PreflightReportBuilder.Build(
            _runtimeSettings,
            executionContext: "ui_interactive",
            useVssSnapshots: useVssSnapshots,
            enabledProviders: _providers.Select(p => p.GetType().Name),
            outputDirectory: outputDirectory);
    }

    private static bool ShowSnapshotPreflightGate(PreflightReport report)
    {
        if (report.HasErrors)
        {
            MessageBox.Show(
                BuildSnapshotPreflightMessage(report, includeContinuePrompt: false),
                "Export Snapshot Preflight",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }

        var operationalWarnings = new List<string>();
        if (report.OutputDirectoryWritable == false)
            operationalWarnings.Add("Output directory is not writable.");

        if (report.AvailableFreeSpaceBytes.HasValue
            && report.AvailableFreeSpaceBytes.Value < report.MinimumRecommendedFreeSpaceBytes)
        {
            operationalWarnings.Add(
                $"Available free space is below the recommended minimum ({FormatBytes(report.AvailableFreeSpaceBytes.Value)} available).");
        }

        if (report.UseVssSnapshots && !report.VssServiceRunning)
            operationalWarnings.Add("VSS-backed export is enabled, but the Volume Shadow Copy service is not running.");

        if (report.UseVssSnapshots && !report.IsAdministrator)
            operationalWarnings.Add("Administrator privileges are recommended for VSS-backed export.");

        var warnings = PreflightReportBuilder.MergeWarnings(report.Warnings, operationalWarnings);
        if (warnings.Length == 0)
            return true;

        MessageBoxResult result = MessageBox.Show(
            BuildSnapshotPreflightMessage(report, includeContinuePrompt: true, additionalWarnings: operationalWarnings),
            "Export Snapshot Preflight",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        return result == MessageBoxResult.OK;
    }

    private static string BuildSnapshotPreflightMessage(
        PreflightReport report,
        bool includeContinuePrompt,
        IReadOnlyCollection<string>? additionalWarnings = null)
    {
        var lines = new List<string>();
        if (report.Errors.Length > 0)
        {
            lines.Add("Preflight errors:");
            lines.AddRange(report.Errors.Select(error => $"- {error}"));
        }

        var warnings = PreflightReportBuilder.MergeWarnings(report.Warnings, additionalWarnings);
        if (warnings.Length > 0)
        {
            if (lines.Count > 0)
                lines.Add(string.Empty);

            lines.Add("Preflight warnings:");
            lines.AddRange(warnings.Select(warning => $"- {warning}"));
        }

        if (!string.IsNullOrWhiteSpace(report.OutputDirectory))
        {
            if (lines.Count > 0)
                lines.Add(string.Empty);

            lines.Add($"Output directory: {report.OutputDirectory}");
        }

        if (includeContinuePrompt)
        {
            lines.Add(string.Empty);
            lines.Add("Continue export?");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatBytes(long value)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = value;
        int unitIndex = 0;
        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }

        return $"{size:0.##} {units[unitIndex]}";
    }

    private async void PublishToCaseRepositoryMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isLongOpRunning)
            return;

        // Pre-fill with the currently open snapshot's folder, if one is loaded.
        var dialog = new PublishToCaseRepositoryDialog(_snapshotPath) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        _isLongOpRunning = true;
        HttpClient? httpClient = null;
        try
        {
            // A URL routes to the HTTP evidence intake; any other value is a filesystem path. The factory owns
            // the rule (shared with the Agent CLI); httpClient is non-null only for an HTTP target.
            var sink = ArtifactSinkFactory.Create(dialog.RepositoryTarget, dialog.Token, out httpClient);

            Mouse.OverrideCursor = Cursors.Wait;
            var result = await Task.Run(() => sink.PublishBundleAsync(dialog.BundleFolder)).ConfigureAwait(true);
            Mouse.OverrideCursor = null;

            switch (result.Status)
            {
                case BundlePublishStatus.Published:
                    MessageBox.Show(
                        $"Published to:\n{result.DestinationPath}\n\n{result.FilesCopied} file(s) copied, {result.FilesSkipped} already present.",
                        "Publish Snapshot", MessageBoxButton.OK, MessageBoxImage.Information);
                    break;
                case BundlePublishStatus.AlreadyPresent:
                    MessageBox.Show(
                        $"This collection is already present in the repository; nothing to do.\n\ncollectionId: {result.CollectionId}",
                        "Publish Snapshot", MessageBoxButton.OK, MessageBoxImage.Information);
                    break;
                default:
                    MessageBox.Show(
                        "Publish failed:\n\n" + string.Join("\n", result.Issues),
                        "Publish Snapshot", MessageBoxButton.OK, MessageBoxImage.Error);
                    break;
            }
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            MessageBox.Show("Publish failed:\n\n" + ex.Message, "Publish Snapshot", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            httpClient?.Dispose();
            _isLongOpRunning = false;
        }
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)

    {

        if (_isLongOpRunning)
            return;
        _isLongOpRunning = true;
        try
        {
            var dialog = new SaveFileDialog
            {
                Filter = "Snapshot Directory|*",
                FileName = "snapshot",
                Title = "Export Snapshot"
            };

            if (dialog.ShowDialog() == true)
            {
                var outputDir = Path.GetDirectoryName(dialog.FileName);
                if (string.IsNullOrEmpty(outputDir))
                    return;

                var preflightReport = BuildSnapshotPreflightReport(outputDir);
                if (!ShowSnapshotPreflightGate(preflightReport))
                    return;

                Mouse.OverrideCursor = Cursors.Wait;

                var snapshotIndex = await Task.Run(() =>
                {
                    var exportIndex = new InMemoryActivityIndex(0);
                    SnapshotMerger.MergeLiveToSnapshot(_index, exportIndex);
                    return exportIndex;
                }).ConfigureAwait(true);

                var exportOptions = BuildSnapshotExportOptions(snapshotIndex.EventCount, preflightReport);
                await Task.Run(() => _snapshotExporter.ExportAsync(snapshotIndex, outputDir, exportOptions)).ConfigureAwait(true);
                Mouse.OverrideCursor = null;
// Create diff if baseline exists
                if (_baselineIndex != null)
                {
                    var diff = SnapshotMerger.CreateDiff(_baselineIndex, snapshotIndex);
                    
                    // Apply diff highlighting to views
                    if (ProcessViewControl != null)
                    {
                        ProcessViewControl.Refresh();
                        var processViewModel = ProcessViewControl.DataContext as ProcessViewModel;
                        processViewModel?.ApplyDiff(diff);
                    }
                    
                    if (NetworkViewControl != null)
                    {
                        NetworkViewControl.Refresh();
                        var networkViewModel = NetworkViewControl.DataContext as NetworkViewModel;
                        networkViewModel?.ApplyDiff(diff);
                    }
                }
                _baselineIndex = snapshotIndex;

                MessageBox.Show($"Snapshot exported successfully to:\n{outputDir}", "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
                if (!_runtimeSettings.Ui.HasSeenExportSnapshotTip)
                {
                    MessageBox.Show(
                        "\u532f\u51fa\u5167\u5bb9\u542b knownLimitations \u7b49\u6b04\u4f4d\uff1b\u64b0\u5beb\u9451\u8b58\u5831\u544a\u6642\u8acb\u4e00\u4f75\u63d0\u4f9b manifest.json\uff0c\u4e26\u5f15\u7528 LIMITATIONS \u8aaa\u660e\u3002",
                        "\u532f\u51fa Snapshot \u8aaa\u660e",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    _runtimeSettings.Ui.HasSeenExportSnapshotTip = true;
                    HostWitnessSettings.Save(_runtimeSettings);
                }
            }
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            LogToAppLog("Export Snapshot failed", ex);
            var hint = ex is UnauthorizedAccessException or System.Security.SecurityException
                ? "\n\nCheck that the output folder is writable and that the current process can access required files."
                : ex is IOException
                    ? "\n\nCheck that the output path is available and that snapshot files are not locked by another process."
                    : "";

            if (ex.Message.IndexOf("VSS", StringComparison.OrdinalIgnoreCase) >= 0 || ex.Message.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0)
                hint += "\n\nVSS errors may indicate that Volume Shadow Copy is unavailable or that the current process lacks the required privileges.";

            MessageBox.Show($"Failed to export snapshot.\n\n{ex.Message}{hint}", "Export Snapshot", MessageBoxButton.OK, MessageBoxImage.Error);

        }

        finally
        {
            Mouse.OverrideCursor = null;
            _isLongOpRunning = false;
        }
    }
}
