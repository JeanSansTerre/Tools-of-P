using ToolsOfP.Memory;

namespace ToolsOfP.Game;

/// <summary>
/// Runs UObject::ProcessEvent calls on the game thread, so the tool can use the game's own functions
/// (add an action state, refill a stat with the HUD updating...).
///
/// How: the UGameEngine object gets a copy of its vtable in which Tick points to a small stub
/// (GameThreadStub.asm). Every frame the stub runs one pending call, then jumps to the real Tick.
/// No game code is patched; uninstalling puts the original vtable pointer back.
///
/// The stub first checks that every object a call uses still exists (see GameThreadStub.asm). A load runs inside one
/// long frame: a call requested during it used to run afterwards, on a character the load had deleted, and crashed the
/// game.
/// </summary>
public sealed class GameThread
{
    // Steam build (Dec 2026): distances from GUObjectArray, measured with UE4SS in the same session.
    private const ulong ProcessEventFromObjectArray = 0x7ff61b0fa160 - 0x7ff616a7bb50;
    private const ulong EngineTickFromObjectArray = 0x7ff61b0fa160 - 0x7ff6183acfe0;
    private const int VTableEntries = 0x200;

    // Block layout
    private const int DataOff = 0x100, ParamsOff = 0x200, ParamsMax = 0x600, VTableOff = 0x1000, BlockSize = 0x2000;
    private const int D_Pending = 0x00, D_Object = 0x08, D_Function = 0x10, D_Params = 0x18, D_ProcessEvent = 0x20,
                      D_OriginalTick = 0x28, D_Counter = 0x30, D_OriginalVTable = 0x38,
                      D_Started = 0x40, D_Finished = 0x48, D_Refused = 0x50, D_Guards = 0x60;
    private const int MaxGuards = 9;

    private static readonly byte[] Stub =
    {
        0x51, 0x52, 0x41, 0x50, 0x41, 0x51, 0x48, 0x83, 0xEC, 0x38, 0xF3, 0x0F, 0x7F, 0x4C, 0x24, 0x20, 0x48, 0xFF, 0x05, 0x19,
        0x01, 0x00, 0x00, 0x48, 0x83, 0x3D, 0xE1, 0x00, 0x00, 0x00, 0x00, 0x74, 0x64, 0x48, 0xFF, 0x05, 0x18, 0x01, 0x00, 0x00,
        0x48, 0x8D, 0x15, 0x31, 0x01, 0x00, 0x00, 0x48, 0x8B, 0x02, 0x48, 0x85, 0xC0, 0x74, 0x21, 0x48, 0x8B, 0x08, 0x48, 0x3B,
        0x4A, 0x08, 0x75, 0x0F, 0xF7, 0x40, 0x08, 0x00, 0x00, 0x00, 0x30, 0x75, 0x06, 0x48, 0x83, 0xC2, 0x10, 0xEB, 0xE0, 0x48,
        0xFF, 0x05, 0xFA, 0x00, 0x00, 0x00, 0xEB, 0x1B, 0x48, 0x8B, 0x0D, 0xA9, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x15, 0xAA, 0x00,
        0x00, 0x00, 0x4C, 0x8B, 0x05, 0xAB, 0x00, 0x00, 0x00, 0xFF, 0x15, 0xAD, 0x00, 0x00, 0x00, 0x48, 0xC7, 0x05, 0x82, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x48, 0xFF, 0x05, 0xC3, 0x00, 0x00, 0x00, 0xF3, 0x0F, 0x6F, 0x4C, 0x24, 0x20, 0x48,
        0x83, 0xC4, 0x38, 0x41, 0x59, 0x41, 0x58, 0x5A, 0x59, 0xFF, 0x25, 0x8D, 0x00, 0x00, 0x00,
    };

    private readonly ProcessMemory _m;
    private readonly Unreal _ue;
    private ulong _engine, _block, _processEvent;
    private readonly Dictionary<string, ulong> _functions = new();

    public bool IsInstalled => _block != 0;
    /// <summary>Why the last <see cref="Call"/> returned null.</summary>
    public string LastError { get; private set; } = "";
    public string Info { get; private set; } = "";

    public GameThread(ProcessMemory m, Unreal ue) { _m = m; _ue = ue; }

    private ulong ModuleEnd => _ue.ModuleBase + 0x10000000; // the image is ~0xB000000 bytes
    private bool InModule(ulong a) => a >= _ue.ModuleBase && a < ModuleEnd;

    /// <summary>Installs the hook. Returns false (with <see cref="Info"/>) if this game build isn't recognised.</summary>
    public bool Install()
    {
        _engine = _ue.FindInstances("GameEngine").FirstOrDefault();
        if (_engine == 0) { Info = "GameEngine object not found."; return false; }

        var vt = _ue.P(_engine);
        if (!InModule(vt))
        {
            // Already hooked by an earlier run of the tool: reuse that block.
            var oldBlock = vt - VTableOff - 8;
            if (_ue.P(oldBlock + DataOff + D_OriginalVTable) is var orig and not 0 && InModule(orig))
            {
                var old = new byte[Stub.Length];
                if (_m.Read(oldBlock, old) && old.AsSpan().SequenceEqual(Stub))
                {
                    _block = oldBlock;
                    _processEvent = _ue.ObjectArray - ProcessEventFromObjectArray;
                    Info = "Reusing the game-thread hook from an earlier run.";
                    return true;
                }
                vt = orig; // the hook of another version of the tool: replace it with this one's
            }
            else
            {
                Info = "GameEngine vtable is in an unexpected place.";
                return false;
            }
        }

        var processEvent = _ue.ObjectArray - ProcessEventFromObjectArray;
        var tick = _ue.ObjectArray - EngineTickFromObjectArray;
        var entries = new ulong[VTableEntries + 1];
        for (var i = 0; i <= VTableEntries; i++) entries[i] = _ue.P(vt - 8 + (ulong)i * 8); // [0] = RTTI locator
        // The live engine is a game subclass that overrides Tick, so find Tick's slot in the base class's
        // default object (UGameEngine), then hook whatever the live engine has in that slot.
        var cdo = _ue.FindInstancesIncludingDefaults("GameEngine").FirstOrDefault(o => _ue.ObjName(o) == "Default__GameEngine");
        var cdoVt = cdo == 0 ? 0 : _ue.P(cdo);
        var tickIndex = -1;
        for (var i = 0; cdoVt != 0 && i < VTableEntries; i++)
            if (_ue.P(cdoVt + (ulong)i * 8) == tick) { tickIndex = i; break; }
        if (tickIndex < 0) tickIndex = Array.IndexOf(entries, tick, 1) - 1;
        var peIndex = Array.IndexOf(entries, processEvent, 1) - 1;
        if (tickIndex >= 0) tick = entries[1 + tickIndex]; // the live engine's own Tick
        if (tickIndex < 0 || peIndex < 0)
        {
            Info = $"This game build isn't supported for game functions yet (Tick {tickIndex}, ProcessEvent {peIndex}).";
            return false;
        }

        var block = _m.AllocExecutable(BlockSize);
        if (block == 0) { Info = "Couldn't allocate memory in the game."; return false; }

        var data = block + DataOff;
        _m.Write(block, Stub);
        _m.TryWrite(data + D_Pending, 0UL);
        _m.TryWrite(data + D_ProcessEvent, processEvent);
        _m.TryWrite(data + D_OriginalTick, tick);
        _m.TryWrite(data + D_OriginalVTable, vt);
        entries[1 + tickIndex] = block;
        var bytes = new byte[entries.Length * 8];
        Buffer.BlockCopy(entries, 0, bytes, 0, bytes.Length);
        _m.Write(block + VTableOff, bytes);
        _m.FlushCode(block, Stub.Length);

        _m.TryWrite(_engine, block + VTableOff + 8); // swap the engine's vtable pointer (one 8-byte write)
        _block = block;
        _processEvent = processEvent;
        Info = $"Game-thread hook on (Tick #{tickIndex}, ProcessEvent #{peIndex}, engine class {_ue.ObjName(_ue.ClassOf(_engine))}).";
        return true;
    }

    /// <summary>Puts the engine's original vtable back. The stub memory stays allocated (harmless).</summary>
    public void Uninstall()
    {
        if (_block == 0 || _engine == 0) return;
        var orig = _ue.P(_block + DataOff + D_OriginalVTable);
        if (orig != 0 && _ue.P(_engine) == _block + VTableOff + 8) _m.TryWrite(_engine, orig);
        _block = 0;
    }

    public ulong FrameCounter => _block == 0 ? 0 : _ue.P(_block + DataOff + D_Counter);

    // ---------- Reflection ----------

    /// <summary>Finds a UFunction by its owner class name (without prefix, e.g. "LActMgrComponent") and name.</summary>
    public ulong Function(string owner, string name)
    {
        var key = owner + ":" + name;
        if (_functions.TryGetValue(key, out var f))
        {
            if (_ue.IsLive(f)) return f;
            _functions.Remove(key); // a blueprint's function, unloaded since
        }
        foreach (var obj in _ue.Objects())
        {
            if (_ue.ObjName(obj) != name) continue;
            if (_ue.ObjName(_ue.ClassOf(obj)) != "Function") continue;
            if (_ue.ObjName(_ue.Outer(obj)) != owner) continue;
            return _functions[key] = obj;
        }
        return 0;
    }

    /// <summary>Where the parameter buffer sits in the game during a call (to point at data placed after the params).</summary>
    public ulong ParamsAddress => _block == 0 ? 0 : _block + ParamsOff;

    public sealed record Param(string Name, int Offset, int Size);

    public (int Size, List<Param> Params) Parameters(ulong function)
    {
        var list = new List<Param>();
        var size = _ue.R<int>(function + 0x58);                     // UStruct::PropertiesSize
        for (var p = _ue.P(function + 0x50); p != 0 && list.Count < 32; p = _ue.P(p + 0x20)) // ChildProperties, FField::Next
            list.Add(new Param(_ue.FNameAt(p + 0x28), _ue.R<int>(p + 0x4C), _ue.R<int>(p + 0x3C)));
        return (size, list);
    }

    /// <summary>
    /// Calls object.function(params) on the game thread and waits for it (up to 2 s).
    /// <paramref name="fill"/> writes the arguments into the parameter buffer, by parameter name.
    /// Returns the parameter buffer after the call (holds out-params and the return value), or null on timeout.
    /// </summary>
    /// <param name="owner">Another object that must still exist when the call runs, or 0.</param>
    public byte[]? Call(ulong obj, ulong function, Action<byte[], Func<string, Param>>? fill = null, int minSize = 0, ulong owner = 0)
    {
        if (_block == 0) { LastError = "hook not installed"; return null; }
        if (obj == 0) { LastError = "target object is null"; return null; }
        if (function == 0) { LastError = "function not found"; return null; }
        var (size, ps) = Parameters(function);
        if (size < 0 || size > ParamsMax) { LastError = $"odd parameter size {size}"; return null; }
        var buf = new byte[Math.Max(Math.Max(size, 8), minSize)];
        Param Get(string n) => ps.FirstOrDefault(p => p.Name == n) ?? throw new InvalidOperationException($"No parameter '{n}'.");
        fill?.Invoke(buf, Get);

        var label = Diag.Enabled ? $"{_ue.ObjName(_ue.ClassOf(obj))}.{_ue.ObjName(function)}" : "";
        var guards = new List<(ulong, ulong)>();
        if (!Guard(guards, obj) || !Guard(guards, function) || (owner != 0 && !Guard(guards, owner)))
        {
            LastError = "the game has already deleted that object";
            Trail(label, "not sent: object deleted");
            return null;
        }
        GuardParameters(guards, buf);
        return Run(_processEvent, obj, function, buf, guards, label);
    }

    /// <summary>Calls a native function target(rcx, rdx = function, r8 = &amp;params) on the game thread.
    /// For a two-argument function (this, params*) pass the params pointer as <paramref name="rdx"/> with
    /// <paramref name="rdxIsParams"/>. <paramref name="owner"/> is the object rcx points into: the call only runs if it
    /// still exists.</summary>
    public byte[]? RawCall(ulong target, ulong rcx, byte[] parameters, bool rdxIsParams, ulong owner)
    {
        if (_block == 0) { LastError = "hook not installed"; return null; }
        var label = Diag.Enabled ? $"{_ue.ObjName(_ue.ClassOf(owner))} broadcast +0x{rcx - owner:X}" : "";
        var guards = new List<(ulong, ulong)>();
        if (!Guard(guards, owner))
        {
            LastError = "the game has already deleted that object";
            Trail(label, "not sent: object deleted");
            return null;
        }
        return Run(target, rcx, rdxIsParams ? _block + ParamsOff : 0, parameters, guards, label);
    }

    private bool Guard(List<(ulong Item, ulong Obj)> guards, ulong obj)
    {
        if (!_ue.CanCheckLive) return true;
        var item = _ue.LiveItem(obj);
        if (item == 0) return false;
        guards.Add((item, obj));
        return true;
    }

    /// <summary>Objects passed as parameters (a world context, a controller...) must still exist too.</summary>
    private void GuardParameters(List<(ulong Item, ulong Obj)> guards, byte[] buf)
    {
        if (!_ue.CanCheckLive) return;
        for (var o = 0; o + 8 <= buf.Length && guards.Count < MaxGuards; o += 8)
        {
            var v = BitConverter.ToUInt64(buf, o);
            if (v < 0x10000 || v > 0x7FFF_FFFF_FFFF || (v & 7) != 0) continue;
            if (_ue.ItemOf(v) is var item and not 0) guards.Add((item, v));
        }
    }

    // The last calls, for the crash report (test builds).
    private readonly Queue<string> _trail = new();
    private long _trailCount;
    public IReadOnlyCollection<string> LastCalls => _trail;

    private void Trail(string label, string result)
    {
        if (!Diag.Enabled) return;
        _trail.Enqueue($"{DateTime.Now:HH:mm:ss.fff} #{++_trailCount} {label}: {result}");
        while (_trail.Count > 150) _trail.Dequeue();
    }

    private byte[]? Run(ulong target, ulong rcx, ulong rdx, byte[] buf, List<(ulong Item, ulong Obj)> guards, string label)
    {
        if (buf.Length > ParamsMax) { LastError = "parameters too big"; return null; }
        var data = _block + DataOff;
        if (!WaitIdle(data)) { LastError = "an earlier call is still running"; Trail(label, "not sent: " + LastError); return null; }
        var g = new byte[(guards.Count + 1) * 16]; // ends with a null pair
        for (var i = 0; i < guards.Count; i++)
        {
            BitConverter.TryWriteBytes(g.AsSpan(i * 16), guards[i].Item);
            BitConverter.TryWriteBytes(g.AsSpan(i * 16 + 8), guards[i].Obj);
        }
        _m.Write(data + D_Guards, g);
        var refused = _ue.P(data + D_Refused);
        _m.Write(_block + ParamsOff, buf);
        _m.TryWrite(data + D_ProcessEvent, target);
        _m.TryWrite(data + D_Object, rcx);
        _m.TryWrite(data + D_Function, rdx);
        _m.TryWrite(data + D_Params, _block + ParamsOff);
        _m.TryWrite(data + D_Pending, 1UL);
        if (!WaitIdle(data))
        {
            // Not started (the game is loading): take it back, so it can't run later in another world.
            var started = _ue.P(data + D_Started) != _ue.P(data + D_Finished);
            if (!started) _m.TryWrite(data + D_Pending, 0UL);
            LastError = started ? "the call is taking more than 2 s" : $"the game didn't run the call within 2 s (frame counter {FrameCounter})";
            Trail(label, _m.HasExited ? "THE GAME CLOSED DURING THIS CALL" : LastError);
            return null;
        }
        if (_ue.P(data + D_Refused) != refused)
        {
            LastError = "the game deleted that object before the call could run";
            Trail(label, "stopped: object deleted before the call ran");
            return null;
        }
        if (_m.HasExited || FrameCounter == 0) { LastError = "the game closed"; Trail(label, "THE GAME CLOSED DURING THIS CALL"); return null; }
        LastError = "";
        Trail(label, "ok");
        _m.Read(_block + ParamsOff, buf);
        return buf;
    }

    private bool WaitIdle(ulong data)
    {
        for (var i = 0; i < 400; i++)
        {
            if (_ue.P(data + D_Pending) == 0 && _ue.P(data + D_Started) == _ue.P(data + D_Finished)) return true;
            Thread.Sleep(5);
        }
        return false;
    }
}
