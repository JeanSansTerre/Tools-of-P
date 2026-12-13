using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using ToolsOfP.Memory;

namespace ToolsOfP.Game;

public sealed record BossSnapshot(ulong Address, string Name, int Hp, int HpMax);

public sealed record GameSnapshot(
    bool Attached, string Status, string Detail,
    bool InGame, int Hp, int HpMax, int Stamina, int StaminaMax, int Ergo,
    IReadOnlyList<BossSnapshot> Bosses);

/// <summary>
/// Finds Lies of P from any PC store (every build's exe is named LOP-&lt;platform&gt;-Shipping), attaches,
/// and runs one worker thread that reads the game, keeps the cheats applied and runs queued commands.
/// All game memory access happens on that thread; the UI only reads <see cref="Snapshot"/> and queues commands.
/// </summary>
public sealed class GameConnection : IDisposable
{
    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;

    private ProcessMemory? _memory;
    private Unreal? _ue;
    private ulong _player;
    private List<ulong> _bosses = new();
    private DateTime _nextPlayerSearch, _nextBossSearch, _nextSnapshot;
    private string _status = "Looking for Lies of P...", _detail = "";

    public volatile GameSnapshot Snapshot = new(false, "Looking for Lies of P...", "", false, 0, 0, 0, 0, 0, Array.Empty<BossSnapshot>());

    // Cheats (set from the UI, applied by the worker every few ms)
    public volatile bool GodMode;           // keep the player's HP at max
    public volatile bool BossesCantDie;     // refill a boss to full when it drops below the threshold
    public volatile int BossRefillPercent = 10;

    public volatile int ProcessId;          // 0 when not attached

    public event Action<string>? Message;   // short result text for the status line

    public GameConnection()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Game worker" };
        _thread.Start();
    }

    public void Enqueue(Action command) => _commands.Enqueue(command);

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
        _status = $"Attached: {game.ProcessName}.exe ({store})";
        _detail = $"{file}\nVersion {ver.FileVersion}, {new FileInfo(file).Length:N0} bytes\n" +
                  $"GUObjectArray base+0x{ue.ObjectArray - ue.ModuleBase:X} ({ue.NumObjects:N0} objects), FNamePool base+0x{ue.NamePool - ue.ModuleBase:X}";
        return true;
    }

    private void Detach()
    {
        _memory?.Dispose();
        _memory = null;
        _ue = null;
        ProcessId = 0;
        _player = 0;
        _bosses = new();
    }

    // ---------- Worker step ----------

    private void Step()
    {
        var ue = _ue!;
        var now = DateTime.UtcNow;

        if (_player == 0 || !ue.IsA(ue.ClassOf(_player), Offsets.PlayerClass))
        {
            _player = 0;
            if (now >= _nextPlayerSearch)
            {
                _nextPlayerSearch = now.AddSeconds(2);
                _player = ue.FindInstances(Offsets.PlayerClass).FirstOrDefault();
            }
        }
        if (_player != 0 && now >= _nextBossSearch)
        {
            _nextBossSearch = now.AddSeconds(3);
            _bosses = ue.FindInstances(Offsets.NpcClass).Where(n => Grade(n) == NpcGrade.Boss).ToList();
        }

        while (_commands.TryDequeue(out var cmd))
        {
            try { cmd(); }
            catch (Exception ex) { Message?.Invoke("Failed: " + ex.Message); }
        }

        if (_player != 0)
        {
            if (GodMode)
            {
                var (hp, max) = (StatAddress(_player, Stat.Hp), StatValue(_player, Stat.HpMax));
                if (hp != 0 && max > 0 && ue.R<int>(hp) < max) ue.W(hp, max);
            }
            if (BossesCantDie)
            {
                foreach (var b in _bosses)
                {
                    var hp = StatAddress(b, Stat.Hp);
                    var max = StatValue(b, Stat.HpMax);
                    var cur = ue.R<int>(hp);
                    if (hp != 0 && max > 0 && cur > 0 && cur * 100 < max * BossRefillPercent) ue.W(hp, max);
                }
            }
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
            Snapshot = new GameSnapshot(ue is not null, _status, _detail, false, 0, 0, 0, 0, 0, Array.Empty<BossSnapshot>());
            return;
        }
        var bosses = _bosses
            .Select(b => new BossSnapshot(b, BossName(b), StatValue(b, Stat.Hp), StatValue(b, Stat.HpMax)))
            .Where(b => b.HpMax > 0)
            .ToList();
        Snapshot = new GameSnapshot(true, _status, _detail, true,
            StatValue(_player, Stat.Hp), StatValue(_player, Stat.HpMax),
            StatValue(_player, Stat.Stamina), StatValue(_player, Stat.StaminaMax),
            ue.R<int>(ErgoAddress()), bosses);
    }

    // ---------- Game data helpers (worker thread only) ----------

    /// <summary>Address of a stat entry's Value in a character's stat table, or 0.</summary>
    private ulong StatAddress(ulong character, Stat stat) => StatEntry(character, stat) is var e and not 0 ? e + Offsets.StatData_Value : 0;

    private ulong StatEntry(ulong character, Stat stat)
    {
        var ue = _ue!;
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

    private ulong ErgoAddress() => _ue!.P(_player + Offsets.PC_PlayingGameData) is var s and not 0 ? s + Offsets.SaveGame_Ergo : 0;

    private NpcGrade Grade(ulong npc) => _ue!.P(npc + Offsets.Npc_NPCInfo) is var info and not 0 ? (NpcGrade)_ue.R<byte>(info + Offsets.NpcInfo_Grade) : NpcGrade.None;

    private string BossName(ulong npc) => _ue!.P(npc + Offsets.Npc_NPCInfo) is var info and not 0 ? _ue.FNameAt(info + Offsets.NpcInfo_CodeName) : _ue.ObjName(npc);

    // ---------- Commands (queue with Enqueue) ----------

    public void AddErgo(int amount) => Enqueue(() =>
    {
        var a = ErgoAddress();
        if (a == 0) { Message?.Invoke("Load a save first."); return; }
        var v = (int)Math.Clamp((long)_ue!.R<int>(a) + amount, 0, 999_999_999);
        _ue.W(a, v);
        Message?.Invoke($"Ergo set to {v:N0}. The on-screen counter updates the next time ergo changes.");
    });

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

    /// <summary>Experiment: turns on the game's own per-stat cheat override for the player's HP.</summary>
    public void SetCheatFlagOnHp(bool on) => Enqueue(() =>
    {
        var e = StatEntry(_player, Stat.Hp);
        var max = StatValue(_player, Stat.HpMax);
        if (e == 0) { Message?.Invoke("Load a save first."); return; }
        _ue!.W(e + Offsets.StatData_ValueForCheat, on ? max : 0);
        _ue.W(e + Offsets.StatData_AppliedCheat, (byte)(on ? 1 : 0));
        Message?.Invoke(on ? "Game cheat flag on HP: ON. Take a hit and tell me what happens." : "Game cheat flag on HP: off.");
    });

    public void Dispose()
    {
        _cts.Cancel();
        _thread.Join(1000);
        Detach();
    }
}
