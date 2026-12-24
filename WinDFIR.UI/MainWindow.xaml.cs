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

public partial class MainWindow : Window
{
    private const int MaxUiEvents = 200_000;
    /// <summary>Cap per dispatcher flush to keep the UI thread responsive under bursts; queue is drained across multiple flushes.</summary>
    private const int MaxUiEventsPerFlushIteration = 2000;

    /// <summary>When true, <see cref="FlushUiEvents"/> schedules another dispatcher callback so pending items are not stranded.</summary>
    internal static bool ShouldScheduleAnotherUiFlush(bool pendingQueueIsNonEmpty) => pendingQueueIsNonEmpty;

    private readonly IActivityIndex _index;

    private readonly List<IProvider> _providers;

    /// <summary>Owns the live providers: forwards their events, starts them, and stops them with a time limit on exit.</summary>
    private readonly ProviderSession _providerSession;

    private readonly ISnapshotExporter _snapshotExporter;

    private bool _isCollecting = false;

    /// <summary>When true, Timeline / Live Process / Live TCP skip automatic refresh (Live Stream has its own pause flag).</summary>
    private bool _isDynamicPaused = false;
    private bool _isLiveStreamPaused = true;
    private DispatcherTimer? _dynamicViewsRefreshTimer;
    private bool _isLiveTcpResolveEnabled = false;
    private bool _isTabSwitching = false;
    private bool _isSavingSessionOnClose = false;
    private bool _allowCloseAfterSessionSave = false;
    // Guards the long-running snapshot/SQLite open & export handlers (all async void) against re-entrancy
    // from a double-click or repeated Ctrl+O/Ctrl+E while a prior operation is still awaiting.
    private bool _isLongOpRunning = false;
    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private DateTime _lastDynamicViewRefreshUtc = DateTime.MinValue;
    private DateTime _lastBrowserRefreshUtc = DateTime.MinValue;
    private DateTime _lastCacheStatusUtc = DateTime.MinValue;
    private DateTime _lastEtwThrottleStatusUtc = DateTime.MinValue;
    private DateTime _lastUiQueueStatusUtc = DateTime.MinValue;
    private readonly ConcurrentQueue<ActivityEvent> _pendingUiEvents = new();
    private int _uiFlushScheduled = 0;
    private long _uiEventCount = 0;
    private long _uiDroppedEvents = 0;
    private long _lastUiDroppedReported = 0;
    private long _lastEvictedReported = 0;
    private DateTime _lastEvictedReportUtc = DateTime.MinValue;
    private DateTime _lastIndexTrimUtc = DateTime.MinValue;
    private readonly ViewRegistryService _viewRegistry = new ViewRegistryService();
    private readonly MainViewModel _mainViewModel;
    private readonly RegistrySearchProvider? _registryProvider;
    private readonly HostWitnessSettings _runtimeSettings;
    private bool _showStatusBarDiagnostics = true;

    public MainWindow()
    {
        InitializeComponent();

        HostWitnessSettings.EnsureSettingsFile();
        _runtimeSettings = HostWitnessSettings.Load();
        FontSize = HostWitnessSettings.GetEffectiveFontSize(_runtimeSettings);
        _showStatusBarDiagnostics = _runtimeSettings.Ui.ShowStatusBarDiagnostics;
        CacheStatusTextBlock.Visibility = _showStatusBarDiagnostics ? Visibility.Visible : Visibility.Collapsed;
        EtwThrottleTextBlock.Visibility = _showStatusBarDiagnostics ? Visibility.Visible : Visibility.Collapsed;
        UiBackpressureTextBlock.Visibility = _showStatusBarDiagnostics ? Visibility.Visible : Visibility.Collapsed;

        var maxEvents = _runtimeSettings.Index?.MaxEvents ?? 200_000;
        _index = new InMemoryActivityIndex(maxEvents == 0 ? 0 : maxEvents);
        _snapshotExporter = new SnapshotExporter();
        
        // Initialize providers (StubProvider only in Debug to avoid mock events in Release)
        _providers = new List<IProvider>
        {
#if DEBUG
            new StubProvider(),
#endif
            new LiveProcessProvider(),
            new LiveServiceProvider(),
            new ProcessApiCrossCheckProvider(),
            new LiveCrossViewProvider(),
            new NetConnectionProvider(),
            new ETWMonitorProvider(),
            new EventLogProvider { SubscribeToNewRecords = true },
            new RecentLnkProvider(),
            new JumpListProvider(),
            new BrowserHistoryProvider(),
            new ScheduledTaskProvider(),
            new PowerShellHistoryProvider(),
            new StartupFolderProvider(),
            new MotwProvider()
        };

        var allowLiveRegistry = RegistryLivePolicy.IsLiveRegistryEnabled(_runtimeSettings);
        _registryProvider = allowLiveRegistry ? new RegistrySearchProvider() : null;
        if (_registryProvider != null)
        {
            _registryProvider.AddDefaultQueries();
            _providers.Add(_registryProvider);
        }

        var offlineHiveProvider = new OfflineHiveRegistryProvider();
        offlineHiveProvider.AddDefaultHivePaths();
        if (_runtimeSettings.Ui?.RawHiveSources != null)
        {
            foreach (var raw in _runtimeSettings.Ui.RawHiveSources)
            {
                if (raw.SizeBytes > 0)
                    offlineHiveProvider.AddRawHive(raw.DriveNumber, raw.OffsetBytes, raw.SizeBytes, raw.HiveName ?? "SYSTEM");
            }
        }
        offlineHiveProvider.SetSnapshotService(new VssSnapshotService());
        _providers.Add(offlineHiveProvider);

        var amcacheProvider = new AmcacheProvider();
        amcacheProvider.SetSnapshotService(new VssSnapshotService());
        _providers.Add(amcacheProvider);

        _providerSession = new ProviderSession(_providers, AcceptEvent);
        _liveSessionStartUtc = DateTime.UtcNow;
        StartLiveSigma();
        
        // Initialize views
        var timelineView = new TimelineView(_index);
        var processView = new ProcessView(_index);
        var staticProcessView = new StaticProcessView();
        var systemInfoView = new SystemInfoView();
        var recentFilesView = new RecentFilesView(_index);
        var prefetchView = new PrefetchView();
        var amcacheView = new AmcacheView();
        // Captured once: the registry providers above are built from these settings at startup only.
        var autorunView = new AutorunView(_index, new AutorunSourceStatus(
            VssSnapshotService.IsRunningAsAdmin(),
            LiveRegistryProviderActive: _registryProvider != null));
        var eventLogView = new EventLogView(_index);
        var detectionsView = new DetectionsView(_index);
        detectionsView.ShowSourceRequested += ShowDetectionSourceInTimeline;
        var suspiciousNowView = new SuspiciousNowView(_index, _liveSessionStartUtc);
        suspiciousNowView.ShowInTimelineRequested += ShowDetectionSourceInTimeline;
        var networkView = new NetworkView(_index);
        var liveStreamView = new LiveStreamView(_index);
        var browsingHistoryView = new BrowsingHistoryView(_index);
        var liveTcpView = new LiveTcpView(_index);
        var mftView = new MftView();
        
        // Register views with registry (decouples view/detach state for future Docking; TECH_DEBT sections 2 and 4)
        _viewRegistry.RegisterDynamicView("Timeline", timelineView);
        _viewRegistry.RegisterDynamicView("Detections", detectionsView);
        _viewRegistry.RegisterDynamicView("SuspiciousNow", suspiciousNowView);
        _viewRegistry.RegisterDynamicView("Process", processView);
        _viewRegistry.RegisterDynamicView("LiveStream", liveStreamView);
        _viewRegistry.RegisterDynamicView("LiveTcp", liveTcpView);
        _viewRegistry.RegisterStaticView("SystemInfo", systemInfoView);
        _viewRegistry.RegisterStaticView("StaticProcess", staticProcessView);
        _viewRegistry.RegisterStaticView("RecentFiles", recentFilesView);
        _viewRegistry.RegisterStaticView("Prefetch", prefetchView);
        _viewRegistry.RegisterStaticView("Amcache", amcacheView);
        _viewRegistry.RegisterStaticView("Autorun", autorunView);
        _viewRegistry.RegisterStaticView("EventLog", eventLogView);
        _viewRegistry.RegisterStaticView("Network", networkView);
        _viewRegistry.RegisterStaticView("BrowsingHistory", browsingHistoryView);
        _viewRegistry.RegisterStaticView("MFT", mftView);
        
        // Ensure Live Stream is paused by default
        liveStreamView.Pause();
        _isLiveStreamPaused = true;
        // Live Stream stays paused until the user clicks Play on that tab; other dynamic views refresh while collecting.
        UpdatePlayPauseButtonIcon(TimelineStartButton, false);
        UpdatePlayPauseButtonIcon(ProcessStartButton, false);
        UpdatePlayPauseButtonIcon(LiveStreamStartButton, true);
        UpdatePlayPauseButtonIcon(LiveTcpStartButton, false);

        // Tab state in ViewModel for decoupling; bindings sync TabControl.SelectedIndex
        _mainViewModel = new MainViewModel
        {
            SelectedStaticTabIndex = 0,
            SelectedDynamicTabIndex = -1
        };
        DataContext = _mainViewModel;

        // When Registry is offline-only or Live: hint mode in menu (forensic vs non-forensic)
        if (RegistrySearchMenuItem != null)
        {
            if (_registryProvider == null)
            {
                RegistrySearchMenuItem.Header = "Registry _Search... (offline: custom only)";
                RegistrySearchMenuItem.ToolTip = "Live Registry disabled by policy (forensic default). Enable it in Settings only for non-forensic triage.";
            }
            else
            {
                RegistrySearchMenuItem.ToolTip = "Re-run default registry queries or run a custom query. Live mode (non-forensic). For forensic use prefer Offline Hive (Settings: Registry use offline only).";
            }
        }

        // Drill-down: from Live Process selection, switch to Timeline and filter by process
        processView.DrillDownRequested = processKey =>
        {
            _mainViewModel.SelectedDynamicTabIndex = 0; // Timeline
            UpdateSharedContent();
            TimelineViewControl?.ApplyProcessFilter(processKey);
        };

        _isTabSwitching = true;
        _isTabSwitching = false;

        // Set initial content
        UpdateSharedContent();
        UpdateDrillDownMenuItemState();

        // Providers are started after optional session restore in MainWindow_Loaded.
    }

    private void MainWindow_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var mod = e.KeyboardDevice.Modifiers;
        var ctrl = (mod & System.Windows.Input.ModifierKeys.Control) != 0;
        var shift = (mod & System.Windows.Input.ModifierKeys.Shift) != 0;
        if (ctrl && e.Key == System.Windows.Input.Key.O)
        {
            OpenSnapshotMenuItem_Click(sender, e);
            e.Handled = true;
        }
        else if (ctrl && e.Key == System.Windows.Input.Key.W)
        {
            CloseSnapshotMenuItem_Click(sender, e);
            e.Handled = true;
        }
        else if (ctrl && e.Key == System.Windows.Input.Key.E)
        {
            ExportButton_Click(sender, e);
            e.Handled = true;
        }
        else if (ctrl && e.Key == System.Windows.Input.Key.L)
        {
            if (TimelineViewControl != null && _mainViewModel.CurrentContentKey == "Timeline")
            {
                TimelineViewControl.Clear();
                e.Handled = true;
            }
        }
        else if (ctrl && shift && e.Key == System.Windows.Input.Key.D)
        {
            DrillDownButton_Click(sender, e);
            e.Handled = true;
        }
    }

    private TimelineView? TimelineViewControl => _viewRegistry.GetDynamicView("Timeline") as TimelineView;
    private ProcessView? ProcessViewControl => _viewRegistry.GetDynamicView("Process") as ProcessView;
    private StaticProcessView? StaticProcessViewControl => _viewRegistry.GetStaticView("StaticProcess") as StaticProcessView;
    private SystemInfoView? SystemInfoViewControl => _viewRegistry.GetStaticView("SystemInfo") as SystemInfoView;
    private RecentFilesView? RecentFilesViewControl => _viewRegistry.GetStaticView("RecentFiles") as RecentFilesView;
    private PrefetchView? PrefetchViewControl => _viewRegistry.GetStaticView("Prefetch") as PrefetchView;
    private AmcacheView? AmcacheViewControl => _viewRegistry.GetStaticView("Amcache") as AmcacheView;
    private AutorunView? AutorunViewControl => _viewRegistry.GetStaticView("Autorun") as AutorunView;
    private EventLogView? EventLogViewControl => _viewRegistry.GetStaticView("EventLog") as EventLogView;
    private DetectionsView? DetectionsViewControl => _viewRegistry.GetDynamicView("Detections") as DetectionsView;
    private SuspiciousNowView? SuspiciousNowViewControl => _viewRegistry.GetDynamicView("SuspiciousNow") as SuspiciousNowView;
    private NetworkView? NetworkViewControl => _viewRegistry.GetStaticView("Network") as NetworkView;
    private LiveStreamView? LiveStreamViewControl => _viewRegistry.GetDynamicView("LiveStream") as LiveStreamView;
    private BrowsingHistoryView? BrowsingHistoryViewControl => _viewRegistry.GetStaticView("BrowsingHistory") as BrowsingHistoryView;
    private LiveTcpView? LiveTcpViewControl => _viewRegistry.GetDynamicView("LiveTcp") as LiveTcpView;
    
    private void UpdateSharedContent()
    {
        if (SharedContentArea == null) return;

        var key = _mainViewModel.CurrentContentKey;
        if (string.IsNullOrEmpty(key))
            return;

        var isDynamic = MainViewModel.DynamicTabKeys.Contains(key);
        var isDetached = isDynamic ? IsDynamicTabDetached(key) : IsStaticTabDetached(key);
        var title = isDynamic ? GetDynamicTabTitle(key) : GetStaticTabTitle(key);
        var view = isDynamic ? GetDynamicViewByKey(key) : GetStaticViewByKey(key);
        SharedContentArea.Content = isDetached ? CreateDetachedPlaceholder(title) : view;
        UpdateDetachButtonState();
    }

    private void TimelineClearButton_Click(object sender, RoutedEventArgs e)
    {
        TimelineViewControl?.Clear();
    }

    private void ProcessClearButton_Click(object sender, RoutedEventArgs e)
    {
        ProcessViewControl?.Clear();
    }

    private void ProcessRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        ProcessViewControl?.Refresh(true);
    }

    private IActivityIndex? _baselineIndex;
    private IActivityIndex? _snapshotIndex;
    private string? _snapshotPath;
    private CollectionTrustReport? _lastTrustReport;

    private void DynamicTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DynamicTabControl == null || StaticTabControl == null || SharedContentArea == null || _isTabSwitching) return;

        if (DynamicTabControl.SelectedIndex != -1)
        {
            _isTabSwitching = true;
            _mainViewModel.SelectedStaticTabIndex = -1;
            _isTabSwitching = false;

            UpdateSharedContent();
            UpdateDrillDownMenuItemState();

            if (DynamicTabControl.SelectedItem == TimelineTab) TimelineViewControl?.Refresh();
            else if (DynamicTabControl.SelectedItem == DetectionsTab) DetectionsViewControl?.Refresh();
            else if (DynamicTabControl.SelectedItem == SuspiciousNowTab) SuspiciousNowViewControl?.Refresh();
            else if (DynamicTabControl.SelectedItem == ProcessTab) ProcessViewControl?.Refresh();
            else if (DynamicTabControl.SelectedItem == LiveTcpTab) LiveTcpViewControl?.Refresh();
            else if (DynamicTabControl.SelectedItem == LiveStreamTab)
            {
                if (LiveStreamViewControl != null && !LiveStreamViewControl.IsPaused && _isLiveStreamPaused)
                    LiveStreamViewControl.Pause();
            }
        }
    }

    private void UpdateDrillDownMenuItemState()
    {
        if (DrillDownMenuItem == null) return;
        var onProcessTab = DynamicTabControl?.SelectedItem == ProcessTab;
        DrillDownMenuItem.IsEnabled = onProcessTab;
    }

    private void StaticTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DynamicTabControl == null || StaticTabControl == null || SharedContentArea == null || _isTabSwitching) return;

        if (StaticTabControl.SelectedIndex != -1)
        {
            _isTabSwitching = true;
            _mainViewModel.SelectedDynamicTabIndex = -1;
            _isTabSwitching = false;

            UpdateSharedContent();
            
            if (StaticTabControl.SelectedItem == SystemInfoTab) SystemInfoViewControl?.Refresh();
            else if (StaticTabControl.SelectedItem == RecentFilesTab) RecentFilesViewControl?.Refresh();
            else if (StaticTabControl.SelectedItem == PrefetchTab) PrefetchViewControl?.Refresh();
            else if (StaticTabControl.SelectedItem == AmcacheTab) AmcacheViewControl?.Refresh();
            else if (StaticTabControl.SelectedItem == AutorunTab) AutorunViewControl?.Refresh();
            else if (StaticTabControl.SelectedItem == EventLogTab) EventLogViewControl?.Refresh();
            else if (StaticTabControl.SelectedItem == NetworkTab) NetworkViewControl?.Refresh();
            else if (StaticTabControl.SelectedItem == BrowsingHistoryTab) BrowsingHistoryViewControl?.Refresh();
        }
    }

    private void LiveStreamClearButton_Click(object sender, RoutedEventArgs e)
    {
        LiveStreamViewControl?.Clear();
    }

    private void LiveTcpClearButton_Click(object sender, RoutedEventArgs e)
    {
        LiveTcpViewControl?.Clear();
    }

    private void LiveTcpRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        LiveTcpViewControl?.Refresh();
    }

    private void StaticProcessRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        StaticProcessViewControl?.Refresh(true);
    }

    private void NetworkRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        NetworkViewControl?.Refresh();
    }

    private async void LiveTcpResolveToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (LiveTcpViewControl == null)
            return;

        _isLiveTcpResolveEnabled = LiveTcpResolveButton.IsChecked == true;
        try
        {
            await LiveTcpViewControl.ToggleResolveAddressAsync(_isLiveTcpResolveEnabled);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Resolve toggle failed: {ex.Message}", "Live TCP", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LiveTcpStateFilterButton_Click(object sender, RoutedEventArgs e)
    {
        if (LiveTcpViewControl == null)
            return;

        var dialog = new LiveTcpStateFilterDialog(LiveTcpViewControl.GetStateFilters())
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true)
        {
            var selected = dialog.GetSelectedStates();
            var allSelected = selected.Count == LiveTcpViewModel.AllStateValues.Length;
            LiveTcpViewControl.SetStateFilters(allSelected ? Array.Empty<string>() : selected);
        }
    }

    private void LiveTcpProtocolToggle_Checked(object sender, RoutedEventArgs e)
    {
        LiveTcpViewControl?.SetProtocolFilters(
            LiveTcpTcpV4ToggleButton.IsChecked == true,
            LiveTcpTcpV6ToggleButton.IsChecked == true,
            LiveTcpUdpV4ToggleButton.IsChecked == true,
            LiveTcpUdpV6ToggleButton.IsChecked == true);
    }

    private void DrillDownButton_Click(object sender, RoutedEventArgs e)
    {
        // Entity drill-down: navigate from selected entity to related views
        // This is a simplified implementation - full drill-down would show related entities
        
        if (DynamicTabControl?.SelectedItem == TimelineTab)
        {
            // If timeline view is active, try to drill down from selected event
            var timelineView = TimelineViewControl;
            // Drill-down logic would be implemented here
            MessageBox.Show("Drill-down feature: Select an event and navigate to related entities.", 
                "Drill Down", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (DynamicTabControl?.SelectedItem == ProcessTab)
        {
            // If process view is active, show related network/file events
            var processView = ProcessViewControl;
            MessageBox.Show("Drill-down feature: Show related network and file events for selected process.", 
                "Drill Down", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (StaticTabControl?.SelectedItem == NetworkTab)
        {
            // If network view is active, show related process/file events
            var networkView = NetworkViewControl;
            MessageBox.Show("Drill-down feature: Show related process and file events for selected connection.", 
                "Drill Down", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
