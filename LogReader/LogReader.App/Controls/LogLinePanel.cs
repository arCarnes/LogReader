namespace LogReader.App.Controls;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;

/// <summary>Keeps one recycled row template and adds a clipped text presenter only for eligible rows.</summary>
public sealed class LogLinePanel : StackPanel
{
    public static readonly DependencyProperty LineTextProperty = DependencyProperty.Register(nameof(LineText), typeof(string),
        typeof(LogLinePanel), new PropertyMetadata(string.Empty,
            static (owner, _) => ((LogLinePanel)owner).UpdateTextPresenter()));

    public string LineText
    {
        get => (string)GetValue(LineTextProperty);
        set => SetValue(LineTextProperty, value);
    }

    private LongLogLineText? _longText;

    protected override void OnVisualChildrenChanged(DependencyObject visualAdded, DependencyObject visualRemoved)
    {
        base.OnVisualChildrenChanged(visualAdded, visualRemoved);
        if (visualAdded is TextBlock && Children.Count == 1)
            UpdateTextPresenter();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == TextElement.FontFamilyProperty || e.Property == FlowDirectionProperty)
            UpdateTextPresenter();
    }

    private void UpdateTextPresenter()
    {
        if (Children.Count == 0 || Children[0] is not TextBlock standard)
            return;

        if (LineText is not { } text || FlowDirection != FlowDirection.LeftToRight ||
            !string.Equals(TextElement.GetFontFamily(this).Source, "Consolas", StringComparison.OrdinalIgnoreCase) ||
            !LongLogLineText.CanSegment(text))
        {
            if (_longText != null)
            {
                Children.Remove(_longText);
                _longText = null;
                standard.Visibility = Visibility.Visible;
            }

            return;
        }

        if (_longText == null)
        {
            var presenter = new LongLogLineText { Text = text };
            presenter.SetBinding(Control.ForegroundProperty, new Binding(nameof(TextBlock.Foreground)) { Source = standard });
            _longText = presenter;
            standard.Visibility = Visibility.Collapsed;
            Children.Add(presenter);
        }
        else
        {
            _longText.Text = text;
        }
    }
}
