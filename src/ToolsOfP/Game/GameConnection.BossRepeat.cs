using System.Text;

namespace ToolsOfP.Game;

/// <summary>One attack a boss can be told to repeat: the game's code name and a short label.</summary>
public sealed record BossAttack(string Code, string Label)
{
    public override string ToString() => Label; // what the drop-down shows
}

/// <summary>
/// Repeat attack (Enemies tab), as in Hunter's Practice Tool: a boss keeps doing one of its attacks.
///
/// How a boss chooses (JeanSansTerre's log of Parade Master's behavior trees): on entering a phase, BTask_SetSkillList gives its
/// AI controller a list of attacks with weights (ALNPCController::SkillLauncher, OriginalSkillList and
/// StandbySkillList). BTask_ChooseUseSkill picks from that list by range and cooldown, the boss walks into range, and
/// BTask_UseSkill starts the attack. A few attacks are written directly in BTask_UseSkill nodes instead ("the player is
/// behind me: use this one").
/// Repeating writes the wanted attack's name over every name in the lists and over those nodes, and keeps its cooldown
/// at 0. The boss still decides when to attack, walks into range and plays its own combos.
/// Only this boss's own data is written (its controller and its running copies of the nodes, never the shared trees),
/// and everything is put back when repeating stops. BTask_UseSkill nodes that ignore cooldowns are scripted moves (the
/// phase change, falling): they are left alone.
/// Test builds log to ToolsOfP-bossrepeat.txt.
/// </summary>
public sealed partial class GameConnection
{
    public volatile bool RepeatBossAttack;
    /// <summary>One line for the Enemies tab: what the nearest boss repeats.</summary>
    public volatile string BossRepeatText = "";
    /// <summary>The nearest boss's attacks, and the code name of the one it repeats ("" for none).</summary>
    public volatile IReadOnlyList<BossAttack> BossAttacks = Array.Empty<BossAttack>();
    public volatile string RepeatedBossAttack = "";

    // ALNPCController::SkillLauncher (FLNPCSkillLauncher)
    private const int Ai_SkillLauncher = 0x0840;
    private const int Launcher_LaunchedSkill = 0x20 + 0x04, Launcher_LaunchAction = 0x20 + 0x1C; // FName, TWeakObjectPtr
    private const int Launcher_OriginalList = 0xE0, Launcher_StandbyList = 0xF0;                 // TArray<FLNPCStandbySkill>
    private const int Launcher_Selected = 0x130, Launcher_Cooltimes = 0x140, Launcher_LastUsed = 0x240;
    private const int Standby_Size = 0x0C, Standby_Percent = 0x08;                               // FName, int32
    private const int CooltimeElem_Size = 0x14, CooltimeElem_Value = 0x08;                       // TMap<FName, float>

    /// <summary>A place in one of the boss's running nodes that names an attack. Index -1: the property itself is the
    /// name; otherwise an entry of the skill list there.</summary>
    private readonly record struct AttackSlot(ulong Node, int Offset, int Index);

    private sealed class RepeatControl
    {
        public ulong Controller;
        public string Code = "";
        public List<(ulong Name, int Percent)> MoveSet = new();             // the game's own list
        public readonly Dictionary<AttackSlot, ulong> Slots = new();        // the game's own names
        public readonly HashSet<AttackSlot> ListSlots = new();              // in BTask_SetSkillList: may name other enemies' attacks
        public readonly HashSet<AttackSlot> EarlierSlots = new();           // seen in an earlier phase
        public List<AttackSlot> SlotsBeforeList = new();                    // known when the game last changed the list
        public ulong Forced;                                                // 0: the boss chooses
        public int Phase;
        public ulong Launch, Launched, LastUsed;
        public bool LaunchSeen;                                             // the launch pointer works on this build
        public DateTime NextScan;
    }

    private readonly Dictionary<ulong, RepeatControl> _repeat = new();              // by boss
    private readonly Dictionary<string, ulong> _repeatWish = new();                 // by boss code name: kept when the fight restarts
    private readonly HashSet<string> _repeatLogged = new(StringComparer.OrdinalIgnoreCase);
    private readonly StringBuilder _repeatLog = new();
    private int _repeatLines;
    private DateTime _nextRepeatStep;
    private bool _repeatWasOn;

    private void ResetBossRepeat()
    {
        _repeat.Clear();
        BossRepeatText = "";
        BossAttacks = Array.Empty<BossAttack>();
        RepeatedBossAttack = "";
    }

    /// <summary>Worker thread, every step: at most 10 times a second, twice when it's neither on nor shown.</summary>
    private void StepBossRepeat(DateTime now)
    {
        var on = RepeatBossAttack;
        if (now < _nextRepeatStep && on == _repeatWasOn) return;
        _nextRepeatStep = now.AddMilliseconds(on || BossTabShown ? 100 : 500);
        var turnedOn = on && !_repeatWasOn;
        if (!on && _repeatWasOn)
        {
            ReleaseBossRepeat();
            _repeatWish.Clear();
        }
        _repeatWasOn = on;
        if (_player == 0) { if (_repeat.Count > 0 || BossRepeatText != "") ResetBossRepeat(); return; }

        foreach (var gone in _repeat.Keys.Where(k => !_bosses.Contains(k)).ToList()) _repeat.Remove(gone);

        RepeatControl? nearest = null;
        var best = float.MaxValue;
        var me = Location(_player);
        foreach (var b in _bosses)
        {
            if (!LivingBoss(b, out _, out _) || RepeatOf(b) is not { } c) continue;
            StepRepeat(b, c, on, turnedOn, now);
            var dist = me is { } p && Location(b) is { } q ? Distance(p, q) : 0f;
            if (dist > BossRange || dist >= best) continue;
            best = dist;
            nearest = c;
        }

        if (nearest is null)
        {
            BossRepeatText = on ? "Waiting for a boss." : "";
            BossAttacks = Array.Empty<BossAttack>();
            RepeatedBossAttack = "";
            return;
        }
        var attacks = Attacks(nearest);
        var list = attacks.Select(a => NameOf(a)).Distinct().Select(n => new BossAttack(n, AttackLabel(n)))
            .OrderBy(a => a.Label, StringComparer.OrdinalIgnoreCase).ToList();
        if (!list.SequenceEqual(BossAttacks)) BossAttacks = list;
        RepeatedBossAttack = nearest.Forced == 0 ? "" : NameOf(nearest.Forced);
        var name = _bossNames.GetValueOrDefault(nearest.Code) ?? nearest.Code;
        BossRepeatText = !on ? ""
            : attacks.Count == 0 ? $"{name}: no attacks found yet."
            : nearest.Forced != 0 ? $"{name}: repeating {AttackLabel(RepeatedBossAttack)}"
            : $"{name}: waiting for its next attack.";
    }

    private void StepRepeat(ulong boss, RepeatControl c, bool on, bool turnedOn, DateTime now)
    {
        var ue = _ue!;
        ReadMoveSet(c);
        var phase = TrackPhase(boss, ue.P(boss + Offsets.Npc_NPCInfo), c.Code);
        if (phase != c.Phase)
        {
            if (c.Phase != 0)
            {
                // The new phase's nodes and list come a moment before the phase counts as changed.
                c.EarlierSlots.UnionWith(c.SlotsBeforeList);
                // The new phase has its own attacks: repeat the next one instead of an attack it no longer has.
                if (c.Forced != 0 && c.MoveSet.Count > 0 && c.MoveSet.All(m => m.Name != c.Forced))
                {
                    RepeatLog($"{c.Code}: phase {phase}, {NameOf(c.Forced)} isn't in its attacks any more");
                    Release(c);
                    _repeatWish.Remove(c.Code);
                }
            }
            c.Phase = phase;
        }
        if (now >= c.NextScan)
        {
            c.NextScan = now.AddMilliseconds(500);
            ScanSlots(c);
        }
        LogRepeatControl(c);

        var launcher = c.Controller + Ai_SkillLauncher;
        var launch = ue.R<ulong>(launcher + Launcher_LaunchAction);
        var last = ue.R<ulong>(launcher + Launcher_LastUsed);
        var launched = ue.R<ulong>(launcher + Launcher_LaunchedSkill);
        var newLaunch = launch != c.Launch && (int)(uint)launch > 0 && launch >> 32 != 0;
        if (newLaunch) c.LaunchSeen = true;
        var fresh = c.LaunchSeen ? newLaunch || (launched != c.Launched && (uint)launched != 0) : last != c.LastUsed && (uint)last != 0;
        var skill = c.LaunchSeen && (uint)launched != 0 ? launched : last;
        if (fresh || last != c.LastUsed)
            RepeatLog($"{c.Code}: launched {NameOf(launched)}, last used {NameOf(last)}, new launch {newLaunch}" +
                      $"{(c.Forced != 0 ? $", repeating {NameOf(c.Forced)}" : "")}, selected {NameOf(ue.R<ulong>(launcher + Launcher_Selected))}");
        c.Launch = launch;
        c.Launched = launched;
        c.LastUsed = last;

        if (!on) return;
        if (c.Forced == 0)
        {
            var attacks = Attacks(c);
            if (_repeatWish.TryGetValue(c.Code, out var wish) && attacks.Contains(wish)) Force(c, wish);
            // Ticking the box takes the attack the boss did last, if it has done one.
            else if ((fresh || turnedOn) && (uint)skill != 0 && attacks.Contains(skill)) Force(c, skill);
        }
        if (c.Forced != 0) ApplyRepeat(c);
    }

    private RepeatControl? RepeatOf(ulong boss)
    {
        if (Control(boss)?.Controller is not { } controller || !_ue!.IsA(_ue.ClassOf(controller), "LNPCController")) return null;
        if (!_repeat.TryGetValue(boss, out var c) || c.Controller != controller)
            _repeat[boss] = c = new RepeatControl { Controller = controller, Code = BossName(boss) };
        return c;
    }

    private void Force(RepeatControl c, ulong attack)
    {
        c.Forced = attack;
        _repeatWish[c.Code] = attack;
        RepeatLog($"{c.Code}: repeating {NameOf(attack)}");
        Message?.Invoke($"Repeating {AttackLabel(NameOf(attack))}.");
    }

    /// <summary>The boss repeats the next attack it chooses.</summary>
    public void PickNextBossAttack() => Enqueue(() =>
    {
        ReleaseBossRepeat();
        _repeatWish.Clear();
        _repeatWasOn = RepeatBossAttack = true; // already on for the next step: it must not take the last attack
        Message?.Invoke("The next attack will be repeated.");
    });

    /// <summary>The nearest boss repeats this attack.</summary>
    public void ChooseBossAttack(string code) => Enqueue(() =>
    {
        var me = _player == 0 ? null : Location(_player);
        var c = _repeat.Where(x => _bosses.Contains(x.Key) && Alive(x.Key) && LivingBoss(x.Key, out _, out _))
            .Select(x => (Control: x.Value, Dist: me is { } p && Location(x.Key) is { } q ? Distance(p, q) : 0f))
            .Where(x => x.Dist <= BossRange).OrderBy(x => x.Dist).Select(x => x.Control).FirstOrDefault();
        var attack = c is null ? 0 : Attacks(c).FirstOrDefault(a => NameOf(a) == code);
        if (c is null || attack == 0) { Message?.Invoke("No boss with that attack nearby."); return; }
        if (c.Forced == attack && RepeatBossAttack) return;
        if (c.Forced != 0) Release(c);
        _repeatWasOn = RepeatBossAttack = true;
        Force(c, attack);
    });

    // ---------- The boss's attacks ----------

    private List<(ulong Name, int Percent)> ReadSkillList(ulong array)
    {
        var ue = _ue!;
        var list = new List<(ulong, int)>();
        var data = ue.P(array);
        var num = ue.R<int>(array + 8);
        if (data == 0 || num is <= 0 or > 64) return list;
        for (var i = 0; i < num; i++)
        {
            var e = data + (ulong)(i * Standby_Size);
            list.Add((ue.R<ulong>(e), ue.R<int>(e + Standby_Percent)));
        }
        return list;
    }

    /// <summary>Notes the attack list the game gave the boss, not the one this feature wrote.</summary>
    private void ReadMoveSet(RepeatControl c)
    {
        var list = ReadSkillList(c.Controller + Ai_SkillLauncher + Launcher_OriginalList);
        if (list.Count == 0 || (c.Forced != 0 && list.All(x => x.Name == c.Forced))) return;
        if (list.SequenceEqual(c.MoveSet)) return;
        c.MoveSet = list;
        c.SlotsBeforeList = c.Slots.Keys.ToList();
        RepeatLog($"{c.Code}: attack list {string.Join(", ", list.Select(x => $"{NameOf(x.Name)} {x.Percent}"))}");
    }

    /// <summary>Finds the attack names in the boss's running copies of its behavior tree nodes.</summary>
    private void ScanSlots(RepeatControl c)
    {
        var ue = _ue!;
        var brain = ue.P(c.Controller + Ai_BrainComponent);
        var data = brain == 0 ? 0 : ue.P(brain + Brain_NodeInstances);
        var count = data == 0 ? 0 : Math.Clamp(ue.R<int>(brain + Brain_NodeInstances + 8), 0, 2000);
        var found = new HashSet<AttackSlot>();
        void Add(AttackSlot slot, bool fromList)
        {
            var now = SlotAddress(slot) is var a and not 0 ? ue.R<ulong>(a) : 0;
            if ((uint)now == 0) return;
            found.Add(slot);
            if (fromList) c.ListSlots.Add(slot); else c.ListSlots.Remove(slot);
            if (!c.Slots.ContainsKey(slot) || now != c.Forced) c.Slots[slot] = now;
        }
        for (var i = 0; i < count; i++)
        {
            var node = ue.P(data + (ulong)(i * 8));
            var cls = node == 0 ? 0 : ue.ClassOf(node);
            if (cls == 0) continue;
            var kind = ue.ObjName(cls);
            if (kind is not ("BTask_UseSkill_C" or "BTask_ChooseUseSkill_C" or "BTask_SetSkillList_C") || !ue.IsLive(node)) continue;
            var ps = NodeProperties(cls);
            if (kind == "BTask_UseSkill_C")
            {
                var name = ps.FirstOrDefault(p => p.Name == "SkillCodeName" && p.Type == "NameProperty");
                var cooldown = ps.FirstOrDefault(p => p.Name == "bUseSkillCooltime");
                if (name is not null && cooldown is not null && ue.R<byte>(node + (ulong)cooldown.Offset) != 0) Add(new(node, name.Offset, -1), false);
                continue;
            }
            var list = ps.FirstOrDefault(p => p.Name is "SkillList" or "Custom Skill List" && p.Type == "ArrayProperty");
            if (list is null) continue;
            for (var k = 0; k < Math.Clamp(ue.R<int>(node + (ulong)list.Offset + 8), 0, 64); k++) Add(new(node, list.Offset, k), kind == "BTask_SetSkillList_C");
        }
        foreach (var s in c.Slots.Keys.Where(s => !found.Contains(s)).ToList())
        {
            c.Slots.Remove(s);
            c.ListSlots.Remove(s);
            c.EarlierSlots.Remove(s);
        }
    }

    /// <summary>Where the slot's name is now, or 0. Looked up each time: the list belongs to a node the game can delete.</summary>
    private ulong SlotAddress(AttackSlot s)
    {
        var ue = _ue!;
        if (s.Index < 0) return s.Node + (ulong)s.Offset;
        var data = ue.P(s.Node + (ulong)s.Offset);
        return data == 0 || s.Index >= ue.R<int>(s.Node + (ulong)s.Offset + 8) ? 0 : data + (ulong)(s.Index * Standby_Size);
    }

    /// <summary>What the boss can be told to repeat: its list, and the attacks its trees name themselves.</summary>
    private HashSet<ulong> Attacks(RepeatControl c)
    {
        var result = c.MoveSet.Select(m => m.Name).Where(n => (uint)n != 0).ToHashSet();
        if (result.Count == 0) return result;
        // Shared trees also name attacks of other enemies: keep those that start like the boss's own.
        var owners = result.Select(n => AttackOwner(NameOf(n))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (slot, name) in c.Slots)
            if (!c.ListSlots.Contains(slot) && !c.EarlierSlots.Contains(slot) && owners.Contains(AttackOwner(NameOf(name)))) result.Add(name);
        return result;
    }

    private static string AttackOwner(string code) => code.IndexOf("_Skill", StringComparison.OrdinalIgnoreCase) is var i and > 0 ? code[..i] : code;

    /// <summary>"FGuide_Skill_11_P2_Fury_Attack" reads "11 P2 Fury Attack".</summary>
    private static string AttackLabel(string code)
    {
        var i = code.IndexOf("_Skill_", StringComparison.OrdinalIgnoreCase);
        return (i > 0 && i + 7 < code.Length ? code[(i + 7)..] : code).Replace('_', ' ');
    }

    // ---------- Writing ----------

    private void ApplyRepeat(RepeatControl c)
    {
        var ue = _ue!;
        if (!ue.IsLive(c.Controller)) return;
        var launcher = c.Controller + Ai_SkillLauncher;
        foreach (var list in new[] { Launcher_OriginalList, Launcher_StandbyList })
        {
            var entries = ReadSkillList(launcher + (ulong)list);
            var data = ue.P(launcher + (ulong)list);
            for (var i = 0; i < entries.Count; i++)
                if (entries[i].Name != c.Forced) ue.W(data + (ulong)(i * Standby_Size), c.Forced);
        }
        foreach (var slot in c.Slots.Keys) WriteSlot(slot, c.Forced);
        ClearCooldown(launcher + Launcher_Cooltimes, c.Forced);
    }

    private void WriteSlot(AttackSlot slot, ulong name)
    {
        var ue = _ue!;
        if (!ue.IsLive(slot.Node)) return;
        var a = SlotAddress(slot);
        if (a != 0 && ue.R<ulong>(a) is var now && now != name && (uint)now != 0) ue.W(a, name);
    }

    private void ClearCooldown(ulong map, ulong skill)
    {
        var ue = _ue!;
        var data = ue.P(map);
        var num = ue.R<int>(map + 8);
        if (data == 0 || num is <= 0 or > 256) return;
        var flags = ue.R<int>(map + 0x2C) > 128 ? ue.P(map + 0x20) : map + 0x10; // as in Unreal.MapPairs
        for (var i = 0; i < num; i++)
        {
            if (((ue.R<uint>(flags + (ulong)(i / 32 * 4)) >> (i % 32)) & 1) == 0) continue;
            var e = data + (ulong)(i * CooltimeElem_Size);
            if (ue.R<ulong>(e) == skill && ue.R<float>(e + CooltimeElem_Value) is var left && left > 0)
            {
                ue.W(e + CooltimeElem_Value, 0f);
                RepeatLog($"  cooldown of {NameOf(skill)} was {left:0.##}, now 0");
            }
        }
    }

    /// <summary>The boss chooses its attacks again.</summary>
    private void Release(RepeatControl c)
    {
        var ue = _ue!;
        var forced = c.Forced;
        c.Forced = 0;
        if (forced == 0 || !ue.IsLive(c.Controller) || !ue.IsA(ue.ClassOf(c.Controller), "LNPCController")) return;
        foreach (var list in new[] { Launcher_OriginalList, Launcher_StandbyList })
        {
            var array = c.Controller + Ai_SkillLauncher + (ulong)list;
            var entries = ReadSkillList(array);
            if (c.MoveSet.Count == 0 || entries.Count == 0 || entries.Any(e => e.Name != forced)) continue; // the game's own by now
            var data = ue.P(array);
            for (var i = 0; i < entries.Count; i++)
            {
                var (name, percent) = c.MoveSet[i % c.MoveSet.Count];
                ue.W(data + (ulong)(i * Standby_Size), name);
                ue.W(data + (ulong)(i * Standby_Size) + Standby_Percent, percent);
            }
        }
        foreach (var (slot, name) in c.Slots)
            if (SlotAddress(slot) is var a and not 0 && ue.R<ulong>(a) == forced) WriteSlot(slot, name);
        RepeatLog($"{c.Code}: chooses again");
    }

    /// <summary>Every boss chooses its attacks again (repeat off, or the tool lets go of the game).</summary>
    private void ReleaseBossRepeat()
    {
        if (_ue is null) return;
        foreach (var c in _repeat.Values) Release(c);
    }

    // ---------- Log (test builds) ----------

    private void LogRepeatControl(RepeatControl c)
    {
        if (!Diag.Enabled || c.MoveSet.Count == 0 || !_repeatLogged.Add($"{c.Code}/{c.Controller:X}")) return;
        string Text(ulong array) => string.Join(", ", ReadSkillList(array).Select(x => $"{NameOf(x.Name)} {x.Percent}"));
        var launcher = c.Controller + Ai_SkillLauncher;
        RepeatLog($"{c.Code}: controller {c.Controller:X}, standby [{Text(launcher + Launcher_StandbyList)}], " +
                  $"named in the trees [{string.Join(", ", c.Slots.Select(s => $"{NameOf(s.Value)}{(c.ListSlots.Contains(s.Key) ? " (list)" : "")}"))}], " +
                  $"can repeat [{string.Join(", ", Attacks(c).Select(NameOf))}]");
    }

    private void RepeatLog(string line)
    {
        if (!Diag.Enabled || _repeatLines >= 3000) return;
        _repeatLines++;
        _repeatLog.AppendLine($"{DateTime.Now:HH:mm:ss.f} {line}");
        try { System.IO.File.WriteAllText(Diag.File("ToolsOfP-bossrepeat.txt"), _repeatLog.ToString()); } catch { }
    }
}
