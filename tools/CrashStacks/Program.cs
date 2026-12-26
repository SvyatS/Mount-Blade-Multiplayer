// Prints where a running (or crashed, but still held by the game's watchdog) process is:
// threads stopped inside native game code with registers and return addresses, then the managed stacks.
// Usage: CrashStacks <pid>
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Runtime;

int pid = int.Parse(args[0]);
using DataTarget target = DataTarget.AttachToProcess(pid, suspend: false);
IDataReader reader = target.DataReader;
using Process process = Process.GetProcessById(pid);
var modules = process.Modules.Cast<ProcessModule>()
    .Select(m => (Name: m.ModuleName, Start: (ulong)m.BaseAddress, End: (ulong)m.BaseAddress + (ulong)m.ModuleMemorySize)).ToArray();

string? Locate(ulong address)
{
    foreach (var m in modules) if (address >= m.Start && address < m.End) return $"{m.Name}+0x{address - m.Start:x}";
    return null;
}

// Offsets of the integer registers in the x64 CONTEXT structure.
string[] names = { "rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15", "rip" };
var values = new HashSet<ulong>();
foreach (ProcessThread thread in process.Threads)
{
    byte[] context = new byte[1232];
    if (!reader.GetThreadContext((uint)thread.Id, 0x10000B, context)) continue;
    ulong[] registers = Registers(context);
    string where = Locate(registers[16]) ?? "?";
    // A thread that crashed waits in ntdll; where it was is in the records the system left on its stack:
    // CONTEXT and, 0x4F0 further, EXCEPTION_RECORD.
    byte[] deep = new byte[0x40000];
    int size = 0;
    for (int page; size < deep.Length && (page = reader.Read(registers[4] + (ulong)size, deep.AsSpan(size, 0x1000 - (int)((registers[4] + (ulong)size) & 0xFFF)))) > 0;) size += page;
    bool crashed = false;
    for (int i = 0x4F0; i + 0x30 <= size && !crashed; i += 8)
    {
        if (BitConverter.ToUInt32(deep, i) != 0xC0000005 || i + 0x30 > size) continue;
        ulong[] then = Registers(deep.AsSpan(i - 0x4F0, 1232));
        if (then[16] == 0 || then[16] != BitConverter.ToUInt64(deep, i + 0x10)) continue;
        crashed = true;
        Report($"CRASHED thread {thread.Id}: access violation ({(BitConverter.ToUInt64(deep, i + 0x20) == 0 ? "reading" : "writing")} {BitConverter.ToUInt64(deep, i + 0x28):x})", then);
    }
    if (crashed || where.StartsWith("ntdll", StringComparison.OrdinalIgnoreCase) || where.StartsWith("win32u", StringComparison.OrdinalIgnoreCase)) continue;
    Report($"Native thread {thread.Id}", registers);
}

ulong[] Registers(ReadOnlySpan<byte> context) => MemoryMarshal.Cast<byte, ulong>(context.Slice(0x78, 17 * 8)).ToArray();

void Report(string title, ulong[] registers)
{
    ulong rip = registers[16];
    Console.WriteLine($"{title} at {Locate(rip) ?? "?"}");
    values.UnionWith(registers);
    Console.WriteLine("  " + string.Join(" ", registers.Select((v, i) => $"{names[i]}={v:x}")));
    byte[] code = new byte[48];
    int read = reader.Read(rip - 16, code);
    Console.WriteLine($"  code from rip-16: {Convert.ToHexString(code, 0, Math.Max(0, read))}");
    // No unwinding: every stack value that points into a module, so some are leftovers.
    byte[] stack = new byte[0x1800];
    read = reader.Read(registers[4], stack);
    ulong[] slots = MemoryMarshal.Cast<byte, ulong>(stack.AsSpan(0, Math.Max(0, read) & ~7)).ToArray();
    values.UnionWith(slots);
    Console.WriteLine("  stack: " + string.Join(" ", slots.Select(Locate).Where(l => l != null).Take(40)));
}

using ClrRuntime runtime = target.ClrVersions[0].CreateRuntime();

// Battle agents whose native side one of those threads was working on.
foreach (ClrObject agent in runtime.Heap.EnumerateObjects().Where(o => o.Type?.Name == "TaleWorlds.MountAndBlade.Agent"))
{
    ClrInstanceField? pointer = agent.Type!.Fields.FirstOrDefault(f => f.Name is "_pointer" or "<Pointer>k__BackingField");
    if (pointer == null || !values.Contains(pointer.Read<ulong>(agent.Address, interior: false))) continue;
    Console.WriteLine($"Agent {pointer.Read<ulong>(agent.Address, interior: false):x}: " + string.Join(", ", agent.Type.Fields
        .Where(f => f.IsPrimitive || f.IsObjectReference || f.Type?.IsEnum == true)
        .Select(f => f.IsObjectReference ? $"{f.Name}={(f.ReadObject(agent.Address, false).IsNull ? "null" : $"{f.ReadObject(agent.Address, false).Address:x}")}"
            : f.Size == 1 ? $"{f.Name}={f.Read<byte>(agent.Address, false)}"
            : f.ElementType == ClrElementType.Float ? $"{f.Name}={f.Read<float>(agent.Address, false)}"
            : f.Size == 8 ? $"{f.Name}={f.Read<ulong>(agent.Address, false):x}" : $"{f.Name}={f.Read<int>(agent.Address, false)}")));
}

foreach (ClrThread thread in runtime.Threads)
{
    List<ClrStackFrame> frames = thread.EnumerateStackTrace(includeContext: false, maxFrames: 80).Where(f => f.Method != null).ToList();
    if (thread.CurrentException == null && frames.All(f => f.Method?.Name?.StartsWith("IL_STUB") == true)) continue;
    Console.WriteLine($"Managed thread {thread.ManagedThreadId} (os {thread.OSThreadId})");
    for (ClrException? e = thread.CurrentException; e != null; e = e.Inner) Console.WriteLine($"  exception {e.Type.Name}: {e.Message}");
    foreach (ClrStackFrame frame in frames) Console.WriteLine($"  {frame.InstructionPointer:x16} {frame.Method!.Signature}");
}
