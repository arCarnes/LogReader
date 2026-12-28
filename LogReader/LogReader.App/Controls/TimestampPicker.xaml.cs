namespace LogReader.App.Controls;

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LogReader.App.ViewModels;
using LogReader.Core;

public partial class TimestampPicker : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(TimestampPicker),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty IncludeDateProperty = DependencyProperty.Register(
        nameof(IncludeDate), typeof(bool), typeof(TimestampPicker), new PropertyMetadata(true));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool IncludeDate
    {
        get => (bool)GetValue(IncludeDateProperty);
        set => SetValue(IncludeDateProperty, value);
    }

    public TimestampPicker()
    {
        InitializeComponent();
        var values = Enumerable.Range(0, 60).Select(n => n.ToString("D2", CultureInfo.InvariantCulture)).ToArray();
        Hour.ItemsSource = values[..24];
        Minute.ItemsSource = values;
        Second.ItemsSource = values;
        DataContextChanged += (_, _) => PickerPopup.IsOpen = false;
        Unloaded += (_, _) => PickerPopup.IsOpen = false;
    }

    private void Editor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.SystemKey == Key.Down && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            e.Handled = true;
            OpenPicker();
        }
    }

    private void Open_Click(object sender, RoutedEventArgs e) => OpenPicker();

    private void OpenPicker()
    {
        PrepareSelection(DateTime.Now);
        PickerPopup.IsOpen = true;
    }

    internal void PrepareSelection(DateTime now)
    {
        var parsed = TimestampParser.TryParseInput(Text, out var original);
        var time = parsed ? original.TimeOfDay : now.TimeOfDay;
        Date.Visibility = IncludeDate ? Visibility.Visible : Visibility.Collapsed;
        Date.SelectedDate = parsed && !original.IsTimeOnly ? original.Value.Date : now.Date;
        Hour.SelectedIndex = time.Hours;
        Minute.SelectedIndex = time.Minutes;
        Second.SelectedIndex = time.Seconds;
    }

    private void Popup_Opened(object sender, EventArgs e) => Hour.Focus();

    private void Popup_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ClosePicker();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => ClosePicker();

    private void Set_Click(object sender, RoutedEventArgs e)
    {
        if (IncludeDate && Date.SelectedDate == null)
        {
            Date.Focus();
            return;
        }

        var time = new TimeSpan(Hour.SelectedIndex, Minute.SelectedIndex, Second.SelectedIndex);
        SetCurrentValue(TextProperty, TimestampText.Edit(Text, IncludeDate ? Date.SelectedDate : null, time));
        ClosePicker();
    }

    private void ClosePicker()
    {
        PickerPopup.IsOpen = false;
        Editor.Focus();
    }
}
