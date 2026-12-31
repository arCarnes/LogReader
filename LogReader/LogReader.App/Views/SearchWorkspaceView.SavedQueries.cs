namespace LogReader.App.Views;

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using LogReader.Core;
using LogReader.Infrastructure.Repositories;

public partial class SearchWorkspaceView
{
    private readonly JsonSavedQueryRepository _savedQueries;
    private bool _openingSavedMenu;
    private int? _dismissedAt;

    private void SavedQueries_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // WPF dismisses the captured menu before routing the same press to its button.
        if (_dismissedAt == e.Timestamp)
            e.Handled = true;
        _dismissedAt = null;
    }

    private async void SavedQueries_Click(object sender, RoutedEventArgs e)
        => await ShowSavedMenuAsync((Button)sender);

    internal async Task ShowSavedMenuAsync(Button button)
    {
        if (button.ContextMenu is { IsOpen: true } openMenu)
        {
            openMenu.IsOpen = false;
            return;
        }

        if (_openingSavedMenu)
            return;

        _openingSavedMenu = true;
        try
        {
            var entries = await _savedQueries.LoadAsync();
            if (!button.IsLoaded)
                return;

            var menu = CreateSavedMenu(button, entries);
            button.ContextMenu = menu;
            menu.AddHandler(Mouse.PreviewMouseDownOutsideCapturedElementEvent, new MouseButtonEventHandler((_, e) =>
            {
                if (e.ChangedButton == MouseButton.Left && button.InputHitTest(e.GetPosition(button)) != null)
                    _dismissedAt = e.Timestamp;
            }));
            menu.Closed += (_, _) =>
            {
                if (button.ContextMenu == menu)
                    button.ContextMenu = null;
            };
            menu.IsOpen = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InstallConfigurationException)
        {
            MessageBox.Show(Window.GetWindow(this), "Could not read the saved query library. " + ex.Message,
                "Saved queries", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _openingSavedMenu = false;
        }
    }

    internal ContextMenu CreateSavedMenu(Button button, SavedQuery[] entries)
    {
        var box = button == SearchSavedButton ? SearchBox : FilterQueryBox;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        var save = new MenuItem
        {
            Header = "Save current query…",
            IsEnabled = !string.IsNullOrWhiteSpace(box.Text)
        };
        save.Click += (_, _) => OpenSavedQueryEditor(entries, box.Text);
        menu.Items.Add(save);
        menu.Items.Add(new Separator());
        foreach (var entry in entries)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = entry.Label, MaxWidth = 380, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = entry.Text
            };
            item.Click += (_, _) =>
            {
                box.SetCurrentValue(TextBox.TextProperty, entry.Text);
                box.Focus();
                box.CaretIndex = box.Text.Length;
            };
            menu.Items.Add(item);
        }

        if (entries.Length == 0)
            menu.Items.Add(new MenuItem { Header = "No saved queries", IsEnabled = false });

        menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = "Manage saved queries…", IsEnabled = entries.Length > 0 };
        manage.Click += (_, _) => OpenSavedQueryEditor(entries, null);
        menu.Items.Add(manage);
        return menu;
    }

    private void OpenSavedQueryEditor(SavedQuery[] entries, string? currentText)
    {
        var editor = new SavedQueriesWindow(_savedQueries, entries, currentText)
        {
            Owner = Window.GetWindow(this)
        };
        editor.ShowDialog();
    }
}
