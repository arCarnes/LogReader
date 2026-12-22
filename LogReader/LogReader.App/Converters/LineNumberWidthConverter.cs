namespace LogReader.App.Converters;

using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

public sealed class LineNumberWidthConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 3 || values[0] is not int totalLines ||
            values[1] is not FontFamily fontFamily || values[2] is not double fontSize || fontSize <= 0)
            return 45d;

        var digits = Math.Max(1, totalLines).ToString(CultureInfo.InvariantCulture).Length;
        var typeface = new Typeface(fontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var width = 0d;
        for (var digit = '0'; digit <= '9'; digit++)
        {
            var text = new FormattedText(new string(digit, digits), CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, typeface, fontSize, Brushes.Black, 1.0);
            width = Math.Max(width, text.WidthIncludingTrailingWhitespace);
        }

        return Math.Max(45, Math.Ceiling(width) + 2);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
