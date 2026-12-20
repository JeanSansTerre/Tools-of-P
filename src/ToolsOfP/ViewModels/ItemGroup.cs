using System.Windows.Input;
using ToolsOfP.Game;

namespace ToolsOfP.ViewModels;

/// <summary>Items tab: categories on the left, the items of the selected category on the right.</summary>
public sealed class ItemGroup : ViewModelBase
{
    private IReadOnlyList<GameConnection.Item> _all = Array.Empty<GameConnection.Item>();
    private IReadOnlyList<string> _categories = Array.Empty<string>();
    private string? _category;
    private IReadOnlyList<GameConnection.Item> _items = Array.Empty<GameConnection.Item>();
    private GameConnection.Item? _selected;
    private string _filter = "";
    private int _count = 1;

    public IReadOnlyList<string> Categories { get => _categories; private set => Set(ref _categories, value); }
    public string? Category { get => _category; set { if (Set(ref _category, value)) Refresh(); } }
    public string Filter { get => _filter; set { if (Set(ref _filter, value)) Refresh(); } }
    public IReadOnlyList<GameConnection.Item> Items { get => _items; private set => Set(ref _items, value); }
    public GameConnection.Item? Selected
    {
        get => _selected;
        set { if (Set(ref _selected, value)) {
                CommandManager.InvalidateRequerySuggested();
                OnPropertyChanged(nameof(ShowUpgrade)); OnPropertyChanged(nameof(ShowCrank)); OnPropertyChanged(nameof(UpgradeLevels)); 
                if (value is not null && Upgrade > value.MaxLevel) Upgrade = value.MaxLevel;
                _choices = UpgradeLevels.Select(l => new LevelChoice(l, value?.Category == "Legion Arms" && l < Roman.Length ? Roman[l] : l.ToString())).ToList();
                OnPropertyChanged(nameof(UpgradeChoices)); OnPropertyChanged(nameof(UpgradeChoice));

            } }
    }
    public int Count { get => _count; set => Set(ref _count, Math.Clamp(value, 1, 9999)); }

    /// <summary>Upgrade level and cranking for weapons (JeanSansTerre).</summary>
    public IReadOnlyList<int> UpgradeLevels => Enumerable.Range(0, (Selected?.MaxLevel ?? 10) + 1).ToList();
    private static readonly string[] Roman = { "-", "I", "II", "III", "IV", "V" };
    /// <summary>Level choices as shown: legion arms go - / I / II / III (JeanSansTerre), the rest are numbers.</summary>
    public IReadOnlyList<LevelChoice> UpgradeChoices => _choices;
    private IReadOnlyList<LevelChoice> _choices = Enumerable.Range(0, 11).Select(l => new LevelChoice(l, l.ToString())).ToList();
    /// <summary>The selected entry of UpgradeChoices. A null from the list being swapped is ignored (it drew a red error box).</summary>
    public LevelChoice? UpgradeChoice
    {
        get => _choices.FirstOrDefault(c => c.Value == Upgrade);
        set { if (value is not null) Upgrade = value.Value; }
    }
    public sealed record LevelChoice(int Value, string Label) { public override string ToString() => Label; }
    private int _upgrade;
    public int Upgrade { get => _upgrade; set { if (Set(ref _upgrade, value)) OnPropertyChanged(nameof(UpgradeChoice)); } }
    public IReadOnlyList<string> Cranks { get; } = new[] { "None", "Motivity", "Technique", "Advance" };
    private int _crank;
    public int Crank { get => _crank; set => Set(ref _crank, value); }
    public bool ShowUpgrade => Selected?.CanUpgrade == true;
    public bool ShowCrank => Selected?.CanCrank == true;

    private void Refresh() =>
        Items = _all.Where(i => Filter.Length > 0
                ? i.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase) || i.CodeName.Contains(Filter, StringComparison.OrdinalIgnoreCase)
                : i.Category == Category).ToList();

    public void Load(IReadOnlyList<GameConnection.Item> items)
    {
        _all = items;
        Categories = items.Select(i => i.Category).Distinct().ToList();
        var keep = Category is not null && Categories.Contains(Category) ? Category : Categories.FirstOrDefault();
        _category = null;
        Category = keep;
    }
}
