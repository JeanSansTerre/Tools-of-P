using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
        _vm.BossOverlay.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(BossOverlayViewModel.IsVisible)) SyncBossOverlay(); };
        _vm.DebugViews.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DebugViewsViewModel.IsDrawing)) SyncDebugOverlay(); };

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

    // ---------- Number boxes (ergo, HP), Hunter's Practice Tool style: arrows apply at once, typed numbers on Enter or click-away ----------

    private static SpinValue? SpinOf(object sender) => (sender as FrameworkElement)?.Tag as SpinValue;

    private TextBox[] SpinBoxes => new[] { ErgoBox, HpBox };

    private static int Big => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;

    private void SpinUp_Click(object sender, RoutedEventArgs e) => SpinOf(sender)?.Step(+Big);
    private void SpinDown_Click(object sender, RoutedEventArgs e) => SpinOf(sender)?.Step(-Big);

    private void SpinBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => SpinOf(sender)?.Apply();

    private void SpinBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (SpinOf(sender) is not { } spin) return;
        switch (e.Key)
        {
            case Key.Enter: spin.Apply(); Keyboard.ClearFocus(); e.Handled = true; break;
            case Key.Escape: spin.Cancel(); Keyboard.ClearFocus(); e.Handled = true; break;
            case Key.Up: spin.Step(+Big); e.Handled = true; break;
            case Key.Down: spin.Step(-Big); e.Handled = true; break;
            case Key.Tab or Key.Left or Key.Right or Key.Home or Key.End: break;
            default: spin.Editing = true; break;
        }
    }

    // The wheel only works once the box is clicked, so scrolling the page doesn't change anything.
    private void SpinBox_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not UIElement { IsKeyboardFocusWithin: true }) return;
        SpinOf(sender)?.Step(e.Delta > 0 ? +Big : -Big);
        e.Handled = true;
    }

    // WPF keeps a text box focused when you click on empty space: drop the focus so a typed number applies.
    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject src) return;
        foreach (var box in SpinBoxes)
            if (box.IsKeyboardFocusWithin && !IsInside(src, box)) Keyboard.ClearFocus();
    }

    // ---------- Stat boxes (Character tab), Hunter's Practice Tool style ----------

    private static StatRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as StatRow;
    private void WarpList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        var group = (sender as FrameworkElement)?.DataContext;
        if (_vm.WarpCommand.CanExecute(group)) _vm.WarpCommand.Execute(group);
    }

    private static int CountStep => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;
    private int SpeedStep => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;
    private void NoClipSpeedUp(object sender, RoutedEventArgs e) => _vm.NoClipSpeed += SpeedStep;
    private void NoClipSpeedDown(object sender, RoutedEventArgs e) => _vm.NoClipSpeed -= SpeedStep;
    private void NoClipSpeed_MouseWheel(object sender, MouseWheelEventArgs e) { _vm.NoClipSpeed += e.Delta > 0 ? SpeedStep : -SpeedStep; e.Handled = true; }

    private void FreecamSpeedUp(object sender, RoutedEventArgs e) => _vm.FreecamSpeed += SpeedStep;
    private void FreecamSpeedDown(object sender, RoutedEventArgs e) => _vm.FreecamSpeed -= SpeedStep;
    private void FreecamSpeed_MouseWheel(object sender, MouseWheelEventArgs e) { _vm.FreecamSpeed += e.Delta > 0 ? SpeedStep : -SpeedStep; e.Handled = true; }

    private int GameSpeedStep => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 50 : 10;
    private void GameSpeedUp(object sender, RoutedEventArgs e) => _vm.GameSpeed += GameSpeedStep;
    private void GameSpeedDown(object sender, RoutedEventArgs e) => _vm.GameSpeed -= GameSpeedStep;
    private void GameSpeed_MouseWheel(object sender, MouseWheelEventArgs e) { _vm.GameSpeed += e.Delta > 0 ? GameSpeedStep : -GameSpeedStep; e.Handled = true; }
    private void CharacterSpeedUp(object sender, RoutedEventArgs e) => _vm.CharacterSpeed += GameSpeedStep;
    private void CharacterSpeedDown(object sender, RoutedEventArgs e) => _vm.CharacterSpeed -= GameSpeedStep;
    private void CharacterSpeed_MouseWheel(object sender, MouseWheelEventArgs e) { _vm.CharacterSpeed += e.Delta > 0 ? GameSpeedStep : -GameSpeedStep; e.Handled = true; }

    private void ItemCountUp(object sender, RoutedEventArgs e) => _vm.ItemList.Count += CountStep;
    private void ItemCountDown(object sender, RoutedEventArgs e) => _vm.ItemList.Count -= CountStep;
    private void ItemCount_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        _vm.ItemList.Count += Math.Sign(e.Delta) * CountStep;
        e.Handled = true;
    }

    private void ClearItemSearch(object sender, RoutedEventArgs e) => _vm.ItemList.Filter = "";
    private void ItemSearch_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) _vm.ItemList.Filter = ""; }

    private void ItemList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.GiveItemCommand.CanExecute(null)) _vm.GiveItemCommand.Execute(null);
    }

    private void CustomWarp_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.WarpCustomCommand.CanExecute(null)) _vm.WarpCustomCommand.Execute(null);
    }

    private void Stat_Up(object sender, RoutedEventArgs e) { if (RowOf(sender) is { } r) _vm.StepStat(r, +1); }
    private void Stat_Down(object sender, RoutedEventArgs e) { if (RowOf(sender) is { } r) _vm.StepStat(r, -1); }
    // The wheel only changes a stat once its box is clicked, so scrolling the page doesn't level you up.
    private void Stat_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not UIElement { IsKeyboardFocusWithin: true } || RowOf(sender) is not { } r) return;
        _vm.StepStat(r, e.Delta > 0 ? +1 : -1);
        e.Handled = true;
    }
    private void Stat_GotFocus(object sender, RoutedEventArgs e) { if (RowOf(sender) is { } r) r.Editing = true; }
    private void Stat_LostFocus(object sender, RoutedEventArgs e) { if (RowOf(sender) is { } r) r.Editing = false; }
    private void Stat_KeyDown(object sender, KeyEventArgs e)
    {
        if (RowOf(sender) is not { } r) return;
        if (e.Key == Key.Enter) { _vm.ApplyStatBox(r); Keyboard.ClearFocus(); e.Handled = true; }
        else if (e.Key == Key.Escape) { r.Editing = false; Keyboard.ClearFocus(); e.Handled = true; }
        else if (e.Key == Key.Up) { _vm.StepStat(r, +1); e.Handled = true; }
        else if (e.Key == Key.Down) { _vm.StepStat(r, -1); e.Handled = true; }
    }

    private static bool IsInside(DependencyObject d, DependencyObject parent)
    {
        for (var x = d; x is not null; x = x is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                 ? System.Windows.Media.VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x == parent) return true;
        return false;
    }

    // ---------- Boss overlay (Bosses tab) ----------

    private BossOverlayWindow? _overlay;

    private DebugOverlayWindow? _debugOverlay;

    private void SyncDebugOverlay()
    {
        if (_vm.DebugViews.IsDrawing) _debugOverlay ??= new DebugOverlayWindow(_vm.DebugViews);
        _debugOverlay?.Run(_vm.DebugViews.IsDrawing);
    }

    private void SyncBossOverlay()
    {
        if (_vm.BossOverlay.IsVisible)
        {
            _overlay ??= new BossOverlayWindow(_vm.BossOverlay, _vm.Settings);
            _overlay.Show();
        }
        else _overlay?.Hide();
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
        _overlay?.Close();
        _debugOverlay?.Close();
        _vm.Dispose();
        base.OnClosing(e);
    }
}
