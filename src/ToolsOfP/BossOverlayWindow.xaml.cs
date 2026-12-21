using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ToolsOfP.Settings;
using ToolsOfP.ViewModels;

namespace ToolsOfP;

/// <summary>
/// The boss overlay: a see-through window above the game (borderless or windowed mode; exclusive full screen
/// draws over every other window). It never takes focus from the game; drag it with the left mouse button,
/// unless Click-through is on.
/// </summary>
public partial class BossOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private readonly BossOverlayViewModel _vm;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _topmost = new() { Interval = TimeSpan.FromSeconds(2) };
    private IntPtr _hwnd;

    public BossOverlayWindow(BossOverlayViewModel vm, AppSettings settings)
    {
        InitializeComponent();
        _vm = vm;
        _settings = settings;
        DataContext = vm;
        if (settings.BossOverlayLeft is { } l && settings.BossOverlayTop is { } t
            && l >= SystemParameters.VirtualScreenLeft && t >= SystemParameters.VirtualScreenTop
            && l < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 50
            && t < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = l;
            Top = t;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = SystemParameters.WorkArea.Left + 40;
            Top = SystemParameters.WorkArea.Top + 120;
        }
        vm.PropertyChanged += Vm_PropertyChanged;
        // The game can push itself above other topmost windows when it takes focus: put the overlay back on top.
        _topmost.Tick += (_, _) => { if (_hwnd != IntPtr.Zero && IsVisible) SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); };
        _topmost.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        ApplyExStyle();
    }

    private void ApplyExStyle()
    {
        if (_hwnd == IntPtr.Zero) return;
        var style = (long)GetWindowLongPtr(_hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        style = _vm.ClickThrough ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT;
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(style));
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BossOverlayViewModel.ClickThrough)) ApplyExStyle();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch (InvalidOperationException) { }
        _settings.BossOverlayLeft = Left;
        _settings.BossOverlayTop = Top;
        _settings.Save();
    }

    protected override void OnClosed(EventArgs e)
    {
        _topmost.Stop();
        _vm.PropertyChanged -= Vm_PropertyChanged;
        base.OnClosed(e);
    }
}
