using System.Windows.Media;
using ToolsOfP.Game;
using ToolsOfP.Settings;

namespace ToolsOfP.ViewModels;

/// <summary>One checkbox of the Debug tab.</summary>
public sealed class DebugToggle(string id, string name, string tip, Func<bool> get, Action<bool> set) : ViewModelBase
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Tip { get; } = tip;
    public bool IsOn { get => get(); set { if (get() == value) return; set(value); OnPropertyChanged(); } }
    public void Refresh() => OnPropertyChanged(nameof(IsOn));
}

/// <summary>A colour of the overlay and what it means.</summary>
public sealed record DebugLegend(string Text, Brush Color);

/// <summary>The Debug tab: what the overlay draws over the game, and what the game stops drawing.</summary>
public sealed class DebugViewsViewModel : ViewModelBase
{
    private readonly AppSettings _s;
    private readonly GameConnection _game;
    private volatile int _layers;

    public DebugViewsViewModel(AppSettings settings, GameConnection game, Action<string> say)
    {
        _s = settings;
        _game = game;
        DebugToggle Layer(DebugLayers l, string name, string tip) => new("Debug." + l, name, tip,
            () => Layers.HasFlag(l),
            on => { _layers = (int)(on ? Layers | l : Layers & ~l); OnPropertyChanged(nameof(Layers)); OnPropertyChanged(nameof(IsDrawing)); say(name + (on ? " on." : " off.")); });
        DebugToggle Hide(HideGroup g, string name, string tip) => new("Debug.Hide" + g, name, tip,
            () => _game.IsHidden(g), on => { _game.SetHidden(g, on); say(name + (on ? " on." : " off.")); });
        Views = new[]
        {
            Layer(DebugLayers.Hitboxes, "Hitboxes", "The shapes that deal damage. Yours are green, enemies' are red. A weapon that isn't attacking is grey."),
            Layer(DebugLayers.Hurtboxes, "Hurtboxes", "The body parts of every character near you, as the game's physics sees them."),
            Layer(DebugLayers.Collision, "Character collision", "The capsule each character bumps into walls and other characters with."),
            Layer(DebugLayers.Sight, "Enemy sight", "The area an enemy sees when it hasn't noticed you, and the circle around it where it senses you moving."),
            Layer(DebugLayers.Triggers, "Trigger zones", "Invisible areas that make something happen: kill zones, damage, water, camera and so on."),
            Layer(DebugLayers.Walls, "Invisible walls", "Walls that block you without being drawn."),
        };
        Hides = new[]
        {
            Hide(HideGroup.Map, "Hide map", "Stops drawing the map, so hitboxes stand out. It's still solid."),
            Hide(HideGroup.Characters, "Hide characters", "Stops drawing you and the enemies."),
            Hide(HideGroup.Effects, "Hide effects", "Stops drawing sparks, fire, smoke and other effects."),
            Hide(HideGroup.Fog, "Hide fog", "Stops drawing fog."),
        };
        Legend = new[]
        {
            L("Your hitbox", DebugInk.PlayerAttack), L("Enemy hitbox", DebugInk.EnemyAttack), L("Weapon, not attacking", DebugInk.Inactive),
            L("Your hurtbox", DebugInk.PlayerBody), L("Enemy hurtbox", DebugInk.EnemyBody), L("Collision", DebugInk.Collision),
            L("Sight", DebugInk.Sight), L("Senses movement", DebugInk.Hearing), L("Trigger zone", DebugInk.Trigger), L("Invisible wall", DebugInk.Wall),
        };
        game.HiddenChanged += () => App.Current?.Dispatcher.BeginInvoke(() => { foreach (var h in Hides) h.Refresh(); });
    }

    public IReadOnlyList<DebugToggle> Views { get; }
    public IReadOnlyList<DebugToggle> Hides { get; }
    public IReadOnlyList<DebugLegend> Legend { get; }

    public DebugLayers Layers => (DebugLayers)_layers;
    /// <summary>At least one view is on: the overlay window is needed.</summary>
    public bool IsDrawing => Layers != DebugLayers.None;

    public int Thickness
    {
        get => _s.DebugLineThickness;
        set { _s.DebugLineThickness = Math.Clamp(value, 1, 6); _s.Save(); OnPropertyChanged(); }
    }

    /// <summary>Hitboxes are only drawn while they can hit.</summary>
    public bool ActiveOnly
    {
        get => _s.DebugActiveOnly;
        set { if (_s.DebugActiveOnly == value) return; _s.DebugActiveOnly = value; _s.Save(); OnPropertyChanged(); }
    }

    public DebugFrame? Read(int width, int height) =>
        _game.ReadDebugFrame(_s.DebugActiveOnly && IsDrawing ? Layers | DebugLayers.ActiveOnly : Layers, width, height);
    public int GameProcessId => _game.ProcessId;

    public void AllOff()
    {
        _layers = 0;
        _game.HideNothing();
        foreach (var t in Views.Concat(Hides)) t.Refresh();
        OnPropertyChanged(nameof(Layers));
        OnPropertyChanged(nameof(IsDrawing));
    }

    private static DebugLegend L(string text, DebugInk ink)
    {
        var b = new SolidColorBrush(ColorOf(ink));
        b.Freeze();
        return new DebugLegend(text, b);
    }

    public static Color ColorOf(DebugInk ink) => ink switch
    {
        DebugInk.PlayerAttack => Color.FromRgb(0x3D, 0xF0, 0x6A),
        DebugInk.EnemyAttack => Color.FromRgb(0xFF, 0x3B, 0x30),
        DebugInk.Inactive => Color.FromArgb(0xA0, 0xB4, 0xB4, 0xB4),
        DebugInk.PlayerBody => Color.FromArgb(0xC0, 0x4F, 0xC3, 0xF7),
        DebugInk.EnemyBody => Color.FromArgb(0xC0, 0xFF, 0xD5, 0x4F),
        DebugInk.Collision => Color.FromRgb(0xFF, 0xFF, 0xFF),
        DebugInk.Sight => Color.FromRgb(0xFF, 0x98, 0x2E),
        DebugInk.Hearing => Color.FromArgb(0xA0, 0xC9, 0x8A, 0x4B),
        DebugInk.Trigger => Color.FromRgb(0xC7, 0x7D, 0xFF),
        _ => Color.FromRgb(0x2D, 0xD4, 0xBF),
    };
}
