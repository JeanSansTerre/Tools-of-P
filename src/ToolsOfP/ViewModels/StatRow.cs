using ToolsOfP.Game;

namespace ToolsOfP.ViewModels;

/// <summary>One level-up stat (Character tab). Steps change the stat in the game right away, like Hunter's Practice Tool.</summary>
public sealed class StatRow(string name, FirstStat stat) : ViewModelBase
{
    private string _box = "";
    public string Name { get; } = name;
    public FirstStat Stat { get; } = stat;
    public string Box { get => _box; set => Set(ref _box, value); }
    public bool Editing { get; set; }
    public int Value { get; set; } = -1;
    public DateTime LastStep { get; set; }
}
