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
            OnPropertyChanged();
            _settings.Save();
            Apply();
        }
    }

    public void Load(IReadOnlyList<GameConnection.Item> items)
    {
        Weapons = items.Where(i => i.IsWeapon).ToList();
        OnPropertyChanged(nameof(Selected));
        Apply();
    }

    private void Apply() =>
        _game.NewGameWeapon = IsOn ? Selected?.CodeName : null;
}
