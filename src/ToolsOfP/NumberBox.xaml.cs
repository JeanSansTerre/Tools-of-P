using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace ToolsOfP;

/// <summary>A number with arrows (speeds, item count): arrows and the mouse wheel change it by Step, or by BigStep with Shift.
/// The bound property keeps it within its limits.</summary>
public partial class NumberBox : UserControl
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(int), typeof(NumberBox),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public int Value { get => (int)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public int Step { get; set; } = 1;
    public int BigStep { get; set; } = 10;

    private bool _percent;
    /// <summary>The value is a percentage, shown as a multiplier: 200 is shown and typed as 2.</summary>
    public bool Percent { get => _percent; set { _percent = value; Box.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget(); } }

    public NumberBox()
    {
        InitializeComponent();
        Box.SetBinding(TextBox.TextProperty, new Binding(nameof(Value))
        {
            Source = this, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus, Converter = new BoxText(this),
        });
    }

    /// <summary>150 -> "1.5".</summary>
    public static string Times(int percent) => (percent / 100m).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>What was typed, or null when it isn't a number. Multipliers take a point or a comma.</summary>
    public static int? Parse(string text, bool percent)
    {
        text = text.Trim();
        if (!percent) return int.TryParse(text, out var whole) ? whole : null;
        return decimal.TryParse(text.TrimEnd('x').Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var times)
               && Math.Abs(times) < 10_000 ? (int)Math.Round(times * 100) : null;
    }

    private sealed class BoxText(NumberBox owner) : IValueConverter
    {
        public object Convert(object value, Type type, object? parameter, CultureInfo culture) =>
            owner.Percent ? Times((int)value) : ((int)value).ToString();
        public object ConvertBack(object value, Type type, object? parameter, CultureInfo culture) =>
            Parse((string)value, owner.Percent) is { } v ? v : DependencyProperty.UnsetValue;
    }

    private void Change(int sign) => SetCurrentValue(ValueProperty, Value + sign * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? BigStep : Step));

    private void Up(object sender, RoutedEventArgs e) => Change(+1);
    private void Down(object sender, RoutedEventArgs e) => Change(-1);
    private void Wheel(object sender, MouseWheelEventArgs e) { Change(Math.Sign(e.Delta)); e.Handled = true; }

    private void Box_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter: Box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource(); e.Handled = true; break;
            case Key.Up: Change(+1); e.Handled = true; break;
            case Key.Down: Change(-1); e.Handled = true; break;
        }
    }
}
