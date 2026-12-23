namespace LogReader.App.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LogReader.App.ViewModels;

internal partial class IndexedViewportFeedback : UserControl
{
    private ListBox? _positioningPreview;
    private IReadOnlyList<LogPreviewLineViewModel>? _positioningPreviewRows;
    private long _previewPositionRevision;

    public IndexedViewportFeedback() => InitializeComponent();

    private void PreviewListBox_Loaded(object sender, RoutedEventArgs e)
        => PositionPreview(sender);

    private void PreviewListBox_TargetUpdated(object sender, DataTransferEventArgs e)
        => Dispatcher.InvokeAsync(() => PositionPreview(sender), DispatcherPriority.Loaded);

    private void PositionPreview(object sender)
    {
        if (sender is not ListBox { IsLoaded: true, DataContext: LogTabViewModel tab } list || !tab.HasPreview || list.Items.Count == 0)
            return;
        if (ReferenceEquals(_positioningPreview, list) && ReferenceEquals(_positioningPreviewRows, tab.PreviewLines))
            return;

        var revision = ++_previewPositionRevision;
        var rows = tab.PreviewLines;
        _positioningPreview = list;
        _positioningPreviewRows = rows;
        var anchor = !tab.AutoScrollEnabled && tab.PreviewAnchor is { } offset
            ? rows.FirstOrDefault(line => line.ByteOffset == offset) : null;
        list.ScrollIntoView(anchor ?? list.Items[^1]);
        foreach (var line in rows.Where(line => tab.PreviewSelectedOffsets.Contains(line.ByteOffset)))
            list.SelectedItems.Add(line);

        // Use the next natural layout pass. Forcing layout here can delay input and index handoff.
        Dispatcher.InvokeAsync(() =>
        {
            if (revision != _previewPositionRevision)
                return;
            _positioningPreview = null;
            _positioningPreviewRows = null;
            if (list.IsLoaded && tab.HasPreview && ReferenceEquals(list.DataContext, tab) &&
                ReferenceEquals(tab.PreviewLines, rows) && (tab.AutoScrollEnabled || tab.PreviewAnchor == null || anchor != null))
            {
                RememberPreview(list, tab);
            }
        }, DispatcherPriority.Loaded);
    }

    private void PreviewListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { DataContext: LogTabViewModel tab } list && !ReferenceEquals(_positioningPreview, list) && tab.HasPreview)
            RememberPreview(list, tab);
    }

    private void PreviewListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ListBox { DataContext: LogTabViewModel tab } list || ReferenceEquals(_positioningPreview, list) || !tab.HasPreview)
            return;
        RememberPreview(list, tab);
        if (e.VerticalChange != 0 && !tab.IsIndexReady &&
            LogViewportView.FindAncestorViewport(list)?.ViewModel is { GlobalAutoScrollEnabled: true } owner)
            owner.GlobalAutoScrollEnabled = false;
    }

    private void PreviewListBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ListBox list && LogViewportView.FindAncestorViewport(list)?.ViewModel is { GlobalAutoScrollEnabled: true } owner)
            owner.GlobalAutoScrollEnabled = false;
    }

    private static void RememberPreview(ListBox list, LogTabViewModel tab)
    {
        var scroll = FindPreviewScrollViewer(list);
        var first = Math.Clamp((int)(scroll?.VerticalOffset ?? 0), 0, Math.Max(0, tab.PreviewLines.Count - 1));
        tab.RememberPreviewPosition(tab.PreviewLines.Count > 0 ? tab.PreviewLines[first].ByteOffset : null,
            list.SelectedItems.OfType<LogPreviewLineViewModel>().Select(line => line.ByteOffset));
    }

    private static ScrollViewer? FindPreviewScrollViewer(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scroll) return scroll;
            var found = FindPreviewScrollViewer(child);
            if (found != null) return found;
        }
        return null;
    }

    private void CopyPreview_CanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = sender is ListBox { DataContext: LogTabViewModel tab } list && tab.HasPreview &&
            ReferenceEquals(LogViewportView.FindAncestorViewport(list)?.ViewModel?.SelectedTab, tab) && list.SelectedItems.Count > 0;
        e.Handled = true;
    }

    private async void CopyPreview_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is ListBox { DataContext: LogTabViewModel tab } list && tab.HasPreview &&
            LogViewportView.FindAncestorViewport(list) is { ViewModel: { } owner } viewport && ReferenceEquals(owner.SelectedTab, tab))
            await owner.RunViewActionAsync(() =>
            {
                viewport.CopyTextToClipboard(tab.GetPreviewCopyText(list.SelectedItems.OfType<LogPreviewLineViewModel>()));
                return Task.CompletedTask;
            }, "Copy Selected Preview Lines Failed");
    }
}
