using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Analysis;
using WinDFIR.Core.Index;
using WinDFIR.Core.Normalization;
using WinDFIR.Core.Snapshot;
using WinDFIR.Core.Repository;
using WinDFIR.Core.Settings;
using WinDFIR.UI.Services;
using WinDFIR.UI.ViewModels;
using WinDFIR.UI.Views;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using WinDFIR.Core;
using WinDFIR.Providers;

namespace WinDFIR.UI;

/// <summary>Per-file outcome of the File ▸ Load ... offline loads: shown after each load and written to exports.</summary>
public partial class MainWindow
{
    /// <summary>Offline loads into the live session, written to the next export as <c>offlineSources</c>.</summary>
    private readonly List<OfflineSourceStatus> _offlineLoads = new();

    /// <summary>Collection warnings seen this session, written to the next export as <c>collectionWarnings</c>.</summary>
    private readonly SessionWarningLog _sessionWarnings = new();

    /// <summary>
    /// Records the load and returns text for the completion dialog listing any file that failed or lost records,
    /// with the icon to use (warning when evidence is incomplete).
    /// </summary>
    private string OfflineLoadNote(IOfflineSourceProvider provider, out MessageBoxImage icon)
    {
        var status = OfflineSourceManifest.FromCompletedRun(provider);
        _offlineLoads.Add(status);

        var problems = status.Files.Where(f => !f.IsComplete || f.Warning is not null).ToList();
        icon = status.AllFilesParsed ? MessageBoxImage.Information : MessageBoxImage.Warning;
        if (problems.Count == 0)
            return "";

        var text = new StringBuilder("\n\n");
        text.Append(status.AllFilesParsed ? "Notes:" : "INCOMPLETE — some evidence was not loaded:");
        foreach (var file in problems.Take(10))
            text.Append("\n• ").Append(TextSanitizer.ForDisplay(System.IO.Path.GetFileName(file.Path), 120)).Append(": ")
                .Append(TextSanitizer.ForDisplay(file.Error ?? file.Warning, 300))
                .Append($" ({file.Records:N0} record(s) loaded)");
        if (problems.Count > 10)
            text.Append($"\n• … {problems.Count - 10} more");
        return text.ToString();
    }

    private async void LoadEvtxMenuItem_Click(object sender, RoutedEventArgs e) =>
        await LoadOfflineSourceAsync(
            "Load Event Log (.evtx)", "Load .evtx failed",
            new OpenFileDialog
            {
                Title = "Load offline event log(s)",
                Filter = "Event log files (*.evtx)|*.evtx|All files (*.*)|*.*",
                Multiselect = true,
                CheckFileExists = true
            },
            files =>
            {
                var provider = new EventLogProvider();
                foreach (var file in files)
                    provider.AddEvtxFile(file);
                return (provider, provider.RunToCompletionAsync);
            },
            refreshEventLogView: true,
            (files, added) => $"Parsed {files} offline event log file(s); added {added} event(s) to the current session.\n\nView them in the Event Log and Timeline tabs (tagged Mode=Offline).");

    private async void LoadSrumMenuItem_Click(object sender, RoutedEventArgs e) =>
        await LoadOfflineSourceAsync(
            "Load SRUM", "Load SRUM failed",
            new OpenFileDialog
            {
                Title = "Load SRUM database (SRUDB.dat)",
                Filter = "SRUM database (SRUDB.dat)|SRUDB.dat|ESE database (*.dat)|*.dat|All files (*.*)|*.*",
                FileName = "SRUDB.dat",
                CheckFileExists = true
            },
            files =>
            {
                var provider = new SrumProvider();
                provider.AddDatabase(files[0]);
                return (provider, provider.RunToCompletionAsync);
            },
            refreshEventLogView: false,
            (_, added) => $"Parsed SRUM database; added {added} event(s) to the current session (per-app network/resource usage, tagged Mode=Offline).\n\nSRUM is high-volume — if the index cap is reached, see the status-bar truncation warning.");

    private async void LoadBitsMenuItem_Click(object sender, RoutedEventArgs e) =>
        await LoadOfflineSourceAsync(
            "Load BITS", "Load BITS failed",
            new OpenFileDialog
            {
                Title = "Load BITS database (qmgr.db)",
                Filter = "BITS database (qmgr.db)|qmgr.db|ESE database (*.db;*.dat)|*.db;*.dat|All files (*.*)|*.*",
                FileName = "qmgr.db",
                CheckFileExists = true
            },
            files =>
            {
                var provider = new BitsProvider();
                provider.AddDatabase(files[0]);
                return (provider, provider.RunToCompletionAsync);
            },
            refreshEventLogView: false,
            (_, added) => $"Parsed BITS database; added {added} record(s) to the current session (download URLs/paths recovered, tagged Mode=Offline).");

    private async void LoadWmiMenuItem_Click(object sender, RoutedEventArgs e) =>
        await LoadOfflineSourceAsync(
            "Load WMI", "Load WMI failed",
            new OpenFileDialog
            {
                Title = "Load WMI CIM repository (OBJECTS.DATA)",
                Filter = "WMI repository (OBJECTS.DATA)|OBJECTS.DATA|All files (*.*)|*.*",
                FileName = "OBJECTS.DATA",
                CheckFileExists = true
            },
            files =>
            {
                var provider = new WmiProvider();
                provider.AddRepository(files[0]);
                return (provider, provider.RunToCompletionAsync);
            },
            refreshEventLogView: false,
            (_, added) => $"Parsed WMI repository; recovered {added} subscription record(s) — filters, consumers, and bindings (tagged Mode=Offline, Category=Persistence).\n\nTriage only: verify a suspicious consumer's command/script against the live repository.");

    /// <summary>
    /// Shared File ▸ Load flow: pick files, run the offline provider to completion feeding the live session, refresh
    /// the views, and report what was added with any per-file problems. One long operation at a time.
    /// </summary>
    /// <param name="caption">Message box caption.</param>
    /// <param name="failureLogMessage">App-log message when the load throws.</param>
    /// <param name="createProvider">Builds the provider for the chosen files and returns how to run it.</param>
    /// <param name="refreshEventLogView">Also refresh the Event Log tab (only .evtx loads feed it).</param>
    /// <param name="successMessage">Text for (files chosen, events added).</param>
    private async Task LoadOfflineSourceAsync(
        string caption,
        string failureLogMessage,
        OpenFileDialog dialog,
        Func<string[], (IOfflineSourceProvider Provider, Func<CancellationToken, Task> Run)> createProvider,
        bool refreshEventLogView,
        Func<int, int, string> successMessage)
    {
        if (_isLongOpRunning)
            return;
        _isLongOpRunning = true;

        try
        {
            if (dialog.ShowDialog() != true)
                return;

            var files = dialog.FileNames;
            if (files.Length == 0)
                return;

            Mouse.OverrideCursor = Cursors.Wait;

            var added = 0;
            var (provider, run) = createProvider(files);

            void CountingHandler(object? s, ActivityEvent ev) => Interlocked.Increment(ref added);

            provider.EventProduced += OnEventProduced;
            provider.EventProduced += CountingHandler;
            try
            {
                await run(CancellationToken.None);
            }
            finally
            {
                provider.EventProduced -= OnEventProduced;
                provider.EventProduced -= CountingHandler;
            }

            UpdateSharedContent();
            if (refreshEventLogView)
                EventLogViewControl?.Refresh();
            TimelineViewControl?.Refresh();

            Mouse.OverrideCursor = null;

            MessageBox.Show(
                successMessage(files.Length, added) + OfflineLoadNote(provider, out var loadIcon),
                caption, MessageBoxButton.OK, loadIcon);
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            LogToAppLog(failureLogMessage, ex);
            MessageBox.Show($"Load failed: {ex.Message}", caption, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            _isLongOpRunning = false;
        }
    }
}
