using System.IO;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>One labelled number on the boss overlay (a damage reduction or an ailment resistance).</summary>
public sealed record BossStatLine(string Label, int Value);

/// <summary>What the boss overlay shows for one boss.</summary>
public sealed record BossInfo(
    ulong Address, string Name, int Hp, int HpMax, int Phase, int Stagger, int StaggerMax,
    IReadOnlyList<BossStatLine> Reductions, IReadOnlyList<BossStatLine> Resists);

/// <summary>
/// Boss overlay data (Bosses tab). Everything is read from memory except the English name, which comes once per
/// boss from the game's own NPCInfoPtrFuncLibrary.GetLocalTextNameLocalize.
/// Phase: bosses change phase either with ALNPCCharacter::ChangePhase (their action group becomes
/// Phase_ActionGroupCodeName) or by swapping to another NPC (FNPCInfo::_swap_npc_code_name, e.g. a new body).
/// Both are counted; test builds log every change to ToolsOfP-bossinfo.txt so the guess can be checked.
/// </summary>
public sealed partial class GameConnection
{
    /// <summary>Set while the overlay is open: the worker then reads the extra boss data.</summary>
    public volatile bool BossInfoWanted;
    public volatile IReadOnlyList<BossInfo> BossInfos = Array.Empty<BossInfo>();

    // ALCharacter / ALNPCCharacter / FNPCInfo fields (ProjectP.hpp, ProjectPContentInfo.hpp)
    private const int Character_LastActionGroup = 0x0A48;  // ALCharacter::LastActionGroupTableCodeName (FName)
    private const int Npc_DefaultActionGroup = 0x132C;     // ALNPCCharacter::Default_ActionGroupCodeName (FName)
    private const int Npc_PhaseActionGroup = 0x1334;       // ALNPCCharacter::Phase_ActionGroupCodeName (FName)
    private const int NpcInfo_SwapNpc = 0x0238;            // FNPCInfo::_swap_npc_code_name (FName)
    private const int Actor_RootComponent = 0x00F0;        // AActor::RootComponent
    private const int Scene_RelativeLocation = 0x010C;     // USceneComponent::RelativeLocation (FVector)
    private const float BossRange = 6000;                  // 60 m: bosses further away are in another arena

    /// <summary>ELSecondStat damage reductions, in the order the overlay lists them.</summary>
    private static readonly (byte Stat, string Label)[] ReductionStats =
    {
        (10, "Slash"), (11, "Strike"), (12, "Pierce"), (19, "Fire"), (21, "Electric"), (20, "Acid"),
    };

    /// <summary>ELSecondStat ailment resistances, named as on the No Ailments list.</summary>
    private static readonly (byte Stat, string Label)[] BossResistStats =
    {
        (122, "Overheat"), (123, "Electric Shock"), (124, "Decay"), (125, "Corruption"),
        (126, "Disruption"), (137, "Break"), (136, "Shock"), (190, "Freeze"),
    };

    private const byte StatGroggy = 48, StatGroggyMax = 78; // E_GROGGY_POINT_CURRENT / _MAX: the stagger gauge

    private sealed class BossPhaseState
    {
        public int Base = 1;            // 2+ when this NPC replaced another one (swap)
        public ulong LastGroup;
        public int Phase = 1;
    }

    private readonly Dictionary<ulong, BossPhaseState> _bossPhase = new();
    private readonly Dictionary<string, int> _swapPhase = new(StringComparer.OrdinalIgnoreCase); // NPC code -> phase it starts at
    private readonly Dictionary<string, string> _bossNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _bossNameAsked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _bossStatsLogged = new(StringComparer.OrdinalIgnoreCase);
    private readonly StringBuilder _bossLog = new();

    private void ResetBossInfo()
    {
        _bossPhase.Clear();
        _swapPhase.Clear();
        BossInfos = Array.Empty<BossInfo>();
    }

    /// <summary>Worker thread, with each snapshot: fills <see cref="BossInfos"/> while the overlay is open.</summary>
    private void PublishBossInfo()
    {
        var ue = _ue;
        if (!BossInfoWanted || ue is null || _player == 0) { if (BossInfos.Count > 0) BossInfos = Array.Empty<BossInfo>(); return; }

        var me = Location(_player);
        var list = new List<(float Dist, BossInfo Info)>();
        foreach (var b in _bosses)
        {
            var stats = ReadStats(b);
            if (!stats.TryGetValue((byte)Stat.HpMax, out var hpMax) || hpMax <= 1) continue;
            var hp = stats.GetValueOrDefault((byte)Stat.Hp);
            if (hp <= 0) continue; // defeated
            var at = Location(b);
            var dist = me is { } p && at is { } q ? Distance(p, q) : 0f;
            if (dist > BossRange) continue;

            var info = ue.P(b + Offsets.Npc_NPCInfo);
            var code = info != 0 ? NameOf(ue.R<ulong>(info + Offsets.NpcInfo_CodeName)) : ue.ObjName(b);
            var phase = TrackPhase(b, info, code);
            LogBossStats(code, stats);
            if (!_bossNames.ContainsKey(code) && _bossNameAsked.Add(code) && info != 0)
            {
                var infoPtr = info;
                Enqueue(() => LookUpBossName(code, infoPtr));
            }

            list.Add((dist, new BossInfo(b, _bossNames.GetValueOrDefault(code) ?? code, hp, hpMax, phase,
                stats.GetValueOrDefault(StatGroggy), stats.GetValueOrDefault(StatGroggyMax),
                ReductionStats.Where(s => stats.ContainsKey(s.Stat)).Select(s => new BossStatLine(s.Label, stats[s.Stat])).ToList(),
                BossResistStats.Where(s => stats.ContainsKey(s.Stat)).Select(s => new BossStatLine(s.Label, stats[s.Stat])).ToList())));
        }
        BossInfos = list.OrderBy(x => x.Dist).Take(3).Select(x => x.Info).ToList();
    }

    /// <summary>The whole stat table of a character in one read: ELSecondStat -> Value.</summary>
    private Dictionary<byte, int> ReadStats(ulong character)
    {
        var ue = _ue!;
        var result = new Dictionary<byte, int>();
        var list = ue.P(ue.P(character + Offsets.Character_StatComponent) + Offsets.StatComponent_StatDataList);
        var data = ue.P(list + Offsets.StatList_StatList);
        var count = Math.Min(ue.R<int>(list + Offsets.StatList_StatList + 8), 512);
        if (data == 0 || count <= 0) return result;
        var buf = new byte[count * Offsets.StatData_Size];
        if (!_memory!.Read(data, buf)) return result;
        for (var i = 0; i < count; i++)
        {
            var o = i * Offsets.StatData_Size;
            result.TryAdd(buf[o + Offsets.StatData_Type], BitConverter.ToInt32(buf, o + Offsets.StatData_Value));
        }
        return result;
    }

    private int TrackPhase(ulong npc, ulong info, string code)
    {
        var ue = _ue!;
        if (!_bossPhase.TryGetValue(npc, out var st))
        {
            st = new BossPhaseState { Base = _swapPhase.GetValueOrDefault(code, 1) };
            _bossPhase[npc] = st;
            BossLog($"{code}: seen, starts at phase {st.Base}");
        }
        var group = ue.R<ulong>(npc + Character_LastActionGroup);
        var phaseGroup = ue.R<ulong>(npc + Npc_PhaseActionGroup);
        var defaultGroup = ue.R<ulong>(npc + Npc_DefaultActionGroup);
        if (group != st.LastGroup)
        {
            BossLog($"{code}: action group {NameOf(group)} (default {NameOf(defaultGroup)}, phase group {NameOf(phaseGroup)})");
            st.LastGroup = group;
        }
        var inPhaseGroup = (uint)phaseGroup != 0 && phaseGroup != defaultGroup && group == phaseGroup;
        var phase = st.Base + (inPhaseGroup ? 1 : 0);
        if (phase != st.Phase) { BossLog($"{code}: phase {phase}"); st.Phase = phase; }

        // The NPC this one turns into (a new body for the next phase) starts one phase later.
        if (info != 0 && ue.R<ulong>(info + NpcInfo_SwapNpc) is var swap && (uint)swap != 0)
        {
            var next = NameOf(swap);
            if (!next.Equals(code, StringComparison.OrdinalIgnoreCase) && _swapPhase.GetValueOrDefault(next) != phase + 1)
            {
                _swapPhase[next] = phase + 1;
                BossLog($"{code}: swaps to {next}");
            }
        }
        return phase;
    }

    private (float X, float Y, float Z)? Location(ulong actor)
    {
        var ue = _ue!;
        var root = ue.P(actor + Actor_RootComponent);
        if (root == 0) return null;
        var x = ue.R<float>(root + Scene_RelativeLocation);
        var y = ue.R<float>(root + Scene_RelativeLocation + 4);
        var z = ue.R<float>(root + Scene_RelativeLocation + 8);
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || (x == 0 && y == 0 && z == 0)) return null;
        return (x, y, z);
    }

    private static float Distance((float X, float Y, float Z) a, (float X, float Y, float Z) b)
    {
        var dx = a.X - b.X; var dy = a.Y - b.Y; var dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>The boss's English name from the game (an FText, turned into a string like the item names).</summary>
    private void LookUpBossName(string code, ulong info)
    {
        if (DateTime.UtcNow < _pauseUntil || _player == 0) { _bossNameAsked.Remove(code); return; }
        var gt = Gt();
        if (gt is null) return;
        var ue = _ue!;
        var fn = gt.Function("NPCInfoPtrFuncLibrary", "GetLocalTextNameLocalize");
        var lib = ue.FindInstancesIncludingDefaults("NPCInfoPtrFuncLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        var ps = fn == 0 ? null : gt.Parameters(fn).Params;
        var ret = ps?.FirstOrDefault(p => p.Name == "ReturnValue");
        var arg = ps?.FirstOrDefault(p => p.Name != "ReturnValue");
        var name = "";
        if (lib != 0 && ret is not null && arg is not null)
        {
            var r = gt.Call(lib, fn, (b, _) => BitConverter.TryWriteBytes(b.AsSpan(arg.Offset), info));
            var toString = gt.Function("KismetTextLibrary", "Conv_TextToString");
            var textLib = ue.FindInstancesIncludingDefaults("KismetTextLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
            var textRet = toString == 0 ? null : gt.Parameters(toString).Params.FirstOrDefault(p => p.Name == "ReturnValue");
            if (r is not null && ret.Size == 0x18 && textLib != 0 && textRet is not null)
            {
                var tr = gt.Call(textLib, toString, (b, p) => Array.Copy(r, ret.Offset, b, p("InText").Offset, 0x18));
                if (tr is not null) name = ReadFString(BitConverter.ToUInt64(tr, textRet.Offset), BitConverter.ToInt32(tr, textRet.Offset + 8));
            }
            else if (r is not null && ret.Size == 0x10) name = ReadFString(BitConverter.ToUInt64(r, ret.Offset), BitConverter.ToInt32(r, ret.Offset + 8));
        }
        name = name.Trim();
        BossLog($"{code}: name \"{name}\" (function {fn != 0}, library {lib != 0}, return size {ret?.Size})");
        if (name.Length > 0 && !name.StartsWith("$*") && !name.Contains("korean", StringComparison.OrdinalIgnoreCase)) _bossNames[code] = name;
    }

    /// <summary>Test builds: every stat of each boss once, to learn what the numbers mean.</summary>
    private void LogBossStats(string code, Dictionary<byte, int> stats)
    {
        if (!Diag.Enabled || !_bossStatsLogged.Add(code)) return;
        var sb = new StringBuilder($"{code}: stats");
        foreach (var (k, v) in stats.OrderBy(s => s.Key)) sb.Append($" {k}={v}");
        BossLog(sb.ToString());
    }

    private void BossLog(string line)
    {
        if (!Diag.Enabled) return;
        _bossLog.AppendLine($"{DateTime.Now:HH:mm:ss.f} {line}");
        try { File.WriteAllText(Diag.File("ToolsOfP-bossinfo.txt"), _bossLog.ToString()); } catch { }
    }
}
