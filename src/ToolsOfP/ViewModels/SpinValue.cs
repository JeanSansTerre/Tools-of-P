namespace ToolsOfP.ViewModels;

/// <summary>
/// A number box with ▲▼ steps (ergo, HP), Hunter's Practice Tool style: a step changes the game value right away;
/// a typed number is applied on Enter or a click elsewhere. Shows the live value otherwise.
/// </summary>
public sealed class SpinValue : ViewModelBase
{
    private readonly Func<int> _step;
    private readonly Action<long> _apply;
    private readonly long _min;
    private readonly Func<long> _max;
    private string _edit = "";

    public SpinValue(Func<int> step, Action<long> apply, long min, Func<long> max, Func<bool> canApply)
    {
        _step = step; _apply = apply; _min = min; _max = max;
        UpCommand = new RelayCommand(() => Step(+1));
        DownCommand = new RelayCommand(() => Step(-1));
        SetCommand = new RelayCommand(Apply, canApply);
        _settle.Tick += Settled;
    }

    public string Edit { get => _edit; set => Set(ref _edit, value); }
    public bool Editing { get; set; }
    public RelayCommand UpCommand { get; }
    public RelayCommand DownCommand { get; }
    public RelayCommand SetCommand { get; }

    private long Current() => long.TryParse(new string(Edit.Where(char.IsDigit).ToArray()), out var v) ? v : 0;

    private DateTime _lastStep;

    private readonly System.Windows.Threading.DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private long _pending;

    /// <summary>One step (x10 with Shift). The game gets the number once you stop clicking or scrolling (0.5 s),
    /// not at every step (JeanSansTerre).</summary>
    public void Step(int sign)
    {
        if (!SetCommand.CanExecute(null)) return;
        var v = Math.Clamp(Current() + sign * (long)_step(), _min, Math.Max(_min, _max()));
        Edit = v.ToString();
        Editing = false;
        _lastStep = DateTime.UtcNow;
        _pending = v;
        _settle.Stop();
        _settle.Start();
    }

    private void Settled(object? sender, EventArgs e)
    {
        _settle.Stop();
        _lastStep = DateTime.UtcNow;
        _apply(_pending);
    }

    /// <summary>Sends the number to the game (if it can take it) and goes back to showing the live value.</summary>
    public void Apply()
    {
        if (Editing && SetCommand.CanExecute(null) && Edit.Any(char.IsDigit)) _apply(Math.Clamp(Current(), _min, Math.Max(_min, _max())));
        Editing = false;
    }

    public void Cancel() => Editing = false;

    /// <summary>Shows the live value unless the user is editing.</summary>
    public void Show(long? live)
    {
        // Right after a step the game value may still be the old one: keep showing the stepped number for a moment.
        if (!Editing && DateTime.UtcNow - _lastStep > TimeSpan.FromMilliseconds(800)) Edit = live?.ToString() ?? "";
    }
}
