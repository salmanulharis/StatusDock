using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using StatusDock.Core.Ipc;

namespace StatusDock.Bridge;

/// <summary>
/// Usage (configured by StatusDock in Claude Code settings):
///   statusdock-bridge.exe hook                 — async hook handler (exec form). Prints nothing.
///   statusdock-bridge.exe statusline [--chain] — statusLine command. Prints one line.
/// Contract: always exit 0, hard deadline, only allowlisted metadata leaves this process,
/// and nothing is sent anywhere except a per-user local named pipe.
/// </summary>
internal static class Program
{
    private const int MaxStdinBytes = 4 * 1024 * 1024;

    private static int Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0] : "";
        var chain = args.Contains("--chain");
        var deadline = mode == "statusline" ? TimeSpan.FromSeconds(chain ? 4 : 1.5) : TimeSpan.FromSeconds(1.5);

        // Absolute safety net: whatever happens, leave quietly before the deadline.
        var timer = new Timer(_ => Environment.Exit(0), null, deadline, Timeout.InfiniteTimeSpan);
        try
        {
            var raw = ReadStdin();
            switch (mode)
            {
                case "hook": RunHook(raw); break;
                case "codex-hook":
                    if (JsonNode.Parse(raw) is JsonObject codex)
                        Send(BridgeProtocol.Envelope(BridgeProtocol.KindCodexHook,
                            BridgeProtocol.FilterCodexHook(codex), null, null));
                    break;
                case "statusline": RunStatusLine(raw, chain); break;
                case "--version": Console.Out.Write("statusdock-bridge " + typeof(Program).Assembly.GetName().Version); break;
            }
        }
        catch
        {
            // Never surface errors to Claude Code.
        }
        finally
        {
            timer.Dispose();
        }
        return 0;
    }

    private static void RunHook(string raw)
    {
        if (JsonNode.Parse(raw) is not JsonObject payload) return;
        var data = BridgeProtocol.FilterHook(payload);
        var (pid, start) = FindClaudeProcess();
        Send(BridgeProtocol.Envelope(BridgeProtocol.KindHook, data, pid, start));
    }

    private static void RunStatusLine(string raw, bool chain)
    {
        JsonObject? payload = null;
        try { payload = JsonNode.Parse(raw) as JsonObject; } catch { }

        if (payload is not null)
        {
            var data = BridgeProtocol.FilterStatusLine(payload);
            var (pid, start) = FindClaudeProcess();
            Send(BridgeProtocol.Envelope(BridgeProtocol.KindStatusLine, data, pid, start));
            if (data["rate_limits"] is JsonObject rl && rl.Count > 0) WriteUsageCache(rl);
        }

        string? text = null;
        if (chain) text = RunChained(raw);
        text ??= payload is null ? "StatusDock" : Summary(payload);
        // Claude Code reads the status line as UTF-8; never use the OEM console code page.
        using var stdout = Console.OpenStandardOutput();
        var bytes = new UTF8Encoding(false).GetBytes(text);
        stdout.Write(bytes, 0, bytes.Length);
        stdout.Flush();
    }

    private static string Summary(JsonObject p)
    {
        var parts = new List<string>();
        if (p["model"] is JsonObject m && m["display_name"] is JsonValue dn && dn.TryGetValue<string>(out var name)) parts.Add(name);
        if (p["rate_limits"] is JsonObject rl)
        {
            foreach (var (key, label) in new[] { ("five_hour", "5h"), ("seven_day", "7d") })
                if (rl[key] is JsonObject w && StatusDock.Core.Common.JsonNum.TryGet(w["used_percentage"], out var pct))
                    parts.Add($"{label} {pct:0}%");
        }
        if (p["context_window"] is JsonObject cw && StatusDock.Core.Common.JsonNum.TryGet(cw["used_percentage"], out var ctx))
            parts.Add($"ctx {ctx:0}%");
        return parts.Count == 0 ? "StatusDock" : string.Join(" · ", parts);
    }

    // ------------------------------------------------------------------ IPC

    private static void Send(JsonObject envelope)
    {
        try
        {
            var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
            using var pipe = new NamedPipeClientStream(".", BridgeProtocol.PipeName(sid), PipeDirection.Out,
                PipeOptions.CurrentUserOnly);
            pipe.Connect(200); // StatusDock not running → TimeoutException → silently dropped
            var bytes = Encoding.UTF8.GetBytes(envelope.ToJsonString() + "\n");
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
        }
        catch
        {
            // listener unavailable: drop
        }
    }

    private static void WriteUsageCache(JsonObject rateLimits)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StatusDock.Data", "data");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "claude-usage.json");
            var o = new JsonObject
            {
                ["observedAt"] = DateTimeOffset.UtcNow.ToString("O"),
                ["rate_limits"] = rateLimits.DeepClone(),
            };
            var tmp = file + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(tmp, o.ToJsonString());
            File.Move(tmp, file, overwrite: true);
        }
        catch { }
    }

    // ------------------------------------------------------------------ chained user statusLine

    private static string? RunChained(string raw)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StatusDock.Data", "data");
            var cfgFile = Path.Combine(dir, "statusline-chain.json");
            if (!File.Exists(cfgFile)) return null;
            var cfg = JsonNode.Parse(File.ReadAllText(cfgFile)) as JsonObject;
            var original = cfg?["originalStatusLineJson"] is JsonValue v && v.TryGetValue<string>(out var s) ? JsonNode.Parse(s) as JsonObject : null;
            var command = original?["command"] is JsonValue c && c.TryGetValue<string>(out var cs) ? cs : null;
            if (string.IsNullOrWhiteSpace(command)) return null;

            var psi = ShellFor(command);
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using var p = Process.Start(psi);
            if (p is null) return null;
            p.StandardInput.Write(raw);
            p.StandardInput.Close();
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(3000)) { try { p.Kill(true); } catch { } return null; }
            return p.ExitCode == 0 ? output.Result.TrimEnd('\r', '\n') : null;
        }
        catch { return null; }
    }

    /// <summary>Mirror Claude Code: Git Bash when available, otherwise PowerShell.</summary>
    private static ProcessStartInfo ShellFor(string command)
    {
        var bash = Environment.GetEnvironmentVariable("CLAUDE_CODE_GIT_BASH_PATH");
        if (string.IsNullOrEmpty(bash) || !File.Exists(bash))
        {
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "\\Programs" })
            {
                var candidate = Path.Combine(root, "Git", "bin", "bash.exe");
                if (File.Exists(candidate)) { bash = candidate; break; }
            }
        }
        if (!string.IsNullOrEmpty(bash) && File.Exists(bash))
        {
            var psi = new ProcessStartInfo(bash);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
            return psi;
        }
        var ps = new ProcessStartInfo("powershell.exe");
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", command }) ps.ArgumentList.Add(a);
        return ps;
    }

    // ------------------------------------------------------------------ helpers

    private static string ReadStdin()
    {
        using var stdin = Console.OpenStandardInput();
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        int n;
        while ((n = stdin.Read(buf, 0, buf.Length)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > MaxStdinBytes) break;
        }
        // Some Windows hosts prefix stdin with a UTF-8 byte order mark; JSON parsing rejects it.
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length).TrimStart('\uFEFF');
    }

    /// <summary>Walk up the parent chain to the owning claude process (for liveness tracking).</summary>
    private static (int? pid, long? startFileTime) FindClaudeProcess()
    {
        try
        {
            var parents = Native.ParentMap();
            var pid = Environment.ProcessId;
            for (var i = 0; i < 6; i++)
            {
                if (!parents.TryGetValue(pid, out var info)) break;
                pid = info.ParentPid;
                if (!parents.TryGetValue(pid, out var parent)) break;
                if (parent.ExeName.StartsWith("claude", StringComparison.OrdinalIgnoreCase))
                    return (pid, Native.CreationFileTime(pid));
            }
        }
        catch { }
        return (null, null);
    }
}

internal static unsafe partial class Native
{
    private const uint TH32CS_SNAPPROCESS = 0x2;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed char szExeFile[260];
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint flags, uint pid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32FirstW(nint snapshot, PROCESSENTRY32W* entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32NextW(nint snapshot, PROCESSENTRY32W* entry);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint h);

    [LibraryImport("kernel32.dll")]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(nint h, long* creation, long* exit, long* kernel, long* user);

    public readonly record struct ProcInfo(int ParentPid, string ExeName);

    public static Dictionary<int, ProcInfo> ParentMap()
    {
        var map = new Dictionary<int, ProcInfo>();
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == -1 || snap == 0) return map;
        try
        {
            PROCESSENTRY32W e = default;
            e.dwSize = (uint)sizeof(PROCESSENTRY32W);
            if (!Process32FirstW(snap, &e)) return map;
            do
            {
                var name = new string(e.szExeFile);
                map[(int)e.th32ProcessID] = new ProcInfo((int)e.th32ParentProcessID, name);
            } while (Process32NextW(snap, &e));
        }
        finally { CloseHandle(snap); }
        return map;
    }

    public static long? CreationFileTime(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == 0) return null;
        try
        {
            long c, x, k, u;
            return GetProcessTimes(h, &c, &x, &k, &u) ? c : null;
        }
        finally { CloseHandle(h); }
    }
}
