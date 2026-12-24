using ToolsOfP.Game;
using ToolsOfP.Settings;

namespace ToolsOfP.ViewModels;

/// <summary>Cheats tab, New game: the weapon every new game gets. The choice is kept between sessions; the checkbox
/// isn't, like every cheat, so that a real run never gets a weapon by surprise.</summary>
public sealed class NewGameWeaponViewModel : ViewModelBase
{
    private readonly AppSettings _settings;
    private readonly GameConnection _game;
    private readonly Action<string> _say;
    private IReadOnlyList<GameConnection.Item> _weapons = Array.Empty<GameConnection.Item>();
    private IReadOnlyList<int> _levels = Array.Empty<int>();
    private bool _isOn;

    public NewGameWeaponViewModel(AppSettings settings, GameConnection game, Action<string> say)
    {
        (_settings, _game, _say) = (settings, game, say);
        Load(game.Items);
    }

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (!Set(ref _isOn, value)) return;
            Apply();
            _say(!value ? "New games: no weapon given." : Selected is { } w ? $"New games start with {w.Name}." : "New games: pick a weapon.");
        }
    }

    public IReadOnlyList<GameConnection.Item> Weapons { get => _weapons; private set => Set(ref _weapons, value); }

    public GameConnection.Item? Selected
    {
        get => _weapons.FirstOrDefault(w => w.CodeName == _settings.NewGameWeapon);
        set
        {
            if (value is null || value.CodeName == _settings.NewGameWeapon) return; // null: the list is being swapped
            _settings.NewGameWeapon = value.CodeName;
            Refresh();
            Save();
        }
    }

    /// <summary>Upgrade levels of the selected weapon (special weapons stop at +5).</summary>
    public IReadOnlyList<int> Levels { get => _levels; private set => Set(ref _levels, value); }

    public int? Level
    {
        get => Math.Clamp(_settings.NewGameWeaponLevel, 0, Selected?.MaxLevel ?? 10);
        set { if (value is not { } v || v == _settings.NewGameWeaponLevel) return; _settings.NewGameWeaponLevel = v; OnPropertyChanged(); Save(); }
    }

    public IReadOnlyList<string> Cranks { get; } = new[] { "None", "Motivity", "Technique", "Advance" };

    public int Crank
    {
        get => Math.Clamp(_settings.NewGameWeaponCrank, 0, 3);
        set { if (value < 0 || value == _settings.NewGameWeaponCrank) return; _settings.NewGameWeaponCrank = value; OnPropertyChanged(); Save(); }
    }

    public void Load(IReadOnlyList<GameConnection.Item> items)
    {
        Weapons = items.Where(i => i.IsWeapon).ToList();
        Refresh();
        Apply();
    }

    private void Refresh()
    {
        var max = Selected?.MaxLevel ?? 10;
        if (_levels.Count != max + 1) Levels = Enumerable.Range(0, max + 1).ToList();
        OnPropertyChanged(nameof(Selected));
        OnPropertyChanged(nameof(Level));
    }

    private void Save() { _settings.Save(); Apply(); }

    private void Apply() =>
        _game.NewGameWeapon = IsOn && Selected is { } w ? new GameConnection.NewGameGift(w.CodeName, Level ?? 0, Crank) : null;
}
