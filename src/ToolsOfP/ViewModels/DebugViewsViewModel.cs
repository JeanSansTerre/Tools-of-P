using System.Numerics;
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
            Layer(DebugLayers.Hitboxes, "Hitboxes", "The shapes that deal damage, yours and the enemies'. A weapon that isn't attacking is grey."),
            Layer(DebugLayers.Hurtboxes, "Hurtboxes", "The body parts of every character near you, as the game's physics sees them."),
            Layer(DebugLayers.Collision, "Character collision", "The capsule each character bumps into walls and other characters with."),
            Layer(DebugLayers.Sight, "Enemy sight", "The area an enemy sees when it hasn't noticed you, and the circle around it where it senses you moving."),
            Layer(DebugLayers.Triggers, "Trigger zones", "Invisible areas that make something happen: kill zones, damage, water, camera and so on."),
            Layer(DebugLayers.Walls, "Invisible walls", "Walls that block you without being drawn."),
            Layer(DebugLayers.Map, "Map collision", "What stops characters and shots, up to 15 m around you, with a 1 m grid on floors. The colour says if it stops both or only one of them."),
            Layer(DebugLayers.NavMesh, "Navmesh", "The floor enemies can walk on, up to 25 m around you. The bright lines are its edges."),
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
            L("Hitbox", DebugInk.Attack), L("Hurtbox", DebugInk.Body), L("Weapon, not attacking", DebugInk.Inactive),
            L("Collision", DebugInk.Collision),
            L("Sight", DebugInk.Sight), L("Senses movement", DebugInk.Hearing), L("Trigger zone", DebugInk.Trigger), L("Invisible wall", DebugInk.Wall),
            L("Map, stops both", DebugInk.Map), L("Map, stops characters only", DebugInk.MapCharacters), L("Map, stops shots only", DebugInk.MapShots),
            L("Navmesh edge", DebugInk.NavEdge), L("Navmesh", DebugInk.NavMesh),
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

    /// <summary>The game draws the shapes itself (GameLines).</summary>
    public bool InGame
    {
        get => _s.DebugInGame;
        set { if (_s.DebugInGame == value) return; _s.DebugInGame = value; _s.Save(); OnPropertyChanged(); }
    }

    public bool ThroughWalls
    {
        get => _s.DebugThroughWalls;
        set { if (_s.DebugThroughWalls == value) return; _s.DebugThroughWalls = value; _s.Save(); OnPropertyChanged(); }
    }

    /// <summary>The game draws the shapes at the moment: the overlay has its own pace only otherwise.</summary>
    public bool DrawsInGame => _s.DebugInGame && _game.DrawsInGame;

    private static readonly Vector3[] LinearColors = Enum.GetValues<DebugInk>().Select(i => { var c = ColorOf(i); return new Vector3(c.ScR, c.ScG, c.ScB); }).ToArray();
    private GameLineStyle Style() => new(LinearColors, _s.DebugLineThickness * 0.3f, _s.DebugThroughWalls);

    /// <summary>In ms.</summary>
    public int LagCorrection
    {
        get => _s.DebugLagCorrection;
        set { _s.DebugLagCorrection = Math.Clamp(value, 0, 60); _s.Save(); OnPropertyChanged(); }
    }

    /// <summary>Hitboxes are only drawn while they can hit.</summary>
    public bool ActiveOnly
    {
        get => _s.DebugActiveOnly;
        set { if (_s.DebugActiveOnly == value) return; _s.DebugActiveOnly = value; _s.Save(); OnPropertyChanged(); }
    }

    public DebugFrame? Read(int width, int height) =>
        _game.ReadDebugFrame(_s.DebugActiveOnly && IsDrawing ? Layers | DebugLayers.ActiveOnly : Layers, width, height, _s.DebugLagCorrection, _s.DebugInGame && IsDrawing ? Style() : null);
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
        DebugInk.Attack => Color.FromRgb(0xFF, 0xE0, 0x1A), // yellow and blue, as usual for hitboxes and hurtboxes (JeanSansTerre)
        DebugInk.Inactive => Color.FromArgb(0xA0, 0xB4, 0xB4, 0xB4),
        DebugInk.Body => Color.FromRgb(0x2F, 0x8C, 0xFF),
        DebugInk.Collision => Color.FromRgb(0xFF, 0xFF, 0xFF),
        DebugInk.Sight => Color.FromRgb(0xFF, 0x98, 0x2E),
        DebugInk.Hearing => Color.FromArgb(0xA0, 0xC9, 0x8A, 0x4B),
        DebugInk.Trigger => Color.FromRgb(0xC7, 0x7D, 0xFF),
        DebugInk.Map => Color.FromRgb(0xB4, 0xC2, 0xD0),
        DebugInk.MapCharacters => Color.FromRgb(0xFF, 0x7A, 0xB8),
        DebugInk.MapShots => Color.FromRgb(0xFF, 0x4B, 0x3E),
        DebugInk.NavEdge => Color.FromRgb(0x5C, 0xFF, 0x5C),
        DebugInk.NavMesh => Color.FromRgb(0x2E, 0x8B, 0x3E),
        _ => Color.FromRgb(0x2D, 0xD4, 0xBF),
    };
}
