using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Triage;
using WinDFIR.UI.ViewModels;

namespace WinDFIR.UI.Views;

public partial class SuspiciousNowView : UserControl
{
    private readonly SuspiciousNowViewModel _viewModel;

    public SuspiciousNowView(IActivityIndex index, DateTime? observedSince)
    {
        InitializeComponent();
        _viewModel = new SuspiciousNowViewModel(index, observedSince);
        DataContext = _viewModel;
        RowsDataGrid.ItemsSource = _viewModel.Rows;
    }

    /// <summary>Raised with the process's start event when the user asks to see it in the Timeline.</summary>
    public event Action<ActivityEvent>? ShowInTimelineRequested;

    public SuspiciousNowViewModel ViewModel => _viewModel;

    public void Refresh() => _viewModel.Refresh();

    /// <summary>Follow the index the Timeline shows (live index or open snapshot).</summary>
    public void SetIndex(IActivityIndex index, DateTime? observedSince) => _viewModel.SetIndex(index, observedSince);

    private void MinLevelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is null)
            return; // fires during InitializeComponent
        if (MinLevelComboBox.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<SuspicionLevel>(tag, out var level))
            _viewModel.MinLevel = level;
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _viewModel.Refresh();

    private void ShowInTimelineButton_Click(object sender, RoutedEventArgs e) => RequestShowInTimeline();

    private void RowsDataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(RowsDataGrid, e.OriginalSource as DependencyObject) is DataGridRow)
            RequestShowInTimeline();
    }

    private void RequestShowInTimeline()
    {
        if (_viewModel.Selected is { } row)
            ShowInTimelineRequested?.Invoke(row.Process.StartEvent);
    }
}
