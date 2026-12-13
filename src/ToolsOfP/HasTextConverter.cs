using System.Globalization;
using System.Windows.Data;

namespace ToolsOfP;

/// <summary>True when the value is a non-empty string (shows a group box's info icon only when it has text).</summary>
public sealed class HasTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is string s && s.Length > 0;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
