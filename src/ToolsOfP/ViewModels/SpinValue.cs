namespace ToolsOfP.ViewModels;

/// <summary>
/// A number box with -/+ steps (ergo, HP). It shows the live game value until the user types or steps; the number
/// only reaches the game on Enter, Set, or a click elsewhere (JeanSansTerre).
/// </summary>
public sealed class SpinValue : ViewModelBase
{
    private readonly Func<int> _step;
    private readonly Action<long> _apply;
    private readonly long _min, _max;
    private string _edit = "";

    public SpinValue(Func<int> step, Action<long> apply, long min, long max, Func<bool> canApply)
    {
        _step = step; _apply = apply; _min = min; _max = max;
        UpCommand = new RelayCommand(() => Step(+1));
        DownCommand = new RelayCommand(() => Step(-1));
        SetCommand = new RelayCommand(Apply, canApply);
    }

    public string Edit { get => _edit; set => Set(ref _edit, value); }
    public bool Editing { get; set; }
    public RelayCommand UpCommand { get; }
    public RelayCommand DownCommand { get; }
    public RelayCommand SetCommand { get; }

    private long Current() => long.TryParse(new string(Edit.Where(char.IsDigit).ToArray()), out var v) ? v : 0;

    public void Step(int sign)
    {
        Editing = true;
        Edit = Math.Clamp(Current() + sign * (long)_step(), _min, _max).ToString();
    }

    /// <summary>Sends the number to the game (if it can take it) and goes back to showing the live value.</summary>
    public void Apply()
    {
        if (Editing && SetCommand.CanExecute(null) && Edit.Any(char.IsDigit)) _apply(Math.Clamp(Current(), _min, _max));
        Editing = false;
    }

    public void Cancel() => Editing = false;

    /// <summary>Shows the live value unless the user is editing.</summary>
    public void Show(long? live)
    {
        if (!Editing) Edit = live?.ToString() ?? "";
    }
}
