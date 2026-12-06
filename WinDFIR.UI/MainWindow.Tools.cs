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

/// <summary>Exit, Settings, Registry search, diagnostic export and About.</summary>
public partial class MainWindow
{
    private void ExitMenuItem_Click(object sender, RoutedEventArgs e)
    {
        Application.Current.Shutdown();
    }

    private void SettingsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow
        {
            Owner = this
        };
        window.ShowDialog();
    }

    private void RegistrySearchMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_registryProvider != null)
        {
            if (!_runtimeSettings.Ui.HasSeenRegistrySearchTip)
            {
                MessageBox.Show(
                    "\u9451\u8b58\u5206\u6790\u8acb\u512a\u5148\u4f7f\u7528 Offline Hive\uff08Settings \u2192 \u50c5\u96e2\u7dda\u767b\u9304\u6a94\uff09\u3002\n\u76ee\u524d\u70ba Live \u67e5\u8a62\uff08\u975e\u9451\u8b58\uff09\uff0c\u50c5\u4f9b\u5373\u6642\u6aa2\u8996\u8207\u8f14\u52a9\u3002",
                    "Registry Search \u8aaa\u660e",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                _runtimeSettings.Ui.HasSeenRegistrySearchTip = true;
                HostWitnessSettings.Save(_runtimeSettings);
            }
        }
        var dialog = new RegistrySearchDialog
        {
            Owner = this,
            Title = _registryProvider == null ? "Registry Search (disabled by policy)" : "Registry Search",
            IsLiveRegistryEnabled = _registryProvider != null,
            RunDefaultQueriesAsync = async (queries, ct) =>
            {
                if (_registryProvider == null || queries == null || queries.Count == 0)
                    return;
                await _registryProvider.RunQueriesAsync(queries, ct);
            },
            RunCustomQueryAsync = async (query, ct) =>
            {
                if (_registryProvider == null)
                    return;
                await _registryProvider.RunQueriesAsync(new[] { query }, ct);
            }
        };
        dialog.ShowDialog();
    }

    private void ExportDiagnosticInfoMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new SaveFileDialog
            {
                Title = "Export diagnostic info",
                Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
                DefaultExt = "txt",
                FileName = $"HostWitness_diagnostic_{DateTime.UtcNow:yyyyMMdd_HHmmss}.txt"
            };
            if (dialog.ShowDialog() != true)
                return;
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var settingsPath = Path.Combine(appData, "HostWitness", "settings.json");
            var logDir = Path.Combine(appData, "HostWitness", "logs");
            var startupLogPath = Path.Combine(logDir, "startup.log");
            var sb = new StringBuilder();
            sb.AppendLine("HostWitness Diagnostic Info");
            sb.AppendLine($"Generated: {DateTime.UtcNow:O} (UTC)");
            sb.AppendLine();
            sb.AppendLine($"Version: {ToolVersionProvider.GetCurrentVersion(typeof(MainWindow))}");
            sb.AppendLine($"Machine: {Environment.MachineName}");
            sb.AppendLine($"Settings: {settingsPath}");
            sb.AppendLine($"Log folder: {logDir}");
            if (_index is InMemoryActivityIndex memIndex)
            {
                sb.AppendLine($"Index events: {memIndex.EventCount}");
                sb.AppendLine($"Index evicted: {memIndex.EvictedEvents}");
            }
            if (_snapshotPath != null)
                sb.AppendLine($"Snapshot loaded: {_snapshotPath}");
            sb.AppendLine($"UI backpressure drops: {Interlocked.Read(ref _uiDroppedEvents)}");
            sb.AppendLine($"Registry mode: {(_registryProvider == null ? "offline_only" : "live_non_forensic")}");
            var etwProvider = _providers.OfType<IEtwThrottleStatsProvider>().FirstOrDefault();
            if (etwProvider != null)
            {
                var etwStats = etwProvider.GetEtwThrottleStats();
                if (etwStats.TotalDrops.Count > 0)
                {
                    sb.AppendLine("ETW throttle (total drops):");
                    foreach (var kv in etwStats.TotalDrops.OrderBy(k => k.Key))
                        sb.AppendLine($"  {kv.Key}: {kv.Value}");
                }
            }
            sb.AppendLine();
            sb.AppendLine("--- Known limitations (see docs/LIMITATIONS.md) ---");
            sb.AppendLine("- File locking: VSS snapshot used where possible; fallback to live path. Admin + VSS service required.");
            sb.AppendLine("- Rootkit/API hooking: Results may be affected if raw registry/MFT parsing is not used; live API can be hooked.");
            sb.AppendLine("- ETW throttling: High-frequency events may be dropped; drop counts reported above and in status bar.");
            sb.AppendLine();
            if (File.Exists(startupLogPath))
            {
                sb.AppendLine("--- Last 30 lines of startup.log ---");
                var lines = File.ReadAllLines(startupLogPath);
                foreach (var line in lines.TakeLast(30))
                    sb.AppendLine(line);
            }
            File.WriteAllText(dialog.FileName, sb.ToString());
            MessageBox.Show($"Diagnostic info saved to:\n{dialog.FileName}", "Export diagnostic info", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to export diagnostic info: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void AboutMenuItem_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            $"HostWitness - Live Forensics & Activity Correlation\n\nVersion {ToolVersionProvider.GetCurrentVersion(typeof(MainWindow))}\n\nA single-host live forensics and activity correlation tool.\n\nCopyright (c) 2026 nine-security Inc. All rights reserved.",
            "About HostWitness",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }
}
