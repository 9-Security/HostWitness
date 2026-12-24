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

/// <summary>Detaching tabs into their own windows and restoring them (dynamic and static tab sets).</summary>
public partial class MainWindow
{
    private void UpdateDetachButtonState()
    {
        var dynKey = GetSelectedDynamicTabKey();
        var staticKey = GetSelectedStaticTabKey();
        var key = dynKey ?? staticKey;
        var isRestore = key != null && (dynKey != null ? IsDynamicTabDetached(key) : IsStaticTabDetached(key));
        _mainViewModel.UpdateDetachState(isRestore);
    }

    private string? GetSelectedDynamicTabKey()
    {
        if (DynamicTabControl?.SelectedItem == TimelineTab) return "Timeline";
        if (DynamicTabControl?.SelectedItem == DetectionsTab) return "Detections";
        if (DynamicTabControl?.SelectedItem == SuspiciousNowTab) return "SuspiciousNow";
        if (DynamicTabControl?.SelectedItem == LiveStreamTab) return "LiveStream";
        if (DynamicTabControl?.SelectedItem == ProcessTab) return "Process";
        if (DynamicTabControl?.SelectedItem == LiveTcpTab) return "LiveTcp";
        return null;
    }

    private string GetDynamicTabTitle(string key)
    {
        return key switch
        {
            "Timeline" => "Timeline View",
            "Detections" => "Detections",
            "SuspiciousNow" => "Suspicious Now",
            "LiveStream" => "Live Stream",
            "Process" => "Live Process",
            "LiveTcp" => "Live TCP View",
            _ => key
        };
    }

    private bool IsDynamicTabDetached(string key) => _viewRegistry.IsDynamicDetached(key);

    private UserControl? GetDynamicViewByKey(string key) => _viewRegistry.GetDynamicView(key);

    private FrameworkElement CreateDetachedPlaceholder(string title)
    {
        return new Border
        {
            BorderBrush = Brushes.LightGray,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16),
            Child = new TextBlock
            {
                Text = $"{title} is detached. Use Restore to bring it back.",
                Foreground = Brushes.DimGray
            }
        };
    }

    private void DynamicDetachButton_Click(object sender, RoutedEventArgs e)
    {
        var dynKey = GetSelectedDynamicTabKey();
        var staticKey = GetSelectedStaticTabKey();
        if (dynKey != null)
        {
            if (IsDynamicTabDetached(dynKey))
                RestoreDetachedTab(dynKey);
            else
                DetachDynamicTab(dynKey);
            return;
        }
        if (staticKey != null)
        {
            if (IsStaticTabDetached(staticKey))
                RestoreStaticTab(staticKey);
            else
                DetachStaticTab(staticKey);
        }
    }

    private void DynamicTabContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.ContextMenu cm || cm.PlacementTarget is not System.Windows.Controls.TabItem tab)
            return;
        var key = tab.Tag as string;
        if (string.IsNullOrEmpty(key))
            return;
        var detached = IsDynamicTabDetached(key);
        if (cm.Items.Count >= 2)
        {
            if (cm.Items[0] is System.Windows.Controls.MenuItem detachItem)
                detachItem.Visibility = detached ? Visibility.Collapsed : Visibility.Visible;
            if (cm.Items[1] is System.Windows.Controls.MenuItem restoreItem)
                restoreItem.Visibility = detached ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void DynamicTabDetachMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.MenuItem mi || mi.Parent is not System.Windows.Controls.ContextMenu cm || cm.PlacementTarget is not System.Windows.Controls.TabItem tab)
            return;
        var key = tab.Tag as string;
        if (!string.IsNullOrEmpty(key) && !IsDynamicTabDetached(key))
            DetachDynamicTab(key);
    }

    private void DynamicTabRestoreMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.MenuItem mi || mi.Parent is not System.Windows.Controls.ContextMenu cm || cm.PlacementTarget is not System.Windows.Controls.TabItem tab)
            return;
        var key = tab.Tag as string;
        if (!string.IsNullOrEmpty(key) && IsDynamicTabDetached(key))
            RestoreDetachedTab(key);
    }

    private void DetachDynamicTab(string key, LayoutPersistence.DetachedTabLayout? detachedLayout = null)
    {
        if (_viewRegistry.TryGetDetachedDynamic(key, out var existingWindow, out _))
        {
            existingWindow!.Activate();
            return;
        }

        var view = GetDynamicViewByKey(key);
        if (view == null)
            return;

        var window = new DetachedTabWindow(GetDynamicTabTitle(key), view)
        {
            Owner = this
        };
        ApplyDetachedLayout(window, detachedLayout);

        window.SetToolBar(CreateDetachedToolBar(key));
        window.RestoreRequested += (_, restoredView) =>
        {
            RestoreDetachedTab(key, restoredView, closeWindow: false);
        };

        _viewRegistry.SetDetachedDynamic(key, window, view);
        window.Show();

        if (DynamicTabControl?.SelectedItem == GetDynamicTabByKey(key))
        {
            SharedContentArea.Content = CreateDetachedPlaceholder(GetDynamicTabTitle(key));
        }

        UpdateDetachButtonState();
    }

    private void RestoreDetachedTab(string key, UserControl? restoredView = null, bool closeWindow = true)
    {
        if (!_viewRegistry.TryGetDetachedDynamic(key, out var window, out var view))
            return;

        if (closeWindow && window!.IsVisible)
        {
            window.SuppressRestore = true;
            window.Close();
        }

        var viewToShow = restoredView ?? view;
        if (viewToShow == null)
            return;

        _viewRegistry.RestoreDynamic(key);

        if (DynamicTabControl?.SelectedItem == GetDynamicTabByKey(key))
        {
            SharedContentArea.Content = viewToShow;
        }

        UpdateDetachButtonState();
    }

    private TabItem? GetDynamicTabByKey(string key)
    {
        return key switch
        {
            "Timeline" => TimelineTab,
            "Detections" => DetectionsTab,
            "SuspiciousNow" => SuspiciousNowTab,
            "LiveStream" => LiveStreamTab,
            "Process" => ProcessTab,
            "LiveTcp" => LiveTcpTab,
            _ => null
        };
    }

    private string? GetSelectedStaticTabKey()
    {
        if (StaticTabControl?.SelectedItem == SystemInfoTab) return "SystemInfo";
        if (StaticTabControl?.SelectedItem == StaticProcessTab) return "StaticProcess";
        if (StaticTabControl?.SelectedItem == RecentFilesTab) return "RecentFiles";
        if (StaticTabControl?.SelectedItem == PrefetchTab) return "Prefetch";
        if (StaticTabControl?.SelectedItem == AmcacheTab) return "Amcache";
        if (StaticTabControl?.SelectedItem == AutorunTab) return "Autorun";
        if (StaticTabControl?.SelectedItem == EventLogTab) return "EventLog";
        if (StaticTabControl?.SelectedItem == NetworkTab) return "Network";
        if (StaticTabControl?.SelectedItem == BrowsingHistoryTab) return "BrowsingHistory";
        if (StaticTabControl?.SelectedItem == MftTab) return "MFT";
        return null;
    }

    private string GetStaticTabTitle(string key)
    {
        return key switch
        {
            "SystemInfo" => "System Info",
            "StaticProcess" => "Process View",
            "RecentFiles" => "Recent Files",
            "Prefetch" => "Prefetch",
            "Amcache" => "Amcache",
            "Autorun" => "Autorun",
            "EventLog" => "Event Log",
            "Network" => "Netstat",
            "BrowsingHistory" => "Browsing History",
            "MFT" => "MFT",
            _ => key
        };
    }

    private bool IsStaticTabDetached(string key) => _viewRegistry.IsStaticDetached(key);

    private UserControl? GetStaticViewByKey(string key) => _viewRegistry.GetStaticView(key);

    private TabItem? GetStaticTabByKey(string key)
    {
        return key switch
        {
            "SystemInfo" => SystemInfoTab,
            "StaticProcess" => StaticProcessTab,
            "RecentFiles" => RecentFilesTab,
            "Prefetch" => PrefetchTab,
            "Amcache" => AmcacheTab,
            "Autorun" => AutorunTab,
            "EventLog" => EventLogTab,
            "Network" => NetworkTab,
            "BrowsingHistory" => BrowsingHistoryTab,
            "MFT" => MftTab,
            _ => null
        };
    }

    private void StaticTabContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.ContextMenu cm || cm.PlacementTarget is not System.Windows.Controls.TabItem tab)
            return;
        var key = tab.Tag as string;
        if (string.IsNullOrEmpty(key))
            return;
        var detached = IsStaticTabDetached(key);
        if (cm.Items.Count >= 2)
        {
            if (cm.Items[0] is System.Windows.Controls.MenuItem detachItem)
                detachItem.Visibility = detached ? Visibility.Collapsed : Visibility.Visible;
            if (cm.Items[1] is System.Windows.Controls.MenuItem restoreItem)
                restoreItem.Visibility = detached ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void StaticTabDetachMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.MenuItem mi || mi.Parent is not System.Windows.Controls.ContextMenu cm || cm.PlacementTarget is not System.Windows.Controls.TabItem tab)
            return;
        var key = tab.Tag as string;
        if (!string.IsNullOrEmpty(key) && !IsStaticTabDetached(key))
            DetachStaticTab(key);
    }

    private void StaticTabRestoreMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.MenuItem mi || mi.Parent is not System.Windows.Controls.ContextMenu cm || cm.PlacementTarget is not System.Windows.Controls.TabItem tab)
            return;
        var key = tab.Tag as string;
        if (!string.IsNullOrEmpty(key) && IsStaticTabDetached(key))
            RestoreStaticTab(key);
    }

    private ToolBar CreateStaticDetachedToolBar(string key)
    {
        var toolBar = new ToolBar();
        var restoreBtn = new Button
        {
            Content = new System.Windows.Shapes.Path
            {
                Data = TryFindResource("RestoreIcon") as System.Windows.Media.Geometry,
                Stretch = System.Windows.Media.Stretch.Uniform,
                Width = 18,
                Height = 18
            },
            ToolTip = "Restore to Main Window",
            Margin = new Thickness(5, 0, 5, 0)
        };
        restoreBtn.Click += (_, __) => RestoreStaticTab(key);
        toolBar.Items.Add(restoreBtn);
        return toolBar;
    }

    private void DetachStaticTab(string key, LayoutPersistence.DetachedTabLayout? detachedLayout = null)
    {
        if (_viewRegistry.TryGetDetachedStatic(key, out var existingWindow, out _))
        {
            existingWindow!.Activate();
            return;
        }

        var view = GetStaticViewByKey(key);
        if (view == null)
            return;

        var window = new DetachedTabWindow(GetStaticTabTitle(key), view) { Owner = this };
        ApplyDetachedLayout(window, detachedLayout);
        window.SetToolBar(CreateStaticDetachedToolBar(key));
        window.RestoreRequested += (_, restoredView) =>
        {
            RestoreStaticTab(key, restoredView, closeWindow: false);
        };

        _viewRegistry.SetDetachedStatic(key, window, view);
        window.Show();

        if (StaticTabControl?.SelectedItem == GetStaticTabByKey(key))
            SharedContentArea.Content = CreateDetachedPlaceholder(GetStaticTabTitle(key));

        UpdateDetachButtonState();
    }

    private void RestoreStaticTab(string key, UserControl? restoredView = null, bool closeWindow = true)
    {
        if (!_viewRegistry.TryGetDetachedStatic(key, out var window, out var view))
            return;

        if (closeWindow && window!.IsVisible)
        {
            window.SuppressRestore = true;
            window.Close();
        }

        var viewToShow = restoredView ?? view;
        if (viewToShow == null)
            return;

        _viewRegistry.RestoreStatic(key);

        if (StaticTabControl?.SelectedItem == GetStaticTabByKey(key))
            SharedContentArea.Content = viewToShow;

        UpdateDetachButtonState();
    }

    private List<LayoutPersistence.DetachedTabLayout> GetDetachedDynamicLayouts()
    {
        var list = new List<LayoutPersistence.DetachedTabLayout>();
        foreach (var item in _viewRegistry.GetDetachedDynamicTabs())
        {
            list.Add(new LayoutPersistence.DetachedTabLayout
            {
                Key = item.Key,
                Left = item.Window.Left,
                Top = item.Window.Top,
                Width = item.Window.Width,
                Height = item.Window.Height
            });
        }

        return list;
    }

    private List<LayoutPersistence.DetachedTabLayout> GetDetachedStaticLayouts()
    {
        var list = new List<LayoutPersistence.DetachedTabLayout>();
        foreach (var item in _viewRegistry.GetDetachedStaticTabs())
        {
            list.Add(new LayoutPersistence.DetachedTabLayout
            {
                Key = item.Key,
                Left = item.Window.Left,
                Top = item.Window.Top,
                Width = item.Window.Width,
                Height = item.Window.Height
            });
        }

        return list;
    }

    private static void ApplyDetachedLayout(DetachedTabWindow window, LayoutPersistence.DetachedTabLayout? layout)
    {
        if (layout == null)
            return;
        if (layout.Width > 200)
            window.Width = layout.Width;
        if (layout.Height > 150)
            window.Height = layout.Height;
        if (!double.IsNaN(layout.Left) && !double.IsNaN(layout.Top))
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = layout.Left;
            window.Top = layout.Top;
        }
    }

    private ToolBar CreateDetachedToolBar(string key)
    {
        var toolBar = new ToolBar { Padding = new Thickness(5) };
        var source = DynamicToolBar;

        void AddIconButton(string geometryKey, string styleKey, string tooltip, RoutedEventHandler handler)
        {
            var geom = source?.FindResource(geometryKey) as Geometry;
            var style = source?.FindResource(styleKey) as Style;
            if (geom == null) return;
            var path = new System.Windows.Shapes.Path
            {
                Data = geom,
                Stretch = Stretch.Uniform,
                Width = 18,
                Height = 18
            };
            if (style != null) path.Style = style;
            var button = new Button
            {
                Content = path,
                Margin = new Thickness(5, 0, 5, 0),
                ToolTip = tooltip
            };
            button.Click += handler;
            toolBar.Items.Add(button);
        }

        ToggleButton AddIconToggle(string imageResourceKey, string tooltip, bool isChecked, RoutedEventHandler checkedHandler)
        {
            var img = source?.FindResource(imageResourceKey) as ImageSource;
            var content = img != null ? (object)new Image { Source = img, Width = 18, Height = 18 } : null;
            var toggle = new ToggleButton
            {
                Content = content,
                IsChecked = isChecked,
                Margin = new Thickness(5, 0, 5, 0),
                ToolTip = tooltip
            };
            toggle.Checked += checkedHandler;
            toggle.Unchecked += checkedHandler;
            toolBar.Items.Add(toggle);
            return toggle;
        }

        ToggleButton? AddProtocolToggle(string geometryKey, string tooltip, bool isChecked, RoutedEventHandler checkedHandler)
        {
            var geom = source?.FindResource(geometryKey) as Geometry;
            if (geom == null) return null;
            var path = new System.Windows.Shapes.Path
            {
                Data = geom,
                Stroke = new SolidColorBrush(Color.FromRgb(0x2B, 0x57, 0x9A)),
                StrokeThickness = 2,
                Stretch = Stretch.Uniform,
                Width = 16,
                Height = 16
            };
            var toggle = new ToggleButton
            {
                Content = path,
                IsChecked = isChecked,
                Margin = new Thickness(5, 0, 5, 0),
                ToolTip = tooltip
            };
            toggle.Checked += checkedHandler;
            toggle.Unchecked += checkedHandler;
            toolBar.Items.Add(toggle);
            return toggle;
        }

        if (key == "Timeline")
        {
            AddIconButton("PlayIcon", "ClearIconStyle", "Play/Pause", (_, e) => StartButton_Click(TimelineStartButton, e));
            AddIconButton("ClearTrashCanGeometry", "ClearIconStyle", "Clear", TimelineClearButton_Click);
        }
        else if (key == "LiveStream")
        {
            AddIconButton("PlayIcon", "ClearIconStyle", "Play/Pause", (_, e) => StartButton_Click(LiveStreamStartButton, e));
            AddIconButton("ClearTrashCanGeometry", "ClearIconStyle", "Clear", LiveStreamClearButton_Click);
        }
        else if (key == "Process")
        {
            AddIconButton("PlayIcon", "ClearIconStyle", "Play/Pause", (_, e) => StartButton_Click(ProcessStartButton, e));
            AddIconButton("RefreshIcon", "RefreshIconStyle", "Refresh", ProcessRefreshButton_Click);
            AddIconButton("ClearTrashCanGeometry", "ClearIconStyle", "Clear", ProcessClearButton_Click);
        }
        else if (key == "LiveTcp")
        {
            AddIconButton("PlayIcon", "ClearIconStyle", "Play/Pause", (_, e) => StartButton_Click(LiveTcpStartButton, e));
            AddIconButton("RefreshIcon", "RefreshIconStyle", "Refresh", LiveTcpRefreshButton_Click);
            AddIconButton("ClearTrashCanGeometry", "ClearIconStyle", "Clear", LiveTcpClearButton_Click);

            ToggleButton? resolve = null;
            resolve = AddIconToggle("ResolveIconImage", "Resolve IP/FQDN", LiveTcpResolveButton.IsChecked == true, (_, e) =>
            {
                LiveTcpResolveButton.IsChecked = resolve!.IsChecked;
                LiveTcpResolveToggle_Checked(LiveTcpResolveButton, e);
            });
            var statesBtn = new Button
            {
                Content = source?.FindResource("StateIconImage") is ImageSource stateImg ? new Image { Source = stateImg, Width = 18, Height = 18 } : null,
                Margin = new Thickness(5, 0, 5, 0),
                ToolTip = "States Filter"
            };
            statesBtn.Click += (_, e) => LiveTcpStateFilterButton_Click(LiveTcpStateFilterButton, e);
            toolBar.Items.Add(statesBtn);

            ToggleButton? tcpV4 = null, tcpV6 = null, udpV4 = null, udpV6 = null;
            tcpV4 = AddProtocolToggle("TcpIcon", "TCP v4", LiveTcpTcpV4ToggleButton.IsChecked == true, (_, e) =>
            {
                if (tcpV4 != null)
                    LiveTcpTcpV4ToggleButton.IsChecked = tcpV4.IsChecked;
                LiveTcpProtocolToggle_Checked(LiveTcpTcpV4ToggleButton, e);
            });
            tcpV6 = AddProtocolToggle("TcpIcon", "TCP v6", LiveTcpTcpV6ToggleButton.IsChecked == true, (_, e) =>
            {
                if (tcpV6 != null)
                    LiveTcpTcpV6ToggleButton.IsChecked = tcpV6.IsChecked;
                LiveTcpProtocolToggle_Checked(LiveTcpTcpV6ToggleButton, e);
            });
            udpV4 = AddProtocolToggle("UdpIcon", "UDP v4", LiveTcpUdpV4ToggleButton.IsChecked == true, (_, e) =>
            {
                if (udpV4 != null)
                    LiveTcpUdpV4ToggleButton.IsChecked = udpV4.IsChecked;
                LiveTcpProtocolToggle_Checked(LiveTcpUdpV4ToggleButton, e);
            });
            udpV6 = AddProtocolToggle("UdpIcon", "UDP v6", LiveTcpUdpV6ToggleButton.IsChecked == true, (_, e) =>
            {
                if (udpV6 != null)
                    LiveTcpUdpV6ToggleButton.IsChecked = udpV6.IsChecked;
                LiveTcpProtocolToggle_Checked(LiveTcpUdpV6ToggleButton, e);
            });
        }

        toolBar.Items.Add(new Separator { Margin = new Thickness(8, 0, 8, 0) });
        AddIconButton("RestoreIcon", "ClearIconStyle", "Restore", (_, __) => RestoreDetachedTab(key));

        return toolBar;
    }
}
