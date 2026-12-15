using System.Windows.Input;
using System.ComponentModel;
using System.Windows;
using ToolsOfP.ViewModels;

namespace ToolsOfP;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;
        PreviewMouseDown += Window_PreviewMouseDown;

        var s = _vm.Settings;
        if (s.WindowLeft is { } l && s.WindowTop is { } t
            && l >= SystemParameters.VirtualScreenLeft && t >= SystemParameters.VirtualScreenTop
            && l < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 50
            && t < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = l;
            Top = t;
        }
        if (s.WindowWidth is { } w && w >= MinWidth) Width = Math.Min(w, SystemParameters.VirtualScreenWidth);
        if (s.WindowHeight is { } h && h >= MinHeight) Height = Math.Min(h, SystemParameters.VirtualScreenHeight);
    }

    // Own title bar buttons (WindowChrome).
    // ---------- Ergo box: typing pauses the live value, Enter sets it, wheel / arrows step ----------

    private void ErgoBox_GotFocus(object sender, KeyboardFocusChangedEventArgs e) { }

    // WPF keeps a text box focused when you click on empty space; drop the focus so the ergo box applies.
    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        // A number stepped with -/+ (box not focused): any click other than -/+ applies it, the box itself included.
        if (!ErgoBox.IsKeyboardFocusWithin)
        {
            if (_vm.ErgoEditing && src is not null && !IsInside(src, ErgoDown) && !IsInside(src, ErgoUp))
            {
                if (_vm.SetErgoCommand.CanExecute(null)) _vm.SetErgoCommand.Execute(null);
                _vm.ErgoEditing = false;
            }
            return;
        }
        if (e.OriginalSource is DependencyObject d && IsInside(d, ErgoBox)) return;
        Keyboard.ClearFocus();
    }

    private static bool IsInside(DependencyObject d, DependencyObject parent)
    {
        for (var x = d; x is not null; x = x is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                 ? System.Windows.Media.VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x == parent) return true;
        return false;
    }

    // Clicking away applies a typed or stepped number (JeanSansTerre). The -/+ and Set buttons don't take focus.
    private void ErgoBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_vm.ErgoEditing && _vm.SetErgoCommand.CanExecute(null)) _vm.SetErgoCommand.Execute(null);
        _vm.ErgoEditing = false;
    }

    private void ErgoBox_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                if (_vm.SetErgoCommand.CanExecute(null)) _vm.SetErgoCommand.Execute(null);
                _vm.ErgoEditing = false;
                e.Handled = true;
                break;
            case Key.Escape:
                _vm.ErgoEditing = false;
                e.Handled = true;
                break;
            case Key.Up:
                _vm.StepErgoBox(+1);
                e.Handled = true;
                break;
            case Key.Down:
                _vm.StepErgoBox(-1);
                e.Handled = true;
                break;
            case Key.Tab or Key.Left or Key.Right or Key.Home or Key.End:
                break;
            default:
                _vm.ErgoEditing = true;
                break;
        }
    }

    private void ErgoBox_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        _vm.StepErgoBox(e.Delta > 0 ? +1 : -1);
        e.Handled = true;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    // A maximized chrome-less window hangs a few pixels past the screen edges; pad it back in.
    private void Window_StateChanged(object? sender, EventArgs e) =>
        BorderThickness = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(1);

    protected override void OnClosing(CancelEventArgs e)
    {
        _vm.Settings.WindowLeft = Left;
        _vm.Settings.WindowTop = Top;
        if (WindowState == WindowState.Normal) { _vm.Settings.WindowWidth = Width; _vm.Settings.WindowHeight = Height; }
        _vm.Dispose();
        base.OnClosing(e);
    }
}
