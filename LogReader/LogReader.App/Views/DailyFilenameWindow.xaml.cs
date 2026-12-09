namespace LogReader.App.Views;

using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using LogReader.Core;
using LogReader.Core.Models;
using Screen = System.Windows.Forms.Screen;

public partial class DailyFilenameWindow : Window
{
    private readonly string _filePath;
    private readonly DateOnly _today;
    private readonly IReadOnlyList<DailyFilename> _detectedDates;
    private bool _ready;

    internal DailyFilenameWindow(string filePath, DateOnly today, IReadOnlyList<DailyFilename> detectedDates, Window? owner = null)
    {
        _filePath = filePath;
        _today = today;
        _detectedDates = detectedDates;
        InitializeComponent();

        if (owner != null)
        {
            Owner = owner;
            var monitor = Screen.FromHandle(new WindowInteropHelper(owner).Handle);
            MaxHeight = monitor.WorkingArea.Height / VisualTreeHelper.GetDpi(owner).DpiScaleY;
        }
        else
        {
            MaxHeight = SystemParameters.WorkArea.Height;
        }

        var filename = Path.GetFileName(filePath);
        Filename.Text = filename;
        DatePicker.ItemsSource = detectedDates.Select(date =>
            $"{filename.Substring(date.DateStart, date.DateLength)} ({date.DateFormat}, character {date.DateStart + 1})")
            .Append("Select manually…").ToArray();
        DetectedDatePanel.Visibility = detectedDates.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DatePicker.SelectedIndex = detectedDates.Count <= 1 ? 0 : -1;
        _ready = true;
        UpdatePreview();
    }

    internal DailyFilename? SelectedDefinition { get; private set; }

    private void InputChanged(object sender, RoutedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        if (!_ready)
            return;

        var index = DatePicker.SelectedIndex;
        var manual = index == _detectedDates.Count;
        ManualDatePanel.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        SelectedDefinition = null;
        FollowButton.IsEnabled = false;
        TodayPath.Clear();
        PreviousPath.Clear();
        PreviewError.Visibility = Visibility.Collapsed;

        if (index < 0)
            return;

        var definition = manual
            ? new DailyFilename(Filename.SelectionStart, Filename.SelectionLength, ManualDateFormat.Text.Trim())
            : _detectedDates[index];
        if (manual && (definition.DateLength == 0 || definition.DateFormat.Length == 0))
            return;

        if (_today == DateOnly.MinValue ||
            !DailyFilenameResolver.TryResolve(_filePath, definition, _today, out var todayPath) ||
            !DailyFilenameResolver.TryResolve(_filePath, definition, _today.AddDays(-1), out var previousPath))
        {
            PreviewError.Text = manual
                ? "Select a complete date and enter a matching, filename-safe date format."
                : "The selected date could not be used to preview the filenames.";
            PreviewError.Visibility = Visibility.Visible;
            return;
        }

        TodayPath.Text = todayPath;
        PreviousPath.Text = previousPath;
        SelectedDefinition = definition;
        FollowButton.IsEnabled = true;
    }

    private void Follow_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDefinition != null)
            DialogResult = true;
    }
}
