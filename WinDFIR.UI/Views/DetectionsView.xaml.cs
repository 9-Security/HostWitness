using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.UI.ViewModels;

namespace WinDFIR.UI.Views;

public partial class DetectionsView : UserControl
{
    private readonly DetectionsViewModel _viewModel;

    public DetectionsView(IActivityIndex index)
    {
        InitializeComponent();
        _viewModel = new DetectionsViewModel(index);
        DataContext = _viewModel;
        GroupsDataGrid.ItemsSource = _viewModel.Groups;
        DetectionsDataGrid.ItemsSource = _viewModel.Detections;
        // A regroup keeps the selected detection, which may sit far down the list: keep it visible so the
        // details pane never describes a row the analyst cannot see.
        GroupsDataGrid.SelectionChanged += (_, _) => ScrollSelectedIntoView(GroupsDataGrid);
        DetectionsDataGrid.SelectionChanged += (_, _) => ScrollSelectedIntoView(DetectionsDataGrid);
    }

    private void ScrollSelectedIntoView(DataGrid grid)
    {
        if (grid.SelectedItem is { } item)
            Dispatcher.BeginInvoke(() => grid.ScrollIntoView(item), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Raised with the matched source event when the user asks to see it in the Timeline.</summary>
    public event Action<ActivityEvent>? ShowSourceRequested;

    public DetectionsViewModel ViewModel => _viewModel;

    public void Refresh() => _viewModel.Refresh();

    /// <summary>Follow the index the Timeline shows (live index or open snapshot).</summary>
    public void SetIndex(IActivityIndex index) => _viewModel.SetIndex(index);

    private void MinLevelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is null)
            return; // fires during InitializeComponent
        _viewModel.MinLevel = MinLevelComboBox.SelectedItem is ComboBoxItem { Tag: string tag }
                              && Enum.TryParse<SigmaLevel>(tag, out var level)
            ? level
            : null;
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        MinLevelComboBox.SelectedIndex = 0;
        _viewModel.ClearFilters();
    }

    private void ShowSourceButton_Click(object sender, RoutedEventArgs e) => RequestShowSource();

    private void DetectionsDataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only a double-click on a row, not on the header or scroll bar.
        if (ItemsControl.ContainerFromElement(DetectionsDataGrid, e.OriginalSource as DependencyObject) is DataGridRow)
            RequestShowSource();
    }

    private void RequestShowSource()
    {
        if (_viewModel.SourceEvent is { } source)
            ShowSourceRequested?.Invoke(source);
        else if (_viewModel.SelectedDetection is not null)
            MessageBox.Show(Window.GetWindow(this),
                "The source event of this detection is not in the current index (it may have been evicted from the live session, or was not loaded with this snapshot).",
                "Detections", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
