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
