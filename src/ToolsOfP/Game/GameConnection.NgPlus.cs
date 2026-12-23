using System.IO;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>
/// Test builds: writes the game's own NG+ scaling table to ToolsOfP-ngplus.txt, to learn at which NG+ enemies stop
/// getting stronger. Reads only. The tables (ProjectPContentInfo.hpp):
/// UNewGamePlusInfoAsset (DB +0x78) _NGPContentChange_array +0x88: one row per NG+ round and enemy group
/// (_NGP_Detail_index), with a multiplier per stat. UNPCInfoAsset (DB +0x78): _NpcGaugeGrowthInfo_array +0xE8 (gauges
/// growing during a fight, per round) and _NpcStatInfo_array +0x148 (base stats, with the enemy's group).
/// Enemies in the world are listed next to their base HP, to check that the multipliers are used as expected.
/// </summary>
public sealed partial class GameConnection
{
    private const int NgpRow = 0xF0, GrowthRow = 0x80, NpcStatRow = 0x1B0;
    private const int NpcInfo_NgpGroup = 0x02B4;             // FNPCInfo::_NGP_Detail_index
    private const int SaveGame_NgpRound = 0x60 + 0x1C;       // FLCharacterSaveData::NewGamePlus_Round

    private static readonly string[] NgpFields =
    {
        "exp", "health", "physical", "fire", "electric", "acid", "fire_resist", "electric_resist", "acid_resist", "curse_resist",
        "contamination_resist", "impact_resist", "break_resist", "frozen_resist", "buildup_attack", "abnormal_penalty", "buildup_recover",
        "tough", "tough_restore", "groggy", "groggy_restore", "groggy_time_min", "groggy_time_max", "groggy_enable_time",
        "groggy_enable_reset", "destruction", "regain_gain", "regain_heal", "regain_max", "guard_sharpness", "durability",
        "guard_stamina", "max_stamina", "restore_stamina", "fire_dot_reduce", "electric_dot_reduce", "acid_dot_reduce",
        "etc_dot_reduce", "slash_reduce", "strike_reduce", "pierce_reduce", "fire_reduce", "electric_reduce", "acid_reduce",
        "skill_use_add", "parts_hp",
    };

    private Unreal? _ngpTablesFor;
    private DateTime _nextNgp;
    private readonly StringBuilder _ngpLog = new();
    private readonly HashSet<string> _ngpSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Hp, int Physical, int Group)> _ngpBase = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Worker thread, in game: the tables once per game, then each kind of enemy once per NG+ round.</summary>
    private void LogNgPlus(DateTime now)
    {
        if (!Diag.Enabled || now < _nextNgp || _ue is not { } ue || _player == 0) return;
        _nextNgp = now.AddSeconds(10);
        var before = _ngpLog.Length;
        if (!ReferenceEquals(_ngpTablesFor, ue))
        {
            _ngpLog.Clear();
            _ngpSeen.Clear();
            _ngpBase.Clear();
            before = 0;
            if (!LogNgpTables(ue)) { _ngpLog.Clear(); return; } // not loaded yet: try again
            _ngpTablesFor = ue;
            LogNgpCode();
        }

        var save = SaveAddress();
        var round = save == 0 ? -1 : ue.R<int>(save + SaveGame_NgpRound);
        foreach (var n in ue.FindInstances(Offsets.NpcClass))
        {
            if (!ue.IsLive(n) || ue.P(n + Offsets.Npc_NPCInfo) is not (var info and not 0)) continue;
            var code = NameOf(ue.R<ulong>(info + Offsets.NpcInfo_CodeName));
            var hp = ReadStats(n).GetValueOrDefault((byte)Stat.HpMax);
            if (hp <= 1 || !_ngpSeen.Add($"{round}/{code}")) continue;
            var b = _ngpBase.GetValueOrDefault(code);
            _ngpLog.AppendLine($"live\tround {round}\t{code}\tgroup {ue.R<int>(info + NpcInfo_NgpGroup)}\tmax HP {hp}\tbase HP {b.Hp}" +
                               (b.Hp > 0 ? $"\tx{(double)hp / b.Hp:0.####}" : ""));
        }
        if (_ngpLog.Length == before) return;
        try { File.WriteAllText(Diag.File("ToolsOfP-ngplus.txt"), _ngpLog.ToString()); } catch { }
    }

    private bool LogNgpTables(Unreal ue)
    {
        _ngpLog.AppendLine($"NG+ tables, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        var found = false;
        foreach (var asset in ue.FindInstances("NewGamePlusInfoAsset"))
        {
            var (data, count) = (ue.P(asset + 0x100), ue.R<int>(asset + 0x108));
            _ngpLog.AppendLine($"{ue.ObjName(asset)}: {count} rows");
            if (data == 0 || count is <= 0 or > 10_000) continue;
            found = true;
            _ngpLog.AppendLine("ngp\tcode\tround\tgroup\t" + string.Join('\t', NgpFields));
            for (var i = 0; i < count; i++)
            {
                var row = data + (ulong)(i * NgpRow);
                _ngpLog.AppendLine($"ngp\t{ue.FNameAt(row + 0x28)}\t{ue.R<int>(row + 0x30)}\t{ue.R<int>(row + 0x34)}\t" +
                                   string.Join('\t', NgpFields.Select((_, f) => ue.R<int>(row + 0x38 + (ulong)(f * 4)))));
            }
        }
        if (!found) return false;

        foreach (var asset in ue.FindInstances("NPCInfoAsset"))
        {
            var (growth, growths) = (ue.P(asset + 0x160), ue.R<int>(asset + 0x168));
            var (stats, statCount) = (ue.P(asset + 0x1C0), ue.R<int>(asset + 0x1C8));
            _ngpLog.AppendLine($"{ue.ObjName(asset)}: {growths} gauge growth rows, {statCount} stat rows");
            if (growth != 0 && growths is > 0 and <= 100_000)
            {
                _ngpLog.AppendLine("growth\tcode\tround\tfills\ttough\tgroggy\tfire\telectric\tacid (then the raw values)");
                for (var i = 0; i < growths; i++)
                {
                    var row = growth + (ulong)(i * GrowthRow);
                    _ngpLog.AppendLine($"growth\t{ue.FNameAt(row + 0x28)}\t" +
                                       string.Join('\t', Enumerable.Range(0, 20).Select(f => ue.R<int>(row + 0x30 + (ulong)(f * 4)))));
                }
            }
            if (stats == 0 || statCount is <= 0 or > 100_000) continue;
            _ngpLog.AppendLine("stat\tcode\thealth\tphysical\tgroup");
            for (var i = 0; i < statCount; i++)
            {
                var row = stats + (ulong)(i * NpcStatRow);
                var code = ue.FNameAt(row + 0x28);
                var b = (Hp: ue.R<int>(row + 0x30), Physical: ue.R<int>(row + 0x34), Group: ue.R<int>(row + 0x170));
                _ngpBase[code] = b;
                _ngpLog.AppendLine($"stat\t{code}\t{b.Hp}\t{b.Physical}\t{b.Group}");
            }
        }
        return true;
    }

    /// <summary>
    /// The table alone doesn't say what the game does past its last round, so the code that searches it is written down
    /// too: a loop over 0xF0-byte rows (add reg, 0F0h or imul by 0F0h) that reads the round (+0x30) and the group (+0x34).
    /// </summary>
    private void LogNgpCode()
    {
        try
        {
            var module = _memory!.Process.MainModule!;
            var start = (ulong)module.BaseAddress;
            var hits = 0;
            foreach (var region in _memory.EnumerateRegions(start, start + (ulong)module.ModuleMemorySize).Where(r => r.IsExecutable))
            {
                var code = new byte[region.Size];
                if (!_memory.Read(region.Start, code)) { _ngpLog.AppendLine($"code: {region.Start - start:X} not readable"); continue; }
                var last = -1;
                for (var i = 0x200; i + 0x300 < code.Length; i++)
                {
                    if (code[i] != 0xF0 || code[i + 1] != 0 || code[i + 2] != 0 || code[i + 3] != 0) continue;
                    var add = code[i - 2] == 0x81 && (code[i - 1] & 0xF8) == 0xC0 && (code[i - 3] & 0xF8) == 0x48;
                    var mul = code[i - 2] == 0x69 && code[i - 1] >= 0xC0;
                    if ((!add && !mul) || (last >= 0 && i - last < 0x200)) continue;
                    if (!Reads(code, i, 0x30) || !Reads(code, i, 0x34)) continue;
                    last = i;
                    if (++hits > 80) continue;
                    _ngpLog.AppendLine($"code\t{region.Start - start + (ulong)i:X}\t{Convert.ToHexString(code, i - 0x200, 0x500)}");
                }
            }
            _ngpLog.AppendLine($"code: {hits} places");
        }
        catch (Exception e) { _ngpLog.AppendLine("code: " + e.Message); }
    }

    /// <summary>Whether a mov or cmp with [reg + offset] is near a place in the code.</summary>
    private static bool Reads(byte[] code, int at, byte offset)
    {
        for (var i = at - 0x100; i < at + 0x100; i++)
            if (code[i] is 0x39 or 0x3B or 0x8B or 0x83 && (code[i + 1] & 0xC0) == 0x40 && (code[i + 1] & 7) != 4 && code[i + 2] == offset) return true;
        return false;
    }
}
