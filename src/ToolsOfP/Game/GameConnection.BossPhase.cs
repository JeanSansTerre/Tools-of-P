using System.Text;

namespace ToolsOfP.Game;

/// <summary>
/// Boss phases at will (Enemies tab): "Stay in phase" and "Next phase".
///
/// A boss's AI data (ULBTreeStateMachineData) says at which HP it changes phase, in one of these places:
///  - SpecConditionActivators: "when HP is at PercentHP or below, use this skill / go to this AI state"
///    (ULNPCSpecConditionHP). The skill is the phase change itself.
///  - Checks on HP inside the behavior trees (GameConnection.BossTree.cs).
///  - The AI states, each with an optional HP range (FLBTreeState::ConditionHP), copied per boss into
///    FLBTreeStateMachine::StateMap.
/// Stay in phase moves the triggers that haven't fired yet out of reach (their value minus 1000), so the boss keeps
/// its move set however low its HP goes. Next phase puts the next trigger back and sets the boss's HP just below it,
/// so the game plays its own phase change. Moved values are recognised by their size, so they can always be put back,
/// also by a later run of the tool.
/// Bosses whose next phase is another body (FNPCInfo::_swap_npc_code_name) change when this one is beaten: Stay in
/// phase keeps them at 1 HP, Next phase leaves them one hit from the change.
/// Test builds log each boss's triggers, skills and results to ToolsOfP-bossphase.txt.
/// </summary>
public sealed partial class GameConnection
{
    public volatile bool HoldBossPhase;     // Stay in phase
    /// <summary>One line for the Enemies tab: the nearest boss's phase and its next trigger.</summary>
    public volatile string BossPhaseText = "";

    private const int Pawn_Controller = 0x0218;             // APawn::Controller
    private const int Ai_StateMachineData = 0x0490;         // ALAIController::BTreeStateMachineData
    private const int Ai_StateMachine = 0x0498;             // ALAIController::BTreeStateMachine (FLBTreeStateMachine)
    private const int Sm_StateMap = 0x18;                   // TMap<FName, FLBTreeStateRuntime>
    private const int Sm_RunningData = 0x70;                // RunningStateMachineData
    private const int SmData_Activators = 0x80;             // TArray<FLNPCSpecCondActivatorSet> (0x18: Condition*, TArray<Action*>)
    private const int SpecHp_Percent = 0x30, SpecHp_CheckOnce = 0x34; // ULNPCSpecConditionHP
    private const int Ai_LastUsedSkill = 0x0840 + 0x0240;   // SkillLauncher.LastUsedSkillCodeName
    // A StateMap element: FName key, FLBTreeStateRuntime (0xD0), 8 bytes of hash links.
    private const int StateElem_Size = 0xE0, StateElem_Value = 0x08;
    private const int State_LowerValue = 0x08 + 0x04, State_UpperType = 0x08 + 0x08, State_UpperValue = 0x08 + 0x0C;
    private const int State_Name = 0x20, State_Active = 0x28, State_ConditionType = 0x29;

    /// <summary>One HP trigger. Percent is on the game's own scale divided to 0-100.</summary>
    private sealed record PhaseTrigger(string Key, ulong Address, bool IsFloat, double Percent, bool Moved, bool IsState,
        ulong Owner = 0, string OwnerClass = ""); // the shared object it sits in; 0 = this boss's own data

    private sealed class PhaseControl
    {
        public ulong Controller;
        public readonly HashSet<string> Fired = new();      // already changed phase on these
        public DateTime KillUntil;                          // Kill was pressed: nothing keeps it alive meanwhile
        public bool SwapReleased;                           // Next phase was asked for on a boss that swaps bodies
        public ulong LastSkill;
    }

    private readonly Dictionary<ulong, PhaseControl> _phaseControl = new();
    private readonly Dictionary<ulong, PhaseTrigger> _movedConditions = new();   // by address: moved values in shared objects
    private readonly HashSet<string> _phaseLogged = new(StringComparer.OrdinalIgnoreCase);
    private readonly StringBuilder _phaseLog = new();
    private int _phaseSkillLines;
    private DateTime _nextPhaseStep;
    private bool _phaseWasHeld;
    /// <summary>Set while the Enemies tab is in view: its lines then follow the boss 10 times a second, else twice.</summary>
    public volatile bool BossTabShown;

    private void ResetBossPhase()
    {
        _phaseControl.Clear();
        _movedConditions.Clear();
        ResetBossTrees();
        BossPhaseText = "";
    }

    /// <summary>Worker thread, every step: at most 10 times a second (twice when it's neither on nor shown), keeps each boss's triggers as asked.</summary>
    private void StepBossPhase(DateTime now)
    {
        var hold = HoldBossPhase;
        if (now < _nextPhaseStep && hold == _phaseWasHeld) return;
        _phaseWasHeld = hold;
        _nextPhaseStep = now.AddMilliseconds(hold || BossTabShown ? 100 : 500);
        if (!hold && _movedConditions.Count > 0) RestoreConditions();
        if (_player == 0) { BossPhaseText = ""; return; }

        foreach (var gone in _phaseControl.Keys.Where(k => !_bosses.Contains(k)).ToList()) _phaseControl.Remove(gone);

        var text = "";
        var best = float.MaxValue;
        var me = Location(_player);
        foreach (var b in _bosses)
        {
            if (!LivingBoss(b, out var hp, out var max)) continue;
            var c = Control(b);
            if (c is null) continue;
            var triggers = Triggers(c.Controller);
            var pct = 100.0 * hp / max;
            // The same check can exist in several copies: they count as one, moved while any of them is.
            var moved = triggers.Where(t => t.Moved).Select(t => t.Key).ToHashSet();
            foreach (var t in triggers)
            {
                // A trigger in place with HP at or under it has fired; it stays fired when HP is refilled. Not judged
                // in a boss's first seconds, while its HP is still being filled in.
                if (!moved.Contains(t.Key) && pct <= t.Percent)
                {
                    if (!Settled(b)) continue;
                    c.Fired.Add(t.Key);
                }
                SetTrigger(t, hold && !c.Fired.Contains(t.Key));
            }
            HoldCurrentState(c, hold);

            var info = _ue!.P(b + Offsets.Npc_NPCInfo);
            var phase = TrackPhase(b, info, BossName(b));
            LogPhase(b, c, triggers, pct, phase);

            var dist = me is { } p && Location(b) is { } q ? Distance(p, q) : 0f;
            if (dist > BossRange || dist >= best) continue;
            best = dist;
            var next = NextTrigger(c, triggers);
            var name = _bossNames.GetValueOrDefault(BossName(b)) ?? BossName(b);
            var after = next is not null ? $"next change at {next.Percent:0.#}% HP"
                      : SwapTarget(b) != 0 ? "next change when this health bar is empty"
                      : "no further change found";
            text = $"{name}: phase {phase}, {after}{(hold && (next is not null || (SwapTarget(b) != 0 && !c.SwapReleased)) ? " (held)" : "")}";
        }
        BossPhaseText = text;
    }

    /// <summary>Bosses "Stay in phase" must keep at 1 HP: beating them starts their next phase.</summary>
    private bool HeldAtOneHp(ulong boss) =>
        HoldBossPhase && SwapTarget(boss) != 0 && !ReleasedForSwap(boss);

    /// <summary>Next phase was asked for on this boss and it needs a last hit, or Kill was: No Death lets go of it.</summary>
    private bool ReleasedForSwap(ulong boss) =>
        _phaseControl.TryGetValue(boss, out var c) && (c.SwapReleased || DateTime.UtcNow < c.KillUntil);

    /// <summary>Starts the nearest boss's next phase. With Stay in phase on, the boss then stays in that one.</summary>
    public void NextBossPhase() => Enqueue(() =>
    {
        ToolUsed(RunCheat.BossHpOrPhase);
        var boss = NearestBoss();
        var c = boss == 0 ? null : Control(boss);
        if (c is null) { Message?.Invoke("No boss found nearby."); return; }
        var code = BossName(boss);
        var name = _bossNames.GetValueOrDefault(code) ?? code;
        var triggers = Triggers(c.Controller);
        var max = StatValue(boss, Stat.HpMax);
        var next = NextTrigger(c, triggers);
        if (next is null)
        {
            if (SwapTarget(boss) == 0)
            {
                PhaseLog($"{code}: next phase asked, nothing found");
                Message?.Invoke($"{name}: no further phase found.");
                return;
            }
            c.SwapReleased = true;
            // Off the No Death list before HP drops, whatever the worker step did last.
            ApplyHpMode(boss, HpMode.Normal);
            SetBossHp(boss, 1);
            PhaseLog($"{code}: next phase asked, next body {NameOf(SwapTarget(boss))}: HP set to 1");
            Message?.Invoke(AllNoDeath || AllNoDamage
                ? $"{name}: turn off All: no death and All: no damage, then hit it once to start the next phase."
                : $"{name}: hit it once to start the next phase.");
            return;
        }

        // Every trigger at this height goes back (the skill and the AI state can sit at the same HP).
        foreach (var t in triggers.Where(t => !c.Fired.Contains(t.Key) && Math.Abs(t.Percent - next.Percent) < 0.01).ToList())
        {
            SetTrigger(t, false);
            c.Fired.Add(t.Key);
        }
        HoldCurrentState(c, HoldBossPhase);
        var target = Math.Max(1, (int)Math.Floor(max * next.Percent / 100.0) - 1);
        SetBossHp(boss, target);
        PhaseLog($"{code}: next phase asked, trigger {next.Key} at {next.Percent:0.##}%: HP set to {target} / {max}");
        Message?.Invoke($"{name}: next phase at {next.Percent:0.#}% HP. It starts after its current move.");
    });

    private ulong NearestBoss()
    {
        var me = _player == 0 ? null : Location(_player);
        return _bosses.Where(b => LivingBoss(b, out _, out _))
            .Select(b => (Boss: b, Dist: me is { } p && Location(b) is { } q ? Distance(p, q) : 0f))
            .Where(x => x.Dist <= BossRange).OrderBy(x => x.Dist).Select(x => x.Boss).FirstOrDefault();
    }

    /// <summary>
    /// Kills the nearest boss through the game's own ULActionUtilFuncLibrary::DoNPCSuicide (death animation, items and
    /// ergo as for a win). Only the nearest: a boss kill is saved. Every cheat that keeps it alive lets go of it first.
    /// If the boss is still standing after that, it's left at 1 HP for a last hit.
    /// </summary>
    public void KillBoss() => Enqueue(() =>
    {
        ToolUsed(RunCheat.BossHpOrPhase);
        if (DateTime.UtcNow < _pauseUntil) { Message?.Invoke("Still loading: try again in a few seconds."); return; }
        var boss = NearestBoss();
        var c = boss == 0 ? null : Control(boss);
        if (c is null) { Message?.Invoke("No boss found nearby."); return; }
        var code = BossName(boss);
        var name = _bossNames.GetValueOrDefault(code) ?? code;

        c.KillUntil = DateTime.UtcNow.AddSeconds(5);
        ApplyHpMode(boss, HpMode.Normal);
        // The next worker step puts these back for everyone else.
        _patch?.SetProtected(NoDeath && Settled(_player) ? new[] { StatEntry(_player, Stat.Hp) } : Array.Empty<ulong>());
        _patch?.SetAll(false, false);

        var ue = _ue!;
        var gt = Gt();
        var lib = ue.FindInstancesIncludingDefaults("LActionUtilFuncLibrary").FirstOrDefault(o => ue.ObjName(o).StartsWith("Default__"));
        var fn = gt?.Function("LActionUtilFuncLibrary", "DoNPCSuicide") ?? 0;
        var called = gt is not null && lib != 0 && fn != 0 && gt.Call(lib, fn, (b, p) =>
        {
            BitConverter.TryWriteBytes(b.AsSpan(p("Actor").Offset), boss);
            b[p("SuicideType").Offset] = 0;     // ELNPCSuicideType::DeadMotion
            b[p("bItemGet").Offset] = 1;
            b[p("bExpGet").Offset] = 1;
            b[p("bPlayDeadSound").Offset] = 1;  // DeadCodeName None, no respawn override
        }, owner: boss) is not null;
        if (called) Thread.Sleep(300);          // the death may take a few frames

        var dead = called && (!Alive(boss) || StatValue(boss, Stat.Hp) <= 0 || IsDead(gt!, boss));
        PhaseLog($"{code}: kill asked, function {fn != 0}, library {lib != 0}, called {called}, HP now {(Alive(boss) ? StatValue(boss, Stat.Hp) : 0)}, dead {dead}{(called ? "" : ", " + gt?.LastError)}");
        if (dead) { Message?.Invoke($"{name} killed."); return; }
        c.KillUntil = DateTime.UtcNow.AddSeconds(60);
        SetBossHp(boss, 1);
        Message?.Invoke(AllNoDeath || AllNoDamage
            ? $"{name} is at 1 HP: turn off All: no death and All: no damage, then hit it once."
            : $"{name} is at 1 HP: hit it once.");
    });

    private bool IsDead(GameThread gt, ulong character)
    {
        var fn = gt.Function("LCharacter", "IsDead");
        var ret = fn == 0 ? null : gt.Parameters(fn).Params.FirstOrDefault(p => p.Name == "ReturnValue");
        return ret is not null && gt.Call(character, fn) is { } r && r[ret.Offset] != 0;
    }

    private bool LivingBoss(ulong b, out int hp, out int max)
    {
        hp = StatValue(b, Stat.Hp);
        max = StatValue(b, Stat.HpMax);
        return hp > 0 && max > 1;
    }

    private PhaseControl? Control(ulong boss)
    {
        var controller = _ue!.P(boss + Pawn_Controller);
        if (!Alive(boss) || !_ue.IsLive(controller) || !_ue.IsA(_ue.ClassOf(controller), "LAIController")) return null;
        if (!_phaseControl.TryGetValue(boss, out var c) || c.Controller != controller)
            _phaseControl[boss] = c = new PhaseControl { Controller = controller };
        return c;
    }

    private ulong SwapTarget(ulong boss)
    {
        var info = _ue!.P(boss + Offsets.Npc_NPCInfo);
        var swap = info == 0 ? 0 : _ue.R<ulong>(info + NpcInfo_SwapNpc);
        return (uint)swap == 0 || swap == _ue.R<ulong>(info + Offsets.NpcInfo_CodeName) ? 0 : swap;
    }

    private static PhaseTrigger? NextTrigger(PhaseControl c, List<PhaseTrigger> triggers) =>
        triggers.Where(t => !c.Fired.Contains(t.Key)).MaxBy(t => t.Percent);

    // ---------- Triggers ----------

    private const double MovedBy = 1000;                    // more than any real percentage on a 0-100 scale

    private ulong StateMachineData(ulong controller)
    {
        var running = _ue!.P(controller + Ai_StateMachine + Sm_RunningData);
        return running != 0 ? running : _ue.P(controller + Ai_StateMachineData);
    }

    private List<PhaseTrigger> Triggers(ulong controller)
    {
        var ue = _ue!;
        var list = new List<PhaseTrigger>();
        foreach (var (condition, _) in Activators(controller))
        {
            if (ue.ObjName(ue.ClassOf(condition)) != "LNPCSpecConditionHP") continue;
            var raw = ue.R<int>(condition + SpecHp_Percent);
            var moved = raw < -MovedBy / 2;
            var percent = moved ? raw + MovedBy : raw;
            if (percent is > 0 and < 100) list.Add(new($"skill:{condition:X}", condition + SpecHp_Percent, false, percent, moved, false, condition, "LNPCSpecConditionHP"));
        }
        // AI states: a state that starts below full HP is a later phase; its range's upper end is the trigger.
        var states = States(controller).Where(s => s.Type == 1 && s.UpperType != 2).ToList();
        var scale = states.Count > 0 && states.Max(s => Unmoved(s.Upper)) <= 1.0001 ? 100.0 : 1.0; // range in 0-1 or in 0-100
        foreach (var s in states)
        {
            var percent = Unmoved(s.Upper) * scale;
            if (percent is > 0 and < 99.99) list.Add(new($"state:{s.Name}", s.Address + State_UpperValue, true, percent, s.Upper < -MovedBy / 2, true));
        }
        list.AddRange(TreeTriggers(controller));
        return list;
    }

    private static double Unmoved(float v) => v < -MovedBy / 2 ? Math.Round(v + MovedBy, 3) : v;

    /// <summary>Puts a trigger out of reach or back where the game had it. Writes only when something changes.</summary>
    private void SetTrigger(PhaseTrigger t, bool move)
    {
        if (move == t.Moved) return;
        if (t.Owner != 0 && !_ue!.IsLive(t.Owner)) return; // unloaded: never write there
        WriteTrigger(t, move);
        if (t.Owner == 0) return;
        if (move) _movedConditions[t.Address] = t; else _movedConditions.Remove(t.Address);
    }

    private void WriteTrigger(PhaseTrigger t, bool move)
    {
        var ue = _ue!;
        if (t.IsFloat)
        {
            var v = ue.R<float>(t.Address);
            ue.W(t.Address, move ? (float)(v - MovedBy) : (float)Unmoved(v));
        }
        else ue.W(t.Address, ue.R<int>(t.Address) + (int)(move ? -MovedBy : MovedBy));
    }

    /// <summary>
    /// With later AI states out of reach, HP can sink below every state's range. The state the boss is in (the lowest
    /// one it has reached) then gets its range opened downwards, so there is always one that fits.
    /// </summary>
    private void HoldCurrentState(PhaseControl c, bool hold)
    {
        var states = States(c.Controller).Where(s => s.Type == 1).ToList();
        if (states.Count == 0) return;
        var pending = Triggers(c.Controller).Where(t => t.IsState && !c.Fired.Contains(t.Key)).Select(t => t.Key).ToHashSet();
        var current = states.Where(s => !pending.Contains($"state:{s.Name}"))
            .MinBy(s => s.UpperType == 2 ? double.MaxValue : Unmoved(s.Upper));
        foreach (var s in states)
        {
            var moved = s.Lower < -MovedBy / 2;
            var move = hold && pending.Count > 0 && s == current;
            if (move != moved) _ue!.W(s.Address + State_LowerValue, move ? (float)(s.Lower - MovedBy) : (float)Unmoved(s.Lower));
        }
    }

    /// <summary>The conditions belong to the boss's shared AI data, which can outlive the boss: put them all back.</summary>
    private void RestoreConditions()
    {
        var ue = _ue!;
        foreach (var t in _movedConditions.Values)
        {
            if (!ue.IsLive(t.Owner) || ue.ObjName(ue.ClassOf(t.Owner)) != t.OwnerClass) continue; // unloaded meanwhile
            var raw = t.IsFloat ? ue.R<float>(t.Address) : ue.R<int>(t.Address);
            if (raw < -MovedBy / 2) WriteTrigger(t, false);
        }
        _movedConditions.Clear();
    }

    /// <summary>When the tool lets go of the game: every trigger back in place.</summary>
    private void ReleaseBossPhases()
    {
        if (_ue is null) return;
        foreach (var c in _phaseControl.Values)
        {
            if (!_ue.IsLive(c.Controller) || !_ue.IsA(_ue.ClassOf(c.Controller), "LAIController")) continue;
            foreach (var t in Triggers(c.Controller)) SetTrigger(t, false);
            HoldCurrentState(c, false);
        }
        RestoreConditions();
    }

    private List<(ulong Condition, List<ulong> Actions)> Activators(ulong controller)
    {
        var ue = _ue!;
        var result = new List<(ulong, List<ulong>)>();
        var sm = StateMachineData(controller);
        if (sm == 0) return result;
        var data = ue.P(sm + SmData_Activators);
        var count = ue.R<int>(sm + SmData_Activators + 8);
        for (var i = 0; data != 0 && i < Math.Min(count, 64); i++)
        {
            var e = data + (ulong)(i * 0x18);
            var condition = ue.P(e);
            if (condition == 0) continue;
            var actions = new List<ulong>();
            var ad = ue.P(e + 8);
            for (var k = 0; ad != 0 && k < Math.Min(ue.R<int>(e + 0x10), 16); k++) actions.Add(ue.P(ad + (ulong)(k * 8)));
            result.Add((condition, actions));
        }
        return result;
    }

    private sealed record AiState(ulong Address, string Name, float Lower, float Upper, byte UpperType, byte Type, bool Active);

    private List<AiState> States(ulong controller)
    {
        var ue = _ue!;
        var result = new List<AiState>();
        var map = controller + Ai_StateMachine + Sm_StateMap;
        var data = ue.P(map);
        var num = ue.R<int>(map + 8);
        if (data == 0 || num is <= 0 or > 64) return result;
        var flags = ue.R<int>(map + 0x2C) > 128 ? ue.P(map + 0x20) : map + 0x10; // as in Unreal.MapPairs
        for (var i = 0; i < num; i++)
        {
            if (((ue.R<uint>(flags + (ulong)(i / 32 * 4)) >> (i % 32)) & 1) == 0) continue;
            var key = data + (ulong)(i * StateElem_Size);
            var s = key + StateElem_Value;
            if (ue.R<ulong>(key) != ue.R<ulong>(s + State_Name)) continue; // the state repeats its key: a layout check
            result.Add(new AiState(s, NameOf(ue.R<ulong>(key)), ue.R<float>(s + State_LowerValue), ue.R<float>(s + State_UpperValue),
                ue.R<byte>(s + State_UpperType), ue.R<byte>(s + State_ConditionType), ue.R<byte>(s + State_Active) != 0));
        }
        return result;
    }

    /// <summary>Sets a boss's HP the way SetPlayerHp does: one below, then the game's own heal of 1, so the game and
    /// its HP bar notice.</summary>
    private void SetBossHp(ulong boss, int value)
    {
        var e = StatEntry(boss, Stat.Hp);
        if (e == 0) return;
        var ue = _ue!;
        if (ue.R<byte>(e + Offsets.StatData_AppliedCheat) != 0)
        {
            // Bosses: No Damage freezes this value: move it too; the next worker step freezes HP again.
            ue.W(e + Offsets.StatData_AppliedCheat, (byte)0);
            ue.W(e + Offsets.StatData_ValueForCheat, value);
        }
        var gt = Gt();
        var comp = ue.P(boss + Offsets.Character_StatComponent);
        var fn = gt?.Function("LStatComponent", "RecoveryStat") ?? 0;
        if (gt is not null && fn != 0 && comp != 0 && value >= 2)
        {
            ue.W(e + Offsets.StatData_Value, value - 1);
            gt.Call(comp, fn, (b, p) => { b[p("StatType").Offset] = (byte)Stat.Hp; BitConverter.TryWriteBytes(b.AsSpan(p("Amount").Offset), 1); });
        }
        if (ue.R<int>(e + Offsets.StatData_Value) != value) ue.W(e + Offsets.StatData_Value, value);
        RedrawHpBar(boss);
    }

    // ---------- Log (test builds) ----------

    private void LogPhase(ulong boss, PhaseControl c, List<PhaseTrigger> triggers, double pct, int phase)
    {
        if (!Diag.Enabled) return;
        var ue = _ue!;
        var code = BossName(boss);
        if (_phaseLogged.Add($"{code}/{c.Controller:X}"))
        {
            var sm = StateMachineData(c.Controller);
            PhaseLog($"{code}: HP {pct:0.#}%, AI {ue.ObjName(ue.ClassOf(c.Controller))}, state machine {(sm == 0 ? "none" : ue.ObjName(sm))}, next body {(SwapTarget(boss) is var s and not 0 ? NameOf(s) : "none")}");
            foreach (var st in States(c.Controller))
                PhaseLog($"  state {st.Name}: HP condition {st.Type}, range {Unmoved(st.Lower):0.###} to {Unmoved(st.Upper):0.###} (upper type {st.UpperType}), active {st.Active}");
            foreach (var (condition, actions) in Activators(c.Controller))
            {
                var cls = ue.ObjName(ue.ClassOf(condition));
                var what = cls switch
                {
                    "LNPCSpecConditionHP" => $"HP {ue.R<int>(condition + SpecHp_Percent)}% once {ue.R<byte>(condition + SpecHp_CheckOnce)}",
                    "LNPCSpecConditionAbnormal" => "abnormal " + NameOf(ue.R<ulong>(condition + 0x30)),
                    "LNPCSpecConditionSignal" => "signal " + ReadFString(ue.P(condition + 0x30), ue.R<int>(condition + 0x38)),
                    _ => cls,
                };
                PhaseLog($"  when {what}: " + string.Join(", ", actions.Select(a => ue.ObjName(ue.ClassOf(a)) switch
                {
                    "LNPCSpecActionSkill" => "skill " + NameOf(ue.R<ulong>(a + 0x28)),
                    "LNPCSpecActionBTreeSM" => $"state {NameOf(ue.R<ulong>(a + 0x28))} cancel {ue.R<byte>(a + 0x30)} restart {ue.R<byte>(a + 0x31)}",
                    "LNPCSpecActionSignal" => "signal " + ReadFString(ue.P(a + 0x38), ue.R<int>(a + 0x40)),
                    var other => other,
                })));
            }
            LogTree(c.Controller);
            PhaseLog($"  triggers: {(triggers.Count == 0 ? "none" : string.Join(", ", triggers.Select(t => $"{t.Key} {t.Percent:0.##}%")))}");
        }
        var skill = ue.R<ulong>(c.Controller + Ai_LastUsedSkill);
        if (skill == c.LastSkill || _phaseSkillLines >= 600) return;
        c.LastSkill = skill;
        _phaseSkillLines++;
        PhaseLog($"{code}: HP {pct:0.#}%, phase {phase}{(HoldBossPhase ? ", held" : "")}, skill {NameOf(skill)}");
    }

    private void PhaseLog(string line)
    {
        if (!Diag.Enabled) return;
        _phaseLog.AppendLine($"{DateTime.Now:HH:mm:ss.f} {line}");
        try { System.IO.File.WriteAllText(Diag.File("ToolsOfP-bossphase.txt"), _phaseLog.ToString()); } catch { }
    }
}
