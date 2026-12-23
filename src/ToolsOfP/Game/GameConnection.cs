using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using ToolsOfP.Memory;

namespace ToolsOfP.Game;

public sealed record BossSnapshot(ulong Address, string Name, int Hp, int HpMax);

public sealed record GameSnapshot(
    bool Attached, string Status, string Detail,
    bool InGame, int Hp, int HpMax, int Stamina, int StaminaMax, int Ergo, int HpCheatValue, bool HpCheatFlag,
    IReadOnlyList<BossSnapshot> Bosses)
{
    public int Level { get; init; }
    /// <summary>Character (levelled) value of each ELFirstStat, indexed by the enum; -1 = unknown.</summary>
    public int[] FirstStats { get; init; } = Array.Empty<int>();
    /// <summary>Lowest value of each ELFirstStat: the starting class value (DefaultStat); 1 = unknown.</summary>
    public int[] FirstStatMins { get; init; } = Array.Empty<int>();
}

/// <summary>
/// Finds Lies of P from any PC store (every build's exe is named LOP-&lt;platform&gt;-Shipping), attaches,
/// and runs one worker thread that reads the game, keeps the cheats applied and runs queued commands.
/// All game memory access happens on that thread; the UI only reads <see cref="Snapshot"/> and queues commands.
/// </summary>
public sealed partial class GameConnection : IDisposable
{
    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;

    private ProcessMemory? _memory;
    private Unreal? _ue;
    private ulong _player;
    private GameThread? _gt;
    private bool _gtTried;
    private DamagePatch? _patch;
    private bool _patchTried;
    private readonly Dictionary<string, CodeDetour?> _detours = new();
    private ulong _broadcast; // the game's multicast-delegate Broadcast, found next to its ergo code
    private bool _broadcastTried;
    private List<ulong> _bosses = new();
    private DateTime _nextPlayerSearch, _nextBossSearch, _nextSnapshot;
    private string _status = "Looking for Lies of P...", _detail = "";

    public volatile GameSnapshot Snapshot = new(false, "Looking for Lies of P...", "", false, 0, 0, 0, 0, 0, 0, false, Array.Empty<BossSnapshot>());

    // Cheats (set from the UI, applied by the worker every few ms)
    public volatile bool BossesCantDie;     // boss HP goes down but stops at 1
    public volatile bool NoDamage;          // the game's own per-stat cheat flag on the player's HP
    public volatile bool BossesNoDamage;    // same flag on the bosses' HP
    public volatile bool NoDeath;           // HP goes down but stops at 1 (experimental, see ApplyNoDeath)
    public volatile bool InfiniteStamina;   // stamina refilled to max every step
    public volatile bool InfiniteFable;     // Fable gauge refilled to max every step
    public volatile bool InfiniteLegion;    // Legion arm gauge refilled to max every step
    public volatile bool NoClip;            // no collision, flying movement; rise/sink with the triggers or hotkeys
    public volatile int NoClipSpeed = 1000; // cm per second
    /// <summary>Per ailment (index into ResistStats): its resistance held very high.</summary>
    public readonly bool[] AilmentImmune = new bool[ResistStats.Length];
    public bool NoAilments { set { for (var i = 0; i < AilmentImmune.Length; i++) AilmentImmune[i] = value; } }
    public volatile bool InfiniteDurability; // code patch: weapon durability can go up but never down
    public volatile bool InfiniteItems;     // code patch: item counts can go up but never down
    public volatile bool InfinitePoise;     // poise (tough point) refilled to max every step
    public volatile bool OneShotKill;       // any enemy HP drop goes to 0 (part of the damage patch)
    public volatile bool AllNoDamage;       // nobody's HP drops (damage patch)
    public volatile bool AllNoDeath;        // everybody's HP stops at 1 (damage patch)
    public volatile bool NoRoll;            // the game's Dash_Disable action state: no dodging, running still works
    public volatile bool DisableAi;         // ULAIUtilFuncLibrary::SetAIEnabled(false)

    public volatile int ProcessId;          // 0 when not attached

    public event Action<string>? Message;   // short result text for the status line

    public GameConnection()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Game worker" };
        _thread.Start();
    }

    public void Enqueue(Action command) => _commands.Enqueue(command);

    /// <summary>How the attached game was started, so the Launch button can start it the same way next time.</summary>
    public string? GameExe { get; private set; }
    public string? GameAumid { get; private set; }

    public static Process? FindGame() =>
        Process.GetProcesses().FirstOrDefault(p =>
            p.ProcessName.StartsWith("LOP-", StringComparison.OrdinalIgnoreCase) &&
            p.ProcessName.EndsWith("-Shipping", StringComparison.OrdinalIgnoreCase));

    private bool Attached => _memory is not null && !_memory.HasExited && _ue is not null;

    private void Run()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                if (!Attached)
                {
                    Detach();
                    if (!TryAttach()) { Publish(); Thread.Sleep(1500); continue; }
                }
                Step();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _status = "Error: " + ex.Message; Detach(); Thread.Sleep(1500); }
            Thread.Sleep(5);
        }
    }

    private bool TryAttach()
    {
        var game = FindGame();
        if (game is null) { _status = "Looking for Lies of P..."; _detail = ""; return false; }

        _memory = ProcessMemory.Open(game);
        if (_memory is null) { _status = "Found the game but can't open it. Run the tool as administrator."; return false; }

        var module = game.MainModule!;
        var file = module.FileName ?? "";
        var ver = FileVersionInfo.GetVersionInfo(file);
        var store = game.ProcessName.Contains("WinGDK", StringComparison.OrdinalIgnoreCase) ? "Game Pass / Microsoft Store"
                  : game.ProcessName.Contains("Win64", StringComparison.OrdinalIgnoreCase) ? "Steam or other Win64 build"
                  : game.ProcessName;
        _status = "Game found, reading the engine...";
        Publish();

        var ue = new Unreal(_memory, (ulong)module.BaseAddress, (ulong)module.ModuleMemorySize, _cts.Token);
        if (!ue.IsValid)
        {
            _status = "Game found, but the engine data wasn't recognised. Please report this.";
            _detail = ue.CandidateInfo;
            _memory.Dispose(); _memory = null;
            Thread.Sleep(3000); // the engine may still be starting
            return false;
        }
        _ue = ue;
        ProcessId = game.Id;
        try { (GameExe, GameAumid) = GameLauncher.Describe(game); } catch { }
        _status = $"Attached: {game.ProcessName}.exe ({store})";
        _detail = $"{file}\nVersion {ver.FileVersion}, {new FileInfo(file).Length:N0} bytes\n" +
                  $"GUObjectArray base+0x{ue.ObjectArray - ue.ModuleBase:X} ({ue.NumObjects:N0} objects), FNamePool base+0x{ue.NamePool - ue.ModuleBase:X}";
        return true;
    }

    private void Detach()
    {
        try
        {
            if (_memory is { HasExited: true }) WriteCrashReport();
            if (_memory is { HasExited: false })
            {
                ResetGameSpeed();
                ResetCharacterSpeed();
                ReleaseHidden();
                ReleaseBossRepeat();
                ReleaseBossPhases();
                _gt?.Uninstall(); _patch?.Uninstall(); foreach (var d in _detours.Values) d?.Disable();
                _cmdBlock?.Uninstall();
            }
        }
        catch { }
        ForgetGameSpeed();
        ForgetCharacterSpeed();
        ForgetHidden();
        _speedFailedFor = 0;
        _cmdBlock = null;
        _cmdTried = false;
        _blockedCommands = new();
        _cmdState = default;
        _noClipCommands = new();
        _getLocFn = _setLocFn = _traceFn = _sysLib = 0; _getLocRet = null;
        _noClipPlayer = _noClipMove = 0;
        _camActor = _camPlayer = _camController = 0; _frozenBy = FreezeKind.None; _fullTickFlag = default; _staticsCdo = 0; _camYawFlag = default; _camPlayerRot = _camControlRot = null;
        if (_cameraMode != 0) { _cameraMode = 0; CameraChanged?.Invoke(CameraMode.Normal); }
        _appliedFn = _takeOffFn = _takeOffIdFn = 0; _appliedRet = null;
        _patch = null;
        _patchTried = false;
        _detours.Clear();
        _broadcast = 0;
        _broadcastTried = false;
        _memory?.Dispose();
        _gt = null;
        _gtTried = false;
        _hpModes.Clear();
        _firstSeen.Clear();
        _frozen.Clear();
        _durabilityHeld.Clear();
        _weaponFull.Clear();
        _weapons = new();
        _items.Clear();
        foreach (var c in StateCheats) c.Reset();
        _dashClasses.Clear(); _stopFn = _lastStopped = 0;
        _aiDisabled = false;
        _memory = null;
        _ue = null;
        ProcessId = 0; _noClipPlayer = 0;
        _player = 0;
        _bosses = new();
        ResetBossInfo();
        ResetBossRepeat();
        ResetBossPhase();
    }

    // ---------- Worker step ----------

    private void Step()
    {
        var ue = _ue!;
        var now = DateTime.UtcNow;

        DropDeadCharacters();
        if (now < _pauseUntil) _player = 0; // quitting: leave the old world alone until it's gone
        else if (_player == 0 || !ue.IsA(ue.ClassOf(_player), Offsets.PlayerClass))
        {
            _player = 0;
            if (now >= _nextPlayerSearch)
            {
                _nextPlayerSearch = now.AddSeconds(2);
                _player = ue.FindInstances(Offsets.PlayerClass).FirstOrDefault(ue.IsLive);
                if (_player != 0) Note($"player found {_player:X}");
            }
        }
        if (_player != 0 && now >= _nextBossSearch)
        {
            _nextBossSearch = now.AddSeconds(3);
            _bosses = ue.FindInstances(Offsets.NpcClass).Where(n => ue.IsLive(n) && Grade(n) == NpcGrade.Boss).ToList();
        }

        // A custom warp from another area: once the new world has a player (and a moment to settle), move there.
        // A custom warp: as soon as the new world has a player, move it to the spot, while the loading screen is still
        // up (JeanSansTerre saw the Stargazer first when this waited for the normal player search and the 8 s cheat pause).
        if (_pendingCustom is { } pending && now >= _pendingCustomNextCheck)
        {
            _pendingCustomNextCheck = now.AddMilliseconds(100);
            if (now > _pendingCustomUntil) { _pendingCustom = null; Message?.Invoke($"{pending.Name}: the area took too long to load."); }
            else
            {
                var w = ue.FindInstances("LWorldSystem").FirstOrDefault();
                var p = w != 0 && NameOf(ue.R<ulong>(w + WorldCurrentLevelName)).Equals(pending.Level, StringComparison.OrdinalIgnoreCase)
                    ? ue.FindInstances(Offsets.PlayerClass).FirstOrDefault(x => x != _pendingOldPlayer) : 0;
                // Move once the game has finished placing the new character (its arrival has played): moving it any
                // earlier left JeanSansTerre in a blank area, then the game put him back at the Stargazer (Puppet of the
                // Future, 1.0.97). At most 12 s after the character appears.
                if (p == 0) _pendingCustomReady = DateTime.MaxValue;
                else if (_pendingCustomReady == DateTime.MaxValue) _pendingCustomReady = now.AddSeconds(12);
                else if (now >= _pendingCustomReady || (_arrivalDonePlayer == p && now >= _arrivalDoneAt.AddMilliseconds(200)))
                {
                    _pendingCustom = null;
                    var target = pending;
                    Enqueue(() => MoveToCustom(target, 300, p)); // within 3 m: the spawn worked
                }
            }
        }

        StepArrivalLock(now);
        StepMenuRestore(now);

        while (_commands.TryDequeue(out var cmd))
        {
            try { cmd(); }
            catch (Exception ex) { Message?.Invoke("Failed: " + ex.Message); }
        }
        StepFreecam();
        StepGameSpeed();
        StepCharacterSpeed();
        StepHide(now);
        StepGameLines();
        FlushDebugLog(now);
        DropDeadCharacters(); // the calls above can take a while: a load may have started meanwhile
        NoteCheats();
        StepBossPhase(now);
        StepBossRepeat(now);

        if (_player != 0)
        {
            // No Death: the code patch when it's available (the HP bar follows), else the cheat-flag fallback.
            var patch = (NoDeath || BossesCantDie || HoldBossPhase || OneShotKill || AllNoDamage || AllNoDeath || InfinitePoise) ? Patch() : _patch;
            var floor = patch is not null ? HpMode.Normal : HpMode.NoDeath;
            ApplyHpMode(_player, NoDamage ? HpMode.NoDamage : NoDeath ? floor : HpMode.Normal);
            foreach (var b in _bosses)
                ApplyHpMode(b, ReleasedForSwap(b) ? HpMode.Normal : BossesNoDamage ? HpMode.NoDamage : BossesCantDie || HeldAtOneHp(b) ? floor : HpMode.Normal);
            patch?.SetOneShotKill(OneShotKill, Settled(_player) ? StatEntry(_player, Stat.Hp) : 0);
            patch?.SetAll(AllNoDamage, AllNoDeath);
            patch?.SetKeep(InfinitePoise && Settled(_player) ? StatEntry(_player, Stat.Poise) : 0);
            ApplyAi(DisableAi && Settled(_player));
            if (patch is not null)
            {
                var list = new List<ulong>();
                if (NoDeath && !NoDamage && Settled(_player)) list.Add(StatEntry(_player, Stat.Hp));
                if ((BossesCantDie || HoldBossPhase) && !BossesNoDamage)
                    list.AddRange(_bosses.Where(b => Settled(b) && !ReleasedForSwap(b) && (BossesCantDie || HeldAtOneHp(b))).Select(b => StatEntry(b, Stat.Hp)));
                patch.SetProtected(list);
            }

            var settled = Settled(_player);
            Freeze(_player, Stat.Stamina, Stat.StaminaMax, InfiniteStamina && settled);
            if (InfiniteFable && settled && !_frozen.ContainsKey((_player, Stat.Fable))) FillFable();
            var fableFull = FableFull();
            Freeze(_player, Stat.Fable, Stat.FableMax, InfiniteFable && settled, highWater: fableFull <= 0, maxOverride: fableFull);
            Freeze(_player, Stat.Legion, Stat.LegionMax, InfiniteLegion && settled);
            Freeze(_player, Stat.Poise, Stat.PoiseMax, InfinitePoise && settled);
            HoldResists(settled);
            ApplyStates(_fireImmune, AilmentImmune[0] && settled ? _player : 0, now);
            ApplyStates(_electricImmune, AilmentImmune[1] && settled ? _player : 0, now);
            ApplyStates(_acidImmune, AilmentImmune[2] && settled ? _player : 0, now);
            if (settled && now >= _nextCleanse && AilmentImmune.Any(a => a)) { _nextCleanse = now.AddMilliseconds(200); CleanseAilments(); }
            ApplyNoClip(NoClip && settled);
            ApplyStates(_superArmor, InfinitePoise && settled ? _player : 0, now);
            if (settled) ApplyNoRoll(NoRoll || NoClip || _frozenBy == FreezeKind.Dilation);
            if (NoRoll && settled && _cmdBlock is null) StopDodges(); // fallback when the command block couldn't be installed
        }
        else { _patch?.SetOneShotKill(false, 0); _patch?.SetKeep(0); }

        // Code patches work with or without a loaded save.
        Detour(InfiniteDurability, "Infinite Durability", DurabilityDetour);
        Detour(InfiniteDurability, "Infinite Durability (use)", SharpnessUseDetour);
        HoldDurability(InfiniteDurability && _player != 0, now);
        Detour(InfiniteItems, "Infinite Items", ItemsDetour);

        RecordStep(now);

        if (_redrawHpAt != default && now >= _redrawHpAt)
        {
            _redrawHpAt = default;
            if (_player != 0) RedrawHpBar(_player);
        }

        if (now >= _nextSnapshot)
        {
            _nextSnapshot = now.AddMilliseconds(200);
            Publish();
        }
    }

    private void Publish()
    {
        var ue = _ue;
        if (ue is null || _player == 0)
        {
            Snapshot = new GameSnapshot(ue is not null, _status, _detail, false, 0, 0, 0, 0, 0, 0, false, Array.Empty<BossSnapshot>());
            if (BossInfos.Count > 0) BossInfos = Array.Empty<BossInfo>();
            return;
        }
        PublishBossInfo();
        var he = StatEntry(_player, Stat.Hp);
        var bosses = _bosses
            .Select(b => new BossSnapshot(b, BossName(b), StatValue(b, Stat.Hp), StatValue(b, Stat.HpMax)))
            .Where(b => b.HpMax > 0)
            .ToList();
        Snapshot = new GameSnapshot(true, _status, _detail, true,
            StatValue(_player, Stat.Hp), StatValue(_player, Stat.HpMax),
            StatValue(_player, Stat.Stamina), StatValue(_player, Stat.StaminaMax),
            ue.R<int>(ErgoAddress()),
            he != 0 ? ue.R<int>(he + Offsets.StatData_ValueForCheat) : 0,
            he != 0 && ue.R<byte>(he + Offsets.StatData_AppliedCheat) != 0,
            bosses)
        {
            Level = _ue!.R<int>(SaveAddress() + Offsets.SaveGame_Level),
            FirstStats = Enumerable.Range(0, 8).Select(i => FirstStatValue((FirstStat)i)).ToArray(),
            FirstStatMins = Enumerable.Range(0, 8).Select(i => FirstStatEntry((FirstStat)i) is var e and not 0 ? Math.Max(1, ue.R<int>(e + 4)) : 1).ToArray(),
        };
    }

    // ---------- Game data helpers (worker thread only) ----------

    /// <summary>Address of a stat entry's Value in a character's stat table, or 0.</summary>
    private ulong StatAddress(ulong character, Stat stat) => StatEntry(character, stat) is var e and not 0 ? e + Offsets.StatData_Value : 0;

    private ulong StatEntry(ulong character, Stat stat)
    {
        var ue = _ue!;
        if (!Alive(character)) return 0; // every stat write goes through here: never write into a deleted character
        var list = ue.P(ue.P(character + Offsets.Character_StatComponent) + Offsets.StatComponent_StatDataList);
        var data = ue.P(list + Offsets.StatList_StatList);
        var count = ue.R<int>(list + Offsets.StatList_StatList + 8);
        for (var i = 0; data != 0 && i < Math.Min(count, 512); i++)
        {
            var e = data + (ulong)(i * Offsets.StatData_Size);
            if (ue.R<byte>(e + Offsets.StatData_Type) == (byte)stat) return e;
        }
        return 0;
    }

    private int StatValue(ulong character, Stat stat) => StatAddress(character, stat) is var a and not 0 ? _ue!.R<int>(a) : -1;

    private ulong SaveAddress() => _ue!.P(_player + Offsets.PC_PlayingGameData);

    /// <summary>
    /// The stat as the level-up screen shows it: DefaultStat (from the starting class) + CharacterStat (points put in);
    /// CharacterStat alone read 0 on JeanSansTerre's character (1.0.44). Falls back to the save's list. -1 = unknown.
    /// </summary>
    private int FirstStatValue(FirstStat stat)
    {
        var ue = _ue!;
        var e = FirstStatEntry(stat);
        var v = e == 0 ? 0 : ue.R<int>(e + 4) + ue.R<int>(e + Offsets.FirstStat_Character);
        if (v <= 0 && SavedFirstStat(stat) is var sv and not 0) v = ue.R<int>(sv);
        return v > 0 ? v : -1;
    }

    /// <summary>The player's FLFirstStatData entry for a stat, or 0.</summary>
    private ulong FirstStatEntry(FirstStat stat)
    {
        if (_player == 0 || stat == 0) return 0;
        var ue = _ue!;
        var data = ue.P(_player + Offsets.PC_FirstStatDataList);
        var count = ue.R<int>(_player + Offsets.PC_FirstStatDataList + 8);
        for (var i = 0; data != 0 && i < Math.Min(count, 16); i++)
        {
            var e = data + (ulong)(i * Offsets.FirstStat_Size);
            if (ue.R<byte>(e) == (byte)stat) return e;
        }
        return 0;
    }

    /// <summary>The save data's copy of a stat (FirstStatSimpleList entry's value address), or 0.</summary>
    private ulong SavedFirstStat(FirstStat stat)
    {
        var save = SaveAddress();
        if (save == 0) return 0;
        var ue = _ue!;
        var data = ue.P(save + Offsets.SaveGame_FirstStats);
        var count = ue.R<int>(save + Offsets.SaveGame_FirstStats + 8);
        for (var i = 0; data != 0 && i < Math.Min(count, 16); i++)
            if (ue.R<byte>(data + (ulong)(i * 8)) == (byte)stat) return data + (ulong)(i * 8) + 4;
        return 0;
    }

    private ulong ErgoAddress() => _ue!.P(_player + Offsets.PC_PlayingGameData) is var s and not 0 ? s + Offsets.SaveGame_Ergo : 0;

    private NpcGrade Grade(ulong npc) => _ue!.P(npc + Offsets.Npc_NPCInfo) is var info and not 0 ? (NpcGrade)_ue.R<byte>(info + Offsets.NpcInfo_Grade) : NpcGrade.None;

    private string BossName(ulong npc) => _ue!.P(npc + Offsets.Npc_NPCInfo) is var info and not 0 ? _ue.FNameAt(info + Offsets.NpcInfo_CodeName) : _ue.ObjName(npc);

    // ---------- Game functions (need the game-thread hook) ----------

    private GameThread? Gt()
    {
        if (_gt is not null || _gtTried) return _gt;
        _gtTried = true;
        var gt = new GameThread(_memory!, _ue!);
        var ok = gt.Install();
        _gameThreadInfo = gt.Info;
        Message?.Invoke(gt.Info);
        return _gt = ok ? gt : null;
    }

    private string _gameThreadInfo = "";

    private DamagePatch? Patch()
    {
        if (_patch is not null || _patchTried) return _patch;
        _patchTried = true;
        var p = new DamagePatch(_memory!);
        var ok = p.Install(_ue!.ModuleBase, (ulong)_memory!.Process.MainModule!.ModuleMemorySize);
        Message?.Invoke(p.Info);
        return _patch = ok ? p : null;
    }

    /// <summary>
    /// The game's multicast-delegate broadcast, called right after its own "add ergo" code
    /// (community CE table, "add 5,000,000 Ergo"): mov [r8],eax / mov rax,[r9+1008] / ... /
    /// lea rcx,[rax+478] / call Broadcast.
    /// </summary>
    private ulong Broadcast()
    {
        if (_broadcast != 0 || _broadcastTried) return _broadcast;
        _broadcastTried = true;
        var code = _memory!.EnumerateRegions(_ue!.ModuleBase, _ue.ModuleBase + (ulong)_memory.Process.MainModule!.ModuleMemorySize).Where(r => r.IsExecutable);
        var hits = AobScanner.Scan(_memory, new AobPattern("41 89 00 49 8B 81 08 10 00 00 8B 98 A4 00 00 00 E8 ?? ?? ?? ?? 48 8D 54 24 ?? 89 5C 24 ?? 48 8D 88 78 04 00 00 E8"), code, maxHits: 2);
        if (hits.Count != 1) return 0;
        var call = hits[0] + 0x25;
        if (!_memory.TryRead(call + 1, out int rel)) return 0;
        return _broadcast = (ulong)((long)call + 5 + rel);
    }

    /// <summary>Makes the HUD redraw the ergo counter (broadcasts UIUpdateCurrentSoul like the game does).</summary>
    private bool RedrawErgo(int ergo)
    {
        var gt = Gt();
        var bc = Broadcast();
        var dispatcher = _ue!.FindInstances("LEventDispatcherSystem").FirstOrDefault();
        if (gt is null || bc == 0 || dispatcher == 0) return false;
        return gt.RawCall(bc, dispatcher + Offsets.EventDispatcher_UIUpdateCurrentSoul, BitConverter.GetBytes(ergo), rdxIsParams: true, owner: dispatcher) is not null;
    }

    /// <summary>Makes the HUD redraw a character's HP bar (broadcasts its DelegateUI_SetHP).</summary>
    private bool RedrawHpBar(ulong character)
    {
        var gt = Gt();
        var bc = Broadcast();
        var hp = StatValue(character, Stat.Hp);
        var max = StatValue(character, Stat.HpMax);
        if (gt is null || bc == 0 || max <= 0) return false;
        var p = new byte[8];
        BitConverter.TryWriteBytes(p.AsSpan(0), Math.Clamp((float)hp / max, 0f, 1f));
        p[4] = 1; // ShowFlag
        return gt.RawCall(bc, character + Offsets.Character_DelegateUI_SetHP, p, rdxIsParams: true, owner: character) is not null;
    }

    private readonly Dictionary<(ulong, Stat), int> _frozen = new();

    /// <summary>A full Fable gauge: units x points per unit. E_FRENZY_POINT_MAX alone isn't a value the HUD can
    /// show (the display disappeared, JeanSansTerre 1.0.16). Falls back to it if the unit stats are missing.</summary>
    private int FableFull()
    {
        var per = StatValue(_player, Stat.FablePerUnit);
        var units = StatValue(_player, Stat.FableUnits);
        var max = StatValue(_player, Stat.FableMax);
        if (per > 0 && units > 0) return max > 0 ? Math.Min(max, per * units) : per * units;
        return 0;
    }

    /// <summary>Fills the Fable gauge through the game (ALPCCharacter::GainFrenzyPoint) so the HUD shows it.</summary>
    private void FillFable()
    {
        var full = FableFull();
        var gt = Gt();
        var fn = gt?.Function("LPCCharacter", "GainFrenzyPoint") ?? 0;
        if (gt is null || fn == 0 || full <= 0) return;
        gt.Call(_player, fn, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("InAmount").Offset), full));
    }

    /// <summary>
    /// Keeps a gauge full with the game's per-stat cheat flag (like No Damage on HP): the game then uses
    /// Value_ForCheat, so the gauge never visibly drops. Refilling the value instead made the bar flicker (JeanSansTerre).
    /// </summary>
    /// <param name="highWater">Hold the highest value the game itself reached instead of the max stat. For Fable:
    /// writing E_FRENZY_POINT_MAX made the Fable display disappear (JeanSansTerre, 1.0.16), so the max stat isn't a value
    /// the HUD can show.</param>
    private void Freeze(ulong character, Stat stat, Stat maxStat, bool on, bool highWater = false, int maxOverride = 0)
    {
        var key = (character, stat);
        var had = _frozen.TryGetValue(key, out var held);
        if (!on && !had) return; // never touch stats we didn't change
        var e = StatEntry(character, stat);
        if (e == 0) return;
        var ue = _ue!;
        var max = StatValue(character, maxStat);
        var value = ue.R<int>(e + Offsets.StatData_Value);
        if (on)
        {
            if (max <= 0) return;
            // The real value still moves under the flag: gains raise the held level, uses don't lower it.
            var target = highWater ? Math.Min(max, Math.Max(had ? held : 0, value)) : max;
            if (value < target) ue.W(e + Offsets.StatData_Value, target);
            if (ue.R<int>(e + Offsets.StatData_ValueForCheat) != target) ue.W(e + Offsets.StatData_ValueForCheat, target);
            if (ue.R<byte>(e + Offsets.StatData_AppliedCheat) == 0) ue.W(e + Offsets.StatData_AppliedCheat, (byte)1);
            _frozen[key] = target;
        }
        else
        {
            ue.W(e + Offsets.StatData_AppliedCheat, (byte)0);
            ue.W(e + Offsets.StatData_ValueForCheat, 0);
            if (value < held) ue.W(e + Offsets.StatData_Value, held); // leave the gauge where it was held
            _frozen.Remove(key);
        }
    }

    // Status ailment immunity: every ailment resistance held at a huge value with the per-stat cheat flag, so
    // build-up never fills the gauge. Writes ToolsOfP-ailments.txt the first time (values before, to check the scale).
    public static readonly Stat[] ResistStats =
        { Stat.FireResist, Stat.ElectricResist, Stat.AcidResist, Stat.CurseResist, Stat.ContaminationResist, Stat.BreakResist, Stat.ImpactResist, Stat.FrozenResist };
    private const int ResistHeld = 99_999;
    private readonly bool[] _resistHeld = new bool[ResistStats.Length];
    private bool _resistLogged;

    private void HoldResists(bool settled)
    {
        var ue = _ue!;
        var any = false;
        for (var i = 0; i < ResistStats.Length; i++)
        {
            var on = AilmentImmune[i] && settled;
            any |= on;
            if (!on && !_resistHeld[i]) continue;
            var e = StatEntry(_player, ResistStats[i]);
            if (e == 0) continue;
            if (on)
            {
                if (ue.R<int>(e + Offsets.StatData_ValueForCheat) != ResistHeld) ue.W(e + Offsets.StatData_ValueForCheat, ResistHeld);
                if (ue.R<byte>(e + Offsets.StatData_AppliedCheat) == 0) ue.W(e + Offsets.StatData_AppliedCheat, (byte)1);
            }
            else
            {
                ue.W(e + Offsets.StatData_AppliedCheat, (byte)0);
                ue.W(e + Offsets.StatData_ValueForCheat, 0);
            }
            _resistHeld[i] = on;
        }
        if (any && !_resistLogged)
        {
            _resistLogged = true;
            var log = new System.Text.StringBuilder();
            foreach (var stat in ResistStats)
            {
                var e = StatEntry(_player, stat);
                log.AppendLine($"{stat} ({(int)stat}): {(e == 0 ? "not found" : $"value {ue.R<int>(e + Offsets.StatData_Value)}, cheat {ue.R<byte>(e + Offsets.StatData_AppliedCheat)}")}");
            }
            try { File.WriteAllText(ToolsOfP.Diag.File("ToolsOfP-ailments.txt"), log.ToString()); } catch { }
        }
    }

    // Ailments whose resistance doesn't stop them (Corruption and Disruption, JeanSansTerre 1.0.120): takes the applied
    // ailment off right away (ULAbnormalComponent at Character+0x8C8: GetAppliedAbnormals, TakeOff(name, true)).
    // Names are matched by element; every name seen goes to ToolsOfP-ailments-seen.txt to check the matching.
    private static readonly string[][] AilmentKeys =
    {
        new[] { "Fire", "Overheat", "Burn" }, new[] { "Electric", "Shock" }, new[] { "Acid", "Decay" },
        new[] { "Curse", "Corruption" }, new[] { "Contamination", "Contami", "Disruption" }, new[] { "Break" }, new[] { "Impact", "Stun" }, new[] { "Frozen", "Freeze", "Frost", "Cold" },
    };
    private DateTime _nextCleanse;
    private readonly HashSet<string> _abnormalsSeen = new();
    private ulong _appliedFn, _takeOffFn, _takeOffIdFn;
    private GameThread.Param? _appliedRet;

    private void CleanseAilments()
    {
        var gt = Gt();
        if (gt is null) return;
        var ue = _ue!;
        var comp = ue.P(_player + 0x8C8);
        if (comp == 0) return;
        if (_appliedFn == 0)
        {
            _appliedFn = gt.Function("LAbnormalComponent", "GetAppliedAbnormals");
            _takeOffFn = gt.Function("LAbnormalComponent", "TakeOff");
            _takeOffIdFn = gt.Function("LAbnormalComponent", "TakeOffByUniqueId");
            _appliedRet = _appliedFn == 0 ? null : gt.Parameters(_appliedFn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        }
        if (_appliedRet is null || _takeOffFn == 0) return;
        var r = gt.Call(comp, _appliedFn);
        if (r is null || _appliedRet.Size < 0x10) return;
        var arr = BitConverter.ToUInt64(r, _appliedRet.Offset);
        var count = BitConverter.ToInt32(r, _appliedRet.Offset + 8);
        var newSeen = false;
        for (var i = 0; arr != 0 && i < Math.Min(count, 64); i++)
        {
            // TArray<FLDurableAbnormalBPPtr>: pointers to FLDurableAbnormal (AbnormalName +0x10, UniqueId +0x80).
            // Read as names they gave garbage (JeanSansTerre's 1.0.121 log).
            var ab = ue.R<ulong>(arr + (ulong)(i * 8));
            if (ab < 0x10000) continue;
            var code = ue.R<ulong>(ab + 0x10);
            var uid = ue.R<long>(ab + 0x80);
            var name = NameOf(code);
            if (name.StartsWith("<bad")) continue;
            if (name.Length == 0 || name == "None") continue;
            newSeen |= _abnormalsSeen.Add(name);
            if (name.StartsWith("Buff", StringComparison.OrdinalIgnoreCase) || name.Contains("Weapon", StringComparison.OrdinalIgnoreCase)) continue;
            for (var k = 0; k < AilmentKeys.Length && k < AilmentImmune.Length; k++)
            {
                if (!AilmentImmune[k] || !AilmentKeys[k].Any(key => name.Contains(key, StringComparison.OrdinalIgnoreCase))) continue;
                if (_takeOffIdFn != 0 && uid != 0)
                    gt.Call(comp, _takeOffIdFn, (b, p) => { BitConverter.TryWriteBytes(b.AsSpan(p("InAbnormalUniqueId").Offset), uid); b[p("Immediately").Offset] = 1; });
                gt.Call(comp, _takeOffFn, (b, p) => { BitConverter.TryWriteBytes(b.AsSpan(p("InAbnormalCodeName").Offset), code); b[p("Immediately").Offset] = 1; });
                break;
            }
        }
        if (newSeen)
            try { File.WriteAllLines(ToolsOfP.Diag.File("ToolsOfP-ailments-seen.txt"), _abnormalsSeen.Order()); } catch { }
    }

    // No Clip: AActor::SetActorEnableCollision(false) and UCharacterMovementComponent::SetMovementMode(MOVE_Flying),
    // like the engine's Ghost cheat. ACharacter::CharacterMovement +0x248, MovementMode +0x168.
    // Flying has no braking by default, so the character slid like on ice (JeanSansTerre): set MaxFlySpeed (+0x198),
    // MaxAcceleration (+0x1A0) and BrakingDecelerationFlying (+0x1C0) while on, and put them back after.
    // Up/down: controller triggers (RT up, LT down), moved smoothly every step; the game's trigger actions are dropped.
    private ulong _noClipPlayer, _noClipMove;
    private (float Fly, float Accel, float Brake) _noClipSaved;
    private int _noClipHotkey;           // +1 / -1 from the rise/sink hotkeys, glides for a short moment
    private DateTime _noClipHotkeyUntil;
    private const int Move_MaxFlySpeed = 0x198, Move_MaxAcceleration = 0x1A0, Move_BrakingDecelerationFlying = 0x1C0;

    private void ApplyNoClip(bool on)
    {
        if (!on && _noClipPlayer == 0) return;
        if (!Alive(_player)) return;
        var gt = Gt();
        if (gt is null) return;
        var ue = _ue!;
        var collision = gt.Function("Actor", "SetActorEnableCollision");
        var mode = gt.Function("CharacterMovementComponent", "SetMovementMode");
        if (on)
        {
            var move = ue.P(_player + 0x248);
            if (_noClipPlayer != _player)
            {
                if (collision != 0) gt.Call(_player, collision, (b, p) => b[p("bNewActorEnableCollision").Offset] = 0);
                _noClipPlayer = _player;
                _noClipMove = move;
                if (move != 0) _noClipSaved = (ue.R<float>(move + Move_MaxFlySpeed), ue.R<float>(move + Move_MaxAcceleration), ue.R<float>(move + Move_BrakingDecelerationFlying));
            }
            if (move != 0 && mode != 0 && ue.R<byte>(move + 0x168) != 5)
                gt.Call(move, mode, (b, p) => b[p("NewMovementMode").Offset] = 5); // MOVE_Flying
            if (!Alive(_player)) return; // deleted during the calls above
            if (move != 0 && move == _noClipMove)
            {
                float speed = Math.Clamp(NoClipSpeed, 100, 20000);
                if (ue.R<float>(move + Move_MaxFlySpeed) != speed) _memory!.TryWrite(move + Move_MaxFlySpeed, speed);
                if (ue.R<float>(move + Move_MaxAcceleration) != speed * 8) _memory!.TryWrite(move + Move_MaxAcceleration, speed * 8);
                if (ue.R<float>(move + Move_BrakingDecelerationFlying) != speed * 8) _memory!.TryWrite(move + Move_BrakingDecelerationFlying, speed * 8);
            }
            NoClipVertical(gt);
        }
        else
        {
            if (_noClipPlayer == _player)
            {
                if (_noClipMove != 0) _memory!.TryWrite(_noClipMove + Move_Velocity + 8, 0f);
                if (!NoClip && Settled(_player)) DropToGround(gt); // only when switched off, never on a player that is going away
                if (collision != 0) gt.Call(_player, collision, (b, p) => b[p("bNewActorEnableCollision").Offset] = 1);
                if (!Alive(_player)) { _noClipPlayer = _noClipMove = 0; return; }
                var move = ue.P(_player + 0x248);
                if (move != 0 && move == _noClipMove && _noClipSaved.Accel > 0)
                {
                    _memory!.TryWrite(move + Move_MaxFlySpeed, _noClipSaved.Fly);
                    _memory!.TryWrite(move + Move_MaxAcceleration, _noClipSaved.Accel);
                    _memory!.TryWrite(move + Move_BrakingDecelerationFlying, _noClipSaved.Brake);
                }
                if (move != 0 && mode != 0) gt.Call(move, mode, (b, p) => b[p("NewMovementMode").Offset] = 3); // MOVE_Falling
            }
            _noClipPlayer = 0;
            _noClipMove = 0;
        }
    }

    private ulong _getLocFn, _setLocFn, _traceFn, _sysLib;
    private GameThread.Param? _getLocRet;
    private const int Move_Velocity = 0xC4; // UMovementComponent::Velocity

    /// <summary>
    /// Up/down by trigger pressure (or a held hotkey), at the No Clip speed. Teleporting every step was jerky (JeanSansTerre,
    /// 1.0.117), so this writes the movement component's vertical velocity instead, many times a frame, with no game call.
    /// </summary>
    private void NoClipVertical(GameThread gt)
    {
        var now = DateTime.UtcNow;
        var (lt, rt, _, _) = ToolsOfP.Native.XInput.Analog();
        float dir = (rt > 0.1f ? rt : 0) - (lt > 0.1f ? lt : 0);
        if (now < _noClipHotkeyUntil) dir += _noClipHotkey;
        dir = Math.Clamp(dir, -1f, 1f);
        if (_noClipMove == 0) return;
        var vz = _ue!.R<float>(_noClipMove + Move_Velocity + 8);
        var want = dir * Math.Clamp(NoClipSpeed, 100, 20000);
        if (Math.Abs(dir) < 0.01f) { if (_noClipRising) { _memory!.TryWrite(_noClipMove + Move_Velocity + 8, 0f); _noClipRising = false; } return; }
        if (vz != want) _memory!.TryWrite(_noClipMove + Move_Velocity + 8, want);
        _noClipRising = true;
    }
    private bool _noClipRising;

    /// <summary>
    /// Leaving No Clip in mid-air: puts the player on the ground straight below (KismetSystemLibrary::LineTraceSingle,
    /// Visibility channel), so the fall can't kill (JeanSansTerre). Stays put if nothing is found within 200 m.
    /// </summary>
    private void DropToGround(GameThread gt)
    {
        var ue = _ue!;
        if (_getLocFn == 0)
        {
            _getLocFn = gt.Function("Actor", "K2_GetActorLocation");
            _setLocFn = gt.Function("Actor", "K2_SetActorLocation");
            _getLocRet = _getLocFn == 0 ? null : gt.Parameters(_getLocFn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        }
        if (_traceFn == 0)
        {
            _traceFn = gt.Function("KismetSystemLibrary", "LineTraceSingle");
            _sysLib = ue.FindInstancesIncludingDefaults("KismetSystemLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        }
        var ret = _getLocRet;
        if (ret is null || _setLocFn == 0 || _traceFn == 0 || _sysLib == 0) return;
        var l = gt.Call(_player, _getLocFn);
        if (l is null) return;
        float x = BitConverter.ToSingle(l, ret.Offset), y = BitConverter.ToSingle(l, ret.Offset + 4), z = BitConverter.ToSingle(l, ret.Offset + 8);
        var player = _player;
        var r = gt.Call(_sysLib, _traceFn, (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), player);
            var st = p("Start").Offset; var en = p("End").Offset;
            BitConverter.TryWriteBytes(b.AsSpan(st), x); BitConverter.TryWriteBytes(b.AsSpan(st + 4), y); BitConverter.TryWriteBytes(b.AsSpan(st + 8), z);
            BitConverter.TryWriteBytes(b.AsSpan(en), x); BitConverter.TryWriteBytes(b.AsSpan(en + 4), y); BitConverter.TryWriteBytes(b.AsSpan(en + 8), z - 20000f);
            b[p("TraceChannel").Offset] = 0;   // Visibility
            b[p("bIgnoreSelf").Offset] = 1;
        });
        var hitP = r is null ? null : gt.Parameters(_traceFn).Params.FirstOrDefault(p => p.Name == "OutHit");
        var okP = gt.Parameters(_traceFn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        if (r is null || hitP is null || okP is null || r[okP.Offset] == 0) return;
        var gz = BitConverter.ToSingle(r, hitP.Offset + 0x18 + 8); // ImpactPoint.Z
        if (z - gz < 150f) return; // already near the ground
        gt.Call(_player, _setLocFn, (b, p) =>
        {
            var o = p("NewLocation").Offset;
            Array.Copy(l, ret.Offset, b, o, 8);
            BitConverter.TryWriteBytes(b.AsSpan(o + 8), gz + 100f); // capsule half height, about
            b[p("bTeleport").Offset] = 1;
        });
    }

    /// <summary>No Clip hotkeys: glide up (+1) or down (-1) for a moment; pressing again (or holding) keeps going.</summary>
    public void NoClipMove(int dir) { _noClipHotkey = dir; _noClipHotkeyUntil = DateTime.UtcNow.AddMilliseconds(250); }

    private DateTime _redrawHpAt;
    private DateTime _pauseUntil;

    // GUObjectArray slot of each character and weapon the tool works on, for the quick "is it still there" check.
    private readonly Dictionary<ulong, ulong> _items = new();

    /// <summary>Whether the game still has this object. Dying, resting or any door that loads an area deletes the
    /// characters, and their memory looks valid for a while after that.</summary>
    private bool Alive(ulong obj)
    {
        if (obj == 0) return false;
        var ue = _ue!;
        if (!ue.CanCheckLive) return true;
        if (_items.TryGetValue(obj, out var item) && ue.ItemHolds(item, obj)) return true;
        item = ue.LiveItem(obj);
        if (item == 0) { _items.Remove(obj); return false; }
        _items[obj] = item;
        return true;
    }

    /// <summary>Forgets the player and the bosses the game has deleted, with everything remembered about them: a new
    /// character can get the same address and must be left alone until it has settled.</summary>
    private void DropDeadCharacters()
    {
        if (_player != 0 && !Alive(_player))
        {
            Note($"player gone {_player:X}");
            Forget(_player);
            _player = 0;
        }
        if (_bosses.All(Alive)) return;
        foreach (var b in _bosses.Where(b => !Alive(b))) { Note($"boss gone {b:X}"); Forget(b); }
        _bosses = _bosses.Where(Alive).ToList();
    }

    private void Forget(ulong character)
    {
        _items.Remove(character);
        _hpModes.Remove(character);
        _firstSeen.Remove(character);
        _bossPhase.Remove(character);
        _bossAilments.Remove(character);
        _phaseControl.Remove(character);
        foreach (var key in _frozen.Keys.Where(k => k.Item1 == character).ToList()) _frozen.Remove(key);
        foreach (var c in StateCheats) if (c.On == character) c.On = 0;
        if (_noClipPlayer == character) _noClipPlayer = _noClipMove = 0;
        if (_aiPlayer == character) _aiPlayer = 0;
        if (character == _player) Array.Clear(_resistHeld);
    }

    /// <summary>Takes every cheat off the current characters and forgets them, before their world goes away.</summary>
    private void ReleaseCharacters()
    {
        foreach (var key in _frozen.Keys.ToList()) Freeze(key.Item1, key.Item2, MaxOf(key.Item2), false);
        foreach (var c in _hpModes.Keys.ToList()) ApplyHpMode(c, HpMode.Normal);
        _patch?.SetProtected(Array.Empty<ulong>());
        _patch?.SetOneShotKill(false, 0);
        _patch?.SetKeep(0);
        foreach (var c in StateCheats)
        {
            if (c.On != 0 && _gt is not null && c.On == _player) StateCall(_gt, c, c.On, "RemoveActionState");
            c.On = 0;
        }
        _durabilityHeld.Clear();
        _weapons = new();
        _hpModes.Clear();
        _firstSeen.Clear();
        _frozen.Clear();
        _player = 0;
        _bosses = new();
        ResetBossInfo();
        ReleaseBossRepeat();
        ResetBossRepeat();
        ReleaseBossPhases();
        ResetBossPhase();
    }

    private static Stat MaxOf(Stat s) => s switch
    {
        Stat.Stamina => Stat.StaminaMax, Stat.Fable => Stat.FableMax, Stat.Legion => Stat.LegionMax, Stat.Poise => Stat.PoiseMax, _ => Stat.HpMax,
    };
    private bool _aiDisabled;
    private ulong _aiPlayer;

    /// <summary>Disable enemy AI: the game's own global switch (ULAIUtilFuncLibrary::SetAIEnabled). Re-applied after
    /// a load, since a new world may start with AI on.</summary>
    private void ApplyAi(bool disable)
    {
        if (disable == _aiDisabled && (!disable || _aiPlayer == _player)) return;
        var gt = Gt();
        var ue = _ue!;
        var fn = gt?.Function("LAIUtilFuncLibrary", "SetAIEnabled") ?? 0;
        var cdo = ue.FindInstancesIncludingDefaults("LAIUtilFuncLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        if (gt is null || fn == 0 || cdo == 0)
        {
            if (disable) { DisableAi = false; Message?.Invoke("Disable AI: the game's AI switch wasn't found."); }
            _aiDisabled = false;
            return;
        }
        gt.Call(cdo, fn, (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), _player);
            b[p("bEnable").Offset] = disable ? (byte)0 : (byte)1;
        });
        _aiDisabled = disable;
        _aiPlayer = _player;
    }

    /// <summary>A cheat made of the game's own action states (ULActionState::ActionState_X FNames), added to the
    /// player's ULActMgrComponent and re-added every 2 s in case an action removes them.</summary>
    private sealed class StateCheat(string name, params string[] functions)
    {
        public string Name { get; } = name;
        public string[] Functions { get; } = functions;
        public List<byte[]>? States;
        public bool Failed;
        public ulong On;          // player the states were added to
        public DateTime Next;
        public void Reset() { States = null; Failed = false; On = 0; }
    }

    // Infinite Poise: refilling the poise stat alone didn't stop staggers (JeanSansTerre, 1.0.18).
    private readonly StateCheat _superArmor = new("Infinite Poise",
        "ActionState_SuperArmor", "ActionState_Immune_Tough",
        // The hit reactions themselves (flinch, knockback, knockdown, stamp, stagger), so an attack still lands and
        // deals damage but doesn't interrupt what you're doing (JeanSansTerre, 1.0.43). Grabs are left alone.
        "ActionState_Immune_HitActionDMGStand", "ActionState_Immune_HitActionKnockBack",
        "ActionState_Immune_HitActionDownAwayUp", "ActionState_Immune_HitActionDownDragStamp", "ActionState_Immune_Groggy");
    // Overheat / Electric Shock / Decay also block the element's damage itself (JeanSansTerre: flamethrowers and electric
    // traps still hurt with only the ailment blocked): the game's ActionState_Immune_<element>_Hit states.
    private readonly StateCheat _fireImmune = new("No Overheat", "ActionState_Immune_Fire_Hit");
    private readonly StateCheat _electricImmune = new("No Electric Shock", "ActionState_Immune_Electric_Hit");
    private readonly StateCheat _acidImmune = new("No Decay", "ActionState_Immune_Acid_Hit");
    private IEnumerable<StateCheat> StateCheats => new[] { _superArmor, _fireImmune, _electricImmune, _acidImmune };

    private CommandBlock? _cmdBlock;
    private bool _cmdTried;
    private List<ulong> _blockedCommands = new();
    private (bool On, ulong Mgr, bool Clip) _cmdState;
    private List<ulong> _noClipCommands = new(); // StrongAttack (R2), SlaveArmPress (L2), Frenzy: the trigger actions

    /// <summary>
    /// No Roll, before the dodge starts: drops the player's dodge commands (the game's own InputCommand_Dash and
    /// InputCommand_DirectLockOnDash names) in ULActMgrComponent::ProcessCommand, so no action starts and no stamina
    /// is spent. Sprint and running use other commands. Writes ToolsOfP-noroll.txt the first time, for diagnosis.
    /// </summary>
    private void ApplyNoRoll(bool on)
    {
        var ue = _ue!;
        if (on && !_cmdTried)
        {
            var gt = Gt();
            if (gt is null) return;
            _cmdTried = true;
            var sb = new System.Text.StringBuilder();
            var cdo = ue.FindInstancesIncludingDefaults("LInputCommand").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
            foreach (var name in new[] { "InputCommand_Dash", "InputCommand_DirectLockOnDash", "InputCommand_StrongAttack", "InputCommand_SlaveArmPress", "InputCommand_Frenzy" })
            {
                var fn = gt.Function("LInputCommand", name);
                var ret = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
                var r = cdo == 0 || ret is null ? null : gt.Call(cdo, fn);
                if (r is null) { sb.AppendLine($"{name}: not found"); continue; }
                var v = BitConverter.ToUInt64(r, ret!.Offset);
                sb.AppendLine($"{name}: {ue.Name((int)v)} #{v >> 32} (0x{v:X})");
                var target = name.Contains("Dash") ? _blockedCommands : _noClipCommands;
                if ((uint)v != 0 && !target.Contains(v)) target.Add(v);
            }
            var pc = gt.Function("LActMgrComponent", "ProcessCommand");
            if (_blockedCommands.Count > 0 && pc != 0)
            {
                var block = new CommandBlock(_memory!);
                if (block.Install(pc, ue.ModuleBase, (ulong)_memory!.Process.MainModule!.ModuleMemorySize)) _cmdBlock = block;
                else Message?.Invoke(block.Info + " Cancelling dodges instead; please send ToolsOfP-noroll.txt.");
                sb.Append(block.Report);
            }
            else
            {
                sb.AppendLine(pc == 0 ? "ProcessCommand not found" : "no dodge command names");
                Message?.Invoke("No Roll: the game's dodge command wasn't found. Cancelling dodges instead; please send ToolsOfP-noroll.txt.");
            }
            try { File.WriteAllText(ToolsOfP.Diag.File("ToolsOfP-noroll.txt"), sb.ToString()); } catch { }
        }
        if (_cmdBlock is null) return;
        var mgr = ue.P(_player + Offsets.Character_ActMgrComponent);
        // The block holds 3 names: while No Clip is on, the trigger actions (JeanSansTerre: triggers fly up/down instead).
        var clip = (NoClip || _frozenBy == FreezeKind.Dilation) && _noClipCommands.Count > 0; // and a time-dilation freecam
        if (_cmdState == (on, mgr, clip)) return;
        _cmdBlock.Set(on && mgr != 0, mgr, clip ? _noClipCommands : _blockedCommands);
        _cmdState = (on, mgr, clip);
    }

    private readonly HashSet<ulong> _dashClasses = new(); // BP_Action_NormalDash_C, BP_Action_LockOnDash_C (JeanSansTerre's recordings)
    private ulong _stopFn;         // ULActBase::Stop
    private ulong _lastStopped;
    private DateTime _lastStoppedAt;

    /// <summary>
    /// No Roll: stops the dodge action (BP_Action_NormalDash_C) as soon as it starts. The game's Dash_Disable state
    /// also blocked jogging (JeanSansTerre, 1.0.32), so it's no longer used. Sprinting is BP_Action_Sprint_C and isn't touched.
    /// </summary>
    private void StopDodges()
    {
        var ue = _ue!;
        var mgr = ue.P(_player + Offsets.Character_ActMgrComponent);
        var data = ue.P(mgr + 0x2C8);                 // ULActMgrComponent::ActiveActionArray
        var count = ue.R<int>(mgr + 0x2C8 + 8);
        for (var i = 0; data != 0 && i < Math.Min(count, 32); i++)
        {
            var a = ue.P(data + (ulong)(i * 8));
            if (a == 0) continue;
            var cls = ue.ClassOf(a);
            if (!_dashClasses.Contains(cls))
            {
                var n = ue.ObjName(cls);
                if (n != "BP_Action_NormalDash_C" && n != "BP_Action_LockOnDash_C") continue;
                _dashClasses.Add(cls);
            }
            if (a == _lastStopped && DateTime.UtcNow - _lastStoppedAt < TimeSpan.FromMilliseconds(100)) continue;
            var gt = Gt();
            if (gt is null) return;
            if (_stopFn == 0) _stopFn = gt.Function("LActBase", "Stop");
            if (_stopFn == 0) return;
            gt.Call(a, _stopFn);
            _lastStopped = a;
            _lastStoppedAt = DateTime.UtcNow;
        }
    }

    private void ApplyStates(StateCheat c, ulong want, DateTime now)
    {
        if (want == c.On && (want == 0 || now < c.Next)) return;
        if (c.Failed && want != 0) return;
        var gt = Gt();
        if (gt is null) return;
        var ue = _ue!;
        if (c.States is null && want != 0)
        {
            var cdo = ue.FindInstancesIncludingDefaults("LActionState").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
            var states = new List<byte[]>();
            foreach (var name in c.Functions)
            {
                var fn = gt.Function("LActionState", name);
                var ret = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
                var r = cdo == 0 || ret is null ? null : gt.Call(cdo, fn);
                if (r is not null) states.Add(r.AsSpan(ret!.Offset, 8).ToArray());
            }
            if (states.Count == 0) { c.Failed = true; Message?.Invoke($"{c.Name}: the game's action state wasn't found."); return; }
            c.States = states;
        }
        if (c.On != 0 && c.On != want && c.On == _player) StateCall(gt, c, c.On, "RemoveActionState"); // never call into a freed character
        if (want != 0)
        {
            StateCall(gt, c, want, "AddActionState");
            if (c.On != want) ReportStates(gt, c, want);
        }
        c.On = want;
        c.Next = now.AddSeconds(2);
    }

    /// <summary>
    /// Adds the states (AddActionState, only those not already on: re-adding every 2 s stacked them), or removes them
    /// with ClearActionState, which drops every stacked copy. A plain RemoveActionState left No Roll stuck on (JeanSansTerre, 1.0.34).
    /// </summary>
    private void StateCall(GameThread gt, StateCheat c, ulong character, string function)
    {
        var mgr = _ue!.P(character + Offsets.Character_ActMgrComponent);
        if (mgr == 0 || c.States is null) return;
        if (function == "RemoveActionState")
        {
            var clear = gt.Function("LActMgrComponent", "ClearActionState");
            var remove = gt.Function("LActMgrComponent", "RemoveActionState");
            foreach (var state in c.States)
            {
                if (clear != 0) gt.Call(mgr, clear, (buf, p) => state.CopyTo(buf, p("State").Offset));
                for (var i = 0; i < 8 && remove != 0 && HasState(gt, mgr, state); i++)
                    gt.Call(mgr, remove, (buf, p) =>
                    {
                        state.CopyTo(buf, p("State").Offset);
                        BitConverter.TryWriteBytes(buf.AsSpan(p("Instigator").Offset), character);
                        buf[p("ImmuneSourceType").Offset] = 1;
                    });
            }
            return;
        }
        var fn = gt.Function("LActMgrComponent", function);
        if (fn == 0) return;
        foreach (var state in c.States)
        {
            if (HasState(gt, mgr, state)) continue;
            gt.Call(mgr, fn, (buf, p) =>
            {
                state.CopyTo(buf, p("State").Offset);
                BitConverter.TryWriteBytes(buf.AsSpan(p("Instigator").Offset), character);
                buf[p("ImmuneSourceType").Offset] = 1; // ELImmuneSourceType::Character
            });
        }
    }

    private bool HasState(GameThread gt, ulong mgr, byte[] state)
    {
        var fn = gt.Function("LActMgrComponent", "FindActionState");
        var ret = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        if (ret is null) return false;
        var r = gt.Call(mgr, fn, (b, p) => state.CopyTo(b, p("State").Offset));
        return r is not null && r[ret.Offset] != 0;
    }

    /// <summary>Writes what the player's combo table (the blueprint that picks an action for each button press)
    /// refers to: commands, action classes, action states. To find how to block the dodge before it starts.</summary>
    public void DumpComboTable() => Enqueue(() =>
    {
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        var ue = _ue!;
        var table = ue.P(ue.P(_player + Offsets.Character_ActMgrComponent) + 0xCD0); // ULActMgrComponent::CurrComboTable
        if (table == 0) { Message?.Invoke("Combo table not found."); return; }
        var fns = new List<ulong>();
        for (var cls = ue.ClassOf(table); cls != 0 && fns.Count < 200; cls = ue.P(cls + 0x40))      // SuperStruct
        {
            if (!ue.ObjName(cls).EndsWith("_C")) break;                                             // blueprint classes only
            for (var f = ue.P(cls + 0x48); f != 0 && fns.Count < 200; f = ue.P(f + 0x28))           // Children, UField::Next
                if (ue.ObjName(ue.ClassOf(f)) == "Function") fns.Add(f);
        }
        var file = WriteScriptReport(fns, "ToolsOfP-combo.txt", 250, 0);
        Message?.Invoke(file is null ? "Couldn't write the combo table report." : $"Wrote {file} ({ue.ObjName(ue.ClassOf(table))}, {fns.Count} functions) next to the tool.");
    });

    // ---------- Action recorder (to find the game's dodge action for No Roll) ----------

    private DateTime _recordUntil;
    private readonly List<string> _recorded = new();
    private readonly HashSet<ulong> _recordSeen = new();

    /// <summary>For 20 s, notes the class of every action the player starts, then writes ToolsOfP-actions.txt.</summary>
    public void RecordActions() => Enqueue(() =>
    {
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        _recorded.Clear();
        _recordSeen.Clear();
        _recordUntil = DateTime.UtcNow.AddSeconds(20);
        Message?.Invoke("Recording actions for 20 s: jog, sprint, dodge, backstep...");
    });

    private DateTime _recordStart;

    private void RecordStep(DateTime now)
    {
        if (_recordUntil == default) return;
        if (_recordStart == default) _recordStart = now;
        var ue = _ue!;
        if (_player != 0)
        {
            var mgr = ue.P(_player + Offsets.Character_ActMgrComponent);
            var data = ue.P(mgr + 0x2C8);                 // ULActMgrComponent::ActiveActionArray
            var count = ue.R<int>(mgr + 0x2C8 + 8);
            var active = new HashSet<ulong>();
            for (var i = 0; data != 0 && i < Math.Min(count, 32); i++)
            {
                var a = ue.P(data + (ulong)(i * 8));
                if (a == 0) continue;
                active.Add(a);
                if (_recordSeen.Add(a))
                    _recorded.Add($"{(now - _recordStart).TotalSeconds,6:0.00}s  {ue.ObjName(ue.ClassOf(a))}  ({ue.ObjName(a)})");
            }
            _recordSeen.IntersectWith(active); // an action object that ends and starts again is noted again
        }
        if (now < _recordUntil) return;
        _recordUntil = default;
        _recordStart = default;
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "ToolsOfP-actions.txt");
            File.WriteAllLines(path, _recorded);
            Message?.Invoke($"Recorded {_recorded.Count} actions to ToolsOfP-actions.txt next to the tool.");
        }
        catch (Exception ex) { Message?.Invoke("Couldn't write ToolsOfP-actions.txt: " + ex.Message); }
    }

    /// <summary>Says on the status line whether the game now reports the states (FindActionState).</summary>
    private void ReportStates(GameThread gt, StateCheat c, ulong character)
    {
        var mgr = _ue!.P(character + Offsets.Character_ActMgrComponent);
        var fn = gt.Function("LActMgrComponent", "FindActionState");
        var ret = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        if (mgr == 0 || ret is null || c.States is null) return;
        var found = c.States.Select(st =>
        {
            var r = gt.Call(mgr, fn, (b, p) => st.CopyTo(b, p("State").Offset));
            return $"{_ue.Name(BitConverter.ToInt32(st, 0))} {(r is null ? "?" : r[ret.Offset] != 0 ? "on" : "off")}";
        });
        Message?.Invoke($"{c.Name}: " + string.Join(", ", found) + ".");
    }

    private readonly Dictionary<ulong, int> _durabilityHeld = new();
    private readonly Dictionary<ulong, int> _weaponFull = new(); // highest durability seen per weapon, for Repair
    private List<ulong> _weapons = new();
    private DateTime _nextWeaponSearch;

    /// <summary>
    /// Data-side backup for Infinite Durability: every weapon item's SharpnessPoint is held at the highest value seen
    /// since the cheat went on (so grinding still raises it). The code patches alone didn't stop wear (JeanSansTerre, 1.0.18).
    /// </summary>
    private void HoldDurability(bool on, DateTime now)
    {
        if (!on) { _durabilityHeld.Clear(); _weapons.Clear(); return; }
        var ue = _ue!;
        if (now >= _nextWeaponSearch)
        {
            _nextWeaponSearch = now.AddSeconds(2);
            _weapons = ue.FindInstances("LWeaponItem");
            foreach (var gone in _durabilityHeld.Keys.Except(_weapons).ToList()) { _durabilityHeld.Remove(gone); _items.Remove(gone); }
        }
        foreach (var w in _weapons)
        {
            // Writing into a weapon the game has deleted would damage whatever uses that memory now.
            if (!Alive(w)) { _durabilityHeld.Remove(w); _items.Remove(w); continue; }
            var a = w + Offsets.WeaponItem_SharpnessPoint;
            if (!_memory!.TryRead(a, out int v) || v < 0 || v > 1_000_000) continue;
            if (_durabilityHeld.TryGetValue(w, out var held) && v < held) ue.W(a, held);
            else _durabilityHeld[w] = v;
        }
    }

    /// <summary>Turns a code patch on or off, finding it the first time it's needed.</summary>
    private void Detour(bool on, string name, Func<CodeDetour> create)
    {
        if (!_detours.TryGetValue(name, out var d))
        {
            if (!on) return;
            d = create();
            if (!d.Find(_ue!.ModuleBase, (ulong)_memory!.Process.MainModule!.ModuleMemorySize)) { Message?.Invoke(d.Info); d = null; }
            _detours[name] = d;
        }
        if (on) d?.Enable(); else d?.Disable();
    }

    /// <summary>Weapon durability (ULWeaponItem::SharpnessPoint, +0xDC) may go up but never down.
    /// Site from the community CE table "Freeze Weapons Durability": mov [rbx+DC],eax.</summary>
    private CodeDetour DurabilityDetour() => new(_memory!, "Infinite Durability", "89 83 DC 00 00 00 45", 0,
        new byte[] { 0x89, 0x83, 0xDC, 0x00, 0x00, 0x00 },
        new byte[]
        {
            0x9C,                                   // pushfq
            0x3B, 0x83, 0xDC, 0x00, 0x00, 0x00,     // cmp eax,[rbx+DC]
            0x7C, 0x06,                             // jl skip (lower: keep the old value)
            0x89, 0x83, 0xDC, 0x00, 0x00, 0x00,     // mov [rbx+DC],eax
            0x9D,                                   // skip: popfq
            0xFF, 0x25, 0x00, 0x00, 0x00, 0x00,     // jmp [rip+0]
            0, 0, 0, 0, 0, 0, 0, 0,
        });

    /// <summary>The durability cost of a hit: "sub eax,r14d / cmovns edi,eax" (eax = durability, r14d = cost).
    /// The first patch alone still let the HUD drain (JeanSansTerre, 1.0.18). Same fix as the community CE table
    /// "Infinite Weapon Sharpness", minus its 999999: the cost is zeroed and the durability kept as it was.</summary>
    private CodeDetour SharpnessUseDetour() => new(_memory!, "Infinite Durability", "41 2B C6 0F 49 F8", 0,
        new byte[] { 0x41, 0x2B, 0xC6, 0x0F, 0x49, 0xF8 },
        new byte[]
        {
            0x45, 0x31, 0xF6,                       // xor r14d,r14d (cost 0; clears SF)
            0x0F, 0x49, 0xF8,                       // cmovns edi,eax (durability unchanged)
            0xFF, 0x25, 0x00, 0x00, 0x00, 0x00,     // jmp [rip+0]
            0, 0, 0, 0, 0, 0, 0, 0,
        });

    /// <summary>Item counts (count at item+0x40, new count in edx) may go up but never down. Site from the
    /// community CE table "No Items Decrease" (start of the count setter). See ItemStub.asm.</summary>
    private CodeDetour ItemsDetour() => new(_memory!, "Infinite Items", "40 53 48 83 EC 20 33 C0 48 8B D9 85 D2 0F 4E", 0,
        new byte[] { 0x40, 0x53, 0x48, 0x83, 0xEC, 0x20 },
        new byte[] { 0x3B, 0x51, 0x40, 0x7D, 0x03, 0x8B, 0x51, 0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0xFF, 0x25, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });

    private enum HpMode { Normal, NoDamage, NoDeath }
    private readonly Dictionary<ulong, HpMode> _hpModes = new();
    private readonly Dictionary<ulong, DateTime> _firstSeen = new();

    /// <summary>A character that just spawned or loaded is left alone for 3 s, until the game has set up its stats
    /// (turning No Damage on during a load froze HP at 1 and made the max 1 too; JeanSansTerre).</summary>
    private bool Settled(ulong character)
    {
        var now = DateTime.UtcNow;
        if (!_firstSeen.TryGetValue(character, out var t)) { _firstSeen[character] = now; return false; }
        return now - t >= TimeSpan.FromSeconds(3) && StatValue(character, Stat.HpMax) > 1 && StatValue(character, Stat.Hp) > 0;
    }

    /// <summary>
    /// Both cheats use the developers' per-stat switch (FLStatSimpleData::bAppliedCheat) on the HP stat.
    /// With it on, the game keeps the cheat value as HP, while the real HP still takes damage (JeanSansTerre, 1.0.7).
    /// No Damage: cheat value frozen. No Death: cheat value follows the real HP, which we floor at 1.
    /// </summary>
    private void ApplyHpMode(ulong character, HpMode mode)
    {
        var known = _hpModes.TryGetValue(character, out var was);
        if (mode == HpMode.Normal && (!known || was == HpMode.Normal)) return; // never touch characters we didn't change
        if (mode != HpMode.Normal && !known && !Settled(character)) return;
        var e = StatEntry(character, Stat.Hp);
        if (e == 0) return;
        var ue = _ue!;
        var value = e + Offsets.StatData_Value;
        var cheat = e + Offsets.StatData_ValueForCheat;
        var flag = e + Offsets.StatData_AppliedCheat;
        switch (mode)
        {
            case HpMode.NoDamage:
                if (was != HpMode.NoDamage || ue.R<byte>(flag) == 0)
                {
                    var cur = Math.Max(1, ue.R<int>(value));
                    ue.W(value, cur);
                    ue.W(cheat, cur);
                    ue.W(flag, (byte)1);
                }
                else ue.W(value, ue.R<int>(cheat)); // the real HP stays where it was frozen
                break;
            case HpMode.NoDeath:
                var v = ue.R<int>(value);
                if (v < 1) { ue.W(value, 1); v = 1; }
                var changed = ue.R<int>(cheat) != v;
                if (changed) ue.W(cheat, v);
                if (ue.R<byte>(flag) == 0) ue.W(flag, (byte)1);
                if (changed && character == _player) RedrawHpBar(character);
                break;
            default:
                ue.W(flag, (byte)0);
                ue.W(cheat, 0);
                break;
        }
        _hpModes[character] = mode;
    }

    /// <summary>Refills HP through the game (the HP bar updates too); falls back to writing the value.</summary>
    public void RefillHp() => Enqueue(() =>
    {
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        // With No Damage (or the No Death fallback) the game shows the cheat value: refill that too (JeanSansTerre, 1.0.20).
        var he = StatEntry(_player, Stat.Hp);
        var hpMax = StatValue(_player, Stat.HpMax);
        if (he != 0 && hpMax > 0 && _ue!.R<byte>(he + Offsets.StatData_AppliedCheat) != 0)
        {
            // Lift the cheat switch for the refill so the game and its HP bar see a normal heal; the next worker
            // step puts No Damage back, frozen at full HP.
            // Only lift the switch: if HP were already written to full, the game's heal below would do nothing and
            // the HP bar would never hear about it (JeanSansTerre, 1.0.35).
            _ue.W(he + Offsets.StatData_AppliedCheat, (byte)0);
        }
        _redrawHpAt = DateTime.UtcNow.AddMilliseconds(400); // redraw once more: the first redraw sometimes doesn't stick (JeanSansTerre, 1.0.25)
        var gt = Gt();
        var comp = _ue!.P(_player + Offsets.Character_StatComponent);
        var fn = gt?.Function("LStatComponent", "RecoveryMaxStat") ?? 0;
        if (gt is not null && fn != 0 && gt.Call(comp, fn, (buf, p) => buf[p("StatType").Offset] = (byte)Stat.Hp) is not null)
        {
            RedrawHpBar(_player);
            Message?.Invoke("HP refilled.");
            return;
        }
        var a = StatAddress(_player, Stat.Hp);
        _ue.W(a, StatValue(_player, Stat.HpMax));
        if (RedrawHpBar(_player)) { Message?.Invoke("HP refilled."); return; }
        var why = gt is null ? _gameThreadInfo : fn == 0 ? "RecoveryMaxStat not found" : gt.LastError;
        Message?.Invoke($"HP refilled (the HP bar updates on your next hit or heal). Game function failed: {why}");
    });

    /// <summary>Step-by-step check of the game-function hook, for bug reports.</summary>
    public void DiagnoseGameFunctions() => Enqueue(() =>
    {
        var sb = new System.Text.StringBuilder();
        var gt = Gt();
        sb.Append("Hook: ").Append(_gameThreadInfo).Append(". ");
        if (gt is null) { Message?.Invoke(sb.ToString()); return; }
        var c0 = gt.FrameCounter; Thread.Sleep(300); var c1 = gt.FrameCounter;
        sb.Append($"Frames in 0.3 s: {c1 - c0}. ");
        var fn = gt.Function("LStatComponent", "RecoveryMaxStat");
        sb.Append(fn == 0 ? "RecoveryMaxStat: not found. " : $"RecoveryMaxStat: found, ");
        if (fn != 0)
        {
            var (size, ps) = gt.Parameters(fn);
            sb.Append($"params size {size} [{string.Join(", ", ps.Select(p => $"{p.Name}@{p.Offset}:{p.Size}"))}]. ");
        }
        var comp = _player == 0 ? 0 : _ue!.P(_player + Offsets.Character_StatComponent);
        sb.Append(comp == 0 ? "No stat component (load a save). " : $"Stat component: {_ue!.ObjName(comp)}. ");
        Message?.Invoke(sb.ToString());
    });

    /// <summary>
    /// Quits to the title screen the way the game's own menu does: runs the "Go to title" confirm callback of
    /// the settings menu (UIW_Setting_C::CallbackGoTitle). The widget exists once the game's menu has been built.
    /// </summary>
    public void Quitout() => Enqueue(() =>
    {
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Quitout isn't available: " + _gameThreadInfo); return; }
        // What the Options menu's "Return to title" (UIW_Setting_C::CallbackGoTitle) does once you confirm, read from
        // its bytecode (JeanSansTerre's ToolsOfP-quitout.txt, 1.0.23): save through ULGameDataSystem, then
        // ULWorldSystem::OpenWorldFromMapType(Lobby). Calling the callback itself did nothing: it checks which popup
        // button was pressed. 1.0.16's ULGameInstance::MainProcess_PlayExit broke running and lock-on: never use it.
        var ue = _ue!;
        var world = ue.FindInstances("LWorldSystem").FirstOrDefault();
        var open = gt.Function("LWorldSystem", "OpenWorldFromMapType");
        if (world == 0 || open == 0) { Message?.Invoke("Quitout: the game's quit functions weren't found."); return; }
        // No save first: JeanSansTerre wants an instant quitout (the game autosaves anyway).
        // Stop writing to the player first: the world (and its characters) is torn down right after this call, and
        // writes into a freed character's stats crashed the game (JeanSansTerre, 1.0.26).
        ReleaseCharacters();
        _pauseUntil = DateTime.UtcNow.AddSeconds(8);
        var ok = gt.Call(world, open, (b, p) => { b[p("TargetMapType").Offset] = 1; b[p("bShowLoadingScreen").Offset] = 1; }) is not null; // ELWorldMapType::Lobby
        Message?.Invoke(ok ? "Quitting to the title screen..." : "Quitout failed: " + gt.LastError);
    });

    // ---------- Warps ----------

    /// <summary>A Stargazer from the game's own teleport list (ULGameDataSystem::GetTeleportList).</summary>
    public sealed record Warp(ulong Code, string CodeName, string Name, int Category, bool Activated, string Area = "");

    public IReadOnlyList<Warp> Stargazers { get; private set; } = Array.Empty<Warp>();
    /// <summary>Boss entrances: the Boss Challenge teleport spots (Area = "Main Game" or "DLC").</summary>
    public IReadOnlyList<Warp> BossWarps { get; private set; } = Array.Empty<Warp>();
    public event Action? StargazersChanged;

    /// <summary>Reads every Stargazer of every teleport menu tab (base game, DLC) with the game's own names.</summary>
    // The last lists read from the game, so the Warps tab can show them while the game is closed or in the menu
    // (JeanSansTerre). Codes are FName ids of that game session: cached rows get code 0 and can't warp until reloaded.
    private sealed record WarpCache(List<Warp> Stargazers, List<Warp> Bosses);
    private static string WarpCachePath => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "ToolsOfP-warps.json");

    private void SaveWarpCache()
    {
        try { File.WriteAllText(WarpCachePath, System.Text.Json.JsonSerializer.Serialize(new WarpCache(Stargazers.ToList(), BossWarps.ToList()))); }
        catch { /* read-only folder: no cache */ }
    }

    /// <summary>Shows the warp lists from the last game session, if any. They can't be used until the game reloads them.</summary>
    public void LoadWarpCache()
    {
        try
        {
            if (Stargazers.Count > 0) return;
            if (!File.Exists(WarpCachePath)) { LoadDefaultWarps(); return; }
            var c = System.Text.Json.JsonSerializer.Deserialize<WarpCache>(File.ReadAllText(WarpCachePath));
            if (c is null) return;
            Stargazers = c.Stargazers.Select(w => w with { Code = 0 }).ToList();
            BossWarps = c.Bosses.Where(w => MiniBosses.Find(w.CodeName) is null).Select(w => w with { Code = 0 }).Concat(MiniBosses.Warps()).ToList();
        }
        catch { LoadDefaultWarps(); }
    }

    /// <summary>The built-in table (Game/DefaultWarps.cs), filtered and named as LoadStargazers does, for display only.</summary>
    private void LoadDefaultWarps()
    {
        var rows = new List<(int Set, Warp W)>();
        var bossRows = new List<(int Index, Warp W)>();
        for (var i = 0; i < DefaultWarps.Table.Length; i++)
        {
            var (codeName, rawCategory, _, chapterText, dlc) = DefaultWarps.Table[i];
            if (StargazerNames.IsTest(codeName, chapterText) || codeName.EndsWith("_Clear", StringComparison.OrdinalIgnoreCase)) continue;
            if (codeName == "LD_Hotel_I_Main") continue; // which hotel is current is only known in game: show the regular one
            var category = StargazerNames.Category(codeName, rawCategory);
            if (StargazerNames.Bosses.TryGetValue(codeName, out var boss))
            {
                bossRows.Add((StargazerNames.BossOrder(codeName, i), new Warp(0, codeName, boss.Name, boss.Dlc ? 1 : 0, false, boss.Dlc ? "DLC" : "Main Game")));
                continue;
            }
            rows.Add(((dlc ? 100_000 : 0) + category * 1000 + StargazerNames.Order(codeName, i),
                new Warp(0, codeName, StargazerNames.Name(codeName), dlc ? 1 : 0, false, StargazerNames.Chapter(category, dlc))));
        }
        Stargazers = rows.OrderBy(r => r.Set).Select(r => r.W).ToList();
        BossWarps = bossRows.OrderBy(b => b.W.Category).ThenBy(b => b.Index).Select(b => b.W).Concat(MiniBosses.Warps()).ToList();
    }

    public void LoadStargazers() => Enqueue(() =>
    {
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Warps: " + _gameThreadInfo); return; }
        var ue = _ue!;
        var data = ue.FindInstances("LGameDataSystem").FirstOrDefault();
        var list = gt.Function("LGameDataSystem", "GetTeleportList");
        if (data == 0 || list == 0) { Message?.Invoke("Warps: the game's teleport list wasn't found."); return; }
        var loc = gt.Function("LTextLocalization", "GetGameStrWithName");
        var locCdo = ue.FindInstancesIncludingDefaults("LTextLocalization").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        var locRet = loc == 0 ? null : gt.Parameters(loc).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var outParam = gt.Parameters(list).Params.FirstOrDefault(p => p.Name == "outTeleportLocationList");
        if (outParam is null) { Message?.Invoke("Warps: unexpected teleport list function."); return; }

        string Localize(ulong code, string fallback)
        {
            if (loc == 0 || locCdo == 0 || locRet is null || (uint)code == 0) return fallback;
            var lr = gt.Call(locCdo, loc, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("CodeName").Offset), code));
            var text = lr is null ? "" : ReadFString(BitConverter.ToUInt64(lr, locRet.Offset), BitConverter.ToInt32(lr, locRet.Offset + 8));
            return text.Length > 0 && !text.Equals(NameOf(code), StringComparison.OrdinalIgnoreCase) ? text : fallback;
        }

        // Which Stargazers this save has activated: the game's own menu list (GetTeleportList per chapter), built by
        // CalcTeleportList (the lists were empty without it, JeanSansTerre 1.0.60).
        var calc = gt.Function("LGameDataSystem", "CalcTeleportList");
        if (calc != 0) gt.Call(data, calc);
        var activated = new HashSet<ulong>();
        var menuCategories = new HashSet<int>();
        for (var category = 0; category < 24; category++)
        {
            var r = gt.Call(data, list, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("CategoryIndex").Offset), category));
            if (r is null) break;
            var arr = BitConverter.ToUInt64(r, outParam.Offset);
            var count = BitConverter.ToInt32(r, outParam.Offset + 8);
            for (var i = 0; arr != 0 && i < Math.Min(count, 200); i++)
            {
                var e = arr + (ulong)(i * 0x20);                          // FLTeleportLocation
                menuCategories.Add(category);
                if (ue.R<byte>(e + 8) != 0) activated.Add(ue.R<ulong>(e));
            }
        }

        // Every Stargazer, activated or not, from the game's teleport table (UTeleportObjectInfoAsset,
        // FTeleportObjectInfo 0x130 each), so you can warp anywhere (JeanSansTerre, 1.0.54).
        var warps = new List<Warp>();
        // The DLC's Stargazers may sit in their own table asset, so read every one.
        var tables = ue.FindInstances("TeleportObjectInfoAsset").Select(a => (Data: ue.P(a + 0x78 + 0x78), Count: ue.R<int>(a + 0x78 + 0x80), Asset: a)).ToList();
        var world = ue.FindInstances("LWorldSystem").FirstOrDefault();
        var dlcFn = gt.Function("LWorldSystem", "IsIncludeDLCMap");
        var dlcRet = dlcFn == 0 ? null : gt.Parameters(dlcFn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var dlcCall = world == 0 || dlcRet is null ? null : gt.Call(world, dlcFn);
        var ownsDlc = dlcCall is null ? menuCategories.Contains(1) : dlcCall[dlcRet!.Offset] != 0 || menuCategories.Contains(1);
        // Hotel Krat: only the one the game itself sends you to now (GetCurrentHotelTosionCoil), so the tool never
        // offers the regular hotel after it was attacked, or the attacked one before (JeanSansTerre: progression breaking).
        var hotelFn = gt.Function("LGameDataSystem", "GetCurrentHotelTosionCoil");
        var hotelRet = hotelFn == 0 ? null : gt.Parameters(hotelFn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var hotelCall = hotelRet is null ? null : gt.Call(data, hotelFn, (b, p) => b[p("IsDLC").Offset] = 0);
        var currentHotel = hotelCall is null ? "" : NameOf(BitConverter.ToUInt64(hotelCall, hotelRet!.Offset));
        var hotels = new[] { "LD_Hotel_Main", "LD_Hotel_I_Main" };
        var rows = new List<(int Set, Warp W)>();
        var bossRows = new List<(int Index, Warp W)>();
        var areaNames = new Dictionary<ulong, string>();
        var diag = new System.Text.StringBuilder($"owns DLC {ownsDlc}, menu tabs {string.Join(",", menuCategories)}\n");
        diag.AppendLine($"current hotel: {currentHotel}");
        foreach (var (tableData, tableCount, tableAsset) in tables)
        {
        diag.AppendLine($"table {ue.ObjName(tableAsset)}: {tableCount} entries");
        for (var i = 0; tableData != 0 && i < Math.Min(tableCount, 2000); i++)
        {
            var e = tableData + (ulong)(i * 0x130);
            if (ue.R<byte>(e + 0x48) != 1) continue;                      // ELTeleportType::E_TORSIONCOIL_DEPLOY: a Stargazer
            var code = ue.R<ulong>(e + 0x28);
            if ((uint)code == 0) continue;
            var codeName = NameOf(code);
            var category = StargazerNames.Category(codeName, ue.R<int>(e + 0xA0)); // _torsioncoil_category: the chapter
            var localText = ReadFString(ue.P(e + 0x30), ue.R<int>(e + 0x38)); // _local_text_name
            var gameName = Localize(ue.R<ulong>(e + 0x40), "");
            var chapterText = ReadFString(ue.P(e + 0xF0), ue.R<int>(e + 0xF8)); // _loading_charpter
            if (StargazerNames.IsTest(codeName, chapterText) || codeName.EndsWith("_Clear", StringComparison.OrdinalIgnoreCase)) continue;
            if (hotels.Contains(codeName) && hotels.Contains(currentHotel) && codeName != currentHotel) continue;
            var dlc = codeName.Contains("DLC", StringComparison.OrdinalIgnoreCase) || chapterText.Contains("DLC", StringComparison.OrdinalIgnoreCase)
                      || ue.ObjName(tableAsset).Contains("DLC", StringComparison.OrdinalIgnoreCase);
            if (dlc && !ownsDlc) continue;
            var set = ue.R<int>(e + 0x9C);
            var name = gameName.Length > 0 ? gameName : StargazerNames.Name(codeName);
            diag.AppendLine($"{codeName}\tname '{localText}' / {NameOf(ue.R<ulong>(e + 0x40))} -> '{gameName}'\tcategory {category}\tset {set}\tchapter '{chapterText}'\tdlc {dlc}\tactive {activated.Contains(code)}");
            if (StargazerNames.Bosses.TryGetValue(codeName, out var boss))
            {
                // Boss Challenge entrances: the game's own spot in front of each boss (Bosses tab).
                bossRows.Add((StargazerNames.BossOrder(codeName, i), new Warp(code, codeName, boss.Name, boss.Dlc ? 1 : 0, false, boss.Dlc ? "DLC" : "Main Game")));
                continue;
            }
            rows.Add(((dlc ? 100_000 : 0) + category * 1000 + StargazerNames.Order(codeName, i), new Warp(code, codeName, name, dlc ? 1 : 0, activated.Contains(code), StargazerNames.Chapter(category, dlc))));
        }
        }
        try { File.WriteAllText(ToolsOfP.Diag.File("ToolsOfP-warps.txt"), diag.ToString()); } catch { }
        if (rows.Count > 0) warps.AddRange(rows.OrderBy(r => r.Set).Select(r => r.W));
        else
            // No table: fall back to the menu list.
            for (var category = 0; category < 6; category++)
            {
                var r = gt.Call(data, list, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("CategoryIndex").Offset), category));
                if (r is null) break;
                var arr = BitConverter.ToUInt64(r, outParam.Offset);
                var count = BitConverter.ToInt32(r, outParam.Offset + 8);
                for (var i = 0; arr != 0 && i < Math.Min(count, 200); i++)
                {
                    var code = ue.R<ulong>(arr + (ulong)(i * 0x20));
                    if ((uint)code != 0) warps.Add(new Warp(code, NameOf(code), Localize(code, NameOf(code)), category, activated.Contains(code), category == 0 ? "Base game" : "DLC"));
                }
            }
        Stargazers = warps;
        BossWarps = bossRows.OrderBy(b => b.W.Category).ThenBy(b => b.Index).Select(b => b.W).Concat(MiniBosses.Warps()).ToList();
        SaveWarpCache();
        StargazersChanged?.Invoke();
        Message?.Invoke(warps.Count == 0 ? "No Stargazers found." : $"{warps.Count} Stargazers found.");
    });

    /// <summary>The Stargazers the loaded save has activated (CalcTeleportList, then GetTeleportList per chapter); null if unknown.</summary>
    private HashSet<ulong>? ActivatedStargazers(GameThread gt)
    {
        var ue = _ue!;
        var data = ue.FindInstances("LGameDataSystem").FirstOrDefault();
        var list = gt.Function("LGameDataSystem", "GetTeleportList");
        var outParam = list == 0 ? null : gt.Parameters(list).Params.FirstOrDefault(p => p.Name == "outTeleportLocationList");
        if (data == 0 || outParam is null) return null;
        var calc = gt.Function("LGameDataSystem", "CalcTeleportList");
        if (calc != 0) gt.Call(data, calc);
        var activated = new HashSet<ulong>();
        for (var category = 0; category < 24; category++)
        {
            var r = gt.Call(data, list, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("CategoryIndex").Offset), category));
            if (r is null) return category == 0 ? null : activated;
            var arr = BitConverter.ToUInt64(r, outParam.Offset);
            var count = BitConverter.ToInt32(r, outParam.Offset + 8);
            for (var i = 0; arr != 0 && i < Math.Min(count, 200); i++)
            {
                var e = arr + (ulong)(i * 0x20);
                if (ue.R<byte>(e + 8) != 0) activated.Add(ue.R<ulong>(e));
            }
        }
        return activated;
    }

    private const bool UseMenuWarp = false;

    private string NameOf(ulong fname) => _ue!.Name((int)(uint)fname) + ((fname >> 32) is var n and > 0 ? "_" + (n - 1) : "");

    private string ReadFString(ulong data, int num)
    {
        if (data == 0 || num <= 1 || num > 1000) return "";
        var bytes = new byte[(num - 1) * 2];
        return _memory!.Read(data, bytes) ? System.Text.Encoding.Unicode.GetString(bytes) : "";
    }

    /// <summary>
    /// Warps to a Stargazer the way the Stargazer menu does: ALPCCharacter::ExecuteAction_TeleportStart(coil,
    /// Stargazer), which plays the warp and loads the destination. Falls back to ULWorldSystem::TeleportToObject.
    /// </summary>
    public void WarpToStargazer(Warp warp) => Enqueue(() =>
    {
        if (MiniBosses.Find(warp.CodeName) is { } spot) { WarpToCustom(spot); return; }
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        if ((uint)warp.Code == 0) { Message?.Invoke("The warp list is still loading from the game. Try again in a moment."); return; }
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Warps: " + _gameThreadInfo); return; }
        var ue = _ue!;
        var start = gt.Function("LPCCharacter", "ExecuteAction_TeleportStart");
        var player = _player;
        // Ask the game again: the list may come from another save, where this Stargazer was activated. The menu's warp
        // to one this save hasn't activated crashes the game (JeanSansTerre, 1.0.120).
        var now = ActivatedStargazers(gt);
        var activatedNow = now?.Contains(warp.Code) ?? warp.Activated;
        if (now is not null && Stargazers.Any(w => w.Code != 0 && w.Activated != now.Contains(w.Code)))
        {
            Stargazers = Stargazers.Select(w => w.Code == 0 ? w : w with { Activated = now.Contains(w.Code) }).ToList();
            StargazersChanged?.Invoke();
        }
        ReleaseCharacters(); // the world is torn down during the load: stop writing to it
        _pauseUntil = DateTime.UtcNow.AddSeconds(8);
        ArmArrivalLock();
        byte[]? r = null;
        // An activated Stargazer: the menu's own warp. Any other: the world's teleport, as the game's cheat reason.
        // Activated Stargazers: the menu's own warp. Not activated: the world's teleport. The menu's warp to a
        // Stargazer the save hasn't activated crashed the game (JeanSansTerre, 1.0.83+: Shipwreck, Coolant Control Room);
        // the invisible walking it was meant to fix is now handled by the arrival lock.
        // 1.0.153: the menu's warp (ExecuteAction_TeleportStart) crashed after spending Quartz at the P-Organ, every
        // time, while the world's teleport didn't (JeanSansTerre). Every Stargazer now uses the world's teleport.
        if (start != 0 && activatedNow && UseMenuWarp)
            r = gt.Call(player, start, (b, p) =>
            {
                BitConverter.TryWriteBytes(b.AsSpan(p("TeleportTorsionCoil").Offset), warp.Code);
                b[p("TeleportReason").Offset] = 2; // ELTeleportReason::Stargazer
            });
        if (r is null)
        {
            var world = ue.FindInstances("LWorldSystem").FirstOrDefault();
            var tp = gt.Function("LWorldSystem", "TeleportToObject");
            // A boss gate in the level we're already in: the game's same-level move only finds spots that are
            // streamed in, so it fails and leaves you where you were. Blank ULWorldSystem::CurrentLevelName (+0x104)
            // so the game opens the level fully, as it does when the gate is in another level.
            const ulong currentLevelName = 0x104;
            var forceReload = world != 0 && warp.CodeName.StartsWith("DLC_BC_", StringComparison.OrdinalIgnoreCase);
            var oldLevel = forceReload ? ue.R<ulong>(world + currentLevelName) : 0;
            if (forceReload) _memory!.Write(world + currentLevelName, BitConverter.GetBytes(0UL));
            if (world != 0 && tp != 0)
                r = gt.Call(world, tp, (b, p) =>
                {
                    BitConverter.TryWriteBytes(b.AsSpan(p("TeleportCodeName").Offset), warp.Code);
                    // Stargazers: the Stargazer reason, so the arrival plays as in the game's own warp (with the Cheat
                    // reason you could walk around invisible before the arrival animation, JeanSansTerre 1.0.74). Boss gates: Cheat.
                    b[p("TeleportReason").Offset] = (byte)(warp.CodeName.StartsWith("DLC_BC_", StringComparison.OrdinalIgnoreCase) ? 11 : 2);
                    b[p("bInGameLoadingScreen").Offset] = 1;
                });
            if (forceReload && r is null) _memory!.Write(world + currentLevelName, BitConverter.GetBytes(oldLevel));
        }
        Message?.Invoke(r is null ? "Warp failed: " + gt.LastError : $"Warping to {warp.Name}...");
    });

    // Arrival lock: after a warp, the new character ignores movement until the game's arrival animation
    // (BP_Action_Teleport_End_C) has played. Some warps let you walk around invisible before it (JeanSansTerre:
    // Savanna Experience Center, Greenhouse Interior).
    private DateTime _arrivalUntil, _arrivalLockedAt, _arrivalNextCheck;
    private ulong _arrivalOldPlayer, _arrivalPlayer, _arrivalController;
    private bool _arrivalSawEnd;

    private bool _arrivalSwitched, _arrivalHidden;
    private ulong _arrivalDonePlayer;
    private DateTime _arrivalDoneAt;
    private readonly HashSet<string> _arrivalActions = new();

    /// <summary>Called by a warp: locks the current character's movement now (same-area warps keep it), and watches
    /// for the new character of a full load to lock it in turn.</summary>
    private void ArmArrivalLock()
    {
        _arrivalOldPlayer = _player;
        _arrivalSwitched = false;
        _arrivalUntil = DateTime.UtcNow.AddSeconds(30);
        _arrivalPlayer = _arrivalController = 0;
        _arrivalFirstSeen = default;
        _arrivalActions.Clear();
        _arrivalHidden = false;
        _arrivalArmedAt = DateTime.UtcNow;
        try { File.WriteAllText(ToolsOfP.Diag.File("ToolsOfP-warplog.txt"), ""); } catch { }
        ArrivalLog("warp started");
        // Never lock (or later unlock) the current character: a full load destroys it and its controller, and calling
        // into them crashed the game (JeanSansTerre, 1.0.86 loading Savanna). Only the new character of the load is locked.
    }

    private void LockArrival(ulong player, DateTime now)
    {
        _arrivalPlayer = player;
        _arrivalController = 0;
        _arrivalSawEnd = false;
        _arrivalLockedAt = now;
        var gt = Gt();
        if (gt is null || player == 0) return;
        var getCtrl = gt.Function("Pawn", "GetController");
        var ret = getCtrl == 0 ? null : gt.Parameters(getCtrl).Params.FirstOrDefault(x => x.Name == "ReturnValue");
        var r = ret is null ? null : gt.Call(player, getCtrl);
        var ctrl = r is null ? 0 : BitConverter.ToUInt64(r, ret!.Offset);
        var ignore = gt.Function("Controller", "SetIgnoreMoveInput");
        if (ctrl != 0 && ignore != 0 && gt.Call(ctrl, ignore, (b, q) => b[q("bNewMoveInput").Offset] = 1) is not null) _arrivalController = ctrl;
    }

    private void StepArrivalLock(DateTime now)
    {
        if (_arrivalUntil == default || now < _arrivalNextCheck) return;
        _arrivalNextCheck = now.AddMilliseconds(50);
        var ue = _ue!;
        if (now > _arrivalUntil) { UnlockArrival(); _arrivalUntil = default; return; }
        if (!_arrivalSwitched)
        {
            var p = ue.FindInstances(Offsets.PlayerClass).FirstOrDefault(x => x != _arrivalOldPlayer);
            if (p != 0 && _arrivalFirstSeen == default) { _arrivalFirstSeen = now; ArrivalLog($"new character {p:X}"); }
            // Only once the new character is fully set up (stats loaded, 0.5 s old): calling into it earlier may have
            // crashed the game (JeanSansTerre, 1.0.87 at Coolant Control Room).
            if (p != 0 && now - _arrivalFirstSeen >= TimeSpan.FromMilliseconds(500) && StatValue(p, Stat.HpMax) > 1 && StatValue(p, Stat.Hp) > 0)
            {
                ArrivalLog("locking movement");
                _arrivalSwitched = true;
                LockArrival(p, now);
                ArrivalLog(_arrivalController != 0 ? "locked" : "no controller yet");
                if (_arrivalController == 0) _arrivalSwitched = false; // not possessed yet: try again
                return;
            }
        }
        if (_arrivalController == 0) { if (_arrivalSwitched) _arrivalUntil = default; return; } // waiting for the load
        // Wait for the arrival animation to start and end (at most 6 s if it never shows, 15 s in all).
        var mgr = ue.P(_arrivalPlayer + Offsets.Character_ActMgrComponent);
        var data = ue.P(mgr + 0x2C8);                 // ULActMgrComponent::ActiveActionArray
        var count = ue.R<int>(mgr + 0x2C8 + 8);
        var ending = false;
        for (var i = 0; data != 0 && i < Math.Min(count, 32); i++)
        {
            var a = ue.P(data + (ulong)(i * 8));
            if (a == 0) continue;
            var cls = ue.ObjName(ue.ClassOf(a));
            if (_arrivalActions.Add(cls)) ArrivalLog("action " + cls);
            if (cls.StartsWith("BP_Action_Teleport", StringComparison.Ordinal)) ending = true;
        }
        if (ending && !_arrivalSawEnd) ArrivalLog("arrival animation");
        if (ending) _arrivalSawEnd = true;
        // AActor::bHidden (bit 5 of +0x58): the character is hidden until it appears.
        var hidden = (ue.R<byte>(_arrivalPlayer + 0x58) & 0x20) != 0;
        if (hidden != _arrivalHidden) { _arrivalHidden = hidden; ArrivalLog(hidden ? "hidden" : "visible"); }
        var waited = now - _arrivalLockedAt;
        // Until the arrival animation has played; if it never shows, until 20 s (the 6 s of 1.0.88 ran out before
        // the arrival at Greenhouse Interior, JeanSansTerre's log).
        if ((_arrivalSawEnd && !ending) || waited > TimeSpan.FromSeconds(20))
        {
            _arrivalDonePlayer = _arrivalPlayer;
            _arrivalDoneAt = now;
            UnlockArrival();
            _arrivalUntil = default;
        }
    }

    // Steps of the last warp with times, in ToolsOfP-warplog.txt: if the game crashes, the last line shows where.
    private DateTime _arrivalFirstSeen, _arrivalArmedAt;
    private void ArrivalLog(string step)
    {
        try
        {
            var path = ToolsOfP.Diag.File("ToolsOfP-warplog.txt");
            File.AppendAllText(path, $"{(DateTime.UtcNow - _arrivalArmedAt).TotalSeconds,6:0.00}s {step}\r\n");
        }
        catch { }
    }

    /// <summary>
    /// Lifts the arrival lock. The controller is asked for again from the current player instead of reusing the one
    /// locked at arrival: after spending Quartz at the P-Organ, the game crashed right at "unlocking" (JeanSansTerre, 1.0.151),
    /// likely because that controller had been replaced. Only a controller the current player has now is touched.
    /// </summary>
    private void UnlockArrival()
    {
        if (_arrivalController == 0) return;
        ArrivalLog("unlocking");
        var locked = _arrivalController;
        _arrivalController = 0;
        var gt = Gt();
        if (gt is null || _player == 0 || _player != _arrivalPlayer) { ArrivalLog("player changed: lock left to the game"); return; }
        var getCtrl = gt.Function("Pawn", "GetController");
        var ret = getCtrl == 0 ? null : gt.Parameters(getCtrl).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var r = ret is null ? null : gt.Call(_player, getCtrl);
        var ctrl = r is null ? 0 : BitConverter.ToUInt64(r, ret!.Offset);
        if (ctrl == 0) { ArrivalLog("no controller now"); return; }
        if (ctrl != locked) ArrivalLog("controller was replaced: unlocking the new one");
        var reset = gt.Function("Controller", "ResetIgnoreMoveInput");
        if (reset != 0) gt.Call(ctrl, reset);
        ArrivalLog("unlocked");
    }

    private Settings.CustomWarp? _pendingCustom;   // a custom warp waiting for its area to finish loading
    private DateTime _pendingCustomUntil, _pendingCustomReady, _pendingCustomNextCheck;
    private ulong _pendingOldPlayer;
    // ---------- Items ----------

    /// <summary>An item from the game's item table (UItemInfoAsset, FItemCommonInfo 0x1C0 each).</summary>
    /// <param name="HandleCode">For a whole weapon: its handle (Code is then the blade), joined by CreateWeaponItem.</param>
    public sealed record Item(ulong Code, string CodeName, string Name, string Category, int MaxStack, ulong HandleCode = 0, string HandleCodeName = "",
        int MaxLevel = 10, bool Crankable = true, ulong[]? LevelCodes = null)
    {
        public bool IsWeapon => HandleCodeName.Length > 0;
        public bool CanUpgrade => IsWeapon || Category is "Blades" or "Legion Arms" || LevelCodes is { Length: > 1 };
        public bool CanCrank => IsWeapon || Category == "Handles";
    }
    public IReadOnlyList<Item> Items { get; private set; } = Array.Empty<Item>();
    public event Action? ItemsChanged;

    /// <summary>Key items every character starts with or needs anyway: not offered (JeanSansTerre). My best matches of the
    /// game's codes: Last Resort, Grinder, Monad's Lamp, Pulse Cell. Wishstones stay: they're consumables (JeanSansTerre).</summary>
    private static readonly HashSet<string> BuiltInItems = new(StringComparer.OrdinalIgnoreCase)
    {
        "Consume_giveup", "Consume_Buff_sharpness_recovery", "Consume_Monard_Lamp", "Consume_Rechargeable_1",
        "Head_Glassess_Venigni", // duplicate of Venigni2 in the mask slot; the accessory one is right (JeanSansTerre)
        "Costume_Factory_Meister", // looks the same as Costume_03, Workshop Master's Workwear (JeanSansTerre)
    };

    private static readonly string[] ItemCategories =
        // ELItemFirstCategory. PARTS are the defense parts (frames, liners, converters); GEAR are the amulets (JeanSansTerre).
        { "Other", "Weapons", "Consumables", "Materials", "Collectibles", "Weapon Parts", "Legion Arms", "Defense Parts", "Costumes", "Gestures", "Core Items", "Amulets" };

    /// <summary>Reads every item the game knows, with its English name from the game's own item-name function.</summary>
    public void LoadItems() => Enqueue(() =>
    {
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Items: " + _gameThreadInfo); return; }
        var ue = _ue!;
        var nameFn = gt.Function("ItemCommonInfoPtrFuncLibrary", "GetLocalTextItemNameLocalize");
        var lib = ue.FindInstancesIncludingDefaults("ItemCommonInfoPtrFuncLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        var nameParams = nameFn == 0 ? null : gt.Parameters(nameFn).Params;
        var ret = nameParams?.FirstOrDefault(p => p.Name == "ReturnValue");
        var ptrParam = nameParams?.FirstOrDefault(p => p.Name != "ReturnValue");
        var textToString = gt.Function("KismetTextLibrary", "Conv_TextToString");
        var textLib = ue.FindInstancesIncludingDefaults("KismetTextLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        var textRet = textToString == 0 ? null : gt.Parameters(textToString).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var items = new List<Item>();
        var seen = new HashSet<ulong>();
        var cached = Items.Where(it => it.Name != StargazerNames.Name(it.CodeName)).GroupBy(it => it.CodeName).ToDictionary(g => g.Key, g => g.First().Name);
        var log = new System.Text.StringBuilder($"name function {(nameFn != 0)}, library {(lib != 0)}, return {ret?.Name} size {ret?.Size}, param {ptrParam?.Name}\n");
        // Weapon limits (JeanSansTerre: Death's Talon is special, +5 max and no cranking). Blade -> its reinforce table's
        // highest grade; handle -> whether it has a Motivity correction (cranking) at all.
        var maxGrade = new Dictionary<ulong, int>();
        var bladeMax = new Dictionary<string, int>();
        var handleCrank = new Dictionary<string, bool>();
        foreach (var asset in ue.FindInstances("ItemInfoAsset"))
        {
            var db = asset + 0x78;
            var rData = ue.P(db + 0x448); var rCount = ue.R<int>(db + 0x450);        // _ItemWeaponReinforce_array, 0xC0 each
            for (var i = 0; rData != 0 && i < Math.Min(rCount, 5000); i++)
            {
                var e = rData + (ulong)(i * 0xC0);
                var table = ue.R<ulong>(e + 0x28);
                var grade = ue.R<int>(e + 0x40);
                if (!maxGrade.TryGetValue(table, out var g) || grade > g) maxGrade[table] = grade;
            }
            var bData = ue.P(db + 0x438); var bCount = ue.R<int>(db + 0x440);        // _ItemBlade_array, 0x200 each
            for (var i = 0; bData != 0 && i < Math.Min(bCount, 2000); i++)
            {
                var e = bData + (ulong)(i * 0x200);
                if (maxGrade.TryGetValue(ue.R<ulong>(e + 0xAC), out var g)) bladeMax[NameOf(ue.R<ulong>(e + 0x28))] = g;
            }
            var hData = ue.P(db + 0x3D8); var hCount = ue.R<int>(db + 0x3E0);        // _ItemHandle_array, 0x1D0 each
            for (var i = 0; hData != 0 && i < Math.Min(hCount, 2000); i++)
            {
                var e = hData + (ulong)(i * 0x1D0);
                handleCrank[NameOf(ue.R<ulong>(e + 0x28))] = (uint)ue.R<ulong>(e + 0xFC) != 0; // _correction_code_name_for_motivity
            }
        }
        log.AppendLine($"reinforce tables {maxGrade.Count}, blades {bladeMax.Count}, handles {handleCrank.Count}");
        var goldenByIcon = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var consumeEffects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in ue.FindInstances("ItemInfoAsset"))
        {
            // FItemInfoDB::_ItemConsume_array (0x108 each): skill, fx, buff and projectile names, to tell lookalike items apart.
            var cdata = ue.P(asset + 0x78 + 0x258);
            var ccount = ue.R<int>(asset + 0x78 + 0x260);
            for (var i = 0; cdata != 0 && i < Math.Min(ccount, 5000); i++)
            {
                var c = cdata + (ulong)(i * 0x108);
                var cname = NameOf(ue.R<ulong>(c + 0x38));
                if (cname.Length == 0) continue;
                consumeEffects[cname] = string.Join(" ", new[] { 0x44, 0x94, 0xA8, 0xC4, 0xD4 }.Select(o => NameOf(ue.R<ulong>(c + (ulong)o))).Where(n => n.Length > 0 && n != "None"));
            }
            var data = ue.P(asset + 0x78 + 0x78);          // FItemInfoDB::_ItemCommon_array
            var count = ue.R<int>(asset + 0x78 + 0x80);
            log.AppendLine($"table {ue.ObjName(asset)}: {count} items");
            for (var i = 0; data != 0 && i < Math.Min(count, 5000); i++)
            {
                var e = data + (ulong)(i * 0x1C0);
                var code = ue.R<ulong>(e + 0x28);
                if ((uint)code == 0 || !seen.Add(code)) continue;
                var codeName = NameOf(code);
                if (codeName.StartsWith("Test_", StringComparison.OrdinalIgnoreCase)) continue; // cut content (JeanSansTerre)
                if (BuiltInItems.Contains(codeName)) continue;
                var first = ue.R<byte>(e + 0x48);
                var second = ue.R<byte>(e + 0x49);
                var maxStack = Math.Max(1, ue.R<int>(e + 0x138));
                var name = cached.TryGetValue(codeName, out var known) ? System.Text.RegularExpressions.Regex.Replace(known, @" \((golden|red|Fire|Decay|with memo|sells [\d,. ]+)\)$", "") : "";
                if (name.Length == 0 && nameFn != 0 && lib != 0 && ret is not null && ptrParam is not null)
                {
                    var r = gt.Call(lib, nameFn, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(ptrParam.Offset), e));
                    if (r is not null && ret.Size == 0x18 && textToString != 0 && textLib != 0 && textRet is not null)
                    {
                        // The name comes back as an FText (JeanSansTerre's 1.0.80 list had none): UKismetTextLibrary::Conv_TextToString.
                        var tr = gt.Call(textLib, textToString, (b, p) => Array.Copy(r, ret.Offset, b, p("InText").Offset, 0x18));
                        if (tr is not null) name = ReadFString(BitConverter.ToUInt64(tr, textRet.Offset), BitConverter.ToInt32(tr, textRet.Offset + 8));
                    }
                    else if (r is not null) name = ReadFString(BitConverter.ToUInt64(r, ret.Offset), BitConverter.ToInt32(r, ret.Offset + 8));
                }
                if (name.Length == 0 || name.StartsWith("$*") || name.Contains("korean", StringComparison.OrdinalIgnoreCase)) name = StargazerNames.Name(codeName);
                var category = first < ItemCategories.Length ? ItemCategories[first] : "Other";
                if (first == 5) category = second is >= 25 and <= 27 ? "Handles" : second is >= 28 and <= 32 ? "Blades" : category;
                // Smaller categories, as on the wiki (JeanSansTerre), from the game's own sub-categories (ELItemSecondCategory).
                category = (first, second) switch
                {
                    (4, 13) or (4, 14) => "Key Items",          // keys, and recollections (quest items)
                    (4, 15) => "Records",
                    (3, 9) => "Exchange Materials",
                    (10, 11) => "Wishstones",
                    (10, 12) => "Activate Function",           // P-Organ cores, tools, supply boxes
                    (10, 10) => "Grindstones",
                    _ => category,
                };
                if (codeName is "Consume_Instrument_01" or "Consume_Nabal") category = "Key Items"; // Faded Whistle, Daylight-Wreathed Horn (JeanSansTerre)
                log.AppendLine($"{codeName}\t{name}\tcat {first}/{second}\tstack {maxStack}");
                if (codeName.Contains("Record", StringComparison.OrdinalIgnoreCase) && first == 4)
                {
                    // Golden records share the normal copy's name; the icon path tells them apart (TSoftObjectPtr: path FName at +0x10).
                    var icon = NameOf(ue.R<ulong>(e + 0x50 + 0x10));
                    log.AppendLine($"  record {codeName}: icon {icon}, grade {ue.R<int>(e + 0x170)}, price {ue.R<int>(e + 0x130)}, sort {ue.R<int>(e + 0x198)}");
                    // Icons end in _G for golden copies and _R for SURVIVOR's red one (UIT_Item_Record_DLC02_R, JeanSansTerre's 1.0.117 log).
                    var tail = icon.Contains('.') ? icon[(icon.LastIndexOf('.') + 1)..] : icon;
                    if (tail.EndsWith("_G", StringComparison.OrdinalIgnoreCase)) goldenByIcon.Add(codeName);
                    if (tail.EndsWith("_R", StringComparison.OrdinalIgnoreCase)) { goldenByIcon.Add(codeName); RedRecords.Add(codeName); }
                }
                items.Add(new Item(code, codeName, name, category, maxStack,
                    MaxLevel: category == "Blades" && bladeMax.TryGetValue(codeName, out var bm) && bm > 0 ? bm : category == "Legion Arms" ? 3 : 10)); // legion arms: - / I / II / III (JeanSansTerre)
                if (codeName.StartsWith("Overselling_", StringComparison.OrdinalIgnoreCase))
                {
                    // Gifts come in copies that differ only in sell price (JeanSansTerre): label each with it.
                    var over = ue.R<int>(e + 0x1B8);  // _overselling_price
                    var sell = ue.R<int>(e + 0x130);  // _selling_price
                    var price = over > 0 ? over : sell;
                    log.AppendLine($"  gift {codeName}: selling {sell}, overselling {over}");
                    if (price > 0) items[^1] = items[^1] with { Name = $"{name} (sells {price.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)})" };
                }
                if (WithMemo.Contains(codeName)) items[^1] = items[^1] with { Name = $"{name} (with memo)" };
                if (codeName.StartsWith("Epic_riddle_box", StringComparison.OrdinalIgnoreCase))
                {
                    // Two Surprise Boxes share a name: one blows up in fire, the other in decay (JeanSansTerre).
                    var fx = consumeEffects.TryGetValue(codeName, out var f) ? f : "";
                    log.AppendLine($"  riddle box {codeName}: {fx}");
                    var kind = fx.Contains("fire", StringComparison.OrdinalIgnoreCase) || fx.Contains("flame", StringComparison.OrdinalIgnoreCase) || fx.Contains("burn", StringComparison.OrdinalIgnoreCase) ? "Fire"
                        : fx.Contains("acid", StringComparison.OrdinalIgnoreCase) || fx.Contains("decay", StringComparison.OrdinalIgnoreCase) || fx.Contains("poison", StringComparison.OrdinalIgnoreCase) ? "Decay"
                        : codeName.EndsWith("01") ? "Fire" : "Decay";
                    items[^1] = items[^1] with { Name = $"{name} ({kind})" };
                }

            }
        }
        try { File.WriteAllText(ToolsOfP.Diag.File("ToolsOfP-items.txt"), log.ToString()); } catch { }
        // Whole weapons: every blade WP_PC_BLD_X with a handle WP_PC_HND_X (Lies of P has no ready-made weapon items).
        var handles = items.Where(it => it.CodeName.StartsWith("WP_PC_HND_")).ToDictionary(it => it.CodeName["WP_PC_HND_".Length..]);
        foreach (var blade in items.Where(it => it.CodeName.StartsWith("WP_PC_BLD_")).ToList())
        {
            var key = blade.CodeName["WP_PC_BLD_".Length..];
            if (!handles.TryGetValue(key, out var handle)) continue;
            var name = blade.Name.EndsWith(" Blade", StringComparison.OrdinalIgnoreCase) ? blade.Name[..^6] : blade.Name;
            if (name.StartsWith("WP PC BLD ")) name = name[10..];
            var max = bladeMax.TryGetValue(blade.CodeName, out var m) && m > 0 ? m : 10;
            var crankable = true; // every weapon can be cranked, special ones as a whole (JeanSansTerre); the table flag was wrong
            log.AppendLine($"weapon {key}: max +{max}, crank {crankable}");
            items.Add(new Item(blade.Code, "Weapon_" + key, name, "Weapons", 1, handle.Code, handle.CodeName, max, crankable));
        }
        // Defense parts: each upgrade is its own item (part_bone_2, part_bone_2_1, part_bone_2_2). One entry per part,
        // with a Level drop-down that picks the code (JeanSansTerre: more readable).
        var parts = items.Where(it => it.Category == "Defense Parts").ToList();
        var partCodes = parts.ToDictionary(it => it.CodeName, it => it);
        foreach (var basePart in parts)
        {
            var levels = new List<ulong> { basePart.Code };
            for (var lvl = 1; partCodes.TryGetValue($"{basePart.CodeName}_{lvl}", out var up); lvl++) levels.Add(up.Code);
            if (levels.Count < 2) continue;
            items.Remove(basePart);
            for (var lvl = 1; lvl < levels.Count; lvl++) items.Remove(partCodes[$"{basePart.CodeName}_{lvl}"]);
            items.Add(basePart with { MaxLevel = levels.Count - 1, LevelCodes = levels.ToArray() });
        }
        // Amulets: upgraded versions are separate items named "<name> +N", not always with related codes
        // (Patience Amulet is AC_atk_L2_3, its +1 AC_mgmt_stat_L2_9_1). One entry per amulet with a Level drop-down (JeanSansTerre).
        var plus = new System.Text.RegularExpressions.Regex(@"^(.*) \+(\d+)$");
        foreach (var group in items.Where(it => it.Category == "Amulets").ToList()
                     .GroupBy(it => plus.Match(it.Name) is { Success: true } m ? m.Groups[1].Value : it.Name))
        {
            var byLevel = new Dictionary<int, Item>();
            foreach (var it in group)
                byLevel[plus.Match(it.Name) is { Success: true } m ? int.Parse(m.Groups[2].Value) : 0] = it;
            if (byLevel.Count < 2 || !byLevel.TryGetValue(0, out var baseAmulet)) continue;
            var levels = new List<ulong>();
            for (var lvl = 0; byLevel.TryGetValue(lvl, out var a); lvl++) levels.Add(a.Code);
            if (levels.Count < 2) continue;
            for (var lvl = 0; lvl < levels.Count; lvl++) items.Remove(byLevel[lvl]);
            items.Add(baseAmulet with { MaxLevel = levels.Count - 1, LevelCodes = levels.ToArray() });
        }
        // Items the game has no English name for are unused (JeanSansTerre: blank letters and databox interpretations).
        // Only when the names came through at all, so a failed name lookup never empties the list.
        // A one-word code (Quartz) reads the same as its fallback, so it isn't counted (JeanSansTerre couldn't find Quartz).
        var unnamed = items.Where(it => !it.IsWeapon && it.CodeName.Contains('_') && it.Name == StargazerNames.Name(it.CodeName)).ToList();
        log.AppendLine($"unnamed items: {unnamed.Count} of {items.Count}");
        if (unnamed.Count < items.Count / 2) items.RemoveAll(it => unnamed.Contains(it));
        // Blades and Handles: only parts of normal weapons that the game names (JeanSansTerre: the ones still called "WP ..."
        // are cut content, and special weapons can't be taken apart).
        var special = items.Where(it => it.IsWeapon && it.MaxLevel < 10).Select(it => it.CodeName["Weapon_".Length..]).ToHashSet();
        items.RemoveAll(it => (it.Category is "Blades" or "Handles")
            && (it.Name.StartsWith("WP ", StringComparison.OrdinalIgnoreCase)
                || special.Contains(it.CodeName.Length > 10 ? it.CodeName[10..] : "")));
        log.AppendLine("golden by icon: " + string.Join(", ", goldenByIcon));
        if (goldenByIcon.Any(c => c.StartsWith("DLC_", StringComparison.OrdinalIgnoreCase)))
        {
            // The icons settle the DLC pairs, so drop the guess.
            GoldenRecords.RemoveWhere(c => c.StartsWith("DLC_", StringComparison.OrdinalIgnoreCase));
            GoldenRecords.UnionWith(goldenByIcon);
        }
        try { File.WriteAllText(ToolsOfP.Diag.File("ToolsOfP-items.txt"), log.ToString()); } catch { }
        items = items.Select(LabelGolden).ToList();
        Items = items.OrderBy(it => it.Category).ThenBy(it => it.Name, StringComparer.OrdinalIgnoreCase).ToList();
        try { File.WriteAllText(ItemCachePath, System.Text.Json.JsonSerializer.Serialize(Items)); } catch { }
        ItemsChanged?.Invoke();
        Message?.Invoke($"{items.Count} items found.");
    });

    // Golden records share their name with the normal copy (JeanSansTerre wants them marked). Main game: *_Golden, plus
    // Collection_Record_10 (its normal copy is Collection_Record_10_Normal). DLC: records 5-8 repeat 1-4; taken as the golden ones
    // unless the icon paths (read in LoadItems) say otherwise.
    private static readonly HashSet<string> GoldenRecords = new(StringComparer.OrdinalIgnoreCase)
        { "Collection_Record_10", "DLC_Collection_Record_5", "DLC_Collection_Record_6", "DLC_Collection_Record_7", "DLC_Collection_Record_8" };

    // Letters that come twice, one with a memo attached (JeanSansTerre). Taken to be the DLC copies.
    private static readonly HashSet<string> WithMemo = new(StringComparer.OrdinalIgnoreCase)
        { "DLC_Collection_Letter_InterviewNoteTrue", "DLC_Collection_Letter_RoseCherry" };

    private static readonly HashSet<string> RedRecords = new(StringComparer.OrdinalIgnoreCase) { "DLC_Collection_Record_7" };

    private static Item LabelGolden(Item it)
    {
        if (!it.CodeName.EndsWith("_Golden", StringComparison.OrdinalIgnoreCase) && !GoldenRecords.Contains(it.CodeName)) return it;
        if (it.Name.EndsWith(" (golden)") || it.Name.EndsWith(" (red)")) return it;
        // SURVIVOR's special copy is red (JeanSansTerre).
        return it with { Name = it.Name + (RedRecords.Contains(it.CodeName) ? " (red)" : " (golden)") };
    }

    private static string ItemCachePath => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "ToolsOfP-items.json");

    /// <summary>The item list from the last game session (names included), for display and to skip naming again.</summary>
    public void LoadItemCache()
    {
        try
        {
            if (Items.Count > 0 || !File.Exists(ItemCachePath)) return;
            Items = (System.Text.Json.JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(ItemCachePath)) ?? new()).Where(i => !i.CodeName.StartsWith("Test_") && !BuiltInItems.Contains(i.CodeName)).Select(i => LabelGolden(i with { Code = 0, HandleCode = 0, LevelCodes = null })).ToList();
        }
        catch { }
    }

    /// <summary>Gives the player an item: ULItemSystem::CreateItem, ULItem::SetCount, ULPlayerInventory::AddItem.</summary>
    public void GiveItem(Item item, int count, int upgrade = 0, int crank = 0) => Enqueue(() =>
    {
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        if ((uint)item.Code == 0) { Message?.Invoke("The item list is still loading from the game. Try again in a moment."); return; }
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Items: " + _gameThreadInfo); return; }
        var ue = _ue!;
        var system = ue.FindInstances("LItemSystem").FirstOrDefault();
        var create = gt.Function("LItemSystem", "CreateItem");
        var add = gt.Function("LPlayerInventory", "AddItem");
        var setCount = gt.Function("LItem", "SetCount");
        var inventory = system == 0 ? 0 : ue.P(system + 0x180);   // ULItemSystem::PlayerInventory
        var createRet = create == 0 ? null : gt.Parameters(create).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        if (system == 0 || inventory == 0 || createRet is null || add == 0) { Message?.Invoke("Items: the game's item system wasn't found."); return; }
        count = Math.Clamp(count, 1, item.MaxStack > 1 ? item.MaxStack : 99);
        upgrade = item.CanUpgrade ? Math.Clamp(upgrade, 0, item.MaxLevel) : 0;
        if (!item.CanCrank) crank = 0;
        var given = 0;
        var createWeapon = gt.Function("LItemSystem", "CreateWeaponItem");
        var weaponRet = createWeapon == 0 ? null : gt.Parameters(createWeapon).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var reinforce = gt.Function("LWeaponItem", "ReinforceBlade");
        var reinforceItem = gt.Function("LItem", "Reinforce");
        var changeCrank = gt.Function("LItemSystem", "ChangeCorrectionHandle");
        // Stackable: one item with the count. Not stackable (weapons, amulets...): one item each.
        // Weapons, and blades/handles given with an upgrade or a crank, come one per item.
        var copies = item.IsWeapon || item.MaxStack <= 1 || upgrade > 0 || crank > 0 ? count : 1;
        for (var n = 0; n < copies; n++)
        {
            ulong obj;
            if (item.IsWeapon)
            {
                if (weaponRet is null || (uint)item.HandleCode == 0) break;
                var w = gt.Call(system, createWeapon, (b, p) =>
                {
                    BitConverter.TryWriteBytes(b.AsSpan(p("HandleCodename").Offset), item.HandleCode);
                    BitConverter.TryWriteBytes(b.AsSpan(p("BladeCodename").Offset), item.Code);
                });
                obj = w is null ? 0 : BitConverter.ToUInt64(w, weaponRet.Offset);
            }
            else
            {
                var code = item.LevelCodes is { Length: > 1 } lc ? lc[Math.Clamp(upgrade, 0, lc.Length - 1)] : item.Code;
                var r = gt.Call(system, create, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("CodeName").Offset), code));
                obj = r is null ? 0 : BitConverter.ToUInt64(r, createRet.Offset);
            }
            if (obj == 0) break;
            if (copies == 1 && !item.IsWeapon && item.MaxStack > 1 && setCount != 0) gt.Call(obj, setCount, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("Count").Offset), count));
            // Legion arms: upgrades are the arm's reinforcement tree (ULSlaveArmReinforcementSystem::FindTreeByDepth),
            // unlocked and activated up to the chosen depth. They belong to the character, not the item.
            if (item.Category == "Legion Arms" && upgrade > 0) UpgradeLegionArm(gt, item.Code, upgrade);
            // Upgrade level: the game's own one-step reinforce, repeated (it stops at the weapon's max).
            for (var u = 0; u < (item.LevelCodes is { Length: > 1 } || item.Category == "Legion Arms" ? 0 : upgrade); u++)
            {
                var fn = item.IsWeapon && reinforce != 0 ? reinforce : reinforceItem;
                if (fn == 0 || gt.Call(obj, fn) is null) break;
            }
            if (gt.Call(inventory, add, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("Item").Offset), obj)) is null) break;
            // Cranking (E_MOTIVITY 1 / E_TECHNIQUE 2 / E_ADVANCE 3): the item's own ULItem::ChangeCorrection, which
            // costs nothing. ULItemSystem::ChangeCorrectionHandle (the crank menu's, with its material cost) didn't
            // crank anything (JeanSansTerre, 1.0.95-1.0.102); kept as a fallback.
            if (crank is >= 1 and <= 3)
            {
                var direct = gt.Function("LItem", "ChangeCorrection");
                if (direct != 0) gt.Call(obj, direct, (b, p) => b[p("Type").Offset] = (byte)crank);
                else if (changeCrank != 0)
                    gt.Call(system, changeCrank, (b, p) =>
                    {
                        b[p("Type").Offset] = (byte)crank;
                        BitConverter.TryWriteBytes(b.AsSpan(p("HandleOrWeapon").Offset), obj);
                    });
            }
            given++;
        }
        Message?.Invoke(given == 0 ? $"Couldn't give {item.Name}: {gt.LastError}" : $"Gave {(copies == 1 ? count : given)} × {item.Name}{(upgrade > 0 ? $" +{upgrade}" : "")}.");
    });

    private void UpgradeLegionArm(GameThread gt, ulong armCode, int depth)
    {
        var ue = _ue!;
        var sys = ue.FindInstances("LSlaveArmReinforcementSystem").FirstOrDefault();
        var find = gt.Function("LSlaveArmReinforcementSystem", "FindTreeByDepth");
        var activate = gt.Function("LSlaveArmTree", "SetActivate");
        var ret = find == 0 ? null : gt.Parameters(find).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        if (sys == 0 || ret is null || activate == 0) { Message?.Invoke("Legion arm upgrades weren't found."); return; }
        var done = 0;
        for (var d = 1; d <= depth; d++)
        {
            var r = gt.Call(sys, find, (b, p) =>
            {
                BitConverter.TryWriteBytes(b.AsSpan(p("SlaveArmItemCodeName").Offset), armCode);
                BitConverter.TryWriteBytes(b.AsSpan(p("Depth").Offset), d);
            });
            var tree = r is null ? 0 : BitConverter.ToUInt64(r, ret.Offset);
            if (tree == 0) break;
            ue.W(tree + 0x30, (byte)1);                                   // ULSlaveArmTree::bUnlock
            gt.Call(tree, activate, (b, p) => { b[p("bNewActivate").Offset] = 1; b[p("bNeedCalcPlayerStat").Offset] = 1; });
            done = d;
        }
        if (done < depth) Message?.Invoke($"Legion arm upgraded to level {done} (its highest).");
    }

    private const ulong WorldCurrentLevelName = 0x104; // ULWorldSystem::CurrentLevelName (FName)

    /// <summary>Reads where the player stands (location, yaw and level) to save it as a custom warp.</summary>
    public void ReadCustomWarp(string name, Action<Settings.CustomWarp> done) => Enqueue(() =>
    {
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Warps: " + _gameThreadInfo); return; }
        var ue = _ue!;
        var world = ue.FindInstances("LWorldSystem").FirstOrDefault();
        var getLoc = gt.Function("Actor", "K2_GetActorLocation");
        var getRot = gt.Function("Actor", "K2_GetActorRotation");
        var locRet = getLoc == 0 ? null : gt.Parameters(getLoc).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var rotRet = getRot == 0 ? null : gt.Parameters(getRot).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var l = locRet is null ? null : gt.Call(_player, getLoc);
        var r = rotRet is null ? null : gt.Call(_player, getRot);
        if (world == 0 || l is null) { Message?.Invoke("Couldn't read your position: " + gt.LastError); return; }
        var px = BitConverter.ToSingle(l, locRet!.Offset); var py = BitConverter.ToSingle(l, locRet.Offset + 4); var pz = BitConverter.ToSingle(l, locRet.Offset + 8);
        // The nearest Stargazer / boss gate spot in the loaded world: the area to load first from elsewhere.
        var anchor = "";
        var best = double.MaxValue;
        foreach (var spot in ue.FindInstances("LTeleportObjectSpot").Take(200))
        {
            var codeName = NameOf(ue.R<ulong>(spot + 0x350));       // ALTeleportObjectSpot::TeleportObjectCodeName
            if (codeName.Length == 0 || codeName == "None") continue;
            var sl = gt.Call(spot, getLoc);
            if (sl is null) continue;
            double dx = BitConverter.ToSingle(sl, locRet.Offset) - px, dy = BitConverter.ToSingle(sl, locRet.Offset + 4) - py, dz = BitConverter.ToSingle(sl, locRet.Offset + 8) - pz;
            var d = dx * dx + dy * dy + dz * dz;
            if (d < best) { best = d; anchor = codeName; }
        }
        var w = new Settings.CustomWarp
        {
            Name = name,
            Level = NameOf(ue.R<ulong>(world + WorldCurrentLevelName)),
            X = BitConverter.ToSingle(l, locRet!.Offset),
            Y = BitConverter.ToSingle(l, locRet.Offset + 4),
            Z = BitConverter.ToSingle(l, locRet.Offset + 8),
            Yaw = r is null ? 0 : BitConverter.ToSingle(r, rotRet!.Offset + 4), // FRotator: Pitch, Yaw, Roll
            Anchor = anchor,
        };
        done(w);
        Message?.Invoke($"Saved {name}.");
    });

    /// <summary>Moves the player to a saved spot (AActor::K2_TeleportTo). Only within the level the player is in.</summary>
    // FLCharacterSaveData sits at PlayingGameData+0x60. On load the game spawns the player at MoveTargetTeleportObject
    // if set, else at LatestTransform (ELSpawnTransformType 1, 2).
    private const ulong SaveLatestTransform = 0x60 + 0x290;      // FTransform: rotation quat +0, translation +0x10
    private const ulong SaveLatestLevel = 0x60 + 0x2F8;          // LatestPersistentLevelName
    private const ulong SaveMoveTarget = 0x60 + 0x310;           // MoveTargetTeleportObject

    /// <summary>
    /// Warps to a saved spot with a load, spawning right there (JeanSansTerre: no stop at the Stargazer first). Loads the
    /// spot's nearest Stargazer area with ULWorldSystem::TeleportToObject, then, while the area loads, clears the
    /// Stargazer target and writes the spot into the save's LatestTransform, which the game spawns you at instead.
    /// If you still land elsewhere, you're moved to the spot once the area is up.
    /// </summary>
    public void WarpToCustom(Settings.CustomWarp warp) => Enqueue(() =>
    {
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Warps: " + _gameThreadInfo); return; }
        var ue = _ue!;
        var world = ue.FindInstances("LWorldSystem").FirstOrDefault();
        var level = world == 0 ? "" : NameOf(ue.R<ulong>(world + WorldCurrentLevelName));
        var sameLevel = warp.Level.Length == 0 || level.Equals(warp.Level, StringComparison.OrdinalIgnoreCase);
        var anchor = Stargazers.Concat(BossWarps).FirstOrDefault(w => (uint)w.Code != 0 && w.CodeName.Equals(warp.Anchor, StringComparison.OrdinalIgnoreCase));
        var tpo = gt.Function("LWorldSystem", "TeleportToObject");
        var save = SaveAddress();
        if (anchor is null || world == 0 || tpo == 0 || save == 0)
        {
            if (sameLevel) { MoveToCustom(warp, 0); return; }
            Message?.Invoke(warp.Anchor.Length == 0
                ? $"{warp.Name} is in another area. Save it again to warp there from anywhere, or warp to a Stargazer there first."
                : $"{warp.Name} is in another area, and its Stargazer wasn't found. Warp to a Stargazer there first.");
            return;
        }
        var log = new System.Text.StringBuilder($"{warp.Name}: level {warp.Level} (now {level}), anchor {warp.Anchor}\n");
        ReleaseCharacters();
        _pauseUntil = DateTime.UtcNow.AddSeconds(8);
        ArmArrivalLock();
        // Same level: blank CurrentLevelName so the game does a full load, as for boss gates.
        if (sameLevel) ue.W(world + WorldCurrentLevelName, 0UL);
        var lr = gt.Call(world, tpo, (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("TeleportCodeName").Offset), anchor.Code);
            b[p("TeleportReason").Offset] = 11; // Cheat
            b[p("bInGameLoadingScreen").Offset] = 1;
        });
        if (lr is null)
        {
            if (sameLevel) ue.W(world + WorldCurrentLevelName, ue.R<ulong>(save + SaveLatestLevel));
            Message?.Invoke("Warp failed: " + gt.LastError);
            return;
        }
        // (1.0.74 wrote the spot into the save's LatestTransform and cleared the Stargazer target: the game crashed
        // during the load, JeanSansTerre. Now the tool moves you as soon as the new world has a player, under the loading screen.)
        _customLog = log;
        _pendingOldPlayer = _player;
        _pendingCustom = warp;
        _pendingCustomReady = DateTime.MaxValue;
        _pendingCustomUntil = DateTime.UtcNow.AddSeconds(90);
        Message?.Invoke($"Warping to {warp.Name}...");
    });

    private System.Text.StringBuilder? _customLog;

    /// <summary>Moves the player to the spot (AActor::K2_TeleportTo) if they're more than `minDistance` units away.</summary>
    private void MoveToCustom(Settings.CustomWarp warp, float minDistance, ulong player = 0)
    {
        var gt = Gt();
        if (player == 0) player = _player;
        if (gt is null || player == 0) return;
        var getLoc = gt.Function("Actor", "K2_GetActorLocation");
        var locRet = getLoc == 0 ? null : gt.Parameters(getLoc).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        var l = locRet is null ? null : gt.Call(player, getLoc);
        double dist = -1;
        if (l is not null)
        {
            double dx = BitConverter.ToSingle(l, locRet!.Offset) - warp.X, dy = BitConverter.ToSingle(l, locRet.Offset + 4) - warp.Y, dz = BitConverter.ToSingle(l, locRet.Offset + 8) - warp.Z;
            dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
        if (_customLog is { } log)
        {
            log.AppendLine($"after load: {dist:0} units from the spot");
            try { File.WriteAllText(ToolsOfP.Diag.File("ToolsOfP-customwarp.txt"), log.ToString()); } catch { }
            _customLog = null;
        }
        if (dist >= 0 && dist <= minDistance) { Message?.Invoke($"Warped to {warp.Name}."); return; }
        var tp = gt.Function("Actor", "K2_TeleportTo");
        var r = tp == 0 ? null : gt.Call(player, tp, (b, p) =>
        {
            var loc = p("DestLocation").Offset;
            BitConverter.TryWriteBytes(b.AsSpan(loc), warp.X);
            BitConverter.TryWriteBytes(b.AsSpan(loc + 4), warp.Y);
            BitConverter.TryWriteBytes(b.AsSpan(loc + 8), warp.Z);
            BitConverter.TryWriteBytes(b.AsSpan(p("DestRotation").Offset + 4), warp.Yaw);
        });
        // Camera behind the character, facing the saved direction (JeanSansTerre): AController::SetControlRotation.
        if (r is not null)
        {
            var getCtrl = gt.Function("Pawn", "GetController");
            var cret = getCtrl == 0 ? null : gt.Parameters(getCtrl).Params.FirstOrDefault(x => x.Name == "ReturnValue");
            var cr = cret is null ? null : gt.Call(player, getCtrl);
            var ctrl = cr is null ? 0 : BitConverter.ToUInt64(cr, cret!.Offset);
            var setRot = gt.Function("Controller", "SetControlRotation");
            if (ctrl != 0 && setRot != 0)
                gt.Call(ctrl, setRot, (b, p) => BitConverter.TryWriteBytes(b.AsSpan(p("NewRotation").Offset + 4), warp.Yaw)); // Pitch 0, Yaw, Roll 0
        }
        Message?.Invoke(r is null ? "Warp failed: " + gt.LastError : $"Warped to {warp.Name}.");
    }

    /// <summary>
    /// Writes what a blueprint function's bytecode refers to (called functions, objects, names, strings), to see what
    /// the game really does in it. Returns the file name, or null if it couldn't be written.
    /// </summary>
    private string? WriteScriptReport(ulong function, string fileName) => WriteScriptReport(new[] { function }, fileName, 25, 1);

    private string? WriteScriptReport(IEnumerable<ulong> functions, string fileName, int maxFunctions, int maxDepth)
    {
        try
        {
            var ue = _ue!;
            var objects = new HashSet<ulong>(ue.Objects());
            var sb = new System.Text.StringBuilder();
            var queue = new Queue<(ulong Fn, int Depth)>();
            var seen = new HashSet<ulong>();
            foreach (var f in functions) queue.Enqueue((f, 0));
            while (queue.Count > 0 && seen.Count < maxFunctions)
            {
                var (fn, depth) = queue.Dequeue();
                if (!seen.Add(fn)) continue;
                var data = ue.P(fn + 0x60);                 // UStruct::Script (TArray<uint8>)
                var len = ue.R<int>(fn + 0x68);
                sb.AppendLine($"== {ue.ObjName(ue.Outer(fn))}.{ue.ObjName(fn)} ({len} bytes of script, flags {ue.R<uint>(fn + 0xB0):X8})");
                if (data == 0 || len <= 0 || len > 200_000) continue;
                var bytes = new byte[len];
                if (!_memory!.Read(data, bytes)) continue;
                for (var i = 0; i + 8 <= len; i++)
                {
                    var v = BitConverter.ToUInt64(bytes, i);
                    if (objects.Contains(v))
                    {
                        var cls = ue.ObjName(ue.ClassOf(v));
                        sb.AppendLine($"  +{i:X4} op {(i > 0 ? bytes[i - 1] : 0):X2} -> {cls} {ue.ObjName(ue.Outer(v))}.{ue.ObjName(v)}");
                        if (cls == "Function" && depth < maxDepth) queue.Enqueue((v, depth + 1));
                        i += 7;
                        continue;
                    }
                    var op = bytes[i];
                    if (op is 0x1B or 0x21 or 0x45) // EX_VirtualFunction, EX_NameConst, EX_LocalVirtualFunction
                    {
                        var n = ue.FNameAt(data + (ulong)i + 1);
                        if (n.Length is > 1 and < 80 && n.All(c => c is >= ' ' and < (char)127))
                            sb.AppendLine($"  +{i:X4} op {op:X2} name {n}");
                    }
                    else if (op == 0x1F) // EX_StringConst
                    {
                        var end = Array.IndexOf(bytes, (byte)0, i + 1);
                        if (end > i + 4 && end - i < 200)
                        {
                            var str = System.Text.Encoding.ASCII.GetString(bytes, i + 1, end - i - 1);
                            if (str.All(c => c is >= ' ' and < (char)127)) sb.AppendLine($"  +{i:X4} string \"{str}\"");
                        }
                    }
                }
            }
            var path = ToolsOfP.Diag.File(fileName);
            File.WriteAllText(path, sb.ToString());
            return fileName;
        }
        catch { return null; }
    }

    /// <summary>Creates a widget of a loaded widget blueprint class (UWidgetBlueprintLibrary::Create), without showing it.</summary>
    private ulong CreateWidget(GameThread gt, string className)
    {
        var ue = _ue!;
        ulong cls = 0, lib = 0;
        foreach (var o in ue.Objects())
        {
            var n = ue.ObjName(o);
            if (cls == 0 && n == className && ue.ObjName(ue.ClassOf(o)) == "WidgetBlueprintGeneratedClass") cls = o;
            else if (lib == 0 && n == "Default__WidgetBlueprintLibrary") lib = o;
            if (cls != 0 && lib != 0) break;
        }
        var create = gt.Function("WidgetBlueprintLibrary", "Create");
        var pc = ue.FindInstances("PlayerController").FirstOrDefault();
        if (cls == 0 || lib == 0 || create == 0 || pc == 0) return 0;
        var ret = gt.Parameters(create).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        if (ret is null) return 0;
        var r = gt.Call(lib, create, (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("WorldContextObject").Offset), _player);
            BitConverter.TryWriteBytes(b.AsSpan(p("WidgetType").Offset), cls);
            BitConverter.TryWriteBytes(b.AsSpan(p("OwningPlayer").Offset), pc);
        });
        return r is null ? 0 : BitConverter.ToUInt64(r, ret.Offset);
    }

    // ---------- Commands (queue with Enqueue) ----------

    public void AddErgo(int amount) => ChangeErgo(old => old + amount);

    public void SetErgo(int value) => ChangeErgo(_ => value);

    private void ChangeErgo(Func<long, long> change) => Enqueue(() =>
    {
        var a = ErgoAddress();
        if (a == 0) { Message?.Invoke("Load a save first."); return; }
        var v = (int)Math.Clamp(change(_ue!.R<int>(a)), 0, 999_999_999);
        _ue.W(a, v);
        Message?.Invoke(RedrawErgo(v) ? $"Ergo set to {v:N0}." : $"Ergo set to {v:N0}. The on-screen counter updates the next time ergo changes.");
    });

    /// <summary>Sets the player's HP (the HP box). Works with No Damage on: the cheat switch is lifted for the write
    /// and the worker freezes HP at the new value again on its next step.</summary>
    public void SetPlayerHp(int value) => Enqueue(() =>
    {
        var e = StatEntry(_player, Stat.Hp);
        var max = StatValue(_player, Stat.HpMax);
        if (e == 0 || max <= 0) { Message?.Invoke("Load a save first."); return; }
        var v = Math.Clamp(value, 1, max);
        var ue = _ue!;
        if (ue.R<byte>(e + Offsets.StatData_AppliedCheat) != 0)
        {
            ue.W(e + Offsets.StatData_AppliedCheat, (byte)0);
            ue.W(e + Offsets.StatData_ValueForCheat, v);
        }
        // The HP bar only follows the game's own heal (a written value or a delegate broadcast doesn't move it), so
        // set HP to one below the target and heal 1 through ULStatComponent::RecoveryStat.
        var gt = Gt();
        var comp = ue.P(_player + Offsets.Character_StatComponent);
        var fn = gt?.Function("LStatComponent", "RecoveryStat") ?? 0;
        if (gt is not null && fn != 0 && comp != 0 && v >= 2)
        {
            ue.W(e + Offsets.StatData_Value, v - 1);
            gt.Call(comp, fn, (b, p) => { b[p("StatType").Offset] = (byte)Stat.Hp; BitConverter.TryWriteBytes(b.AsSpan(p("Amount").Offset), 1); });
        }
        if (ue.R<int>(e + Offsets.StatData_Value) != v) ue.W(e + Offsets.StatData_Value, v); // e.g. if a negative amount was ignored
        RedrawHpBar(_player);
        _redrawHpAt = DateTime.UtcNow.AddMilliseconds(400);
        Message?.Invoke(v == value ? $"HP set to {v}." : $"HP set to {v} (max {max}).");
    });

    /// <summary>
    /// Sets a level-up stat. First through the game: the level-up screen tells the player about each change by
    /// broadcasting ULEventDispatcherSystem::UIChangeFirstStat(stat, change). If the stat didn't move, the values are
    /// written directly (the level, the character's list and the save's list). The level follows the change.
    /// </summary>
    public void SetFirstStat(FirstStat stat, int value) => Enqueue(() =>
    {
        var e = FirstStatEntry(stat);
        var save = SaveAddress();
        if (e == 0 || save == 0) { Message?.Invoke("Load a save first."); return; }
        var ue = _ue!;
        var cur = FirstStatValue(stat);
        if (cur <= 0) { Message?.Invoke($"{stat}: couldn't read the current value."); return; }
        // The game can't take a stat below its starting class value (CharacterStat would go negative); JeanSansTerre hit
        // this lowering Capacity (1.0.50).
        var floor = Math.Max(1, ue.R<int>(e + 4));
        var asked = value;
        value = Math.Clamp(value, floor, 99);
        var delta = value - cur;
        if (delta == 0) { if (asked < floor) Message?.Invoke($"{stat} can't go below {floor}, your starting class value."); return; }
        var oldCharacter = ue.R<int>(e + Offsets.FirstStat_Character);
        var saved = SavedFirstStat(stat);
        var oldSaved = saved == 0 ? 0 : ue.R<int>(saved);
        var level = ue.R<int>(save + Offsets.SaveGame_Level);

        // Write the stat straight into the character's list (and the save's), then let the level-up screen's
        // confirm (ALStatRoomPCCharacter::UIConfirmCharacterStat) recompute everything from it: JeanSansTerre's
        // ToolsOfP-stats.txt (1.0.56) showed the confirm recomputes HP max etc. from the list, while its "change"
        // step refuses outside the screen. Lowering works the same way.
        ue.W(e + Offsets.FirstStat_Character, oldCharacter + delta);
        ue.W(e + Offsets.FirstStat_Total, ue.R<int>(e + Offsets.FirstStat_Total) + delta);
        if (saved != 0 && oldSaved > 0) ue.W(saved, oldSaved + delta); // the save keeps either the full value or the points put in
        ue.W(save + Offsets.SaveGame_Level, Math.Max(1, level + delta));
        var recomputed = Gt() is { } gt && RecomputeStats(gt);
        var note = asked < floor ? $" (it can't go below {floor}, your starting class value)" : "";
        Message?.Invoke(recomputed ? $"{stat} set to {value}{note}."
            : _statRoomMissing ? $"{stat} set to {value}{note}. For defence, attack and the rest to follow, open the game's level-up screen at a Stargazer once, then set it again."
            : $"{stat} set to {value}{note}, but the other stats couldn't be recomputed.");
    });

    /// <summary>
    /// Recomputes the secondary stats from the level-up stats: the level-up screen's confirm on its preview character,
    /// with its copy brought up to date and nothing pending. Returns false if the preview character doesn't exist yet.
    /// </summary>
    private bool RecomputeStats(GameThread gt)
    {
        var ue = _ue!;
        var room = ue.FindInstances("LStatRoomPCCharacter").FirstOrDefault();
        _statRoomMissing = room == 0;
        var confirm = gt.Function("LStatRoomPCCharacter", "UIConfirmCharacterStat");
        if (room == 0 || confirm == 0) return false;
        SyncStatRoom(room);
        var ergoAt = ErgoAddress();
        var ergo = ergoAt == 0 ? 0 : ue.R<int>(ergoAt);
        var log = new System.Text.StringBuilder();
        StatLog(log, "before confirm", room);
        var ok = gt.Call(room, confirm) is not null;
        StatLog(log, "after confirm", room);
        if (ergoAt != 0 && ue.R<int>(ergoAt) != ergo) { ue.W(ergoAt, ergo); RedrawErgo(ergo); }
        try { File.WriteAllText(ToolsOfP.Diag.File("ToolsOfP-stats.txt"), log.ToString()); } catch { }
        return ok;
    }

    private bool _statRoomMissing;

    /// <summary>For ToolsOfP-stats.txt: the player's stats, the preview character's copy and its pending raises.</summary>
    private void StatLog(System.Text.StringBuilder sb, string when, ulong room)
    {
        var ue = _ue!;
        string List(ulong at, int stride, int fields)
        {
            var data = ue.P(at); var n = ue.R<int>(at + 8);
            var parts = new List<string>();
            for (var i = 0; data != 0 && i < Math.Min(n, 16); i++)
            {
                var e = data + (ulong)(i * stride);
                parts.Add(ue.R<byte>(e) + ":" + string.Join("/", Enumerable.Range(1, fields).Select(f => ue.R<int>(e + (ulong)(f * 4)))));
            }
            return $"[{n}] " + string.Join(" ", parts);
        }
        sb.AppendLine($"{when}: level {ue.R<int>(SaveAddress() + Offsets.SaveGame_Level)}, ergo {ue.R<int>(ErgoAddress())}");
        sb.AppendLine("  player " + List(_player + Offsets.PC_FirstStatDataList, Offsets.FirstStat_Size, 5));
        sb.AppendLine("  room   " + List(room + 0xEF8, Offsets.FirstStat_Size, 5));
        sb.AppendLine("  raise  " + List(room + 0xF08, 8, 1));
        sb.AppendLine("  HP max " + StatValue(_player, Stat.HpMax));
    }

    /// <summary>Copies the player's stats into the preview character's SimulateFirstStatDataList (+0xEF8) and
    /// empties its pending raises (WillRaiseFirstStatCounts, +0xF08).</summary>
    private void SyncStatRoom(ulong room)
    {
        var ue = _ue!;
        var src = ue.P(_player + Offsets.PC_FirstStatDataList);
        var srcCount = ue.R<int>(_player + Offsets.PC_FirstStatDataList + 8);
        var dst = ue.P(room + 0xEF8);
        var dstCount = ue.R<int>(room + 0xEF8 + 8);
        var entry = new byte[Offsets.FirstStat_Size];
        for (var i = 0; src != 0 && i < Math.Min(srcCount, 16); i++)
        {
            if (!_memory!.Read(src + (ulong)(i * Offsets.FirstStat_Size), entry)) continue;
            for (var j = 0; dst != 0 && j < Math.Min(dstCount, 16); j++)
            {
                var d = dst + (ulong)(j * Offsets.FirstStat_Size);
                if (ue.R<byte>(d) == entry[0]) { _memory.Write(d, entry); break; }
            }
        }
        ue.W(room + 0xF08 + 8, 0);
    }

    private bool _levelUpDumped;

    /// <summary>
    /// Writes ToolsOfP-levelup.txt once: the bytecode of the game's level-up screen (UIW_CharacterUpgrade_C), to see
    /// what its "Upgrade" button calls so the secondary stats (HP, stamina, attack...) follow a stat change. The
    /// class only exists once the level-up screen has been opened in this game session.
    /// </summary>
    private void DumpLevelUpScript()
    {
        if (_levelUpDumped) return;
        var ue = _ue!;
        var cls = ue.Objects().FirstOrDefault(o => ue.ObjName(o) == "UIW_CharacterUpgrade_C" && ue.ObjName(ue.ClassOf(o)).EndsWith("GeneratedClass"));
        if (cls == 0) { Message?.Invoke("To help fix the secondary stats: open the game's level-up screen once (at a Stargazer), close it, then change a stat again."); return; }
        var fns = new List<ulong>();
        for (var f = ue.P(cls + 0x48); f != 0 && fns.Count < 200; f = ue.P(f + 0x28))
            if (ue.ObjName(ue.ClassOf(f)) == "Function") fns.Add(f);
        var file = WriteScriptReport(fns, "ToolsOfP-levelup.txt", 300, 1);
        _levelUpDumped = file is not null;
        if (file is not null) Message?.Invoke($"Wrote {file} next to the tool. Please send it so the secondary stats can follow.");
    }

    /// <summary>Repairs (full durability) or breaks (0) the weapon in your hands, through ULWeaponItem's own functions.</summary>
    public void RepairWeapon(bool repair) => Enqueue(() =>
    {
        if (_player == 0) { Message?.Invoke(DateTime.UtcNow < _pauseUntil ? "Still loading from the last warp: try again in a few seconds." : "Load a save first."); return; }
        if (!repair && InfiniteDurability) { Message?.Invoke("Turn Infinite Durability off to break your weapon."); return; }
        var gt = Gt();
        if (gt is null) { Message?.Invoke("Weapons: " + _gameThreadInfo); return; }
        var ue = _ue!;
        var onHand = gt.Function("LWeaponItem", "IsOnHand");
        var fn = repair ? gt.Function("LWeaponItem", "RestoreSharpness") : gt.Function("LWeaponItem", "SetSharpnessPoint");
        var ret = onHand == 0 ? null : gt.Parameters(onHand).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        if (fn == 0 || ret is null) { Message?.Invoke("Weapons: the game's durability functions weren't found."); return; }
        var done = 0;
        foreach (var w in ue.FindInstances("LWeaponItem"))
        {
            var r = gt.Call(w, onHand);
            if (r is null || r[ret.Offset] == 0) continue;
            var before = ue.R<int>(w + Offsets.WeaponItem_SharpnessPoint);
            if (before > 0 && before <= 100_000 && (!_weaponFull.TryGetValue(w, out var known) || before > known)) _weaponFull[w] = before;
            if (repair)
            {
                // As the grinder does (IsGrinding): a plain restore no longer worked once a broken weapon had hit
                // something (JeanSansTerre, 1.0.34).
                gt.Call(w, fn, (b, p) => { BitConverter.TryWriteBytes(b.AsSpan(p("InPoint").Offset), 1_000_000); b[p("IsGrinding").Offset] = 1; });
                var now2 = ue.R<int>(w + Offsets.WeaponItem_SharpnessPoint);
                if (now2 > 100_000) ue.W(w + Offsets.WeaponItem_SharpnessPoint, _weaponFull.GetValueOrDefault(w, before)); // the game didn't cap it
                else if (_weaponFull.TryGetValue(w, out var full) && now2 < full) ue.W(w + Offsets.WeaponItem_SharpnessPoint, full); // last resort
            }
            else
                gt.Call(w, fn, (b, p) => { BitConverter.TryWriteBytes(b.AsSpan(p("InSharpnessPoint").Offset), 0); b[p("IsGrinding").Offset] = 0; });
            var after = ue.R<int>(w + Offsets.WeaponItem_SharpnessPoint);
            if (_durabilityHeld.ContainsKey(w)) _durabilityHeld[w] = after;
            done++;
        }
        if (repair && done > 0)
        {
            // The game's own full restore (resting at a Stargazer), which also resets what still made the next hit
            // bounce off (JeanSansTerre, 1.0.41).
            var restore = gt.Function("LItemSystem", "RestoreWeaponSharpnessMax");
            var items = ue.FindInstances("LItemSystem").FirstOrDefault();
            if (restore != 0 && items != 0) gt.Call(items, restore);
            RebuildWeapons(gt);
        }
        Message?.Invoke(done == 0 ? "No weapon in your hands." : repair ? "Weapon repaired." : "Weapon broken.");
    });

    /// <summary>After a repair: puts a broken blade back together (ALWeapon::JoinHandleAndBlade(false)) and tells the
    /// HUD the new durability (OnUpdateWeaponSharpness), which otherwise only updated on the next hit (JeanSansTerre, 1.0.38).</summary>
    private void RebuildWeapons(GameThread gt)
    {
        var ue = _ue!;
        var hasBroken = gt.Function("LWeapon", "HasBroken");
        var join = gt.Function("LWeapon", "JoinHandleAndBlade");
        var ret = hasBroken == 0 ? null : gt.Parameters(hasBroken).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        if (join != 0 && ret is not null)
            foreach (var w in ue.FindInstances("LWeapon").Where(w => ue.P(w + 0xA0) == _player || ue.P(w + 0xD8) == _player)) // AActor Owner / Instigator
            {
                var r = gt.Call(w, hasBroken);
                if (r is not null && r[ret.Offset] != 0) gt.Call(w, join, (b, p) => b[p("bBrokenBladeBuild").Offset] = 0);
            }

        var bc = Broadcast();
        var dispatcher = ue.FindInstances("LEventDispatcherSystem").FirstOrDefault();
        if (bc == 0 || dispatcher == 0) return;
        foreach (var item in _weaponFull)
        {
            var cur = ue.R<int>(item.Key + Offsets.WeaponItem_SharpnessPoint);
            var p = new byte[12];
            BitConverter.TryWriteBytes(p.AsSpan(0), cur);
            BitConverter.TryWriteBytes(p.AsSpan(4), Math.Max(cur, item.Value));
            p[8] = 1; // IsGrinding
            gt.RawCall(bc, dispatcher + 0x1F8, p, rdxIsParams: true, owner: dispatcher); // ULEventDispatcherSystem::OnUpdateWeaponSharpness
        }

        // Buffs that switch on below a durability threshold (the broken-weapon penalty) re-check right away.
        var check = gt.Function("LSpecialBuff_Abnormal_By_Sharpness_Condition", "CheckSharpness");
        if (check == 0 || _weaponFull.Count == 0) return;
        var (curNow, maxNow) = _weaponFull.Select(i => (ue.R<int>(i.Key + Offsets.WeaponItem_SharpnessPoint), i.Value)).Max();
        foreach (var buff in ue.FindInstances("LSpecialBuff_Abnormal_By_Sharpness_Condition"))
            gt.Call(buff, check, (b, p) =>
            {
                BitConverter.TryWriteBytes(b.AsSpan(p("CurrentSharpness").Offset), curNow);
                BitConverter.TryWriteBytes(b.AsSpan(p("MaxSharpness").Offset), Math.Max(curNow, maxNow));
                b[p("IsGrinding").Offset] = 1;
            });
    }

    public void SetPlayerHpPercent(int percent) => Enqueue(() =>
    {
        var a = StatAddress(_player, Stat.Hp);
        var max = StatValue(_player, Stat.HpMax);
        if (a == 0 || max <= 0) { Message?.Invoke("Load a save first."); return; }
        _ue!.W(a, Math.Max(1, max * percent / 100));
        Message?.Invoke($"HP set to {percent}%.");
    });

    public void SetBossHpPercent(int percent) => Enqueue(() =>
    {
        if (_bosses.Count == 0) { Message?.Invoke("No boss found nearby."); return; }
        foreach (var b in _bosses)
        {
            var a = StatAddress(b, Stat.Hp);
            var max = StatValue(b, Stat.HpMax);
            if (a != 0 && max > 0) _ue!.W(a, Math.Max(percent == 0 ? 0 : 1, max * percent / 100));
        }
        Message?.Invoke(percent == 0 ? "Boss HP set to 0 (it dies on its next hit)." : $"Boss HP set to {percent}%.");
    });

    /// <summary>Turns every cheat off in the game, then stops the worker.</summary>
    public void Dispose()
    {
        RepeatBossAttack = HoldBossPhase = BossesCantDie = NoDamage = BossesNoDamage = NoDeath = false;
        InfiniteStamina = InfiniteFable = InfiniteLegion = InfiniteDurability = InfiniteItems = InfinitePoise = OneShotKill = NoAilments = false;
        AllNoDamage = AllNoDeath = DisableAi = NoRoll = NoClip = GameSpeedOn = CharacterSpeedOn = false;
        HideNothing();
        ResetCamera(); // unfreezes the game and gives it its camera back
        Thread.Sleep(300); // the worker removes No Damage / No Death on its next steps
        _cts.Cancel();
        _thread.Join(1000);
        Detach();
    }
}
