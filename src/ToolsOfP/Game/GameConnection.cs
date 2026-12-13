using System.Diagnostics;
using System.IO;
using ToolsOfP.Memory;

namespace ToolsOfP.Game;

public sealed record PlayerSnapshot(int Hp, int HpMax, int Stamina, int StaminaMax, int Ergo);

/// <summary>
/// Finds Lies of P from any PC store (every build's exe is named LOP-&lt;platform&gt;-Shipping),
/// attaches to it and reads the player. Read-only for now.
/// </summary>
public sealed class GameConnection : IDisposable
{
    private ProcessMemory? _memory;
    private Unreal? _ue;
    private ulong _player;
    private DateTime _nextPlayerSearch;

    public bool IsAttached => _memory is not null && !_memory.HasExited && _ue is not null;
    public string Status { get; private set; } = "Looking for Lies of P...";
    public string Detail { get; private set; } = "";

    public static Process? FindGame() =>
        Process.GetProcesses().FirstOrDefault(p =>
            p.ProcessName.StartsWith("LOP-", StringComparison.OrdinalIgnoreCase) &&
            p.ProcessName.EndsWith("-Shipping", StringComparison.OrdinalIgnoreCase));

    /// <summary>Call from a background thread. Returns true once attached.</summary>
    public bool TryAttach(CancellationToken ct)
    {
        if (IsAttached) return true;
        Detach();

        var game = FindGame();
        if (game is null) { Status = "Looking for Lies of P..."; Detail = ""; return false; }

        _memory = ProcessMemory.Open(game);
        if (_memory is null) { Status = "Found the game but can't open it. Run the tool as administrator."; return false; }

        var module = game.MainModule!;
        var file = module.FileName ?? "";
        var ver = FileVersionInfo.GetVersionInfo(file);
        var store = game.ProcessName.Contains("WinGDK", StringComparison.OrdinalIgnoreCase) ? "Game Pass / Microsoft Store"
                  : game.ProcessName.Contains("Win64", StringComparison.OrdinalIgnoreCase) ? "Steam or other Win64 build"
                  : game.ProcessName;
        Status = "Game found, reading the engine...";

        var ue = new Unreal(_memory, (ulong)module.BaseAddress, (ulong)module.ModuleMemorySize, ct);
        if (!ue.IsValid)
        {
            Status = "Game found, but the engine data wasn't recognised. Please report this.";
            Detail = ue.CandidateInfo;
            _memory.Dispose(); _memory = null;
            return false;
        }
        _ue = ue;
        Status = $"Attached: {game.ProcessName}.exe ({store})";
        Detail = $"{file}\nVersion {ver.FileVersion}, {new FileInfo(file).Length:N0} bytes\n" +
                 $"GUObjectArray base+0x{ue.ObjectArray - ue.ModuleBase:X} ({ue.NumObjects:N0} objects), FNamePool base+0x{ue.NamePool - ue.ModuleBase:X}";
        return true;
    }

    /// <summary>Reads the player, or null when not in game (menus, loading).</summary>
    public PlayerSnapshot? ReadPlayer()
    {
        if (!IsAttached) return null;
        var ue = _ue!;

        if (_player == 0 || !ue.IsA(ue.ClassOf(_player), Offsets.PlayerClass))
        {
            _player = 0;
            if (DateTime.UtcNow < _nextPlayerSearch) return null;
            _nextPlayerSearch = DateTime.UtcNow.AddSeconds(2);
            _player = ue.FindInstances(Offsets.PlayerClass).FirstOrDefault();
            if (_player == 0) return null;
        }

        var stats = new Dictionary<byte, int>();
        var list = ue.P(ue.P(_player + Offsets.Character_StatComponent) + Offsets.StatComponent_StatDataList);
        var data = ue.P(list + Offsets.StatList_StatList);
        var count = ue.R<int>(list + Offsets.StatList_StatList + 8);
        for (var i = 0; data != 0 && i < Math.Min(count, 512); i++)
        {
            var e = data + (ulong)(i * Offsets.StatData_Size);
            stats[ue.R<byte>(e + Offsets.StatData_Type)] = ue.R<int>(e + Offsets.StatData_Value);
        }
        int Get(Stat s) => stats.TryGetValue((byte)s, out var v) ? v : -1;

        var ergo = ue.R<int>(ue.P(_player + Offsets.PC_PlayingGameData) + Offsets.SaveGame_Ergo);
        return new PlayerSnapshot(Get(Stat.Hp), Get(Stat.HpMax), Get(Stat.Stamina), Get(Stat.StaminaMax), ergo);
    }

    public void Detach()
    {
        _memory?.Dispose();
        _memory = null;
        _ue = null;
        _player = 0;
    }

    public void Dispose() => Detach();
}
