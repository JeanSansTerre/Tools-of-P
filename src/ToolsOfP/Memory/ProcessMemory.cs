using System.Diagnostics;
using static ToolsOfP.Native.NativeMethods;

namespace ToolsOfP.Memory;

/// <summary>A committed, readable memory region of the target process.</summary>
public readonly record struct MemoryRegion(ulong Start, ulong Size, uint Protect)
{
    public ulong End => Start + Size;

    public bool IsExecutable =>
        (Protect & 0xFF) is PAGE_EXECUTE or PAGE_EXECUTE_READ or PAGE_EXECUTE_READWRITE or PAGE_EXECUTE_WRITECOPY;
}

/// <summary>Reads and writes another process's memory (ReadProcessMemory / WriteProcessMemory).</summary>
public sealed unsafe class ProcessMemory : IDisposable
{
    private IntPtr _handle;

    public Process Process { get; }

    private ProcessMemory(Process process, IntPtr handle)
    {
        Process = process;
        _handle = handle;
    }

    public static ProcessMemory? Open(Process process)
    {
        var handle = OpenProcess(
            PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_VM_OPERATION | PROCESS_QUERY_INFORMATION,
            false, process.Id);
        return handle == IntPtr.Zero ? null : new ProcessMemory(process, handle);
    }

    public bool HasExited
    {
        get
        {
            try { return Process.HasExited; }
            catch { return true; }
        }
    }

    /// <summary>The game's exit code once it has closed: 0 for a normal exit, 0xC0000005 for an access violation...</summary>
    public uint? ExitCode => HasExited && GetExitCodeProcess(_handle, out var code) ? code : null;

    public bool Read(ulong address, Span<byte> buffer)
    {
        if (address == 0 || buffer.IsEmpty) return false;
        fixed (byte* p = buffer)
        {
            return ReadProcessMemory(_handle, address, p, (nuint)buffer.Length, out var read)
                   && read == (nuint)buffer.Length;
        }
    }

    public bool Write(ulong address, ReadOnlySpan<byte> data)
    {
        if (address == 0 || data.IsEmpty) return false;
        fixed (byte* p = data)
        {
            return WriteProcessMemory(_handle, address, p, (nuint)data.Length, out var written)
                   && written == (nuint)data.Length;
        }
    }

    /// <summary>Allocates executable memory in the game, within 2 GB of <paramref name="near"/> (for rel32 jumps).
    /// Returns 0 if nothing free was found.</summary>
    public ulong AllocExecutableNear(ulong near, int size)
    {
        const ulong step = 0x10000, range = 0x7000_0000;
        for (ulong d = 0x100000; d < range; d += step)
        {
            foreach (var candidate in new[] { near - d, near + d })
            {
                if (candidate < 0x10000) continue;
                var a = VirtualAllocEx(_handle, candidate & ~(step - 1), (nuint)size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                if (a != 0) return a;
            }
        }
        return 0;
    }

    /// <summary>Allocates executable memory anywhere in the game. Returns 0 on failure.</summary>
    public ulong AllocExecutable(int size) =>
        VirtualAllocEx(_handle, 0, (nuint)size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);

    public void FlushCode(ulong address, int size) => FlushInstructionCache(_handle, address, (nuint)size);

    public bool TryRead<T>(ulong address, out T value) where T : unmanaged
    {
        T tmp = default;
        var ok = Read(address, new Span<byte>(&tmp, sizeof(T)));
        value = ok ? tmp : default;
        return ok;
    }

    public bool TryWrite<T>(ulong address, T value) where T : unmanaged =>
        Write(address, new ReadOnlySpan<byte>(&value, sizeof(T)));

    /// <summary>Follows a pointer chain: [[[start]+o1]+o2]... Returns 0 if any link is null or unreadable.</summary>
    public ulong ResolvePointerChain(ulong start, params int[] offsets)
    {
        if (!TryRead(start, out ulong ptr) || ptr == 0) return 0;
        foreach (var off in offsets)
        {
            if (!TryRead(ptr + (ulong)(long)off, out ptr) || ptr == 0) return 0;
        }
        return ptr;
    }

    /// <summary>Lists committed, readable (non-guard) regions between two addresses.</summary>
    public List<MemoryRegion> EnumerateRegions(ulong from = 0x10000, ulong to = 0x7FFF_FFFF_FFFF)
    {
        var result = new List<MemoryRegion>();
        var address = from;
        while (address < to)
        {
            if (VirtualQueryEx(_handle, address, out var info, (nuint)sizeof(MEMORY_BASIC_INFORMATION)) == 0)
                break;

            var start = info.BaseAddress;
            var size = info.RegionSize;
            if (size == 0) break;

            if (info.State == MEM_COMMIT
                && (info.Protect & PAGE_GUARD) == 0
                && (info.Protect & 0xFF) != PAGE_NOACCESS
                && info.Protect != 0)
            {
                result.Add(new MemoryRegion(start, size, info.Protect));
            }

            address = start + size;
        }
        return result;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
