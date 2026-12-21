using System.Collections.ObjectModel;
using System.Windows.Media;
using ToolsOfP.Game;
using ToolsOfP.Settings;

namespace ToolsOfP.ViewModels;

/// <summary>One boss on the overlay. Updated in place so the window doesn't rebuild five times a second.</summary>
public sealed class BossCard : ViewModelBase
{
    private string _name = "", _hpText = "", _phaseText = "", _staggerText = "", _reductions = "", _resists = "";
    private double _hpRatio, _staggerRatio;

    public ulong Address { get; init; }
    public string Name { get => _name; set => Set(ref _name, value); }
    public string HpText { get => _hpText; set => Set(ref _hpText, value); }
    public double HpRatio { get => _hpRatio; set => Set(ref _hpRatio, value); }
    public string PhaseText { get => _phaseText; set => Set(ref _phaseText, value); }
    public string StaggerText { get => _staggerText; set => Set(ref _staggerText, value); }
    public double StaggerRatio { get => _staggerRatio; set => Set(ref _staggerRatio, value); }
    public string Reductions { get => _reductions; set => Set(ref _reductions, value); }
    public string Resists { get => _resists; set => Set(ref _resists, value); }

    public bool HasStagger => StaggerText.Length > 0;
    public bool HasReductions => Reductions.Length > 0;
    public bool HasResists => Resists.Length > 0;

    public void Load(BossInfo b)
    {
        Name = b.Name;
        HpText = $"{Math.Max(0, b.Hp):N0} / {b.HpMax:N0}";
        HpRatio = b.HpMax > 0 ? Math.Clamp((double)b.Hp / b.HpMax, 0, 1) : 0;
        PhaseText = $"Phase {b.Phase}";
        StaggerText = b.StaggerMax > 0 ? $"{Math.Max(0, b.Stagger):N0} / {b.StaggerMax:N0}" : "";
        StaggerRatio = b.StaggerMax > 0 ? Math.Clamp((double)b.Stagger / b.StaggerMax, 0, 1) : 0;
        Reductions = string.Join("   ", b.Reductions.Select(s => $"{s.Label} {s.Value}"));
        Resists = string.Join("   ", b.Resists.Select(s => $"{s.Label} {s.Value}"));
        OnPropertyChanged(nameof(HasStagger));
        OnPropertyChanged(nameof(HasReductions));
        OnPropertyChanged(nameof(HasResists));
    }
}

/// <summary>The boss overlay's settings (Bosses tab) and the bosses it shows.</summary>
public sealed class BossOverlayViewModel : ViewModelBase
{
    private readonly AppSettings _s;
    private readonly GameConnection _game;
    private bool _isOpen, _hasBoss;

    public BossOverlayViewModel(AppSettings settings, GameConnection game) { _s = settings; _game = game; }

    public ObservableCollection<BossCard> Cards { get; } = new();

    /// <summary>The overlay window is shown (the Bosses tab button and its hotkey).</summary>
    public bool IsOpen
    {
        get => _isOpen;
        set { if (Set(ref _isOpen, value)) { _game.BossInfoWanted = value; OnPropertyChanged(nameof(IsVisible)); } }
    }

    public bool HasBoss { get => _hasBoss; private set { if (Set(ref _hasBoss, value)) OnPropertyChanged(nameof(IsVisible)); } }
    public bool NoBoss => !HasBoss;
    /// <summary>Open, and not hidden for lack of a boss.</summary>
    public bool IsVisible => IsOpen && (HasBoss || !HideWithoutBoss);

    public int Opacity
    {
        get => _s.BossOverlayOpacity;
        set { _s.BossOverlayOpacity = Math.Clamp(value, 10, 100); _s.Save(); OnPropertyChanged(); OnPropertyChanged(nameof(WindowOpacity)); }
    }
    public double WindowOpacity => _s.BossOverlayOpacity / 100.0;

    public int Background
    {
        get => _s.BossOverlayBackground;
        set { _s.BossOverlayBackground = Math.Clamp(value, 0, 100); _s.Save(); OnPropertyChanged(); OnPropertyChanged(nameof(Backdrop)); }
    }
    public Brush Backdrop
    {
        get
        {
            // Fully clear would make the window impossible to grab; 1/255 still catches the mouse.
            var b = new SolidColorBrush(Color.FromArgb((byte)Math.Max(1, _s.BossOverlayBackground * 255 / 100), 0x0A, 0x15, 0x18));
            b.Freeze();
            return b;
        }
    }

    public bool ShowHp { get => _s.BossOverlayHp; set { _s.BossOverlayHp = value; _s.Save(); OnPropertyChanged(); } }
    public bool ShowPhase { get => _s.BossOverlayPhase; set { _s.BossOverlayPhase = value; _s.Save(); OnPropertyChanged(); } }
    public bool ShowStagger { get => _s.BossOverlayStagger; set { _s.BossOverlayStagger = value; _s.Save(); OnPropertyChanged(); } }
    public bool ShowReductions { get => _s.BossOverlayReductions; set { _s.BossOverlayReductions = value; _s.Save(); OnPropertyChanged(); } }
    public bool ShowResists { get => _s.BossOverlayResists; set { _s.BossOverlayResists = value; _s.Save(); OnPropertyChanged(); } }

    public bool ClickThrough { get => _s.BossOverlayClickThrough; set { _s.BossOverlayClickThrough = value; _s.Save(); OnPropertyChanged(); } }
    public bool HideWithoutBoss
    {
        get => _s.BossOverlayHideWithoutBoss;
        set { _s.BossOverlayHideWithoutBoss = value; _s.Save(); OnPropertyChanged(); OnPropertyChanged(nameof(IsVisible)); }
    }

    /// <summary>UI thread, every tick.</summary>
    public void Update(IReadOnlyList<BossInfo> bosses)
    {
        for (var i = Cards.Count - 1; i >= 0; i--)
            if (bosses.All(b => b.Address != Cards[i].Address)) Cards.RemoveAt(i);
        for (var i = 0; i < bosses.Count; i++)
        {
            var b = bosses[i];
            var at = -1;
            for (var j = 0; j < Cards.Count; j++) if (Cards[j].Address == b.Address) { at = j; break; }
            if (at < 0) { at = Math.Min(i, Cards.Count); Cards.Insert(at, new BossCard { Address = b.Address }); }
            else if (at != i && i < Cards.Count) { Cards.Move(at, i); at = i; }
            Cards[at].Load(b);
        }
        HasBoss = Cards.Count > 0;
        OnPropertyChanged(nameof(NoBoss));
    }
}
