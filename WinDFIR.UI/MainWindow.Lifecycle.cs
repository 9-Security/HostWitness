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

/// <summary>Window startup and shutdown, last-session restore and save, layout save and restore.</summary>
public partial class MainWindow
{
    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Apply saved layout if present (position, size, detached tabs). Startup tab is always System Info.
        var layoutState = LayoutPersistence.LoadState();
        if (layoutState != null)
        {
            var left = layoutState.Left;
            var top = layoutState.Top;
            var width = layoutState.Width;
            var height = layoutState.Height;
            if (!double.IsNaN(width) && width > 200) Width = width;
            if (!double.IsNaN(height) && height > 200) Height = height;
            if (!double.IsNaN(left) && left >= -100) Left = left;
            if (!double.IsNaN(top) && top >= -100) Top = top;

            var (detachedDynamic, detachedStatic) = MainViewModel.SortDetachedTabs(layoutState);
            foreach (var detached in detachedDynamic)
                DetachDynamicTab(detached.Key, detached);
            foreach (var detached in detachedStatic)
                DetachStaticTab(detached.Key, detached);
        }

        // Default startup tab: System Info (static index 0), no dynamic tab selected
        _mainViewModel.SelectedStaticTabIndex = 0;
        _mainViewModel.SelectedDynamicTabIndex = -1;
        if (StaticTabControl != null) StaticTabControl.SelectedIndex = 0;
        if (DynamicTabControl != null) DynamicTabControl.SelectedIndex = -1;
        UpdateSharedContent();
        if (Application.Current != null)
            Application.Current.SessionEnding += OnWindowsSessionEnding;
        try
        {
            // Restore session before starting live providers to avoid mixing restored + new live events.
            TryRestoreLastSession();
            await StartProvidersAsync();
            SetupDynamicViewsRefreshTimer();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Startup error: {ex.Message}", "HostWitness", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    /// <summary>
    /// Refreshes Timeline / Live Process / Live TCP on a timer so views stay current when few index events arrive
    /// (FlushUiEvents only runs when the UI event queue is flushed).
    /// </summary>
    private void SetupDynamicViewsRefreshTimer()
    {
        if (_dynamicViewsRefreshTimer != null)
            return;

        _dynamicViewsRefreshTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _dynamicViewsRefreshTimer.Tick += (_, _) => OnDynamicViewsRefreshTimerTick();
        _dynamicViewsRefreshTimer.Start();
    }

    private void OnDynamicViewsRefreshTimerTick()
    {
        // Also when the host is quiet: the worker may finish a scan after the last event was flushed.
        UpdateLiveSigmaStatus();
        if (!_isCollecting || _isDynamicPaused)
            return;

        var nowUtc = DateTime.UtcNow;
        if ((nowUtc - _lastDynamicViewRefreshUtc).TotalMilliseconds < 1000)
            return;

        _lastDynamicViewRefreshUtc = nowUtc;

        if (DynamicTabControl?.SelectedItem == TimelineTab && TimelineViewControl != null)
            TimelineViewControl.Refresh();
        else if (DynamicTabControl?.SelectedItem == ProcessTab && ProcessViewControl != null)
            ProcessViewControl.Refresh();
        else if (DynamicTabControl?.SelectedItem == LiveTcpTab && LiveTcpViewControl != null)
            LiveTcpViewControl.Refresh();
    }

    private async void MainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)

    {

        _dynamicViewsRefreshTimer?.Stop();

        // Save layout (position, size, tab selection) — only on the first close pass; Close() below
        // re-enters this handler and we must not re-read detached-window geometry while they tear down.
        if (!_allowCloseAfterSessionSave)
        try
        {
            var dynIdx = DynamicTabControl?.SelectedIndex ?? -1;
            var staticIdx = StaticTabControl?.SelectedIndex ?? 0;
            LayoutPersistence.Save(
                Left,
                Top,
                Width,
                Height,
                dynIdx,
                staticIdx,
                GetDetachedDynamicLayouts(),
                GetDetachedStaticLayouts());
        }
        catch
        {
            // ignore
        }

        if (_allowCloseAfterSessionSave)
            return;
        if (_isSavingSessionOnClose)
        {
            e.Cancel = true;
            return;
        }

        // Persist the LIVE index as the restorable session, never an opened read-only snapshot: a snapshot
        // is already a file on disk, and saving it here would discard this run's live capture. An empty live
        // timeline leaves any saved session as it is: there is nothing to save, and nobody was asked.
        var current = _index;

        // Ask instead of always saving: a live run collects events within seconds, so an automatic save made
        // every launch offer a restore. Declining also removes the previously saved session, so it stops asking.
        var hasEvents = current.GetEventsByTimeRange(DateTime.MinValue, DateTime.MaxValue).Any();
        var answer = hasEvents
            ? MessageBox.Show(
                this,
                "Save this session so it can be restored the next time HostWitness starts?\n\n" +
                "Yes: save it.\n" +
                "No: do not save, and remove any previously saved session.\n" +
                "Cancel: keep HostWitness open.",
                "Save session",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question)
            : MessageBoxResult.None;
        var sessionAction = DecideSessionCloseAction(hasEvents, answer);
        if (sessionAction == SessionCloseAction.KeepOpen)
        {
            e.Cancel = true;
            _dynamicViewsRefreshTimer?.Start();
            return;
        }

        e.Cancel = true;
        _isSavingSessionOnClose = true;
        Title = ClosingTitle;
        try
        {
            // Bounded: a provider stuck in I/O must not keep the window from closing, and several stuck providers
            // must not add up either (total budget). Once stopped, the session forwards nothing more, so post-stop
            // callbacks (including an abandoned provider's) cannot touch the index while the session is saved.
            // Abandoned providers are not disposed, and disposal of the rest is bounded too (off the UI thread).
            var stopResult = await _providerSession.StopAsync(
                TimeSpan.FromSeconds(ExitStopTimeoutSeconds), TimeSpan.FromSeconds(ExitStopTotalTimeoutSeconds));
            StopLiveSigma();
            LogProviderLifecycleExceptions("Provider stop on exit failed", stopResult.Failures);
            foreach (var provider in stopResult.TimedOut)
                LogToAppLog("Provider stop on exit", new TimeoutException(
                    $"Provider '{provider.Name}' did not stop in time and was abandoned."));
            var session = _providerSession;
            LogProviderLifecycleExceptions("Provider dispose on exit failed", await Task.Run(() => session.DisposeProviders()));

            if (stopResult.Failures.Count > 0 || stopResult.TimedOut.Count > 0)
            {
                MessageBox.Show(
                    "One or more providers failed to stop cleanly during exit. See the application log for details.",
                    "Provider Shutdown",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            var folder = SessionPersistence.GetDefaultSessionFolder();
            if (sessionAction == SessionCloseAction.Save)
                await SessionPersistence.SaveAsync(current, folder);
            else if (sessionAction == SessionCloseAction.Clear)
                SessionPersistence.ClearSavedSession(folder);
        }
        catch (Exception ex)
        {
            LogToAppLog("Session save on exit failed", ex);
            System.Diagnostics.Debug.WriteLine($"Session save on exit failed: {ex.Message}");
            MessageBox.Show($"Session save on exit failed.\n\n{ex.Message}", "Session Save", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isSavingSessionOnClose = false;
            _allowCloseAfterSessionSave = true;
            Close();
        }
    }
    /// <summary>Longest wait per provider when closing; a provider still running after it is abandoned.</summary>
    private const int ExitStopTimeoutSeconds = 15;

    /// <summary>Longest wait for all providers together when closing (plus a short grace for the rest).</summary>
    private const int ExitStopTotalTimeoutSeconds = 30;

    /// <summary>Longest the session save may hold up a Windows logoff or shutdown.</summary>
    private const int SessionEndSaveTimeoutSeconds = 20;

    private const string ClosingTitle = "HostWitness - closing (stopping collection)…";

    /// <summary>
    /// Windows is logging off or shutting down: <see cref="Window.Closing"/> is not raised then and nobody can
    /// answer a prompt, so save the live session (if it has events) rather than lose the capture. The next start
    /// offers it for restore as usual. Providers are still running, which the index allows (concurrent reads);
    /// the save writes temporary files first, so being killed mid-save keeps the previous session intact.
    /// </summary>
    private void OnWindowsSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        if (_allowCloseAfterSessionSave || _isSavingSessionOnClose)
            return;
        try
        {
            var current = _index;
            if (!current.GetEventsByTimeRange(DateTime.MinValue, DateTime.MaxValue).Any())
                return;
            var save = SessionPersistence.SaveAsync(current, SessionPersistence.GetDefaultSessionFolder());
            if (!save.Wait(TimeSpan.FromSeconds(SessionEndSaveTimeoutSeconds)))
                LogToAppLog("Session save at Windows session end", new TimeoutException(
                    $"The session was not saved within {SessionEndSaveTimeoutSeconds} s."));
        }
        catch (Exception ex)
        {
            LogToAppLog("Session save at Windows session end failed", ex);
        }
    }

    internal enum SessionCloseAction
    {
        /// <summary>Save the live timeline as the session offered for restore at next start.</summary>
        Save,

        /// <summary>Remove any saved session (nothing to restore next time).</summary>
        Clear,

        /// <summary>Leave any saved session as it is (nothing to save, and the analyst was not asked).</summary>
        KeepSaved,

        /// <summary>The analyst cancelled closing.</summary>
        KeepOpen
    }

    /// <summary>
    /// What closing does with the session. An empty timeline leaves any saved session alone (the analyst was not
    /// asked, so nothing is deleted on their behalf); otherwise their answer decides, and only an explicit Yes saves.
    /// </summary>
    internal static SessionCloseAction DecideSessionCloseAction(bool hasEvents, MessageBoxResult answer) =>
        !hasEvents ? SessionCloseAction.KeepSaved
        : answer switch
        {
            MessageBoxResult.Yes => SessionCloseAction.Save,
            MessageBoxResult.Cancel => SessionCloseAction.KeepOpen,
            _ => SessionCloseAction.Clear
        };

    private void LogProviderLifecycleExceptions(string context, IReadOnlyCollection<Exception> exceptions)
    {
        foreach (var exception in exceptions)
        {
            LogToAppLog(context, exception);
            System.Diagnostics.Debug.WriteLine($"{context}: {exception.Message}");
        }
    }

    private void TryRestoreLastSession()
    {
        var folder = SessionPersistence.GetDefaultSessionFolder();
        var sessionInfo = SessionPersistence.GetSavedSessionInfo(folder);
        if (sessionInfo.EventCount <= 0) return;
        if (sessionInfo.SessionSchemaVersion > SessionPersistence.CurrentSessionSchemaVersion)
        {
            MessageBox.Show(
                "A saved session was found, but it was written by a newer version of HostWitness. Update HostWitness to restore this session.",
                "Restore session",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }
        var savedAtLabel = string.IsNullOrEmpty(sessionInfo.SavedAt) ? "" : $" (saved {ParseSavedAtLabel(sessionInfo.SavedAt)})";
        var retentionWarning = string.Empty;
        if (_index is InMemoryActivityIndex memoryIndex &&
            memoryIndex.MaxEventCapacity > 0 &&
            sessionInfo.EventCount > memoryIndex.MaxEventCapacity)
        {
            retentionWarning = $"\n\nCurrent live index cap is {memoryIndex.MaxEventCapacity:N0} events, so restore will keep the newest {memoryIndex.MaxEventCapacity:N0}.";
        }

        var result = MessageBox.Show(
            $"Restore previous session? ({sessionInfo.EventCount:N0} events{savedAtLabel}){retentionWarning}",
            "Restore session",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;
        try
        {
            var loadResult = SessionPersistence.TryLoadSession(folder);
            if (!loadResult.Success)
            {
                var detail = loadResult.Failure switch
                {
                    SessionLoadFailureKind.UnsupportedSchemaVersion =>
                        "This session format is not supported by this build.",
                    SessionLoadFailureKind.MissingOrEmptyTimeline =>
                        "Session metadata exists but the timeline file is missing or empty.",
                    SessionLoadFailureKind.TimelineParseError =>
                        "The timeline file could not be read.",
                    _ => "Unknown error."
                };
                MessageBox.Show(detail, "Restore session", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var events = loadResult.Events;
            foreach (var evt in events)
                _index.AddEvent(evt);
            // The live read re-reads the same records; live Sigma must not raise the restored detections again.
            _liveSigma?.MarkReported(events);

            TimelineViewControl?.Refresh();

            if (_index is InMemoryActivityIndex currentIndex &&
                currentIndex.MaxEventCapacity > 0 &&
                events.Count > currentIndex.MaxEventCapacity)
            {
                MessageBox.Show(
                    $"Loaded {events.Count:N0} events from session. The current live index retained the newest {currentIndex.MaxEventCapacity:N0} events.",
                    "Session restored",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            MessageBox.Show($"Restored {events.Count:N0} events to the timeline.", "Session restored", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogToAppLog("Session restore failed", ex);
            MessageBox.Show($"Failed to restore session: {ex.Message}", "Restore session", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Appends a single line to %AppData%\HostWitness\logs\app.log for runtime errors (Session/Layout/SQLite etc.).</summary>
    private static void LogToAppLog(string context, Exception ex)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HostWitness", "logs");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "app.log");
            var line = $"[{DateTime.UtcNow:O}] {context}: {ex.Message}{Environment.NewLine}";
            File.AppendAllText(path, line);
        }
        catch
        {
            // ignore logging failures
        }
    }

    private static string ParseSavedAtLabel(string savedAtUtc)
    {
        if (string.IsNullOrEmpty(savedAtUtc)) return "";
        if (DateTime.TryParse(savedAtUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var utc))
            return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return savedAtUtc;
    }

    private void SaveSessionMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var current = _snapshotIndex ?? _index;
        try
        {
            var folder = SessionPersistence.GetDefaultSessionFolder();
            var count = SessionPersistence.Save(current, folder);
            MessageBox.Show($"Session saved ({count} events). You can restore it on next start.", "Save session", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogToAppLog("Save session (menu) failed", ex);
            MessageBox.Show($"Failed to save session: {ex.Message}", "Save session", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SaveLayoutMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dynIdx = DynamicTabControl?.SelectedIndex ?? -1;
            var staticIdx = StaticTabControl?.SelectedIndex ?? 0;
            LayoutPersistence.Save(
                Left,
                Top,
                Width,
                Height,
                dynIdx,
                staticIdx,
                GetDetachedDynamicLayouts(),
                GetDetachedStaticLayouts());
            MessageBox.Show("Layout saved. It will be restored on next start.", "Save layout", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogToAppLog("Save layout failed", ex);
            MessageBox.Show($"Failed to save layout: {ex.Message}", "Save layout", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RestoreLayoutMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HostWitness", "layout.json");
            if (File.Exists(path)) File.Delete(path);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            _mainViewModel.SelectedStaticTabIndex = 0;
            _mainViewModel.SelectedDynamicTabIndex = -1;
            if (StaticTabControl != null) StaticTabControl.SelectedIndex = 0;
            if (DynamicTabControl != null) DynamicTabControl.SelectedIndex = -1;
            UpdateSharedContent();
            MessageBox.Show("Layout reset to default. Position/size will be centered on next start.", "Restore layout", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogToAppLog("Restore layout failed", ex);
            MessageBox.Show($"Failed to restore layout: {ex.Message}", "Restore layout", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
