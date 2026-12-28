using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

// sdbench <StatusDock.exe> [--warmup s] [--sample s] [--label x] [-- app args]
// Runs the app in a job object, so CPU, I/O and process counts include helpers that have already exited.
// Ends it with WM_QUERYENDSESSION (the normal WPF shutdown path) and reports leftovers. Prints one JSON line.
int Arg(string n, int d) { var i = Array.IndexOf(args, n); return i > 0 ? int.Parse(args[i + 1]) : d; }
string Str(string n, string d) { var i = Array.IndexOf(args, n); return i > 0 ? args[i + 1] : d; }
var split = Array.IndexOf(args, "--");
var appArgs = split < 0 ? [] : args[(split + 1)..];
int warm = Arg("--warmup", 15), sample = Arg("--sample", 30);

var job = Native.CreateJobObjectW(0, null);
var psi = new ProcessStartInfo(args[0]) { UseShellExecute = false };
foreach (var a in appArgs) psi.ArgumentList.Add(a);
var sw = Stopwatch.StartNew();
using var p = Process.Start(psi)!;
Native.AssignProcessToJobObject(job, p.Handle);
double? tray = null, strip = null, allStrips = null;
var strips = 0;
var started = p.StartTime;
while (sw.Elapsed.TotalSeconds < warm)
{
    var (n, trayHwnd) = Windows(p.Id);
    var t = (DateTime.Now - started).TotalMilliseconds;
    if (tray is null && trayHwnd != 0 && Native.HasIcon(trayHwnd)) tray = t;
    if (n > 0) strip ??= t;
    if (n > strips) { strips = n; allStrips = t; }
    Thread.Sleep(sw.Elapsed.TotalSeconds < 5 ? 5 : 250);
    if (p.HasExited) { Console.WriteLine($"exited early: {p.ExitCode}"); return 1; }
}
p.Refresh();
var a0 = Native.Account(job); var c0 = p.TotalProcessorTime; Native.GetProcessIoCounters(p.Handle, out var io0); var t0 = sw.Elapsed;
double maxPriv = 0, maxTree = 0, sumPriv = 0, sumPws = 0, sumWs = 0, sumTree = 0, sumTreePws = 0; var k = 0; uint maxProc = 0;
while ((sw.Elapsed - t0).TotalSeconds < sample)
{
    var (priv, ws, pws) = Native.Mem(p.Handle);
    double tree = 0, treePws = 0; var ids = Native.Pids(job);
    foreach (var id in ids)
    {
        var h = Native.OpenProcess(0x1000, false, id);
        if (h == 0) continue;
        var m = Native.Mem(h); tree += m.priv; treePws += m.pws; Native.CloseHandle(h);
    }
    maxPriv = Math.Max(maxPriv, priv); maxTree = Math.Max(maxTree, tree); maxProc = Math.Max(maxProc, (uint)ids.Count);
    sumPriv += priv; sumWs += ws; sumPws += pws; sumTree += tree; sumTreePws += treePws; k++;
    Thread.Sleep(1000);
}
p.Refresh();
var a1 = Native.Account(job); var secs = (sw.Elapsed - t0).TotalSeconds; Native.GetProcessIoCounters(p.Handle, out var io1);
var cpu = (p.TotalProcessorTime - c0).TotalMilliseconds;
int threads = p.Threads.Count, handles = p.HandleCount; var peakWs = p.PeakWorkingSet64 / 1048576.0; var peakPriv = p.PeakPagedMemorySize64 / 1048576.0;
var modules = p.Modules.Count;
var end = Stopwatch.StartNew();
Close(p.Id);
var clean = p.WaitForExit(10000);
var exitMs = end.ElapsedMilliseconds;
Thread.Sleep(500);
var left = Native.Pids(job).Count;
if (!clean || left > 0) Native.TerminateJobObject(job, 1);
double R(double v) => Math.Round(v, 1);
Console.WriteLine(JsonSerializer.Serialize(new
{
    label = Str("--label", ""), trayMs = tray is { } x ? R(x) : (double?)null, stripMs = strip is { } y ? R(y) : (double?)null, allStripsMs = allStrips is { } z ? R(z) : (double?)null, strips,
    privMB = R(sumPriv / k), privWsMB = R(sumPws / k), wsMB = R(sumWs / k), peakPrivMB = R(peakPriv), peakWsMB = R(peakWs),
    treePrivMB = R(sumTree / k), treePrivWsMB = R(sumTreePws / k), treePeakPrivMB = R(maxTree), maxProcesses = maxProc,
    sampleS = R(secs), appCpuMsPerMin = R(cpu / secs * 60), treeCpuMsPerMin = R((a1.cpuMs - a0.cpuMs) / secs * 60), launches = a1.total - a0.total, totalLaunches = a1.total,
    ioWriteOpsPerMin = R((io1.WriteOps - io0.WriteOps) / secs * 60), ioWriteKBPerMin = R((io1.WriteBytes - io0.WriteBytes) / 1024.0 / secs * 60),
    ioReadOpsPerMin = R((io1.ReadOps - io0.ReadOps) / secs * 60), ioOtherOpsPerMin = R((io1.OtherOps - io0.OtherOps) / secs * 60), threads, handles, modules, cleanExit = clean, exitMs, leftoverProcesses = left,
}));
return 0;

static (int strips, nint tray) Windows(int pid)
{
    var n = 0; nint tray = 0; var sb = new StringBuilder(64);
    Native.EnumWindows((h, _) =>
    {
        Native.GetWindowThreadProcessId(h, out var q);
        if (q != pid) return true;
        sb.Clear(); Native.GetWindowTextW(h, sb, 64); var t = sb.ToString();
        if (t == "StatusDock strip" && Native.IsWindowVisible(h)) n++;
        if (t == "StatusDockTrayWindow") tray = h;
        return true;
    }, 0);
    return (n, tray);
}
static void Close(int pid)
{
    var list = new List<nint>();
    Native.EnumWindows((h, _) => { Native.GetWindowThreadProcessId(h, out var q); if (q == pid) list.Add(h); return true; }, 0);
    foreach (var h in list) Native.SendMessageTimeoutW(h, 0x11, 0, 0, 2, 4000, out _); // WM_QUERYENDSESSION
}

static unsafe class Native
{
    public delegate bool EnumProc(nint h, nint l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc f, nint l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint h, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(nint h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll")] public static extern nint SendMessageTimeoutW(nint h, uint m, nint w, nint l, uint f, uint t, out nint r);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern nint CreateJobObjectW(nint a, string? n);
    [DllImport("kernel32.dll")] public static extern bool AssignProcessToJobObject(nint j, nint p);
    [DllImport("kernel32.dll")] public static extern bool TerminateJobObject(nint j, uint c);
    [DllImport("kernel32.dll")] static extern bool QueryInformationJobObject(nint j, int c, void* p, int n, out int r);
    [DllImport("kernel32.dll")] public static extern nint OpenProcess(uint a, bool i, int pid);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(nint h);
    [DllImport("kernel32.dll")] static extern bool K32GetProcessMemoryInfo(nint h, void* p, int n);
    [DllImport("kernel32.dll")] public static extern bool GetProcessIoCounters(nint h, out Io io);
    [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref Nid id, out Rect r);
    public struct Io { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    struct Rect { public int L, T, R, B; }
    struct Nid { public uint cb; public nint hwnd; public uint id; public Guid g; }
    public static bool HasIcon(nint h) { var n = new Nid { cb = (uint)sizeof(Nid), hwnd = h, id = 1 }; return Shell_NotifyIconGetRect(ref n, out _) == 0; }
    // PROCESS_MEMORY_COUNTERS_EX2: PrivateUsage at 72, PrivateWorkingSetSize at 80.
    public static (double priv, double ws, double pws) Mem(nint h)
    {
        var b = stackalloc byte[96]; *(uint*)b = 96;
        if (!K32GetProcessMemoryInfo(h, b, 96)) return default;
        return (*(ulong*)(b + 72) / 1048576.0, *(ulong*)(b + 16) / 1048576.0, *(ulong*)(b + 80) / 1048576.0);
    }
    public static (double cpuMs, uint total) Account(nint j)
    {
        var b = stackalloc byte[48]; QueryInformationJobObject(j, 1, b, 48, out _);
        return ((*(long*)b + *(long*)(b + 8)) / 10000.0, *(uint*)(b + 36));
    }
    public static List<int> Pids(nint j)
    {
        var b = stackalloc byte[8 + 8 * 256]; QueryInformationJobObject(j, 3, b, 8 + 8 * 256, out _);
        var l = new List<int>(); for (var i = 0; i < *(uint*)(b + 4); i++) l.Add((int)*(long*)(b + 8 + 8 * i)); return l;
    }
}
