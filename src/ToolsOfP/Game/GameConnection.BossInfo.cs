using System.IO;
using System.Text;

namespace ToolsOfP.Game;

/// <summary>One labelled number on the boss overlay (a damage reduction or an ailment resistance).</summary>
public sealed record BossStatLine(string Label, int Value);

/// <summary>One ailment building up on a boss: the bar fills until it procs (Active).</summary>
public sealed record BossAilment(int Index, string Label, float Current, float Max, bool Active, float RemainRatio);

/// <summary>What the boss overlay shows for one boss.</summary>
public sealed record BossInfo(
    ulong Address, string Name, int Hp, int HpMax, int Phase, int Stagger, int StaggerMax,
    IReadOnlyList<BossStatLine> Reductions, IReadOnlyList<BossStatLine> Resists, IReadOnlyList<BossAilment> Ailments);

/// <summary>
/// Boss overlay data (Enemies tab). Everything is read from memory except the English name, which comes once per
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

    /// <summary>ELSecondStat ailment resistances, named as on the Status Immunity list.</summary>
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
        _bossAilments.Clear();
        _abnormalBlocks.Clear();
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
                var boss = b;
                Enqueue(() => LookUpBossName(code, infoPtr, boss));
            }

            list.Add((dist, new BossInfo(b, _bossNames.GetValueOrDefault(code) ?? code, hp, hpMax, phase,
                stats.GetValueOrDefault(StatGroggy), stats.GetValueOrDefault(StatGroggyMax),
                ReductionStats.Where(s => stats.ContainsKey(s.Stat)).Select(s => new BossStatLine(s.Label, stats[s.Stat])).ToList(),
                BossResistStats.Where(s => stats.ContainsKey(s.Stat)).Select(s => new BossStatLine(s.Label, stats[s.Stat])).ToList(),
                BossAilments(b, code, stats))));
        }
        BossInfos = list.OrderBy(x => x.Dist).Take(3).Select(x => x.Info).ToList();
    }

    // ---------- Ailment buildup ----------
    // ULAbnormalComponent (Character+0x8C8) GetAppliedAbnormals -> TArray of FLDurableAbnormal pointers (as for Status Immunity).
    // FLDurableAbnormal: AbnormalName +0x10, RemainDuration +0x74, MaxDuration +0x78, ActiveBuildup FLBuildupInfo +0x248,
    // ActiveGauge FLBuildupInfo +0x270 (MaxGauge +0x14, CurrentGauge +0x18 floats, Visible +0x1C).
    private const int Abnormal_Remain = 0x74, Abnormal_MaxDuration = 0x78, Abnormal_Buildup = 0x248, Abnormal_Gauge = 0x270;
    private const int Buildup_Max = 0x14, Buildup_Current = 0x18;
    private static readonly string[] AilmentLabels = { "Overheat", "Electric Shock", "Decay", "Corruption", "Disruption", "Break", "Shock", "Freeze" };
    private readonly Dictionary<ulong, (DateTime At, List<BossAilment> List)> _bossAilments = new();
    private readonly HashSet<string> _bossAbnormalLogged = new(StringComparer.OrdinalIgnoreCase);

    private List<BossAilment> BossAilments(ulong npc, string code, Dictionary<byte, int> stats)
    {
        var now = DateTime.UtcNow;
        if (_bossAilments.TryGetValue(npc, out var c) && now - c.At < TimeSpan.FromMilliseconds(150)) return c.List;
        var list = ReadBossAilments(npc, code, stats);
        _bossAilments[npc] = (now, list);
        return list;
    }

    /// <summary>Fire, electric and acid resistance stats: the buildup a boss takes before the ailment procs
    /// (Parade Master's fire resistance 274 was the gauge of its Elemental_Debuff_Fire when it procced, JeanSansTerre's log).</summary>
    private static readonly byte[] AilmentResistStat = { 122, 123, 124 };

    private List<BossAilment> ReadBossAilments(ulong npc, string code, Dictionary<byte, int> stats)
    {
        // Only fire, electric and acid can be put on an enemy (weapons, grindstones, throwables); the other
        // ailments are only for the player's character (JeanSansTerre, as the wiki lists for bosses).
        var cur = new float[3];
        var gaugeMax = new float[3];
        var active = new bool[3];
        var remainRatio = new float[3];
        var ue = _ue!;
        var comp = ue.P(npc + 0x8C8);
        var gt = DateTime.UtcNow < _pauseUntil ? null : Gt();
        if (gt is not null && comp != 0)
        {
            if (_appliedFn == 0)
            {
                _appliedFn = gt.Function("LAbnormalComponent", "GetAppliedAbnormals");
                _appliedRet = _appliedFn == 0 ? null : gt.Parameters(_appliedFn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
            }
            var r = _appliedRet is { Size: >= 0x10 } ? gt.Call(comp, _appliedFn) : null;
            var arr = r is null ? 0 : BitConverter.ToUInt64(r, _appliedRet!.Offset);
            var count = r is null ? 0 : BitConverter.ToInt32(r, _appliedRet!.Offset + 8);
            for (var i = 0; arr != 0 && i < Math.Min(count, 64); i++)
            {
                var ab = ue.R<ulong>(arr + (ulong)(i * 8));
                if (ab < 0x10000) continue;
                var name = NameOf(ue.R<ulong>(ab + 0x10));
                if (name.Length == 0 || name == "None" || name.StartsWith("<bad")) continue;
                float b14 = ue.R<float>(ab + Abnormal_Buildup + Buildup_Max), b18 = ue.R<float>(ab + Abnormal_Buildup + Buildup_Current);
                int remain = ue.R<int>(ab + Abnormal_Remain), maxDur = ue.R<int>(ab + Abnormal_MaxDuration);
                if (Diag.Enabled && _bossAbnormalLogged.Add($"{code}/{name}/{(remain > 0 ? 1 : 0)}"))
                    BossLog($"{code}: abnormal {name} buildup +14 {b14} +18 {b18} remain {remain}/{maxDur}");
                var k = AilmentOf(name);
                if (k < 0 || remain <= 0 || maxDur <= 0) continue;
                active[k] = true;
                remainRatio[k] = Math.Max(remainRatio[k], Math.Clamp((float)remain / maxDur, 0, 1));
            }
        }
        if (comp != 0) FindBuildup(comp, code, cur, gaugeMax);

        var result = new List<BossAilment>();
        for (var k = 0; k < 3; k++)
        {
            // The live gauge's full mark when the boss has one (it rises after each proc: Parade Master's decay
            // went 186 -> 279 in JeanSansTerre's 1.0.178 log), else the resistance stat.
            var max = gaugeMax[k] >= 1 ? (int)MathF.Round(gaugeMax[k]) : stats.GetValueOrDefault(AilmentResistStat[k]);
            if (max <= 0 && !active[k]) continue;
            result.Add(new BossAilment(k, AilmentLabels[k], active[k] ? max : Math.Clamp(cur[k], 0, max), max, active[k], remainRatio[k]));
        }
        return result;
    }

    private static int AilmentOf(string name)
    {
        if (name.StartsWith("Buff", StringComparison.OrdinalIgnoreCase) || name.Contains("Weapon", StringComparison.OrdinalIgnoreCase)) return -1;
        var k = Array.FindIndex(AilmentKeys, keys => keys.Any(key => name.Contains(key, StringComparison.OrdinalIgnoreCase)));
        return k is >= 0 and <= 2 ? k : -1;
    }

    // ---------- Finding the buildup before the proc ----------
    // The applied list only holds an ailment once it procs. Its buildup before that is kept in the component's
    // native data, which the header dump doesn't describe. Guess: the component keeps every abnormal it knows
    // (building up or running) in a TArray, as pointers or inline FLDurableAbnormal (0x2A8 each); its
    // FLBuildupInfo +0x248 holds the gauge. Test builds also log every value that changes in the component and
    // in the blocks its arrays point to, so the real place shows up after a few fire/electric/acid hits.
    private const int CompSize = 0x2D0;
    private readonly Dictionary<ulong, Dictionary<ulong, byte[]>> _abnormalBlocks = new();
    private int _diffLines;
    private string _lastEntriesKey = "";
    private readonly Dictionary<ulong, int> _diffCounts = new(); // a slot that keeps changing (a timer) is logged 3 times only

    private void FindBuildup(ulong comp, string code, float[] cur, float[] gaugeMax)
    {
        var ue = _ue!;
        var compBytes = new byte[CompSize];
        if (!_memory!.Read(comp, compBytes)) return;
        var blocks = new List<(ulong Address, int Size, string What)> { (comp, CompSize, "component") };
        var seen = new HashSet<ulong>();
        var found = new List<string>();
        var arrays = new List<string>();
        for (var off = 0xC8; off + 16 <= CompSize; off += 8)
        {
            var ptr = BitConverter.ToUInt64(compBytes, off);
            var num = BitConverter.ToInt32(compBytes, off + 8);
            var max = BitConverter.ToInt32(compBytes, off + 12);
            if (ptr < 0x10000 || (ptr & 7) != 0 || num <= 0 || num > 256 || max < num || max > 4096) continue;
            arrays.Add($"+0x{off:X}({num})");
            blocks.Add((ptr, Math.Min(num * 0x40, 0x800), $"array +0x{off:X} ({num})"));
            // Every pointer-sized slot of the array's data, not only a plain pointer list: a TMap / TSet keeps a key
            // and hash links next to each pointer. While one ailment ran, a second one's gauge wasn't in the
            // +0xD0 pointer list (JeanSansTerre, 1.0.179).
            var data = new byte[Math.Min(num * 0x30, 0xC00)];
            if (!_memory.Read(ptr, data)) continue;
            for (var o = 0; o + 8 <= data.Length; o += 8)
            {
                var e = BitConverter.ToUInt64(data, o);
                if (e < 0x10000 || (e & 7) != 0 || !seen.Add(e)) continue;
                if (TryBuildupEntry(e, cur, gaugeMax, blocks, $"array +0x{off:X} @0x{o:X}*") is { } f) found.Add($"+0x{off:X}@0x{o:X} {f}");
            }
        }
        // The component's own pointer fields too (one object per ailment kind is possible).
        for (var off = 0xC8; off + 8 <= CompSize; off += 8)
        {
            var e = BitConverter.ToUInt64(compBytes, off);
            if (e < 0x10000 || (e & 7) != 0 || !seen.Add(e)) continue;
            if (TryBuildupEntry(e, cur, gaugeMax, blocks, $"field +0x{off:X}*") is { } f) found.Add($"field +0x{off:X} {f}");
        }
        if (Diag.Enabled)
        {
            var key = string.Join(", ", found.Select(x => x[..x.LastIndexOf(' ')]));
            if (key != _lastEntriesKey)
            {
                _lastEntriesKey = key;
                BossLog($"{code}: ailment entries [{string.Join("; ", found)}] arrays [{string.Join(" ", arrays)}]");
            }
        }
        if (!Diag.Enabled || _diffLines > 1500) return;
        if (!_abnormalBlocks.TryGetValue(comp, out var prev)) _abnormalBlocks[comp] = prev = new();
        foreach (var (address, size, what) in blocks)
        {
            var now = new byte[size];
            if (!_memory.Read(address, now)) continue;
            if (prev.TryGetValue(address, out var old) && old.Length == size)
            {
                for (var o = 0; o + 4 <= size; o += 4)
                {
                    var a = BitConverter.ToInt32(old, o); var b = BitConverter.ToInt32(now, o);
                    if (a == b) continue;
                    var slot = address + (ulong)o;
                    _diffCounts[slot] = _diffCounts.GetValueOrDefault(slot) + 1;
                    if (_diffCounts[slot] > 3) continue;
                    BossLog($"{code}: {what} +0x{o:X}: {a} -> {b} (float {BitConverter.ToSingle(old, o):0.##} -> {BitConverter.ToSingle(now, o):0.##})");
                    if (++_diffLines > 1500) { BossLog("(change log full)"); return; }
                }
            }
            prev[address] = now;
        }
    }

    // Found in JeanSansTerre's 1.0.178 log: ULAbnormalComponent+0xD0 is a TArray of FLDurableAbnormal pointers that holds
    // Elemental_Debuff_Fire / _Electric / _Acid_Dot while they build up. ActiveBuildup (+0x248): MaxGauge +0x14,
    // CurrentGauge +0x18 (fire 154 then sinking slowly, decay 236 of 279; both 0 again after a proc).
    private string? TryBuildupEntry(ulong e, float[] cur, float[] gaugeMax, List<(ulong, int, string)>? blocks, string? what)
    {
        var ue = _ue!;
        var fname = ue.R<ulong>(e + 0x10);
        if ((uint)fname == 0 || (uint)fname > 0x4000000 || (fname >> 32) > 64) return null;
        var name = NameOf(fname);
        if (name.Length == 0 || name == "None" || name.StartsWith("<bad") || !name.StartsWith("Elemental_Debuff", StringComparison.OrdinalIgnoreCase)) return null;
        var k = AilmentOf(name);
        if (k < 0) return null;
        blocks?.Add((e + 0x240, 0x60, $"{what} {name} buildup"));
        float max = ue.R<float>(e + Abnormal_Buildup + Buildup_Max), now = ue.R<float>(e + Abnormal_Buildup + Buildup_Current);
        if (float.IsFinite(max) && max > 0 && max < 1e6f) gaugeMax[k] = MathF.Max(gaugeMax[k], max);
        if (float.IsFinite(now) && now > 0 && now < 1e6f) cur[k] = MathF.Max(cur[k], now);
        return $"{name} {now:0}/{max:0} remain {ue.R<int>(e + Abnormal_Remain)}";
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
    private void LookUpBossName(string code, ulong info, ulong boss)
    {
        // The name data belongs to the boss: only while it's still there.
        if (DateTime.UtcNow < _pauseUntil || _player == 0 || !Alive(boss) || _ue!.P(boss + Offsets.Npc_NPCInfo) != info) { _bossNameAsked.Remove(code); return; }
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
            var r = gt.Call(lib, fn, (b, _) => BitConverter.TryWriteBytes(b.AsSpan(arg.Offset), info), owner: boss);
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
