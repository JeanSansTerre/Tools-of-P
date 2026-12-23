using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ToolsOfP.Game;
using ToolsOfP.Native;
using ToolsOfP.ViewModels;

namespace ToolsOfP;

/// <summary>
/// Draws the debug views: a see-through window exactly over the game's picture that never takes the mouse or the focus
/// (borderless or windowed mode; exclusive full screen draws over every other window).
///
/// A background thread reads the game and prepares each picture. The window asks for one right before each screen refresh
/// and waits a few milliseconds for it, so what it shows is as fresh as possible and a slow read never freezes the tool.
/// </summary>
public sealed class DebugOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOACTIVATE = 0x10;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    private readonly DebugViewsViewModel _vm;
    private readonly Picture _picture = new();
    private readonly DispatcherTimer _follow = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly AutoResetEvent _wanted = new(false), _ready = new(false);
    private const int WaitMs = 6;           // for a fresh picture, per screen refresh
    private TimeSpan _refresh;
    private readonly Pen[] _pens = new Pen[Enum.GetValues<DebugInk>().Length];
    private readonly Brush[] _brushes = new Brush[Enum.GetValues<DebugInk>().Length];
    private Thread? _reader;
    private volatile bool _running;
    private volatile Drawing? _latest;
    private Drawing? _shown;
    private volatile int _width, _height;   // of the game's picture, in pixels
    private double _dip = 1;                // device-independent units per pixel (only read by the reader thread)
    private IntPtr _hwnd, _game;
    private int _gamePid, _ticks;

    public DebugOverlayWindow(DebugViewsViewModel vm)
    {
        _vm = vm;
        Title = "Tools of P debug views";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;
        Focusable = false;
        Left = Top = -10_000; // until it's put over the game
        Width = Height = 100;
        Content = _picture;
        foreach (var ink in Enum.GetValues<DebugInk>()) { var b = new SolidColorBrush(DebugViewsViewModel.ColorOf(ink)); b.Freeze(); _brushes[(int)ink] = b; }
        MakePens();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DebugViewsViewModel.Thickness)) MakePens(); };
        _follow.Tick += (_, _) => FollowGame();
    }

    private void MakePens()
    {
        foreach (var ink in Enum.GetValues<DebugInk>())
        {
            var strong = ink == DebugInk.Attack;
            var pen = new Pen(_brushes[(int)ink], _vm.Thickness * (strong ? 1.25 : ink is DebugInk.Body or DebugInk.Inactive ? 0.75 : 1));
            pen.Freeze();
            _pens[(int)ink] = pen;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr((long)GetWindowLongPtr(_hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT));
    }

    /// <summary>Starts or stops drawing.</summary>
    public void Run(bool on)
    {
        if (on == _running) return;
        _running = on;
        if (on)
        {
            Show();
            FollowGame();
            _follow.Start();
            CompositionTarget.Rendering += OnRendering;
            timeBeginPeriod(1); // waits of 1 ms instead of 15
            _reader = new Thread(ReadLoop) { IsBackground = true, Name = "Debug views" };
            _reader.Start();
        }
        else
        {
            CompositionTarget.Rendering -= OnRendering;
            _follow.Stop();
            _wanted.Set();
            _reader?.Join(500);
            timeEndPeriod(1);
            _latest = _shown = null;
            _picture.Set(null);
            Hide();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Run(false);
        base.OnClosed(e);
    }

    // ---------- Staying over the game ----------

    private void FollowGame()
    {
        var pid = _vm.GameProcessId;
        if (pid != _gamePid || _game == IntPtr.Zero)
        {
            _gamePid = pid;
            _game = IntPtr.Zero;
            if (pid != 0) try { using var p = Process.GetProcessById(pid); _game = p.MainWindowHandle; } catch { }
        }
        var origin = new POINT();
        var rect = new RECT();
        var front = NativeMethods.GetForegroundWindow();
        NativeMethods.GetWindowThreadProcessId(front, out var frontPid);
        // Only over the game itself: not over a browser after Alt+Tab. The tool's own window may be in front.
        var visible = _game != IntPtr.Zero && !IsIconic(_game) && (frontPid == (uint)pid || frontPid == (uint)Environment.ProcessId)
                      && GetClientRect(_game, out rect) && rect.Right >= 100 && rect.Bottom >= 100 && ClientToScreen(_game, ref origin);
        if (!visible)
        {
            if (_game != IntPtr.Zero && !GetClientRect(_game, out _)) _game = IntPtr.Zero; // that window is gone
            _width = _height = 0;
            return;
        }
        var moved = _width != rect.Right || _height != rect.Bottom || _x != origin.X || _y != origin.Y;
        (_x, _y) = (origin.X, origin.Y);
        // The game can push itself above other topmost windows when it takes focus: back on top every 2 s.
        if (moved || _ticks++ % 8 == 0) SetWindowPos(_hwnd, HWND_TOPMOST, _x, _y, rect.Right, rect.Bottom, SWP_NOACTIVATE);
        // Read after the move: another screen can have another scale.
        Volatile.Write(ref _dip, HwndSource.FromHwnd(_hwnd)?.CompositionTarget?.TransformFromDevice.M11 ?? 1);
        (_width, _height) = (rect.Right, rect.Bottom);
    }
    private int _x = int.MinValue, _y;

    // ---------- Drawing ----------

    private void ReadLoop()
    {
        while (_running)
        {
            if (_vm.DrawsInGame) Thread.Sleep(1); else _wanted.WaitOne(100); // else at the game's own pace, see DebugScene.WaitForFrame
            if (!_running) return;
            try { _latest = Prepare(); }
            catch (Exception ex) { Debug.WriteLine(ex); _latest = Nothing; Thread.Sleep(200); }
            _ready.Set();
        }
    }

    private static readonly Drawing Nothing = MakeNothing();
    private static Drawing MakeNothing() { var d = new DrawingGroup(); d.Freeze(); return d; }

    private static readonly Typeface Font = new("Segoe UI");

    private Drawing Prepare()
    {
        int w = _width, h = _height;
        // The size doesn't matter to lines the game draws, which stay while another window is in front.
        var frame = w == 0 && !_vm.DrawsInGame ? null : _vm.Read(Math.Max(w, 100), Math.Max(h, 100));
        if (w == 0) return Nothing;
        if (frame is null || frame.IsEmpty) return Nothing;
        var dip = Volatile.Read(ref _dip);
        Point At(System.Numerics.Vector2 v) => new(v.X * dip, v.Y * dip);
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            for (var ink = frame.Lines.Length - 1; ink >= 0; ink--) // hitboxes last, on top
            {
                if (frame.Lines[ink].Count == 0) continue;
                var geometry = new StreamGeometry();
                using (var g = geometry.Open())
                {
                    var last = new System.Numerics.Vector2(float.NaN);
                    foreach (var (a, b) in frame.Lines[ink])
                    {
                        if (a != last) g.BeginFigure(At(a), false, false); // arcs come as chains
                        g.LineTo(At(b), true, false);
                        last = b;
                    }
                }
                geometry.Freeze();
                dc.DrawGeometry(null, _pens[ink], geometry);
            }
            foreach (var l in frame.Labels)
                dc.DrawText(new FormattedText(l.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Font, 12, _brushes[(int)l.Ink], 1 / dip), At(l.At));
        }
        group.Freeze();
        return group;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (e is RenderingEventArgs r) { if (r.RenderingTime == _refresh) return; _refresh = r.RenderingTime; } // raised twice for one refresh
        _ready.Reset();
        _wanted.Set();
        if (_width != 0 && !_vm.DrawsInGame) _ready.WaitOne(WaitMs);
        var d = _latest;
        if (d is null || ReferenceEquals(d, _shown)) return;
        _shown = d;
        _picture.Set(d);
    }

    private sealed class Picture : FrameworkElement
    {
        private Drawing? _drawing;
        public Picture() { IsHitTestVisible = false; }
        public void Set(Drawing? d) { _drawing = d; InvalidateVisual(); }
        protected override void OnRender(DrawingContext dc) { if (_drawing is not null) dc.DrawDrawing(_drawing); }
    }
}
