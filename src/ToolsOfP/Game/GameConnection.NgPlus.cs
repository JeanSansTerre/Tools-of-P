using System.IO;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>
/// The NG+ level (Cheats tab) and, in test builds, the game's scaling table (ToolsOfP-ngplus.txt).
///
/// The save's NewGamePlus_Round is 1 on a first playthrough, 2 in NG+1 ... 8 in NG+7. When an enemy is created, the game
/// takes the row of UNewGamePlusInfoAsset with the highest round up to the save's (exe+0x1DBB750, read from
/// ULGameDataSystem+0xA0, the player's save object). The table ends at 8, so NG+7 is the hardest: later ones reuse it.
///
/// Tables (ProjectPContentInfo.hpp): UNewGamePlusInfoAsset (DB +0x78) _NGPContentChange_array +0x88, one row per round
/// and enemy group (_NGP_Detail_index) with multipliers in 1/10000. UNPCInfoAsset (DB +0x78): _NpcGaugeGrowthInfo_array
/// +0xE8 and _NpcStatInfo_array +0x148 (base stats).
/// </summary>
public sealed partial class GameConnection
{
    private const int NgpRow = 0xF0, GrowthRow = 0x80, NpcStatRow = 0x1B0;
    private const int NpcInfo_NgpGroup = 0x02B4;             // FNPCInfo::_NGP_Detail_index
    private const int SaveGame_NgpRound = 0x60 + 0x1C;       // FLCharacterSaveData::NewGamePlus_Round

    private const int SaveGame_DefaultStat = 0x60 + 0x4C;    // FLCharacterSaveData::DefaultStatCodeName (the combat style)

    /// <summary>NewGamePlus_Round in NG+7, the last one that makes enemies stronger.</summary>
    public const int NgPlus7Round = 8;

    /// <summary>
    /// Puts every new game at NG+7 (JeanSansTerre). Only a character that this toggle saw picking its first weapon: a save that
    /// already has one stays as it is, however young. Not before the pick, because the table where a new character picks
    /// its combat style and weapon isn't offered in NG+ (Fextralife wiki, unchecked).
    /// </summary>
    public bool NgPlus7OnNewGames { get => _ngPlus7; set => _ngPlus7 = value; }
    private volatile bool _ngPlus7;

    private DateTime _nextNgCheck, _noWeaponSince, _pickedAt;
    private ulong _noWeaponPlayer; // the character seen without a weapon; a load makes another one
    private bool _awaitingPick;

    private void StepNgPlus7(DateTime now)
    {
        if (now < _nextNgCheck) return;
        _nextNgCheck = now.AddMilliseconds(500);
        if (_noWeaponPlayer != 0 && _noWeaponPlayer != _player) { _noWeaponPlayer = 0; _awaitingPick = false; }
        if (NewGamePlayTime() is not { } time || CarriedWeapons(out _) is not (var weapons and >= 0)) return;

        if (weapons == 0)
        {
            // Twice in a row: the inventory of an existing save could be empty for a moment while it loads. NewGamePlayTime
            // already waits 3 s after a load. No longer than that: JeanSansTerre picked 4.5 s after the first check (1.0.228).
            if (_noWeaponPlayer == 0) { _noWeaponPlayer = _player; _noWeaponSince = now; }
            _awaitingPick = now - _noWeaponSince >= TimeSpan.FromMilliseconds(400);
            _pickedAt = default;
            return;
        }
        if (!_awaitingPick)
        {
            if (_noWeaponPlayer != 0) LogNewGame("NG+7: seen without a weapon too briefly", time);
            _noWeaponPlayer = 0;
            return;
        }
        if (_pickedAt == default) _pickedAt = now;
        if (now - _pickedAt < TimeSpan.FromSeconds(2)) return; // let the game finish the pick
        _awaitingPick = false;
        _noWeaponPlayer = 0;
        if (!_ngPlus7) { LogNewGame("NG+7: off at the pick", time); return; }

        var ue = _ue!;
        var save = SaveAddress();
        var old = ue.R<int>(save + SaveGame_NgpRound);
        if (old != 1 || !Alive(_player)) { LogNewGame($"NG+7 not set: round {old}", time); return; }
        if (!ue.W(save + SaveGame_NgpRound, NgPlus7Round)) { Message?.Invoke("New game: NG+7 couldn't be set."); return; }
        ToolUsed(RunCheat.NgPlus);
        LogNewGame($"NG+7 set, style {ue.FNameAt(save + SaveGame_DefaultStat)}", time);
        Message?.Invoke("New game: NG+7 set. Enemies already here keep their strength until you rest at a Stargazer.");
    }

    /// <summary>FLCharacterSaveData::CharacterName, to tell saves apart.</summary>
    private string SaveCharacter(ulong save) => save == 0 ? "" : ReadFString(_ue!.P(save + 0x60), _ue.R<int>(save + 0x68));

    public static string NgName(int round) => round <= 1 ? "NG" : $"NG+{round - 1}";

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
}
