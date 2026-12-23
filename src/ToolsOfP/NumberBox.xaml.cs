using System.Windows;
using System.Windows.Controls;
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

    public NumberBox() => InitializeComponent();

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
