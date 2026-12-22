using System.Text;

namespace ToolsOfP.Game;

/// <summary>
/// The other place a boss's phase change can sit: a check on its HP inside the behavior tree of an AI state.
/// Parade Master has no HP triggers in its AI data; its states are Combat and Combat_Phase2, and something in the
/// Combat tree sends it to the second (JeanSansTerre's 1.0.181 log).
/// The node classes are game blueprints that aren't in the header dump, so their properties are read through the
/// engine's reflection: a decorator number whose name (or whose class name) speaks of HP is taken as a trigger.
/// Blueprint nodes are copied for each running boss (UBehaviorTreeComponent::NodeInstances), so both the tree's own
/// node and the copies are changed. Test builds log the whole tree once per boss.
/// </summary>
public sealed partial class GameConnection
{
    private const int Ai_BrainComponent = 0x02A0;           // AAIController::BrainComponent
    private const int Brain_NodeInstances = 0x0128;         // UBehaviorTreeComponent::NodeInstances (TArray)
    private const int Tree_Root = 0x30, Tree_RootDecorators = 0x40; // UBehaviorTree
    private const int Composite_Children = 0x58, CompositeChild_Size = 0x30; // child composite, child task, decorators +0x10
    private const int Node_Name = 0x30, Decorator_Inverse = 0x60;
    private const int Struct_Super = 0x40, Struct_Children = 0x50, Field_Class = 0x08, Field_Next = 0x20, Field_Name = 0x28,
                      Property_Size = 0x3C, Property_Offset = 0x4C;

    private sealed record NodeProperty(string Name, string Type, int Offset, int Size);
    private sealed record TreeNode(ulong Address, string Class, int Depth, bool IsDecorator);

    private readonly Dictionary<ulong, List<NodeProperty>> _nodeProperties = new();   // by class
    private readonly Dictionary<ulong, List<TreeNode>> _trees = new();                // by state machine data

    private void ResetBossTrees()
    {
        _nodeProperties.Clear();
        _trees.Clear();
    }

    /// <summary>The properties a node's own (game) classes add; the engine's base classes are left out.</summary>
    private List<NodeProperty> NodeProperties(ulong cls)
    {
        if (_nodeProperties.TryGetValue(cls, out var known)) return known;
        var ue = _ue!;
        var list = new List<NodeProperty>();
        var c = cls;
        for (var depth = 0; c != 0 && depth < 16; depth++, c = ue.P(c + Struct_Super))
        {
            if (ue.ObjName(c) is "BTNode" or "BTDecorator" or "BTTaskNode" or "BTService" or "BTCompositeNode"
                or "BTDecorator_BlueprintBase" or "BTTask_BlueprintBase" or "BTService_BlueprintBase" or "Object") break;
            var n = 0;
            for (var p = ue.P(c + Struct_Children); p != 0 && n < 64; p = ue.P(p + Field_Next), n++)
                list.Add(new(ue.FNameAt(p + Field_Name), ue.FNameAt(ue.P(p + Field_Class)), ue.R<int>(p + Property_Offset), ue.R<int>(p + Property_Size)));
        }
        return _nodeProperties[cls] = list;
    }

    /// <summary>Every node of the behavior trees of a boss's AI states (subtrees included), in tree order.</summary>
    private List<TreeNode> TreeNodes(ulong controller)
    {
        var sm = StateMachineData(controller);
        if (sm == 0) return new();
        if (_trees.TryGetValue(sm, out var known)) return known;
        var ue = _ue!;
        var nodes = new List<TreeNode>();
        var seen = new HashSet<ulong>();
        var complete = true;

        void Add(ulong node, int depth, bool decorator)
        {
            if (node != 0 && seen.Add(node) && nodes.Count < 3000) nodes.Add(new(node, ue.ObjName(ue.ClassOf(node)), depth, decorator));
        }
        void Decorators(ulong array, int depth)
        {
            var data = ue.P(array);
            for (var i = 0; data != 0 && i < Math.Min(ue.R<int>(array + 8), 32); i++) Add(ue.P(data + (ulong)(i * 8)), depth, true);
        }
        void Composite(ulong node, int depth)
        {
            if (node == 0 || depth > 40 || seen.Contains(node)) return;
            Add(node, depth, false);
            var data = ue.P(node + Composite_Children);
            var count = Math.Min(ue.R<int>(node + Composite_Children + 8), 128);
            for (var i = 0; data != 0 && i < count; i++)
            {
                var child = data + (ulong)(i * CompositeChild_Size);
                Decorators(child + 0x10, depth + 1);
                Composite(ue.P(child), depth + 1);
                var task = ue.P(child + 8);
                if (task == 0) continue;
                Add(task, depth + 1, false);
                foreach (var p in NodeProperties(ue.ClassOf(task)).Where(p => p.Name.EndsWith("BehaviorAsset"))) Tree(ue.P(task + (ulong)p.Offset), depth + 2);
            }
        }
        void Tree(ulong tree, int depth)
        {
            if (tree == 0 || !seen.Add(tree)) return;
            nodes.Add(new(tree, "tree " + ue.ObjName(tree), depth, false));
            Decorators(tree + Tree_RootDecorators, depth + 1);
            Composite(ue.P(tree + Tree_Root), depth + 1);
        }

        var states = States(controller);
        foreach (var s in states)
        {
            var tree = ue.P(s.Address);
            if (tree != 0 && ue.P(tree + Tree_Root) == 0) complete = false; // still loading
            Tree(tree, 0);
        }
        if (complete && nodes.Count > 0) _trees[sm] = nodes;
        return nodes;
    }

    private static bool SpeaksOfHp(string name) =>
        name.Contains("HP") || name.Contains("Hp") || name.Contains("Health", StringComparison.OrdinalIgnoreCase);

    /// <summary>Where a decorator keeps the HP it compares with: the highest number, when it holds a range.</summary>
    private (int Offset, bool IsFloat, double Percent, bool Moved)? HpThreshold(ulong node, ulong cls)
    {
        var ue = _ue!;
        var byClass = SpeaksOfHp(ue.ObjName(cls));
        (int, bool, double, bool)? best = null;
        void Take(int offset, bool isFloat)
        {
            var raw = isFloat ? ue.R<float>(node + (ulong)offset) : ue.R<int>(node + (ulong)offset);
            if (!double.IsFinite(raw)) return;
            var moved = raw < -MovedBy / 2;
            var v = moved ? Math.Round(raw + MovedBy, 3) : raw;
            var percent = isFloat && v <= 1 ? v * 100 : v;      // 0.6 and 60 both mean 60%
            if (percent is <= 0 or >= 99.99) return;
            if (best is null || percent > best.Value.Item3) best = (offset, isFloat, percent, moved);
        }
        foreach (var p in NodeProperties(cls).Where(p => byClass || SpeaksOfHp(p.Name)))
        {
            if (p.Type == "FloatProperty") Take(p.Offset, true);
            else if (p.Type == "IntProperty") Take(p.Offset, false);
            else if (p.Type == "StructProperty" && p.Size == 8) { Take(p.Offset, true); Take(p.Offset + 4, true); }             // FLFloatInterval
            else if (p.Type == "StructProperty" && p.Size == 0x10) { Take(p.Offset + 4, true); Take(p.Offset + 0xC, true); }    // FFloatRange
        }
        return best;
    }

    /// <summary>The HP checks in a boss's trees, on the trees' own nodes and on this boss's running copies.</summary>
    private IEnumerable<PhaseTrigger> TreeTriggers(ulong controller)
    {
        var ue = _ue!;
        var decorators = TreeNodes(controller).Where(n => n.IsDecorator).Select(n => n.Address).ToList();
        if (decorators.Count == 0) yield break;
        var hpClasses = decorators.Select(ue.ClassOf).Distinct()
            .Where(c => c != 0 && (SpeaksOfHp(ue.ObjName(c)) || NodeProperties(c).Any(p => SpeaksOfHp(p.Name)))).ToHashSet();
        if (hpClasses.Count == 0) yield break;

        var brain = ue.P(controller + Ai_BrainComponent);
        var data = brain == 0 ? 0 : ue.P(brain + Brain_NodeInstances);
        var count = data == 0 ? 0 : Math.Clamp(ue.R<int>(brain + Brain_NodeInstances + 8), 0, 2000);
        var copies = Enumerable.Range(0, count).Select(i => ue.P(data + (ulong)(i * 8)));
        foreach (var node in decorators.Concat(copies).Distinct())
        {
            var cls = node == 0 ? 0 : ue.ClassOf(node);
            if (!hpClasses.Contains(cls) || HpThreshold(node, cls) is not { } t) continue;
            var name = ue.ObjName(cls);
            yield return new($"tree:{name}:{t.Percent:0.##}", node + (ulong)t.Offset, t.IsFloat, t.Percent, t.Moved, false, node, name);
        }
    }

    /// <summary>Test builds: the whole tree with every node's own values.</summary>
    private void LogTree(ulong controller)
    {
        var ue = _ue!;
        var sb = new StringBuilder();
        foreach (var n in TreeNodes(controller))
        {
            sb.Append(' ', 2 + n.Depth * 2).Append(n.IsDecorator ? "? " : "- ").Append(n.Class);
            if (!n.Class.StartsWith("tree "))
            {
                var title = ReadFString(ue.P(n.Address + Node_Name), ue.R<int>(n.Address + Node_Name + 8));
                if (title.Length > 0) sb.Append($" \"{title}\"");
                if (n.IsDecorator && (ue.R<byte>(n.Address + Decorator_Inverse) & 1) != 0) sb.Append(" NOT");
                foreach (var p in NodeProperties(ue.ClassOf(n.Address)).Where(p => p.Name is not ("UberGraphFrame" or "LAIOwner")))
                    sb.Append($" {p.Name}={NodeValue(n.Address + (ulong)p.Offset, p)}");
            }
            sb.AppendLine();
        }
        PhaseLog("  trees:" + Environment.NewLine + sb.ToString().TrimEnd());
    }

    private string NodeValue(ulong a, NodeProperty p)
    {
        var ue = _ue!;
        switch (p.Type)
        {
            case "FloatProperty": return ue.R<float>(a).ToString("0.###");
            case "IntProperty": return ue.R<int>(a).ToString();
            case "BoolProperty" or "ByteProperty" or "EnumProperty": return ue.R<byte>(a).ToString();
            case "NameProperty": return NameOf(ue.R<ulong>(a));
            case "StrProperty": return "\"" + ReadFString(ue.P(a), ue.R<int>(a + 8)) + "\"";
            case "ObjectProperty": return ue.P(a) is var o and not 0 ? ue.ObjName(o) : "null";
            case "ArrayProperty": // skill lists: FLNPCStandbySkill (FName, percent), 0xC each
                var data = ue.P(a);
                var num = ue.R<int>(a + 8);
                if (data == 0 || num <= 0) return "[]";
                if (!p.Name.Contains("Skill")) return $"[{num}]";
                return "[" + string.Join(", ", Enumerable.Range(0, Math.Min(num, 32)).Select(i =>
                    $"{NameOf(ue.R<ulong>(data + (ulong)(i * 0xC)))} {ue.R<int>(data + (ulong)(i * 0xC) + 8)}")) + "]";
            default: // structs and the rest: raw
                var bytes = Enumerable.Range(0, Math.Clamp(p.Size, 0, 0x28)).Select(i => ue.R<byte>(a + (ulong)i).ToString("X2"));
                return $"{p.Type}:{string.Concat(bytes)}";
        }
    }
}
