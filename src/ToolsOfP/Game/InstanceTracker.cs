namespace ToolsOfP.Game;

/// <summary>
/// Finds the live instances of a few classes again and again without going through every engine object each time.
/// The engine keeps hundreds of thousands of objects, and asking each one for its class is one read per object. This
/// remembers what sat in each slot of the object array, and only asks the slots that changed since the last look (the
/// array itself is copied in large blocks, which is quick).
/// A slot can get a new object at the same address as the old one, which looks unchanged: so everything is asked again
/// every <see cref="RecheckAfter"/>, and after <see cref="Forget"/> (an area load).
/// </summary>
public sealed class InstanceTracker
{
    private static readonly TimeSpan RecheckAfter = TimeSpan.FromSeconds(30);

    private readonly Unreal _ue;
    private readonly string[] _classes;
    private ulong[] _slots = Array.Empty<ulong>();
    private readonly SortedDictionary<int, (ulong Obj, int Classes)> _found = new();
    private DateTime _recheckAt;

    public InstanceTracker(Unreal ue, params string[] classes) { _ue = ue; _classes = classes; }

    /// <summary>The next look goes through everything.</summary>
    public void Forget() => _recheckAt = default;

    /// <summary>Live instances of one of the classes or its subclasses, without the Default__ objects.</summary>
    public List<ulong> Find(string className)
    {
        var bit = 1 << Array.IndexOf(_classes, className);
        Look();
        return _found.Values.Where(f => (f.Classes & bit) != 0 && !_ue.ObjName(f.Obj).StartsWith("Default__")).Select(f => f.Obj).ToList();
    }

    private void Look()
    {
        var now = DateTime.UtcNow;
        if (now >= _recheckAt)
        {
            _recheckAt = now + RecheckAfter;
            Array.Clear(_slots);
            _found.Clear();
        }
        var classes = new Dictionary<ulong, int>(); // not kept: a class can be unloaded
        _ue.EachSlot((index, obj) =>
        {
            if (index >= _slots.Length) Array.Resize(ref _slots, Math.Max(index + 1, _ue.NumObjects) + 4096);
            if (_slots[index] == obj) return;
            _slots[index] = obj;
            _found.Remove(index);
            if (obj == 0) return;
            var cls = _ue.ClassOf(obj);
            if (cls == 0) { _slots[index] = 0; return; } // still being made: ask again next time
            if (!classes.TryGetValue(cls, out var kind))
            {
                for (var i = 0; i < _classes.Length; i++)
                    if (_ue.IsA(cls, _classes[i])) kind |= 1 << i;
                classes[cls] = kind;
            }
            if (kind != 0) _found[index] = (obj, kind);
        });
    }
}
