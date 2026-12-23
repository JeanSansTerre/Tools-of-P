using System.Windows.Input;
using ToolsOfP.Game;

namespace ToolsOfP.ViewModels;

/// <summary>One Warps sub-tab (Main, DLC...): chapters on the left, the warps of the selected chapter on the right.</summary>
public sealed class WarpGroup(string help) : ViewModelBase
{
    /// <summary>What the info icon under the lists says.</summary>
    public string Help { get; } = help;

    private IReadOnlyList<GameConnection.Warp> _all = Array.Empty<GameConnection.Warp>();
    private IReadOnlyList<string> _chapters = Array.Empty<string>();
    private string? _chapter;
    private IReadOnlyList<GameConnection.Warp> _items = Array.Empty<GameConnection.Warp>();
    private GameConnection.Warp? _selected;

    public IReadOnlyList<string> Chapters { get => _chapters; private set => Set(ref _chapters, value); }
    public string? Chapter
    {
        get => _chapter;
        set { if (Set(ref _chapter, value)) Items = _all.Where(w => w.Area == value).ToList(); }
    }
    public IReadOnlyList<GameConnection.Warp> Items { get => _items; private set => Set(ref _items, value); }
    public GameConnection.Warp? Selected
    {
        get => _selected;
        set { if (Set(ref _selected, value)) CommandManager.InvalidateRequerySuggested(); }
    }
    public bool IsEmpty => _all.Count == 0;

    public void Load(IReadOnlyList<GameConnection.Warp> warps)
    {
        _all = warps;
        Chapters = warps.Select(w => w.Area).Distinct().ToList();
        var keep = Chapter is not null && Chapters.Contains(Chapter) ? Chapter : Chapters.FirstOrDefault();
        _chapter = null;
        Chapter = keep;
        OnPropertyChanged(nameof(IsEmpty));
    }
}
