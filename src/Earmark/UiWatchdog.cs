using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Earmark;

/// <summary>
/// Diagnostics for "Earmark froze". A watchdog thread notices when Earmark's window thread stops responding and
/// logs what it's doing: the piece of Earmark's own work it's stuck in (if any), whether it's busy or waiting,
/// and the system modules on its stack (which name, say, a call into another process it's waiting on). Also logs
/// any single piece of work on the window thread that takes longer than 300 ms.
/// </summary>
static class UiWatchdog
{
    static uint _uiThreadId;
    static long _lastBeat;
    static DispatcherOperation? _op;
    static long _opStarted;
    static readonly byte[] StackCopy = new byte[256 * 1024];
    static readonly Dictionary<string, (uint Rva, string Name)[]> Exports = new();

    public static void Start(Dispatcher dispatcher)
    {
        try { StartWatching(dispatcher); }
        catch (Exception ex) { PlaybackLog.Write("ui watchdog unavailable: " + ex.Message); } // diagnostics only
    }

    static void StartWatching(Dispatcher dispatcher)
    {
        _uiThreadId = GetCurrentThreadId();
        Volatile.Write(ref _lastBeat, Stopwatch.GetTimestamp());
        dispatcher.Hooks.OperationStarted += (_, e) =>
        {
            _opStarted = Stopwatch.GetTimestamp();
            _op = e.Operation;
        };
        dispatcher.Hooks.OperationCompleted += (_, e) => Finished(e.Operation);
        dispatcher.Hooks.OperationAborted += (_, e) => Finished(e.Operation);
        var beat = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(200) };
        beat.Tick += (_, _) => Volatile.Write(ref _lastBeat, Stopwatch.GetTimestamp());
        beat.Start();
        new Thread(Watch) { IsBackground = true, Name = "UI watchdog", Priority = ThreadPriority.AboveNormal }.Start();
        // Once things are up: which other threads' windows share Earmark's input (see Ties).
        new Thread(() =>
        {
            Thread.Sleep(20000);
            try { PlaybackLog.Write("ui ties: " + Ties()); } catch { }
        }) { IsBackground = true }.Start();
    }

    // While a stall is on: what ran on the window thread (name -> count, total ms). Window thread only.
    static volatile bool _counting;
    static readonly Dictionary<string, (int Count, double Ms)> Ran = new();

    static void Finished(DispatcherOperation operation)
    {
        if (_op != operation) return;
        double ms = Seconds(Stopwatch.GetTimestamp() - _opStarted) * 1000;
        _op = null;
        if (ms > 300) PlaybackLog.Write($"ui: {NameOf(operation)} took {ms:0} ms ({operation.Priority})");
        if (_counting)
        {
            string name = $"{NameOf(operation)} ({operation.Priority})";
            lock (Ran) Ran[name] = Ran.TryGetValue(name, out var r) ? (r.Count + 1, r.Ms + ms) : (1, ms);
        }
    }

    static string TakeRan()
    {
        lock (Ran)
        {
            string top = string.Join(", ", Ran.OrderByDescending(r => r.Value.Ms).Take(6)
                .Select(r => $"{r.Key} x{r.Value.Count} {r.Value.Ms:0} ms"));
            int count = Ran.Values.Sum(r => r.Count);
            Ran.Clear();
            return count == 0 ? "nothing" : $"{count} operations: {top}";
        }
    }

    static void Watch()
    {
        bool stalled = false;
        long stallStart = 0, nextSample = 0;
        TimeSpan cpuAtStart = default;
        int samples = 0;
        while (true)
        {
            Thread.Sleep(200);
            try
            {
                long now = Stopwatch.GetTimestamp();
                double gap = Seconds(now - Volatile.Read(ref _lastBeat));
                if (!stalled)
                {
                    if (gap < 1.0) continue;
                    stalled = true;
                    _counting = true;
                    stallStart = now;
                    nextSample = now;
                    samples = 0;
                    cpuAtStart = UiThread()?.TotalProcessorTime ?? default;
                }
                if (gap < 0.5)
                {
                    var cpu = (UiThread()?.TotalProcessorTime ?? default) - cpuAtStart;
                    _counting = false;
                    PlaybackLog.Write($"ui stall over after {Seconds(now - stallStart) + 1:0.0} s (window thread busy {cpu.TotalMilliseconds:0} ms of it); ran {TakeRan()}");
                    stalled = false;
                    continue;
                }
                if (samples < 5 && now >= nextSample)
                {
                    samples++;
                    nextSample = now + Stopwatch.Frequency * 2;
                    Sample(gap, cpuAtStart);
                }
            }
            catch (Exception ex)
            {
                PlaybackLog.Write("ui watchdog: " + ex.Message);
                Thread.Sleep(5000);
            }
        }
    }

    static void Sample(double gap, TimeSpan cpuAtStart)
    {
        var op = _op;
        string doing = op != null
            ? $"in {NameOf(op)} ({op.Priority}) for {Seconds(Stopwatch.GetTimestamp() - _opStarted):0.0} s"
            : "between pieces of work";
        var thread = UiThread();
        string state = thread == null ? "?" : thread.ThreadState == System.Diagnostics.ThreadState.Wait
            ? $"waiting ({thread.WaitReason})" : thread.ThreadState.ToString();
        double cpu = ((thread?.TotalProcessorTime ?? default) - cpuAtStart).TotalMilliseconds;
        PlaybackLog.Write($"ui stall {gap:0.0} s: {doing}; thread {state}, busy {cpu:0} ms; stack: {Stack()}");
        PlaybackLog.Write("ui stall ties: " + Ties());
    }

    // ───────────── windows of other threads tied to Earmark's input ─────────────
    // Windows gives a window and the windows of other threads that are its children, or that it owns or is owned by,
    // one shared input queue. If one of those threads stops reading input, Earmark's input stops with it. Lists every
    // such tie touching Earmark's windows, and whether the other side is responding.

    public static string Ties()
    {
        uint pid = (uint)Environment.ProcessId;
        var lines = new List<string>();
        EnumWindows((top, unused) =>
        {
            uint topThread = GetWindowThreadProcessId(top, out uint topPid);
            IntPtr owner = GetWindow(top, 4 /*GW_OWNER*/);
            if (owner != IntPtr.Zero)
            {
                uint ownerThread = GetWindowThreadProcessId(owner, out uint ownerPid);
                if ((topPid == pid || ownerPid == pid) && ownerThread != topThread)
                    lines.Add($"owned {Window(top)} by {Window(owner)}");
            }
            if (topPid == pid)
                EnumChildWindows(top, (child, unused2) =>
                {
                    IntPtr parent = GetAncestor(child, 1 /*GA_PARENT*/);
                    if (GetWindowThreadProcessId(child, out _) != GetWindowThreadProcessId(parent, out _))
                        lines.Add($"child {Window(child)} in {Window(parent)}");
                    return true;
                }, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
        return lines.Count == 0 ? "none" : string.Join("; ", lines.Distinct());
    }

    static string Window(IntPtr hwnd)
    {
        uint thread = GetWindowThreadProcessId(hwnd, out uint pid);
        var name = new StringBuilder(80);
        GetClassName(hwnd, name, name.Capacity);
        string who = pid == (uint)Environment.ProcessId
            ? thread == _uiThreadId ? "Earmark window thread" : $"Earmark thread {thread}"
            : $"pid {pid} thread {thread}";
        string state = "";
        if (thread != _uiThreadId)
            state = SendMessageTimeout(hwnd, 0 /*WM_NULL*/, IntPtr.Zero, IntPtr.Zero, 0x2 /*SMTO_ABORTIFHUNG*/, 150, out _) == IntPtr.Zero
                ? ", NOT RESPONDING" : ", responding";
        return $"{name}[{who}{state}]";
    }

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr param);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr param);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeoutMs, out IntPtr result);

    static ProcessThread? UiThread()
    {
        using var process = Process.GetCurrentProcess();
        foreach (ProcessThread t in process.Threads)
            if (t.Id == _uiThreadId) return t;
        return null;
    }

    static string NameOf(DispatcherOperation operation)
    {
        try
        {
            var name = typeof(DispatcherOperation).GetProperty("Name", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(operation) as string;
            if (!string.IsNullOrEmpty(name)) return name;
            if (typeof(DispatcherOperation).GetField("_method", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(operation) is Delegate d)
                return $"{d.Method.DeclaringType?.Name}.{d.Method.Name}";
        }
        catch { }
        return "?";
    }

    // ───────────── the window thread's stack: system modules on it, found by scanning for return addresses ─────────────

    static unsafe string Stack()
    {
        const uint access = 0x0002 /*SUSPEND_RESUME*/ | 0x0008 /*GET_CONTEXT*/ | 0x0040 /*QUERY_INFORMATION*/;
        IntPtr h = OpenThread(access, false, _uiThreadId);
        if (h == IntPtr.Zero) return "?";
        ulong rip, rsp;
        int length;
        try
        {
            var tbi = new ThreadBasicInformation();
            if (NtQueryInformationThread(h, 0, ref tbi, Marshal.SizeOf<ThreadBasicInformation>(), out _) != 0) return "?";
            ulong stackBase = (ulong)Marshal.ReadIntPtr(tbi.TebBaseAddress, 8);
            // The context must be 16-byte aligned; nothing is allocated while the thread is suspended.
            byte* raw = stackalloc byte[1232 + 16];
            byte* ctx = (byte*)(((ulong)raw + 15) & ~15UL);
            new Span<byte>(ctx, 1232).Clear();
            *(uint*)(ctx + 0x30) = 0x100001; // CONTEXT_CONTROL (AMD64)
            // While the window thread is suspended nothing here may wait for .NET's garbage collector (which would
            // wait for the suspended thread): no collection may start until it's resumed.
            bool noGc;
            try { noGc = GC.TryStartNoGCRegion(4_000_000); }
            catch (InvalidOperationException) { noGc = false; }
            if (!noGc) return "(skipped)";
            if (SuspendThread(h) == uint.MaxValue)
            {
                GC.EndNoGCRegion();
                return "?";
            }
            try
            {
                if (!GetThreadContext(h, (IntPtr)ctx)) return "?";
                rip = *(ulong*)(ctx + 0xF8);
                rsp = *(ulong*)(ctx + 0x98);
                length = (int)Math.Min(stackBase > rsp ? stackBase - rsp : 0, (ulong)StackCopy.Length);
                fixed (byte* buffer = StackCopy)
                    if (!ReadProcessMemory(GetCurrentProcess(), (IntPtr)rsp, (IntPtr)buffer, (IntPtr)length, out _)) length = 0;
            }
            finally
            {
                ResumeThread(h);
                try { GC.EndNoGCRegion(); } catch (InvalidOperationException) { }
            }
        }
        finally
        {
            CloseHandle(h);
        }

        var modules = new List<(ulong Base, ulong End, string Name)>();
        using (var process = Process.GetCurrentProcess())
            foreach (ProcessModule m in process.Modules)
                modules.Add(((ulong)m.BaseAddress, (ulong)m.BaseAddress + (ulong)m.ModuleMemorySize, m.ModuleName ?? "?"));
        var frames = new List<string> { Find(modules, rip) != null ? Describe(modules, rip) : JitMap.Name(rip) ?? $"0x{rip:X}" };
        for (int i = 0; i + 8 <= length && frames.Count < 28; i += 8)
        {
            ulong value = BitConverter.ToUInt64(StackCopy, i);
            string? frame = null;
            if (Find(modules, value) != null) { if (LooksLikeReturn(value)) frame = Describe(modules, value); }
            else if (JitMap.Name(value) is { } method && LooksLikeReturn(value)) frame = method;
            if (frame == null) continue;
            if (frames[^1] != frame) frames.Add(frame);
        }
        return string.Join(" < ", frames);
    }

    static (ulong Base, ulong End, string Name)? Find(List<(ulong Base, ulong End, string Name)> modules, ulong address)
    {
        foreach (var m in modules)
            if (address >= m.Base && address < m.End) return m;
        return null;
    }

    static string Describe(List<(ulong Base, ulong End, string Name)> modules, ulong address)
    {
        if (Find(modules, address) is not { } m) return $"0x{address:X}";
        string module = System.IO.Path.GetFileNameWithoutExtension(m.Name);
        uint rva = (uint)(address - m.Base);
        var exports = ExportsOf(m.Name, m.Base);
        (uint Rva, string Name) best = default;
        foreach (var e in exports)
            if (e.Rva <= rva && e.Rva > best.Rva) best = e;
        return best.Name != null && rva - best.Rva < 0x10000 ? $"{module}!{best.Name}+0x{rva - best.Rva:X}" : $"{module}+0x{rva:X}";
    }

    // A value on the stack is a return address if the bytes just before it are a call instruction.
    static unsafe bool LooksLikeReturn(ulong address)
    {
        byte* b = stackalloc byte[8];
        if (!ReadProcessMemory(GetCurrentProcess(), (IntPtr)(address - 8), (IntPtr)b, (IntPtr)8, out _)) return false;
        return b[3] == 0xE8                                          // call rel32
            || (b[2] == 0xFF && (b[3] == 0x15 || (b[3] & 0xF8) == 0x90)) // call [rip+disp32] / [reg+disp32]
            || (b[1] == 0x48 && b[2] == 0xFF && b[3] == 0x15)
            || (b[6] == 0xFF && (b[7] & 0xF8) == 0xD0)                // call reg
            || (b[5] == 0x41 && b[6] == 0xFF && (b[7] & 0xF8) == 0xD0)
            || (b[5] == 0xFF && (b[6] & 0xF8) == 0x50);               // call [reg+disp8]
    }

    static (uint Rva, string Name)[] ExportsOf(string name, ulong moduleBase)
    {
        lock (Exports)
        {
            if (Exports.TryGetValue(name, out var cached)) return cached;
            var list = new List<(uint, string)>();
            try
            {
                var b = (IntPtr)(long)moduleBase;
                int pe = Marshal.ReadInt32(b, 0x3C);
                uint dir = (uint)Marshal.ReadInt32(b, pe + 0x88); // PE32+ export directory
                if (dir != 0)
                {
                    int names = Marshal.ReadInt32(b, (int)dir + 0x18);
                    uint functions = (uint)Marshal.ReadInt32(b, (int)dir + 0x1C);
                    uint namePtrs = (uint)Marshal.ReadInt32(b, (int)dir + 0x20);
                    uint ordinals = (uint)Marshal.ReadInt32(b, (int)dir + 0x24);
                    for (int i = 0; i < names && i < 20000; i++)
                    {
                        uint nameRva = (uint)Marshal.ReadInt32(b, (int)(namePtrs + i * 4));
                        ushort ordinal = (ushort)Marshal.ReadInt16(b, (int)(ordinals + i * 2));
                        uint rva = (uint)Marshal.ReadInt32(b, (int)(functions + ordinal * 4));
                        string? n = Marshal.PtrToStringAnsi(b + (int)nameRva);
                        if (n != null) list.Add((rva, n));
                    }
                }
            }
            catch { }
            var result = list.ToArray();
            Exports[name] = result;
            return result;
        }
    }

    static double Seconds(long ticks) => (double)ticks / Stopwatch.Frequency;

    [StructLayout(LayoutKind.Sequential)]
    struct ThreadBasicInformation
    {
        public int ExitStatus;
        public IntPtr TebBaseAddress;
        public IntPtr ClientIdProcess;
        public IntPtr ClientIdThread;
        public IntPtr AffinityMask;
        public int Priority;
        public int BasePriority;
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
    [DllImport("kernel32.dll")] static extern uint SuspendThread(IntPtr thread);
    [DllImport("kernel32.dll")] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] static extern bool GetThreadContext(IntPtr thread, IntPtr context);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(IntPtr process, IntPtr address, IntPtr buffer, IntPtr size, out IntPtr read);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationThread(IntPtr thread, int infoClass, ref ThreadBasicInformation info, int size, out int returned);
}

/// <summary>
/// Names for Earmark's own (just-in-time compiled) code on a stack: listens to .NET's method-compiled events and
/// keeps each method's code address range. Started first thing at launch.
/// </summary>
sealed class JitMap : EventListener
{
    static JitMap? _instance;
    static readonly object Gate = new();
    static readonly List<(ulong Start, ulong End, string Name)> Methods = new();

    public static void Start()
    {
        try { _instance ??= new JitMap(); }
        catch { /* diagnostics only */ }
    }

    public static string? Name(ulong address)
    {
        lock (Gate)
        {
            int lo = 0, hi = Methods.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                var m = Methods[mid];
                if (address < m.Start) hi = mid - 1;
                else if (address >= m.End) lo = mid + 1;
                else return $"{m.Name}+0x{address - m.Start:X}";
            }
        }
        return null;
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x10); // JIT
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        try
        {
            if (e.EventName == null || !e.EventName.StartsWith("MethodLoadVerbose", StringComparison.Ordinal) || e.PayloadNames == null) return;
            object? Get(string name) { int i = e.PayloadNames.IndexOf(name); return i >= 0 && e.Payload != null ? e.Payload[i] : null; }
            ulong start = Convert.ToUInt64(Get("MethodStartAddress"));
            ulong size = Convert.ToUInt64(Get("MethodSize"));
            if (start == 0 || size == 0) return;
            string name = $"{Get("MethodNamespace")}.{Get("MethodName")}";
            lock (Gate)
            {
                int lo = 0, hi = Methods.Count;
                while (lo < hi) { int mid = (lo + hi) / 2; if (Methods[mid].Start < start) lo = mid + 1; else hi = mid; }
                // A method compiled again (tiering) replaces nothing: its old code may still be on a stack.
                Methods.Insert(lo, (start, start + size, name));
            }
        }
        catch { }
    }
}
