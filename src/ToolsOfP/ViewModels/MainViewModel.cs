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
    private const int EscapeKey = 0x1B, BackspaceKey = 0x08, DeleteKey = 0x2E;

    private readonly CancellationTokenSource _cts = new();
    private readonly GameConnection _game = new();
    private readonly KeyboardHook _keyboard = new();
    private readonly DispatcherTimer _timer;
    private bool _updating;
    private UpdateInfo? _update;
    private HotkeyActionViewModel? _recording;
    private string _status = "Looking for Lies of P...", _statusDetail = "", _lastAction = "", _updateStatus = "";
    private string _hp = "-", _stamina = "-", _ergo = "-", _tokenBox = "", _bossText = "No boss nearby";
    private bool _isAttached, _inGame;

    public AppSettings Settings { get; } = AppSettings.Load();

    public MainViewModel()
    {
        CheckUpdatesCommand = new RelayCommand(() => _ = CheckUpdatesAsync(userAsked: true), () => !_updating);
        InstallUpdateCommand = new RelayCommand(() => _ = InstallUpdateAsync(), () => _update is not null && !_updating);
        SaveTokenCommand = new RelayCommand(SaveToken);
        DiagnoseCommand = new RelayCommand(() => { LastAction = "Testing game functions..."; _game.DiagnoseGameFunctions(); }, () => IsAttached);
        QuitoutCommand = new RelayCommand(() => _game.Quitout(), () => InGame);
        AddErgoCommand = new RelayCommand(() => _game.AddErgo(Settings.ErgoAmount), () => InGame);
        SubErgoCommand = new RelayCommand(() => _game.AddErgo(-Settings.ErgoAmount), () => InGame);
        SetErgoCommand = new RelayCommand(SetErgoFromBox, () => InGame);
        ErgoBoxUpCommand = new RelayCommand(() => StepErgoBox(+1));
        ErgoBoxDownCommand = new RelayCommand(() => StepErgoBox(-1));
        PlayerHpCommand = new RelayCommand(() => _game.RefillHp(), () => InGame);
        BossHpCommand = new RelayCommand(p => _game.SetBossHpPercent(int.Parse((string)p!)), _ => InGame);
        RecordHotkeyCommand = new RelayCommand(p => StartRecording(p as HotkeyActionViewModel));
        ClearHotkeyCommand = new RelayCommand(p => ClearHotkey(p as HotkeyActionViewModel));

        _game.Message += m => App.Current?.Dispatcher.BeginInvoke(() => LastAction = m);

        HotkeyActions = new List<HotkeyActionViewModel>
        {
            new("Toggle.NoDamage", "No Damage", () => NoDamage = !NoDamage),
            new("Toggle.NoDeath", "No Death", () => NoDeath = !NoDeath),
            new("Toggle.BossesNoDamage", "Bosses: No Damage", () => BossesNoDamage = !BossesNoDamage),
            new("Toggle.BossesCantDie", "Bosses: No Death", () => BossesCantDie = !BossesCantDie),
            new("Toggle.InfiniteStamina", "Infinite Stamina", () => InfiniteStamina = !InfiniteStamina),
            new("Toggle.InfiniteFable", "Infinite Fable", () => InfiniteFable = !InfiniteFable),
            new("Toggle.InfiniteLegion", "Infinite Legion", () => InfiniteLegion = !InfiniteLegion),
            new("Toggle.InfiniteDurability", "Infinite Durability", () => InfiniteDurability = !InfiniteDurability),
            new("Toggle.InfiniteItems", "Infinite Items", () => InfiniteItems = !InfiniteItems),
            new("Toggle.InfinitePoise", "Infinite Poise", () => InfinitePoise = !InfinitePoise),
            new("Toggle.OneShotKill", "One-Shot Kill", () => OneShotKill = !OneShotKill),
            new("Toggle.DisableAi", "Disable AI", () => DisableAi = !DisableAi),
            new("Toggle.AllNoDeath", "All: No Death", () => AllNoDeath = !AllNoDeath),
            new("Toggle.AllNoDamage", "All: No Damage", () => AllNoDamage = !AllNoDamage),
            new("AddErgo", "Ergo up", () => _game.AddErgo(Settings.ErgoAmount)),
            new("SubErgo", "Ergo down", () => _game.AddErgo(-Settings.ErgoAmount)),
            new("Quitout", "Quitout", () => _game.Quitout()),
            new("PlayerHp.100", "Refill your HP", () => _game.RefillHp()),
            new("BossHp.100", "Boss HP: full", () => _game.SetBossHpPercent(100)),
            new("BossHp.75", "Boss HP: 75%", () => _game.SetBossHpPercent(75)),
            new("BossHp.50", "Boss HP: 50%", () => _game.SetBossHpPercent(50)),
            new("BossHp.25", "Boss HP: 25%", () => _game.SetBossHpPercent(25)),
            new("BossHp.1", "Boss HP: 1", () => _game.SetBossHpPercent(1)),
        };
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
    public RelayCommand SetErgoCommand { get; }
    public RelayCommand ErgoBoxUpCommand { get; }
    public RelayCommand ErgoBoxDownCommand { get; }

    /// <summary>Changes the number in the ergo box by the step amount. Nothing reaches the game until Set or Enter.</summary>
    public void StepErgoBox(int sign)
    {
        var digits = new string(ErgoEdit.Where(char.IsDigit).ToArray());
        long.TryParse(digits, out var v);
        ErgoEditing = true;
        ErgoEdit = Math.Clamp(v + sign * (long)Settings.ErgoAmount, 0, 999_999_999).ToString();
    }

    private string _ergoEdit = "";
    /// <summary>The ergo box: shows the live ergo, unless the user is typing in it.</summary>
    public string ErgoEdit { get => _ergoEdit; set => Set(ref _ergoEdit, value); }
    public bool ErgoEditing { get; set; }

    private void SetErgoFromBox()
    {
        var digits = new string(ErgoEdit.Where(char.IsDigit).ToArray());
        if (digits.Length == 0 || !long.TryParse(digits, out var v)) { LastAction = "Type a number of ergo."; return; }
        _game.SetErgo((int)Math.Min(v, 999_999_999));
        ErgoEditing = false; // back to showing the live value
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
    public RelayCommand PlayerHpCommand { get; }
    public RelayCommand BossHpCommand { get; }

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
        IsAttached = s.Attached;
        StatusText = s.Status;
        StatusDetail = s.Detail;
        InGame = s.InGame;
        if (!s.InGame)
        {
            HpText = StaminaText = ErgoText = "-";
            if (!ErgoEditing) ErgoEdit = "";
            BossText = "No boss nearby";
            return;
        }
        HpText = s.HpCheatFlag ? $"{s.Hp} / {s.HpMax}   (cheat flag on, cheat value {s.HpCheatValue})" : $"{s.Hp} / {s.HpMax}";
        StaminaText = $"{s.Stamina} / {s.StaminaMax}";
        ErgoText = s.Ergo.ToString("N0");
        if (!ErgoEditing) ErgoEdit = s.Ergo.ToString();
        BossText = s.Bosses.Count == 0 ? "No boss nearby"
            : string.Join("\n", s.Bosses.Select(b => $"{b.Name}: {b.Hp} / {b.HpMax}"));
    }

    // ---------- Hotkeys ----------

    public IReadOnlyList<HotkeyActionViewModel> HotkeyActions { get; }
    public RelayCommand RecordHotkeyCommand { get; }
    public RelayCommand ClearHotkeyCommand { get; }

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

        if (!HotkeysEnabled || !IsAttached) return;
        if (HotkeysOnlyWhenGameFocused && !GameIsFocused()) return;
        foreach (var a in HotkeyActions.Where(a => a.Matches(chord))) a.Run();
    }

    private bool GameIsFocused()
    {
        NativeMethods.GetWindowThreadProcessId(NativeMethods.GetForegroundWindow(), out var pid);
        return pid != 0 && pid == (uint)_game.ProcessId;
    }

    // ---------- Updates ----------

    public RelayCommand CheckUpdatesCommand { get; }
    public RelayCommand InstallUpdateCommand { get; }
    public RelayCommand SaveTokenCommand { get; }
    public RelayCommand DiagnoseCommand { get; }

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

    /// <summary>Only needed while the GitHub repo is private.</summary>
    public string TokenBox { get => _tokenBox; set => Set(ref _tokenBox, value); }
    public bool HasToken => !string.IsNullOrEmpty(Settings.GitHubTokenProtected);

    private void SaveToken()
    {
        Settings.GitHubTokenProtected = Updater.ProtectToken(TokenBox);
        Settings.Save();
        TokenBox = "";
        OnPropertyChanged(nameof(HasToken));
        LastAction = HasToken ? "GitHub token saved (encrypted for your Windows account)." : "GitHub token removed.";
        _ = CheckUpdatesAsync(userAsked: true);
    }

    private void RaiseUpdateProps()
    {
        OnPropertyChanged(nameof(UpdateAvailable));
        OnPropertyChanged(nameof(NoUpdateAvailable));
        OnPropertyChanged(nameof(UpdateButtonText));
    }

    private async Task CheckUpdatesAsync(bool userAsked)
    {
        var token = Updater.UnprotectToken(Settings.GitHubTokenProtected);
        _updating = true;
        CommandManager.InvalidateRequerySuggested();
        if (userAsked) UpdateStatus = "Checking...";
        try
        {
            var info = await Updater.CheckAsync(token, Settings.TestBuilds, _cts.Token);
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
        var token = Updater.UnprotectToken(Settings.GitHubTokenProtected);
        if (_update is null) return;
        _updating = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            Settings.Save();
            var progress = new Progress<double>(f => LastAction = $"Downloading build {_update.Version.ToString(3)}... {f:P0}");
            await Updater.DownloadAndRestartAsync(token, _update, Settings.TestBuilds, progress, _cts.Token);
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
