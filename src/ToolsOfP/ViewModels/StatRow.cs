using ToolsOfP.Game;

namespace ToolsOfP.ViewModels;

/// <summary>One level-up stat (Character tab). Steps only change the box; the game gets one change once the steps
/// stop for half a second (JeanSansTerre: one update, not one per step).</summary>
public sealed class StatRow(string name, FirstStat stat) : ViewModelBase
{
    private string _box = "";
    public string Name { get; } = name;
    public FirstStat Stat { get; } = stat;
    public string Box { get => _box; set => Set(ref _box, value); }
    public bool Editing { get; set; }
    public int Value { get; set; } = -1;
    /// <summary>Starting class value: the box doesn't go below it.</summary>
    public int Min { get; set; } = 1;
    public DateTime LastStep { get; set; }

    private System.Windows.Threading.DispatcherTimer? _settle;

    /// <summary>Runs <paramref name="apply"/> once no step has happened for 500 ms.</summary>
    public void Debounce(Action apply)
    {
        _settle ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _settle.Stop();
        _settle.Tick -= OnTick;
        _pending = apply;
        _settle.Tick += OnTick;
        _settle.Start();
    }

    public bool Pending => _pending is not null;
    private Action? _pending;

    private void OnTick(object? sender, EventArgs e)
    {
        _settle!.Stop();
        var a = _pending;
        _pending = null;
        a?.Invoke();
    }
}
