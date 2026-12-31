namespace LogReader.App.Views;

using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using LogReader.Core;
using LogReader.Infrastructure.Repositories;

public partial class SavedQueriesWindow : Window
{
    private readonly JsonSavedQueryRepository _repository;
    private readonly ObservableCollection<Draft> _drafts;
    private readonly bool _managing;
    private Draft? _renameTarget;
    private bool _saving;

    internal SavedQueriesWindow(JsonSavedQueryRepository repository, SavedQuery[] entries, string? currentText)
    {
        InitializeComponent();
        _repository = repository;
        _drafts = new(entries.Select(entry => new Draft(entry)));
        _managing = currentText is null;
        Entries.ItemsSource = _drafts;

        if (_managing)
        {
            Notice.Text = "Delete removes a query immediately after confirmation. Save applies edits. Cancel discards unsaved edits.";
            Entries.SelectedIndex = 0;
            SaveButton.IsEnabled = _drafts.Count > 0;
            QueryBox.TextChanged += (_, _) =>
            {
                if (Entries.SelectedItem is Draft selected && selected.Text != QueryBox.Text)
                {
                    selected.Update(QueryBox.Text, NameBox.Text);
                    RefreshConflicts();
                    ErrorText.Text = string.Empty;
                }
            };
        }
        else
        {
            Title = "Save current query";
            Entries.Visibility = DeleteButton.Visibility = Visibility.Collapsed;
            QueryBox.Text = currentText;
            var existing = Array.FindIndex(entries, entry => entry.Text == currentText);
            if (existing >= 0)
            {
                NameBox.Text = entries[existing].Name ?? string.Empty;
                OfferRename(_drafts[existing]);
            }
        }

        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    private void EntryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.RemovedItems.Count > 0 && e.RemovedItems[0] is Draft previous)
            previous.Update(QueryBox.Text, NameBox.Text);

        var selected = Entries.SelectedItem as Draft;
        NameBox.Text = selected?.Name ?? string.Empty;
        QueryBox.Text = selected?.Text ?? string.Empty;
        NameBox.IsEnabled = QueryBox.IsEnabled = DeleteButton.IsEnabled = selected != null;
        ErrorText.Text = string.Empty;
    }

    private void OfferRename(Draft existing)
    {
        _renameTarget = existing;
        Notice.Text = string.IsNullOrWhiteSpace(existing.Name)
            ? "This query is already saved without a name. Choose Rename to change it."
            : $"This query is already saved as “{existing.Name}”. Choose Rename to change its name.";
        QueryBox.IsReadOnly = true;
        SaveButton.Content = "Rename";
        KeepEditingButton.Visibility = Visibility.Visible;
        ErrorText.Text = string.Empty;
    }

    private void KeepEditing_Click(object sender, RoutedEventArgs e)
    {
        _renameTarget = null;
        Notice.Text = string.Empty;
        QueryBox.IsReadOnly = false;
        SaveButton.Content = "Save";
        KeepEditingButton.Visibility = Visibility.Collapsed;
        QueryBox.Focus();
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync();

    internal async Task SaveAsync()
    {
        if (_saving)
            return;

        if (_managing)
        {
            if (Entries.SelectedItem is Draft selected)
                selected.Update(QueryBox.Text, NameBox.Text);

            var empty = _drafts.FirstOrDefault(draft => string.IsNullOrWhiteSpace(draft.Text));
            var duplicate = _drafts.FirstOrDefault(draft => draft.HasConflict);
            if (empty != null || duplicate != null)
            {
                Entries.SelectedItem = empty ?? duplicate;
                Entries.ScrollIntoView(Entries.SelectedItem);
                ErrorText.Text = empty != null
                    ? "Enter a query."
                    : "The marked entries have identical query text. Edit or delete one of them.";
                QueryBox.Focus();
                return;
            }

            await PersistAsync(_drafts.Select(draft => draft.ToQuery()).ToArray(), closeAfterSave: true);
            return;
        }

        var text = QueryBox.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            ErrorText.Text = "Enter a query.";
            QueryBox.Focus();
            return;
        }

        var existing = _drafts.FirstOrDefault(draft => draft.Text == text);
        if (existing != null && existing != _renameTarget)
        {
            OfferRename(existing);
            return;
        }

        var changes = _drafts.Select(draft => draft.ToQuery()).ToList();
        var updated = CreateQuery(text, NameBox.Text);
        if (existing == null)
            changes.Add(updated);
        else
            changes[_drafts.IndexOf(existing)] = updated;

        await PersistAsync(changes.ToArray(), closeAfterSave: true);
    }

    private static SavedQuery CreateQuery(string text, string name)
    {
        var trimmed = name.Trim();
        return new SavedQuery(text, trimmed.Length == 0 ? null : trimmed);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Entries.SelectedItem is Draft selected &&
            MessageBox.Show(this, $"Delete “{selected.Original.Label}” from saved queries now?", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            await DeleteSelectedAsync();
    }

    internal async Task DeleteSelectedAsync()
    {
        if (_saving || Entries.SelectedItem is not Draft selected)
            return;

        var index = Entries.SelectedIndex;
        // Persist only the deletion. Other drafts may contain incomplete or duplicate edits.
        var remaining = _drafts.Where(draft => draft != selected).Select(draft => draft.Original).ToArray();
        if (!await PersistAsync(remaining, closeAfterSave: false))
            return;

        _drafts.RemoveAt(index);
        SaveButton.IsEnabled = _drafts.Count > 0;
        Entries.SelectedIndex = Math.Min(index, _drafts.Count - 1);
        RefreshConflicts();
    }

    private void RefreshConflicts()
    {
        var duplicates = _drafts.GroupBy(draft => draft.Text, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group)
            .ToHashSet();
        foreach (var draft in _drafts)
            draft.HasConflict = duplicates.Contains(draft);
    }

    private async Task<bool> PersistAsync(SavedQuery[] changes, bool closeAfterSave)
    {
        _saving = true;
        Editor.IsEnabled = false;
        try
        {
            await _repository.SaveAsync(changes);
            _saving = false;
            if (closeAfterSave)
                DialogResult = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InstallConfigurationException)
        {
            ErrorText.Text = "Could not save the library. " + ex.Message;
            return false;
        }
        finally
        {
            _saving = false;
            Editor.IsEnabled = true;
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_saving)
            e.Cancel = true;
    }

    internal sealed class Draft(SavedQuery query) : ObservableObject
    {
        private bool _hasConflict;
        public SavedQuery Original { get; } = query;
        public string Text { get; private set; } = query.Text;
        public string Name { get; private set; } = query.Name ?? string.Empty;
        public string Label => string.IsNullOrWhiteSpace(Name) ? Text : Name;

        public bool HasConflict
        {
            get => _hasConflict;
            set => SetProperty(ref _hasConflict, value);
        }

        public void Update(string text, string name)
        {
            Text = text;
            Name = name;
            OnPropertyChanged(nameof(Text));
            OnPropertyChanged(nameof(Label));
        }

        public SavedQuery ToQuery() => CreateQuery(Text, Name);
    }
}
