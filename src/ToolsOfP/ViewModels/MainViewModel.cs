using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ToolsOfP.Game;
using ToolsOfP.Hotkeys;
using ToolsOfP.Native;
using ToolsOfP.Settings;
using ToolsOfP.Updates;

namespace ToolsOfP.ViewModels;

public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private const int EscapeKey = 0x1B, BackspaceKey = 0x08, DeleteKey = 0x2E, F1Key = 0x70, F24Key = 0x87;

    private readonly CancellationTokenSource _cts = new();
    private readonly GameConnection _game = new();
    private readonly KeyboardHook _keyboard = new();
    private readonly DispatcherTimer _timer;
    private bool _updating;
    private UpdateInfo? _update;
    private HotkeyActionViewModel? _recording;
    private string _status = "Looking for Lies of P...", _statusDetail = "", _lastAction = "", _updateStatus = "";
    private string _hp = "-", _stamina = "-", _ergo = "-", _bossText = "No boss nearby";
    private bool _isAttached, _inGame;

    public AppSettings Settings { get; } = AppSettings.Load();

    public MainViewModel()
    {
        if (Settings.NoClipSpeed > 200) Settings.NoClipSpeed /= 100; // was cm/s
        _game.NoClipSpeed = Math.Clamp(Settings.NoClipSpeed, 1, 200) * 100;
        _game.FreecamSpeed = Math.Clamp(Settings.FreecamSpeed, 1, 200) * 100;
        _game.GameSpeed = Math.Clamp(Settings.GameSpeed, GameConnection.MinGameSpeed, GameConnection.MaxGameSpeed);
        _game.CharacterSpeed = Math.Clamp(Settings.CharacterSpeed, GameConnection.MinCharacterSpeed, GameConnection.MaxCharacterSpeed);
        _game.CameraChanged += _ => App.Current?.Dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(FreecamText)));
        FreecamCommand = new RelayCommand(() => _game.CycleCamera(), () => InGame);
        CheckUpdatesCommand = new RelayCommand(() => _ = CheckUpdatesAsync(userAsked: true), () => !_updating);
        InstallUpdateCommand = new RelayCommand(() => _ = InstallUpdateAsync(), () => _update is not null && !_updating);
        QuitoutCommand = new RelayCommand(() => _game.Quitout(), () => InGame);
        LaunchCommand = new RelayCommand(() =>
        {
            try { LastAction = GameLauncher.Launch(Settings.GameExe, Settings.GameAumid); }
            catch (Exception ex) { LastAction = "Couldn't start the game: " + ex.Message; }
        }, () => !IsAttached);
        AddErgoCommand = new RelayCommand(() => _game.AddErgo(Settings.ErgoAmount), () => InGame);
        SubErgoCommand = new RelayCommand(() => _game.AddErgo(-Settings.ErgoAmount), () => InGame);
        Ergo = new SpinValue(() => Settings.ErgoAmount, v => _game.SetErgo((int)v), 0, () => 999_999_999, () => InGame);
        Hp = new SpinValue(() => Settings.HpStep, v => _game.SetPlayerHp((int)v), 1, () => _game.Snapshot.HpMax > 0 ? _game.Snapshot.HpMax : 999_999, () => InGame);
        DisableAllCommand = new RelayCommand(DisableAll);
        RepairWeaponCommand = new RelayCommand(() => _game.RepairWeapon(true), () => InGame);
        NgPlusCommand = new RelayCommand(ToggleNgPlus7, () => InGame && (_ngRound is >= 1 and < GameConnection.NgPlus7Round || CanUndoNg));
        BreakWeaponCommand = new RelayCommand(() => _game.RepairWeapon(false), () => InGame);
        Stats = new[]
        {
            new StatRow("Vitality", FirstStat.Vitality), new StatRow("Vigor", FirstStat.Vigor),
            new StatRow("Capacity", FirstStat.Capacity), new StatRow("Motivity", FirstStat.Motivity),
            new StatRow("Technique", FirstStat.Technique), new StatRow("Advance", FirstStat.Advance),
        };
        PlayerHpCommand = new RelayCommand(() => _game.RefillHp(), () => InGame);
        KillBossCommand = new RelayCommand(_ => _game.KillBoss(), _ => InGame);
        BossHpCommand = new RelayCommand(p => _game.SetBossHpPercent(int.Parse((string)p!)), _ => InGame);
        NextBossPhaseCommand = new RelayCommand(_ => _game.NextBossPhase(), _ => InGame);
        PickNextBossAttackCommand = new RelayCommand(() => _game.PickNextBossAttack(), () => InGame);
        BossOverlay = new BossOverlayViewModel(Settings, _game);
        BossOverlay.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(BossOverlayViewModel.IsOpen)) OnPropertyChanged(nameof(BossOverlayButtonText)); };
        DebugViews = new DebugViewsViewModel(Settings, _game, m => LastAction = m);
        ToggleBossOverlayCommand = new RelayCommand(ToggleBossOverlay);
        RecordHotkeyCommand = new RelayCommand(p => StartRecording(p as HotkeyActionViewModel));

        _game.Message += m => App.Current?.Dispatcher.BeginInvoke(() => LastAction = m);
        _game.StargazersChanged += () => App.Current?.Dispatcher.BeginInvoke(RefreshWarpCategories);
        _game.LoadWarpCache();
        _game.ItemsChanged += () => App.Current?.Dispatcher.BeginInvoke(() => { ItemList.Load(_game.Items); NewGameWeapon.Load(_game.Items); });
        _game.LoadItemCache();
        ItemList.Load(_game.Items);
        NewGameWeapon = new NewGameWeaponViewModel(Settings, _game, m => LastAction = m);
        GiveItemCommand = new RelayCommand(() => { if (ItemList.Selected is { } i) _game.GiveItem(i, ItemList.Count, i.CanUpgrade ? ItemList.Upgrade : 0, i.CanCrank ? ItemList.Crank : 0); }, () => InGame && ItemList.Selected is not null);
        RefreshWarpCategories();
        OpenMenuCommand = new RelayCommand(OpenSelectedMenu, () => InGame && SelectedMenu is not null);
        MenuGroups = _game.Menus.Select(m => m.Group).Distinct().ToList();
        SelectedMenuGroup = MenuGroups.FirstOrDefault();
        Ailments = new AilmentToggle[]
        {
            new(this, 0, "Overheat", "Overheat (fire) never builds up on you."),
            new(this, 1, "Electric Shock", "Electric shock never builds up on you."),
            new(this, 2, "Decay", "Decay (acid) never builds up on you."),
            new(this, 3, "Corruption", "Corruption never builds up on you."),
            new(this, 4, "Disruption", "Disruption never builds up on you."),
            new(this, 5, "Break", "Break never builds up on you."),
            new(this, 6, "Shock", "Shock never builds up on you."),
            new(this, 7, "Freeze", "Freeze (DLC) never builds up on you."),
        };
        CustomWarps = new System.Collections.ObjectModel.ObservableCollection<CustomWarp>(Settings.CustomWarps);
        SaveCustomCommand = new RelayCommand(() =>
        {
            var name = string.IsNullOrWhiteSpace(CustomWarpName) ? $"Spot {CustomWarps.Count + 1}" : CustomWarpName.Trim();
            _game.ReadCustomWarp(name, w => App.Current?.Dispatcher.BeginInvoke(() =>
            {
                CustomWarps.Add(w);
                SaveCustomWarps();
                SelectedCustom = w;
                CustomWarpName = "";
            }));
        }, () => InGame);
        WarpCustomCommand = new RelayCommand(() => { if (SelectedCustom is { } w) _game.WarpToCustom(w); }, () => InGame && SelectedCustom is not null);
        DeleteCustomCommand = new RelayCommand(() =>
        {
            if (SelectedCustom is not { } w) return;
            CustomWarps.Remove(w);
            SaveCustomWarps();
        }, () => SelectedCustom is not null);
        MoveCustomUpCommand = new RelayCommand(() => MoveCustom(-1), () => SelectedCustom is { } w && CustomWarps.IndexOf(w) > 0);
        MoveCustomDownCommand = new RelayCommand(() => MoveCustom(+1), () => SelectedCustom is { } w && CustomWarps.IndexOf(w) < CustomWarps.Count - 1);
        RenameCustomCommand = new RelayCommand(() =>
        {
            if (SelectedCustom is not { } w || string.IsNullOrWhiteSpace(CustomWarpName)) return;
            var i = CustomWarps.IndexOf(w);
            w.Name = CustomWarpName.Trim();
            SelectedCustom = null;
            CustomWarps[i] = w; // refresh the row
            SelectedCustom = w;
            CustomWarpName = "";
            SaveCustomWarps();
        }, () => SelectedCustom is not null && !string.IsNullOrWhiteSpace(CustomWarpName));
        SavePositionCommand = new RelayCommand(SavePosition, () => InGame);
        LoadPositionCommand = new RelayCommand(LoadPosition, () => InGame && Settings.Position is not null);
        WarpCommand = new RelayCommand(o => { if ((o as WarpGroup)?.Selected is { } w) _game.WarpToStargazer(w); }, o => InGame && (o as WarpGroup)?.Selected is not null);

        // One group per tab of the app, in the order of its controls (JeanSansTerre: no scrolling through one long list).
        HotkeyGroups = new HotkeyGroup[]
        {
            new("Cheats", new HotkeyActionViewModel[]
            {
                new("Toggle.NoDeath", "No Death", () => NoDeath = !NoDeath),
                new("Toggle.NoDamage", "No Damage", () => NoDamage = !NoDamage),
                new("Toggle.NoRoll", "No Roll", () => NoRoll = !NoRoll),
                new("Toggle.InfiniteStamina", "Infinite Stamina", () => InfiniteStamina = !InfiniteStamina),
                new("Toggle.InfiniteFable", "Infinite Fable", () => InfiniteFable = !InfiniteFable),
                new("Toggle.InfiniteLegion", "Infinite Legion", () => InfiniteLegion = !InfiniteLegion),
                new("Toggle.InfiniteDurability", "Infinite Durability", () => InfiniteDurability = !InfiniteDurability),
                new("Toggle.InfiniteItems", "Infinite Items", () => InfiniteItems = !InfiniteItems),
                new("Toggle.InfinitePoise", "Infinite Poise", () => InfinitePoise = !InfinitePoise),
                new("Toggle.AllNoDeath", "All: No Death", () => AllNoDeath = !AllNoDeath),
                new("Toggle.AllNoDamage", "All: No Damage", () => AllNoDamage = !AllNoDamage),
                new("Toggle.DisableAi", "Disable AI", () => DisableAi = !DisableAi),
                new("Toggle.OneShotKill", "One-Shot Kill", () => OneShotKill = !OneShotKill),
                new("Toggle.NoClip", "No Clip", () => NoClip = !NoClip),
                new("NoClip.Up", "No Clip: rise", () => _game.NoClipMove(+1), needsGame: true),
                new("NoClip.Down", "No Clip: sink", () => _game.NoClipMove(-1), needsGame: true),
                new("NoClip.Faster", "No Clip: faster", () => { NoClipSpeed += 1; LastAction = $"No Clip speed: {NoClipSpeed} m/s"; }),
                new("NoClip.Slower", "No Clip: slower", () => { NoClipSpeed -= 1; LastAction = $"No Clip speed: {NoClipSpeed} m/s"; }),
                new("Freecam", "Freecam", () => _game.CycleCamera(), needsGame: true),
                new("Freecam.Faster", "Freecam: faster", () => { FreecamSpeed += 1; LastAction = $"Freecam speed: {FreecamSpeed} m/s"; }),
                new("Freecam.Slower", "Freecam: slower", () => { FreecamSpeed -= 1; LastAction = $"Freecam speed: {FreecamSpeed} m/s"; }),
                new("Toggle.GameSpeed", "Game Speed", () => GameSpeedOn = !GameSpeedOn),
                new("GameSpeed.Faster", "Game Speed: faster", () => { GameSpeed += 10; LastAction = $"Game Speed: {GameSpeed}%"; }),
                new("GameSpeed.Slower", "Game Speed: slower", () => { GameSpeed -= 10; LastAction = $"Game Speed: {GameSpeed}%"; }),
                new("Toggle.CharacterSpeed", "Character Speed", () => CharacterSpeedOn = !CharacterSpeedOn),
                new("CharacterSpeed.Faster", "Character Speed: faster", () => { CharacterSpeed += 10; LastAction = $"Character Speed: {CharacterSpeed}%"; }),
                new("CharacterSpeed.Slower", "Character Speed: slower", () => { CharacterSpeed -= 10; LastAction = $"Character Speed: {CharacterSpeed}%"; }),
            }),
            new("Character", new HotkeyActionViewModel[]
            {
                new("PlayerHp.100", "Refill your HP", () => _game.RefillHp(), needsGame: true),
                new("AddErgo", "Ergo up", () => _game.AddErgo(Settings.ErgoAmount), needsGame: true),
                new("SubErgo", "Ergo down", () => _game.AddErgo(-Settings.ErgoAmount), needsGame: true),
                new("Position.Save", "Save position", SavePosition, needsGame: true),
                new("Position.Load", "Load position", LoadPosition, needsGame: true),
            }),
            new("Bosses", new HotkeyActionViewModel[]
            {
                new("Toggle.BossesCantDie", "Bosses: No Death", () => BossesCantDie = !BossesCantDie),
                new("Toggle.BossesNoDamage", "Bosses: No Damage", () => BossesNoDamage = !BossesNoDamage),
                new("BossHp.100", "Boss HP: full", () => _game.SetBossHpPercent(100), needsGame: true),
                new("BossHp.75", "Boss HP: 75%", () => _game.SetBossHpPercent(75), needsGame: true),
                new("BossHp.50", "Boss HP: 50%", () => _game.SetBossHpPercent(50), needsGame: true),
                new("BossHp.25", "Boss HP: 25%", () => _game.SetBossHpPercent(25), needsGame: true),
                new("BossHp.1", "Boss HP: 1", () => _game.SetBossHpPercent(1), needsGame: true),
                new("BossHp.Kill", "Boss: kill", () => _game.KillBoss(), needsGame: true),
                new("Toggle.HoldBossPhase", "Boss: stay in phase", () => HoldBossPhase = !HoldBossPhase),
                new("NextBossPhase", "Boss: next phase", () => _game.NextBossPhase(), needsGame: true),
                new("Toggle.RepeatBossAttack", "Boss: repeat attack", () => RepeatBossAttack = !RepeatBossAttack),
                new("RepeatBossAttack.Next", "Boss: repeat the next attack", () => { if (InGame) _game.PickNextBossAttack(); }, needsGame: true),
                new("BossOverlay", "Boss overlay", ToggleBossOverlay),
            }),
            new("Debug", DebugViews.Views.Concat(DebugViews.Hides).Select(t => new HotkeyActionViewModel(t.Id, t.Name, () => t.IsOn = !t.IsOn)).ToArray()),
            new("General", new HotkeyActionViewModel[]
            {
                new("Quitout", "Quitout", () => _game.Quitout(), needsGame: true),
                new("DisableAll", "Disable all", DisableAll),
            }),
        };
        HotkeyActions = HotkeyGroups.SelectMany(g => g.Actions).ToList();
        foreach (var a in HotkeyActions)
            if (Settings.Hotkeys.TryGetValue(a.Id, out var b)) a.Binding = b;
        UpdateHotkeyConflicts();
        _keyboard.KeyPressed += c => App.Current?.Dispatcher.BeginInvoke(() => OnKeyPressed(c));

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();

        if (Settings.CheckUpdatesAtStartup) _ = CheckUpdatesAsync(userAsked: false);
    }

    public string Version => "v" + Updater.CurrentVersion.ToString(3);

    public string StatusText { get => _status; private set => Set(ref _status, value); }
    public string StatusDetail { get => _statusDetail; private set => Set(ref _statusDetail, value); }
    public bool IsAttached { get => _isAttached; private set => Set(ref _isAttached, value); }
    public bool InGame { get => _inGame; private set { if (Set(ref _inGame, value)) CommandManager.InvalidateRequerySuggested(); } }
    public string LastAction { get => _lastAction; set => Set(ref _lastAction, value); }

    public string HpText { get => _hp; private set => Set(ref _hp, value); }
    public string StaminaText { get => _stamina; private set => Set(ref _stamina, value); }
    public string ErgoText { get => _ergo; private set => Set(ref _ergo, value); }
    public string BossText { get => _bossText; private set => Set(ref _bossText, value); }

    public bool AlwaysOnTop
    {
        get => Settings.AlwaysOnTop;
        set { Settings.AlwaysOnTop = value; Settings.Save(); OnPropertyChanged(); }
    }

    // ---------- Cheats ----------

    public RelayCommand AddErgoCommand { get; }
    public RelayCommand SubErgoCommand { get; }
    public SpinValue Ergo { get; private set; } = null!;
    public SpinValue Hp { get; private set; } = null!;
    public RelayCommand DisableAllCommand { get; }
    public RelayCommand RepairWeaponCommand { get; }
    public RelayCommand BreakWeaponCommand { get; }

    public IReadOnlyList<StatRow> Stats { get; }
    public RelayCommand NgPlusCommand { get; }
    private int _ngRound;
    private string _ngCharacter = "";
    private string _ngText = "-", _ngButtonText = "Set NG+7";
    public string NgText { get => _ngText; private set => Set(ref _ngText, value); }
    public string NgButtonText { get => _ngButtonText; private set => Set(ref _ngButtonText, value); }

    /// <summary>The tool put this character at NG+7 (a save that got there by itself has nothing to undo).</summary>
    private bool CanUndoNg => _ngRound >= GameConnection.NgPlus7Round && Settings.NgRoundBefore.ContainsKey(_ngCharacter);

    private void ToggleNgPlus7()
    {
        var (character, old, undo) = (_ngCharacter, _ngRound, CanUndoNg);
        var round = undo ? Settings.NgRoundBefore[character] : GameConnection.NgPlus7Round;
        _game.SetNgRound(round, character, () => App.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (undo) Settings.NgRoundBefore.Remove(character);
            else Settings.NgRoundBefore[character] = old;
            Settings.Save();
            ShowNg(round, character);
        }));
    }

    private void ShowNg(int round, string character)
    {
        var before = (_ngRound, CanUndoNg);
        (_ngRound, _ngCharacter) = (round, character);
        NgText = round is >= 1 and <= 1000 ? GameConnection.NgName(round) : "-";
        NgButtonText = CanUndoNg ? $"Back to {GameConnection.NgName(Settings.NgRoundBefore[character])}" : "Set NG+7";
        if (before != (_ngRound, CanUndoNg)) System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private string _levelText = "-";
    public string LevelText { get => _levelText; private set => Set(ref _levelText, value); }

    /// <summary>Arrow or wheel on a stat: changes it in the game right away.</summary>
    public void StepStat(StatRow row, int delta)
    {
        if (!InGame || row.Value < 0) { LastAction = "Load a save first."; return; }
        row.Value = Math.Clamp(row.Value + delta, row.Min, 99);
        row.Box = row.Value.ToString();
        row.LastStep = DateTime.UtcNow;
        row.Debounce(() => { row.LastStep = DateTime.UtcNow; _game.SetFirstStat(row.Stat, row.Value); });
    }

    /// <summary>Enter in a stat box.</summary>
    public void ApplyStatBox(StatRow row)
    {
        row.Editing = false;
        if (!int.TryParse(row.Box.Trim(), out var v)) return;
        row.Value = Math.Clamp(v, row.Min, 99);
        row.Box = row.Value.ToString();
        row.LastStep = DateTime.UtcNow;
        _game.SetFirstStat(row.Stat, row.Value);
    }

    public int HpStep
    {
        get => Settings.HpStep;
        set { Settings.HpStep = Math.Clamp(value, 1, 99_999); Settings.Save(); OnPropertyChanged(); }
    }

    /// <summary>Turns every cheat off (like the button in the earlier practice tools).</summary>
    public void DisableAll()
    {
        NoDamage = NoDeath = BossesNoDamage = BossesCantDie = HoldBossPhase = RepeatBossAttack = false;
        InfiniteStamina = InfiniteFable = InfiniteLegion = InfiniteDurability = InfiniteItems = InfinitePoise = NoAilments = false;
        OneShotKill = DisableAi = AllNoDeath = AllNoDamage = NoRoll = NoClip = GameSpeedOn = CharacterSpeedOn = false;
        NewGameWeapon.IsOn = false;
        _game.ResetCamera();
        DebugViews.AllOff();
        LastAction = "All cheats off.";
    }

    private bool Toggle(bool value, string name)
    {
        LastAction = value ? name + " on." : name + " off.";
        return value;
    }

    public bool InfiniteStamina
    {
        get => _game.InfiniteStamina;
        set { _game.InfiniteStamina = Toggle(value, "Infinite Stamina"); OnPropertyChanged(); }
    }

    public bool InfiniteFable
    {
        get => _game.InfiniteFable;
        set { _game.InfiniteFable = Toggle(value, "Infinite Fable"); OnPropertyChanged(); }
    }

    public bool NoClip
    {
        get => _game.NoClip;
        set { _game.NoClip = Toggle(value, "No Clip"); OnPropertyChanged(); }
    }

    /// <summary>No Clip flying speed, kept in the settings (JeanSansTerre).</summary>
    public int NoClipSpeed
    {
        get => Settings.NoClipSpeed;
        set { Settings.NoClipSpeed = Math.Clamp(value, 1, 200); _game.NoClipSpeed = Settings.NoClipSpeed * 100; Settings.Save(); OnPropertyChanged(); }
    }

    /// <summary>Freecam button: cycles the game's camera, a frozen flying camera, and that camera locked in place.</summary>
    public RelayCommand FreecamCommand { get; }

    public string FreecamText => _game.Camera switch
    {
        CameraMode.Free => "Freecam: Free",
        CameraMode.Locked => "Freecam: Locked",
        _ => "Freecam: Normal",
    };

    /// <summary>Freecam flying speed in m/s, kept in the settings.</summary>
    public int FreecamSpeed
    {
        get => Settings.FreecamSpeed;
        set { Settings.FreecamSpeed = Math.Clamp(value, 1, 200); _game.FreecamSpeed = Settings.FreecamSpeed * 100; Settings.Save(); OnPropertyChanged(); }
    }

    public bool GameSpeedOn
    {
        get => _game.GameSpeedOn;
        set { _game.GameSpeedOn = Toggle(value, "Game Speed"); OnPropertyChanged(); }
    }

    /// <summary>Game Speed in % of the normal speed, kept in the settings.</summary>
    public int GameSpeed
    {
        get => Settings.GameSpeed;
        set { Settings.GameSpeed = _game.GameSpeed = Math.Clamp(value, GameConnection.MinGameSpeed, GameConnection.MaxGameSpeed); Settings.Save(); OnPropertyChanged(); }
    }

    public bool CharacterSpeedOn
    {
        get => _game.CharacterSpeedOn;
        set { _game.CharacterSpeedOn = Toggle(value, "Character Speed"); OnPropertyChanged(); }
    }

    /// <summary>Character Speed in % of the normal speed, kept in the settings.</summary>
    public int CharacterSpeed
    {
        get => Settings.CharacterSpeed;
        set { Settings.CharacterSpeed = _game.CharacterSpeed = Math.Clamp(value, GameConnection.MinCharacterSpeed, GameConnection.MaxCharacterSpeed); Settings.Save(); OnPropertyChanged(); }
    }

    /// <summary>One toggle per status ailment (JeanSansTerre).</summary>
    public sealed class AilmentToggle(MainViewModel vm, int index, string name, string tip) : ViewModelBase
    {
        public string Name { get; } = name;
        public string Tip { get; } = tip;
        public bool IsOn
        {
            get => vm._game.AilmentImmune[index];
            set { vm._game.AilmentImmune[index] = vm.Toggle(value, "No " + Name); OnPropertyChanged(); }
        }
        public void Refresh() => OnPropertyChanged(nameof(IsOn));
    }
    public IReadOnlyList<AilmentToggle> Ailments { get; }
    private bool NoAilments
    {
        set { _game.NoAilments = value; foreach (var a in Ailments) a.Refresh(); }
    }
    public bool InfiniteLegion
    {
        get => _game.InfiniteLegion;
        set { _game.InfiniteLegion = Toggle(value, "Infinite Legion"); OnPropertyChanged(); }
    }

    public bool InfiniteDurability
    {
        get => _game.InfiniteDurability;
        set { _game.InfiniteDurability = Toggle(value, "Infinite Durability"); OnPropertyChanged(); }
    }

    public bool InfiniteItems
    {
        get => _game.InfiniteItems;
        set { _game.InfiniteItems = Toggle(value, "Infinite Items"); OnPropertyChanged(); }
    }

    public bool InfinitePoise
    {
        get => _game.InfinitePoise;
        set { _game.InfinitePoise = Toggle(value, "Infinite Poise"); OnPropertyChanged(); }
    }

    public bool NoRoll
    {
        get => _game.NoRoll;
        set { _game.NoRoll = Toggle(value, "No Roll"); OnPropertyChanged(); }
    }

    public bool DisableAi
    {
        get => _game.DisableAi;
        set { _game.DisableAi = Toggle(value, "Disable AI"); OnPropertyChanged(); }
    }

    public bool AllNoDeath
    {
        get => _game.AllNoDeath;
        set { _game.AllNoDeath = Toggle(value, "All: No Death"); OnPropertyChanged(); }
    }

    public bool AllNoDamage
    {
        get => _game.AllNoDamage;
        set { _game.AllNoDamage = Toggle(value, "All: No Damage"); OnPropertyChanged(); }
    }

    public bool OneShotKill
    {
        get => _game.OneShotKill;
        set { _game.OneShotKill = Toggle(value, "One-Shot Kill"); OnPropertyChanged(); }
    }
    public RelayCommand QuitoutCommand { get; }

    // ---------- Warps ----------

    private bool _warpsRequested;
    public RelayCommand WarpCommand { get; }
    /// <summary>Warps sub-tabs (JeanSansTerre): Main, DLC; chapters on the left, Stargazers on the right.</summary>
    public WarpGroup MainWarps { get; } = new("Double-click a Stargazer to warp. Works even for Stargazers you haven't activated (greyed out).");
    public WarpGroup DlcWarps { get; } = new("Double-click a Stargazer to warp. Works even for Stargazers you haven't activated (greyed out).");
    public WarpGroup BossWarpGroup { get; } = new("Double-click a boss to warp in front of its arena, at the spot the game's Boss Challenge uses.");

    public RelayCommand SavePositionCommand { get; }
    public RelayCommand LoadPositionCommand { get; }
    private void SavePosition() => _game.SavePosition(p => App.Current?.Dispatcher.BeginInvoke(() =>
    {
        Settings.Position = p;
        Settings.Save();
        CommandManager.InvalidateRequerySuggested();
    }));
    private void LoadPosition()
    {
        if (Settings.Position is { } p) _game.LoadPosition(p);
        else LastAction = "No position saved yet.";
    }

    /// <summary>Warps > Custom: spots the user saved, kept in the settings file.</summary>
    public System.Collections.ObjectModel.ObservableCollection<CustomWarp> CustomWarps { get; }
    private CustomWarp? _selectedCustom;
    public CustomWarp? SelectedCustom
    {
        get => _selectedCustom;
        set { if (Set(ref _selectedCustom, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); }
    }
    private string _customWarpName = "";
    public string CustomWarpName
    {
        get => _customWarpName;
        set { if (Set(ref _customWarpName, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); }
    }
    public RelayCommand SaveCustomCommand { get; }
    public RelayCommand WarpCustomCommand { get; }
    public RelayCommand DeleteCustomCommand { get; }
    public RelayCommand MoveCustomUpCommand { get; }
    public RelayCommand MoveCustomDownCommand { get; }
    public RelayCommand RenameCustomCommand { get; }
    private void MoveCustom(int step)
    {
        if (SelectedCustom is not { } w) return;
        var i = CustomWarps.IndexOf(w);
        var j = i + step;
        if (i < 0 || j < 0 || j >= CustomWarps.Count) return;
        CustomWarps.Move(i, j);
        SelectedCustom = w;
        SaveCustomWarps();
    }
    private void SaveCustomWarps()
    {
        Settings.CustomWarps = CustomWarps.ToList();
        Settings.Save();
    }

    // ---------- Items ----------
    public ItemGroup ItemList { get; } = new();
    public NewGameWeaponViewModel NewGameWeapon { get; }

    // ---------- Menu tab ----------

    public RelayCommand OpenMenuCommand { get; }

    /// <summary>The P-Organ menus on a save where it isn't unlocked yet: warn first that activating it is permanent
    /// for this save (JeanSansTerre), then activate and open.</summary>
    private async void OpenSelectedMenu()
    {
        if (SelectedMenu is not { } m) return;
        var tier = m.Tiers > 0 ? SelectedTier - 1 : -1;
        var activate = false;
        if (m.RowName is "Quartz" or "Quartz_Custom")
        {
            var locked = await Task.Run(() => _game.POrganLocked());
            if (locked == true)
            {
                if (!await AskAsync("The P-Organ isn't unlocked on this save yet. Opening it will activate the P-Organ permanently for this save. If you have no Quartz for the activation, the tool provides the one it costs.", "Activate")) return;
                activate = true;
            }
        }
        _game.OpenMenu(m, tier, activate);
    }
    public IReadOnlyList<string> MenuGroups { get; }
    public System.Collections.ObjectModel.ObservableCollection<MenuEntry> MenuEntries { get; } = new();
    private string? _selectedMenuGroup;
    private MenuEntry? _selectedMenu;

    public string? SelectedMenuGroup
    {
        get => _selectedMenuGroup;
        set
        {
            if (!Set(ref _selectedMenuGroup, value)) return;
            MenuEntries.Clear();
            foreach (var m in _game.Menus.Where(m => m.Group == value)) MenuEntries.Add(m);
            SelectedMenu = MenuEntries.FirstOrDefault();
        }
    }

    public MenuEntry? SelectedMenu
    {
        get => _selectedMenu;
        set
        {
            if (!Set(ref _selectedMenu, value)) return;
            MenuTiers.Clear();
            if (value is { Tiers: > 0 })
            {
                MenuTiers.Add("Current stock");
                for (var i = 1; i <= value.Tiers; i++) MenuTiers.Add($"Stock {i}");
            }
            SelectedTier = 0;
            OnPropertyChanged(nameof(HasTiers));
        }
    }

    /// <summary>Shop stock to preview: 0 = what the save has; n = stage n-1, put back when the shop closes (JeanSansTerre).</summary>
    public System.Collections.ObjectModel.ObservableCollection<string> MenuTiers { get; } = new();
    private int _selectedTier;
    public int SelectedTier { get => _selectedTier; set => Set(ref _selectedTier, value); }
    public bool HasTiers => SelectedMenu is { Tiers: > 0 };

    // In-app confirmation (JeanSansTerre: no Windows message box, same style as the app). Shown over the window.
    private TaskCompletionSource<bool>? _ask;
    private string _askText = "", _askYes = "Yes";
    public string AskText { get => _askText; private set => Set(ref _askText, value); }
    public string AskYesText { get => _askYes; private set => Set(ref _askYes, value); }
    private bool _isAsking;
    public bool IsAsking { get => _isAsking; private set => Set(ref _isAsking, value); }
    public RelayCommand AskYesCommand => _askYesCommand ??= new RelayCommand(() => EndAsk(true));
    public RelayCommand AskNoCommand => _askNoCommand ??= new RelayCommand(() => EndAsk(false));
    private RelayCommand? _askYesCommand, _askNoCommand;

    private Task<bool> AskAsync(string text, string yes)
    {
        _ask?.TrySetResult(false);
        _ask = new TaskCompletionSource<bool>();
        AskText = text;
        AskYesText = yes;
        IsAsking = true;
        return _ask.Task;
    }

    private void EndAsk(bool yes)
    {
        IsAsking = false;
        var ask = _ask;
        _ask = null;
        ask?.TrySetResult(yes);
    }

    public RelayCommand GiveItemCommand { get; }
    private bool _itemsRequested;

    private void RefreshWarpCategories()
    {
        MainWarps.Load(_game.Stargazers.Where(w => w.Category == 0).ToList());
        DlcWarps.Load(_game.Stargazers.Where(w => w.Category != 0).ToList());
        BossWarpGroup.Load(_game.BossWarps);
    }
    public RelayCommand LaunchCommand { get; }
    public RelayCommand PlayerHpCommand { get; }
    public RelayCommand BossHpCommand { get; }
    public RelayCommand KillBossCommand { get; }
    public RelayCommand NextBossPhaseCommand { get; }
    public RelayCommand PickNextBossAttackCommand { get; }

    /// <summary>The Debug tab.</summary>
    public DebugViewsViewModel DebugViews { get; }

    public BossOverlayViewModel BossOverlay { get; }
    public RelayCommand ToggleBossOverlayCommand { get; }
    public string BossOverlayButtonText => BossOverlay.IsOpen ? "Hide boss overlay" : "Show boss overlay";

    private void ToggleBossOverlay()
    {
        BossOverlay.IsOpen = !BossOverlay.IsOpen;
        LastAction = BossOverlay.IsOpen ? "Boss overlay on." : "Boss overlay off.";
    }

    /// <summary>Stay in phase: bosses keep their current phase whatever their HP.</summary>
    public bool HoldBossPhase
    {
        get => _game.HoldBossPhase;
        set { _game.HoldBossPhase = value; OnPropertyChanged(); LastAction = value ? "Stay in phase on." : "Stay in phase off."; }
    }

    private string _bossPhaseText = "";
    public string BossPhaseText { get => _bossPhaseText; private set => Set(ref _bossPhaseText, value); }

    /// <summary>Repeat attack: each boss keeps doing the same attack.</summary>
    public bool RepeatBossAttack
    {
        get => _game.RepeatBossAttack;
        set { _game.RepeatBossAttack = _shownRepeat = value; OnPropertyChanged(); LastAction = value ? "Repeat attack on." : "Repeat attack off."; }
    }
    private bool _shownRepeat;

    private string _bossRepeatText = "";
    public string BossRepeatText { get => _bossRepeatText; private set => Set(ref _bossRepeatText, value); }

    private IReadOnlyList<BossAttack> _bossAttacks = Array.Empty<BossAttack>();
    /// <summary>The nearest boss's attacks, for the drop-down.</summary>
    public IReadOnlyList<BossAttack> BossAttacks { get => _bossAttacks; private set => Set(ref _bossAttacks, value); }

    private BossAttack? _selectedBossAttack;
    private bool _refreshingAttacks;
    private DateTime _attackPicked;
    /// <summary>Picking an attack makes the nearest boss repeat it at once.</summary>
    public BossAttack? SelectedBossAttack
    {
        get => _selectedBossAttack;
        set
        {
            if (_refreshingAttacks || !Set(ref _selectedBossAttack, value) || value is null) return;
            _attackPicked = DateTime.UtcNow;
            _game.ChooseBossAttack(value.Code);
        }
    }

    /// <summary>Shows what the game thread found: the attack list, and the attack being repeated as the selected one.</summary>
    private void RefreshBossRepeat()
    {
        if (_shownRepeat != _game.RepeatBossAttack) { _shownRepeat = _game.RepeatBossAttack; OnPropertyChanged(nameof(RepeatBossAttack)); }
        BossRepeatText = InGame ? _game.BossRepeatText : "";
        _refreshingAttacks = true; // a drop-down whose list changes clears its selection by itself
        var before = BossAttacks;
        BossAttacks = InGame ? _game.BossAttacks : Array.Empty<BossAttack>();
        _refreshingAttacks = false;
        if (DateTime.UtcNow - _attackPicked < TimeSpan.FromMilliseconds(500)) return; // a pick on its way to the game
        var repeated = _game.RepeatedBossAttack;
        var selected = repeated == "" ? null : BossAttacks.FirstOrDefault(a => a.Code == repeated);
        if (_selectedBossAttack == selected && ReferenceEquals(before, BossAttacks)) return;
        _selectedBossAttack = selected;
        OnPropertyChanged(nameof(SelectedBossAttack));
    }

    public bool BossesCantDie
    {
        get => _game.BossesCantDie;
        set { _game.BossesCantDie = value; OnPropertyChanged(); LastAction = value ? "Bosses: No Death on (HP stops at 1)." : "Bosses: No Death off."; }
    }

    public int ErgoAmount
    {
        get => Settings.ErgoAmount;
        set { Settings.ErgoAmount = Math.Clamp(value, 1, 99_999_999); Settings.Save(); OnPropertyChanged(); }
    }

    public bool NoDamage
    {
        get => _game.NoDamage;
        set { _game.NoDamage = value; OnPropertyChanged(); LastAction = value ? "No Damage on." : "No Damage off."; }
    }

    public bool BossesNoDamage
    {
        get => _game.BossesNoDamage;
        set { _game.BossesNoDamage = value; OnPropertyChanged(); LastAction = value ? "Bosses: No Damage on." : "Bosses: No Damage off."; }
    }

    public bool NoDeath
    {
        get => _game.NoDeath;
        set { _game.NoDeath = value; OnPropertyChanged(); LastAction = value ? "No Death on. Your HP stops at 1." : "No Death off."; }
    }

    // ---------- Game loop ----------

    private void Tick()
    {
        if (NoDeath != _game.NoDeath) OnPropertyChanged(nameof(NoDeath));
        if (DisableAi != _game.DisableAi) OnPropertyChanged(nameof(DisableAi));
        var s = _game.Snapshot;
        if (IsAttached != s.Attached) CommandManager.InvalidateRequerySuggested();
        IsAttached = s.Attached;
        if (s.Attached && _game.GameExe is { Length: > 0 } exe && (exe != Settings.GameExe || _game.GameAumid != Settings.GameAumid))
        {
            Settings.GameExe = exe;
            Settings.GameAumid = _game.GameAumid;
            Settings.Save();
        }
        StatusText = s.Status;
        StatusDetail = s.Detail;
        InGame = s.InGame;
        if (s.InGame && !_warpsRequested) { _warpsRequested = true; _game.LoadStargazers(); }
        if (s.InGame && !_itemsRequested) { _itemsRequested = true; _game.LoadItems(); }
        if (!s.Attached) _warpsRequested = _itemsRequested = false;
        if (!s.InGame)
        {
            HpText = StaminaText = ErgoText = "-";
            Ergo.Show(null);
            Hp.Show(null);
            LevelText = "-";
            ShowNg(0, "");
            foreach (var r in Stats) { r.Value = -1; if (!r.Editing) r.Box = ""; }
            BossText = "No boss nearby";
            BossPhaseText = "";
            RefreshBossRepeat();
            BossOverlay.Update(Array.Empty<BossInfo>());
            return;
        }
        HpText = $"{s.Hp} / {s.HpMax}";
        StaminaText = $"{s.Stamina} / {s.StaminaMax}";
        ErgoText = s.Ergo.ToString("N0");
        Ergo.Show(s.Ergo);
        Hp.Show(s.Hp);
        LevelText = s.Level > 0 ? s.Level.ToString() : "-";
        ShowNg(s.NgRound, s.Character);
        foreach (var r in Stats)
        {
            if (r.Editing || r.Pending || DateTime.UtcNow - r.LastStep < TimeSpan.FromMilliseconds(800)) continue;
            r.Value = (int)r.Stat < s.FirstStats.Length ? s.FirstStats[(int)r.Stat] : -1;
            r.Min = (int)r.Stat < s.FirstStatMins.Length ? s.FirstStatMins[(int)r.Stat] : 1;
            r.Box = r.Value >= 0 ? r.Value.ToString() : "";
        }
        BossText = s.Bosses.Count == 0 ? "No boss nearby"
            : string.Join("\n", s.Bosses.Select(b => $"{b.Name}: {b.Hp} / {b.HpMax}"));
        BossPhaseText = _game.BossPhaseText;
        RefreshBossRepeat();
        BossOverlay.Update(_game.BossInfos);
    }

    // ---------- Hotkeys ----------

    /// <summary>The Hotkeys tab's sub-tabs.</summary>
    public IReadOnlyList<HotkeyGroup> HotkeyGroups { get; }
    public IReadOnlyList<HotkeyActionViewModel> HotkeyActions { get; }
    public RelayCommand RecordHotkeyCommand { get; }

    public bool HotkeysEnabled
    {
        get => Settings.HotkeysEnabled;
        set { Settings.HotkeysEnabled = value; Settings.Save(); OnPropertyChanged(); }
    }

    public bool HotkeysOnlyWhenGameFocused
    {
        get => Settings.HotkeysOnlyWhenGameFocused;
        set { Settings.HotkeysOnlyWhenGameFocused = value; Settings.Save(); OnPropertyChanged(); }
    }

    private void StartRecording(HotkeyActionViewModel? action)
    {
        if (action is null) return;
        if (_recording is not null) _recording.IsRecording = false;
        _recording = action;
        action.IsRecording = true;
    }

    private void ClearHotkey(HotkeyActionViewModel? action)
    {
        if (action is null) return;
        action.Binding = null;
        Settings.Hotkeys.Remove(action.Id);
        Settings.Save();
        UpdateHotkeyConflicts();
    }

    private void UpdateHotkeyConflicts()
    {
        foreach (var a in HotkeyActions)
        {
            var others = a.Binding is { Key: > 0 } b
                ? HotkeyActions.Where(o => o != a && o.Binding is { Key: > 0 } ob && ob.Key == b.Key && ob.Ctrl == b.Ctrl && ob.Alt == b.Alt && ob.Shift == b.Shift).Select(o => o.Name).ToList()
                : new List<string>();
            a.Conflict = others.Count > 0 ? "Same key as: " + string.Join(", ", others) : "";
        }
    }

    private void OnKeyPressed(KeyChord chord)
    {
        if (_recording is { } rec)
        {
            rec.IsRecording = false;
            _recording = null;
            if (chord.Key == EscapeKey) return;
            if (chord.Key is BackspaceKey or DeleteKey && !chord.Ctrl && !chord.Alt && !chord.Shift) { ClearHotkey(rec); return; }
            var binding = new HotkeyBinding { Key = chord.Key, Ctrl = chord.Ctrl, Alt = chord.Alt, Shift = chord.Shift };
            foreach (var other in HotkeyActions.Where(a => a != rec && a.Matches(chord)).ToList()) ClearHotkey(other);
            rec.Binding = binding;
            Settings.Hotkeys[rec.Id] = binding;
            Settings.Save();
            UpdateHotkeyConflicts();
            return;
        }

        if (!HotkeysEnabled) return;
        // Before the game runs, the tool's own window takes the game's place, so cheats can be set up in advance.
        if (HotkeysOnlyWhenGameFocused && !IsFocused(IsAttached ? _game.ProcessId : Environment.ProcessId)) return;
        if (!IsAttached && IsTyping(chord)) return;
        foreach (var a in HotkeyActions.Where(a => a.Matches(chord)))
        {
            if (a.NeedsGame && !IsAttached) LastAction = $"{a.Name}: the tool isn't connected to the game.";
            else a.Run();
        }
    }

    private static bool IsFocused(int processId)
    {
        NativeMethods.GetWindowThreadProcessId(NativeMethods.GetForegroundWindow(), out var pid);
        return pid != 0 && pid == (uint)processId;
    }

    /// <summary>The key goes into one of the tool's text boxes (a number, a warp's name): it isn't meant as a hotkey.</summary>
    private static bool IsTyping(KeyChord c) =>
        !c.Ctrl && !c.Alt && c.Key is not (>= F1Key and <= F24Key)
        && IsFocused(Environment.ProcessId) && Keyboard.FocusedElement is TextBox { IsReadOnly: false };

    // ---------- Run codes ----------

    private string _runCodeText = "";
    /// <summary>A code typed from someone's loading screen (Settings tab).</summary>
    public string RunCodeText
    {
        get => _runCodeText;
        set { if (Set(ref _runCodeText, value)) OnPropertyChanged(nameof(RunCodeResult)); }
    }

    public string RunCodeResult
    {
        get
        {
            if (string.IsNullOrWhiteSpace(RunCodeText)) return "";
            if (RunCode.Decode(RunCodeText, out var error) is not { } code) return error;
            var shown = code.TimeUtc.ToLocalTime();
            var last = code.MinutesSince switch
            {
                null => "",
                RunCode.MaxMinutesSince => "Last cheat active: more than 17 hours before this screen\n",
                { } m => $"Last cheat active: {shown.AddMinutes(-m):g}, {(m < 60 ? $"{m} min" : $"{m / 60} h {m % 60:00} min")} before this screen\n",
            };
            return $"Valid code\nOn at that moment: {RunCode.Names(code.On)}\n{last}Used before, off by then: {RunCode.Names(code.Used & ~code.On)}\n"
                   + $"Shown: {shown:g} (your time)\nTool version: 1.0.{code.Build}";
        }
    }

    // ---------- Updates ----------

    public RelayCommand CheckUpdatesCommand { get; }
    public RelayCommand InstallUpdateCommand { get; }

    public string UpdateStatus { get => _updateStatus; private set => Set(ref _updateStatus, value); }
    public bool UpdateAvailable => _update is not null;
    public bool NoUpdateAvailable => _update is null;
    public string UpdateButtonText => _update is null ? "" : $"Update to {_update.Version.ToString(3)}";

    public bool TestBuilds
    {
        get => Settings.TestBuilds;
        set
        {
            Settings.TestBuilds = value; Settings.Save(); OnPropertyChanged();
            _update = null; RaiseUpdateProps();
            _ = CheckUpdatesAsync(userAsked: true);
        }
    }

    public bool CheckUpdatesAtStartup
    {
        get => Settings.CheckUpdatesAtStartup;
        set { Settings.CheckUpdatesAtStartup = value; Settings.Save(); OnPropertyChanged(); }
    }

    private void RaiseUpdateProps()
    {
        OnPropertyChanged(nameof(UpdateAvailable));
        OnPropertyChanged(nameof(NoUpdateAvailable));
        OnPropertyChanged(nameof(UpdateButtonText));
    }

    private async Task CheckUpdatesAsync(bool userAsked)
    {
        _updating = true;
        CommandManager.InvalidateRequerySuggested();
        if (userAsked) UpdateStatus = "Checking...";
        try
        {
            var info = await Updater.CheckAsync(Settings.TestBuilds, _cts.Token);
            var current = Updater.CurrentVersion;
            _update = info.Version > new Version(current.Major, current.Minor, Math.Max(current.Build, 0)) ? info : null;
            UpdateStatus = _update is null
                ? $"You have the latest build ({current.ToString(3)})."
                : $"Build {info.Version.ToString(3)} is available.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _update = null;
            if (userAsked) UpdateStatus = "Update check failed: " + ex.Message;
        }
        finally
        {
            _updating = false;
            RaiseUpdateProps();
            if (userAsked) LastAction = UpdateStatus;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (_update is null) return;
        _updating = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            Settings.Save();
            var progress = new Progress<double>(f => LastAction = $"Downloading build {_update.Version.ToString(3)}... {f:P0}");
            await Updater.DownloadAndRestartAsync(_update, Settings.TestBuilds, progress, _cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastAction = "Update failed: " + ex.Message;
            _updating = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _cts.Cancel();
        _keyboard.Dispose();
        _game.Dispose(); // turns every cheat off in the game first
        Settings.Save();
    }
}
