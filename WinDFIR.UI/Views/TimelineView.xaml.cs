using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Settings;
using WinDFIR.UI.ViewModels;

namespace WinDFIR.UI.Views;

public partial class TimelineView : UserControl
{
    private readonly TimelineViewModel _viewModel;

    // True while the quick-range buttons push dates into the pickers, so the SelectedDateChanged handlers
    // do not snap the view model's precise Start/End times back to whole-day boundaries.
    private bool _suppressDateChanged;

    public TimelineView(IActivityIndex index)
    {
        InitializeComponent();
        _viewModel = new TimelineViewModel(index);
        DataContext = _viewModel;
        
        TimelineDataGrid.ItemsSource = _viewModel.Rows;

        OverviewChart.RangeSelected += (start, end) => _viewModel.SetTimeRange(start, end);
        OverviewChart.RangeCleared += () => _viewModel.ClearTimeRange();
        // The range can change from the chart, quick-range buttons or a detection jump: mirror it in the pickers.
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TimelineViewModel.StartTime) or nameof(TimelineViewModel.EndTime))
                SyncDatePickersFromViewModel();
        };
    }

    public TimelineViewModel ViewModel => _viewModel;

    /// <summary>
    /// Live tick. At the top the grid follows the newest events; scrolled down, the first visible row stays first,
    /// so new events listed above it do not push what the analyst is reading out of view.
    /// </summary>
    public void Refresh()
    {
        var scroller = FindScrollViewer(TimelineDataGrid);
        TimelineRow? anchor = null;
        // Item scrolling (the DataGrid default): the vertical offset is the index of the first visible row.
        if (scroller is { VerticalOffset: >= 1 } && (int)scroller.VerticalOffset < _viewModel.Rows.Count)
            anchor = _viewModel.Rows[(int)scroller.VerticalOffset];

        _viewModel.Refresh();

        if (anchor is not null && scroller is not null)
        {
            var at = _viewModel.Rows.IndexOf(anchor); // -1 when the row left the list (evicted)
            if (at >= 0 && at != (int)scroller.VerticalOffset)
                scroller.ScrollToVerticalOffset(at);
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer)
                return viewer;
            if (FindScrollViewer(child) is { } nested)
                return nested;
        }
        return null;
    }

    /// <summary>Switch timeline to a snapshot index (e.g. after Open Snapshot).</summary>
    public void SetSnapshotIndex(IActivityIndex snapshotIndex)
    {
        _viewModel.SetIndex(snapshotIndex);
    }

    /// <summary>Apply drill-down filter by process (from Live Process selection). Switches to events for this process only.</summary>
    public void ApplyProcessFilter(ProcessKey processKey)
    {
        _viewModel.ApplyProcessFilter(processKey);
    }

    /// <summary>Show <paramref name="target"/> in context (± <paramref name="context"/>), selected and scrolled into view.</summary>
    public void FocusEvent(ActivityEvent target, TimeSpan context)
    {
        _viewModel.FocusEvent(target, context);
        FilterTextBox.Clear();
        SyncDatePickersFromViewModel();
        if (_viewModel.SelectedRow is { } selected)
        {
            // The grid may not have generated its rows yet right after the tab switch.
            Dispatcher.BeginInvoke(() => TimelineDataGrid.ScrollIntoView(selected),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    public void Clear()
    {
        _viewModel.ClearView();
        _viewModel.ClearProcessFilter();
        StartDatePicker.SelectedDate = null;
        EndDatePicker.SelectedDate = null;
        FilterTextBox.Clear();
        DetailsTextBlock.Text = string.Empty;
    }

    private void ClearProcessFilterButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ClearProcessFilter();
    }

    private void StartDatePicker_SelectedDateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDateChanged)
            return;
        if (StartDatePicker.SelectedDate.HasValue)
        {
            _viewModel.StartTime = StartDatePicker.SelectedDate.Value.Date;
        }
        else
        {
            _viewModel.StartTime = null;
        }
    }

    private void EndDatePicker_SelectedDateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDateChanged)
            return;
        if (EndDatePicker.SelectedDate.HasValue)
        {
            _viewModel.EndTime = EndDatePicker.SelectedDate.Value.Date.AddDays(1).AddTicks(-1);
        }
        else
        {
            _viewModel.EndTime = null;
        }
    }

    private void FilterTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            _viewModel.FilterText = textBox.Text;
        }
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        Clear();
    }

    private void SyncDatePickersFromViewModel()
    {
        _suppressDateChanged = true;
        try
        {
            // Show the day in the pickers but keep the view model's precise (time-of-day) range intact.
            StartDatePicker.SelectedDate = _viewModel.StartTime?.Date;
            EndDatePicker.SelectedDate = _viewModel.EndTime?.Date;
        }
        finally
        {
            _suppressDateChanged = false;
        }
    }

    private void TimeRangeAll_Click(object sender, RoutedEventArgs e) => _viewModel.ClearTimeRange();

    private void TimeRangeToday_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SetTimeRangeToday();
        SyncDatePickersFromViewModel();
    }

    private void TimeRange24h_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SetTimeRangeLast24Hours();
        SyncDatePickersFromViewModel();
    }

    private void TimeRange7d_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SetTimeRangeLast7Days();
        SyncDatePickersFromViewModel();
    }

    private void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        var n = _viewModel.Events.Count;
        if (n == 0)
        {
            MessageBox.Show("目前無事件可匯出（篩選結果為 0 筆）。請調整時間範圍或篩選條件。", "Timeline Export", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var settings = HostWitnessSettings.Load();
        var defaultDir = settings.Ui?.ExportDefaultDirectory?.Trim();
        var suggestedName = _viewModel.GetSuggestedExportFileName("csv");
        var dlg = new SaveFileDialog
        {
            Title = $"Export timeline events to CSV (將匯出 {n} 筆)",
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
            DefaultExt = "csv",
            FileName = suggestedName,
            InitialDirectory = !string.IsNullOrEmpty(defaultDir) && Directory.Exists(defaultDir) ? defaultDir : null
        };
        if (dlg.ShowDialog() == true)
        {
            var err = _viewModel.ExportToCsv(dlg.FileName);
            if (err != null)
                MessageBox.Show($"匯出失敗：{err}\n\n請確認路徑可寫入、磁碟空間足夠。", "Timeline Export", MessageBoxButton.OK, MessageBoxImage.Error);
            else
                MessageBox.Show($"已匯出 {n} 筆事件至：\n{dlg.FileName}", "Timeline Export", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ExportJson_Click(object sender, RoutedEventArgs e)
    {
        var n = _viewModel.Events.Count;
        if (n == 0)
        {
            MessageBox.Show("目前無事件可匯出（篩選結果為 0 筆）。請調整時間範圍或篩選條件。", "Timeline Export", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var settings = HostWitnessSettings.Load();
        var defaultDir = settings.Ui?.ExportDefaultDirectory?.Trim();
        var suggestedName = _viewModel.GetSuggestedExportFileName("json");
        var dlg = new SaveFileDialog
        {
            Title = $"Export timeline events to JSON (將匯出 {n} 筆)",
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            DefaultExt = "json",
            FileName = suggestedName,
            InitialDirectory = !string.IsNullOrEmpty(defaultDir) && Directory.Exists(defaultDir) ? defaultDir : null
        };
        if (dlg.ShowDialog() == true)
        {
            var err = _viewModel.ExportToJson(dlg.FileName);
            if (err != null)
                MessageBox.Show($"匯出失敗：{err}\n\n請確認路徑可寫入、磁碟空間足夠。", "Timeline Export", MessageBoxButton.OK, MessageBoxImage.Error);
            else
                MessageBox.Show($"已匯出 {n} 筆事件至：\n{dlg.FileName}", "Timeline Export", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void TimelineDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TimelineDataGrid.SelectedItem is TimelineRow { Event: var selectedEvent })
        {
            var details = new StringBuilder();
            details.AppendLine($"Category: {selectedEvent.Category}");
            details.AppendLine($"Action: {selectedEvent.Action}");
            details.AppendLine($"Timestamp: {selectedEvent.Timestamp:O}");
            details.AppendLine($"Confidence: {selectedEvent.Confidence}");
            
            if (!string.IsNullOrEmpty(selectedEvent.Summary))
            {
                details.AppendLine($"Summary: {selectedEvent.Summary}");
            }
            
            details.AppendLine();
            
            if (selectedEvent.SubjectProcess.HasValue)
            {
                details.AppendLine($"Subject Process: {selectedEvent.SubjectProcess.Value}");
            }
            
            if (selectedEvent.SubjectUser.HasValue)
            {
                details.AppendLine($"Subject User: {selectedEvent.SubjectUser.Value}");
            }
            
            if (selectedEvent.ObjectFile.HasValue)
            {
                details.AppendLine($"Object File: {selectedEvent.ObjectFile.Value}");
            }
            
            if (!string.IsNullOrEmpty(selectedEvent.ObjectUrl))
            {
                details.AppendLine($"Object URL: {selectedEvent.ObjectUrl}");
            }
            
            details.AppendLine();
            details.AppendLine($"Evidence ({selectedEvent.Evidence.Count}):");
            foreach (var evidence in selectedEvent.Evidence)
            {
                details.AppendLine($"  - {evidence}");
            }
            
            details.AppendLine();
            details.AppendLine("Fields:");
            foreach (var field in selectedEvent.Fields)
            {
                details.AppendLine($"  {field.Key}: {field.Value}");
            }
            
            DetailsTextBlock.Text = details.ToString();
        }
        else
        {
            DetailsTextBlock.Text = string.Empty;
        }
    }
}
