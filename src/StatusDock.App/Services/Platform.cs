using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using StatusDock.Core.Common;
using StatusDock.Core.Settings;
using StatusDock.App.Interop;

namespace StatusDock.App.Services;

/// <summary>Daily rolling log in %LOCALAPPDATA%\StatusDock\logs, 7 days retained. Never log secrets or prompts.</summary>
public sealed class FileLog : ILog
{
    private readonly string _dir;
    private readonly object _gate = new();

    public FileLog(string dir)
    {
        _dir = dir;
        try
        {
            Directory.CreateDirectory(dir);
            foreach (var f in new DirectoryInfo(dir).GetFiles("statusdock-*.log").Where(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-7)))
                f.Delete();
        }
        catch { }
    }

    public void Info(string message) => Write("INFO", message, null);
    public void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);
    public void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private void Write(string level, string message, Exception? ex)
    {
        try
        {
            var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {message}";
            if (ex is not null) line += $" | {ex.GetType().Name}: {ex.Message}";
            lock (_gate)
                File.AppendAllText(Path.Combine(_dir, $"statusdock-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine);
        }
        catch { }
    }
}

/// <summary>Secrets live in Windows Credential Manager (per user, DPAPI-protected by Windows), never in files.</summary>
public static class CredentialStore
{
    public static void Write(string target, string secret)
    {
        var bytes = Encoding.Unicode.GetBytes(secret);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var cred = new NativeMethods.CREDENTIALW
            {
                Type = NativeMethods.CRED_TYPE_GENERIC,
                TargetName = target,
                CredentialBlob = blob,
                CredentialBlobSize = (uint)bytes.Length,
                Persist = NativeMethods.CRED_PERSIST_LOCAL_MACHINE,
                UserName = Environment.UserName,
                Comment = "StatusDock",
            };
            if (!NativeMethods.CredWriteW(ref cred, 0))
                throw new InvalidOperationException($"Could not save the credential (error {Marshal.GetLastWin32Error()}).");
        }
        finally
        {
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
        }
    }

    public static string? Read(string target)
    {
        if (!NativeMethods.CredReadW(target, NativeMethods.CRED_TYPE_GENERIC, 0, out var ptr)) return null;
        try
        {
            var cred = Marshal.PtrToStructure<NativeMethods.CREDENTIALW>(ptr);
            if (cred.CredentialBlob == 0 || cred.CredentialBlobSize == 0) return null;
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.Unicode.GetString(bytes);
        }
        finally { NativeMethods.CredFree(ptr); }
    }

    public static void Delete(string target) => NativeMethods.CredDeleteW(target, NativeMethods.CRED_TYPE_GENERIC, 0);

    public static string HrmTarget(string origin)
    {
        var host = Uri.TryCreate(origin, UriKind.Absolute, out var u) ? u.Host : origin;
        return $"StatusDock/HRM/{host}";
    }
}

/// <summary>Per-user "launch at sign-in" via HKCU\...\Run. No admin rights needed.</summary>
public static class AutoStart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "StatusDock";

    public static string Command => $"\"{Environment.ProcessPath}\" --background";

    public static bool IsEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        return k?.GetValue(Name) is string;
    }

    public static void Set(bool enabled)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key, true);
        if (enabled) k.SetValue(Name, Command);
        else if (k.GetValue(Name) is not null) k.DeleteValue(Name, false);
    }

    /// <summary>Keep the registered path current (e.g. portable exe moved).</summary>
    public static void Refresh(bool enabled)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        var current = k?.GetValue(Name) as string;
        if (enabled && current != Command) Set(true);
        if (!enabled && current is not null) Set(false);
    }
}

/// <summary>
/// One StatusDock per Windows user session. A second launch signals the first instead:
/// plain launch → show the dashboard; <c>--popup</c> → toggle the taskbar popup (bindable to a hotkey).
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private readonly EventWaitHandle _popup;
    private readonly List<RegisteredWaitHandle> _waits = [];

    private SingleInstance(Mutex m, EventWaitHandle show, EventWaitHandle popup) { _mutex = m; _show = show; _popup = popup; }

    public static SingleInstance? TryAcquire(bool popupRequest = false)
    {
        var user = Environment.UserName.Replace('\\', '_');
        var mutex = new Mutex(true, $@"Local\StatusDock.Instance.{user}", out var created);
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\StatusDock.Show.{user}");
        var popup = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\StatusDock.Popup.{user}");
        if (created) return new SingleInstance(mutex, show, popup);
        (popupRequest ? popup : show).Set();
        mutex.Dispose();
        show.Dispose();
        popup.Dispose();
        return null;
    }

    public void OnActivationRequested(Action action) =>
        _waits.Add(ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => action(), null, -1, false));

    public void OnPopupRequested(Action action) =>
        _waits.Add(ThreadPool.RegisterWaitForSingleObject(_popup, (_, _) => action(), null, -1, false));

    public void Dispose()
    {
        foreach (var w in _waits) w.Unregister(null);
        try { _mutex.ReleaseMutex(); } catch { }
        _mutex.Dispose();
        _show.Dispose();
        _popup.Dispose();
    }
}

/// <summary>Process liveness with PID-reuse protection (creation time must not post-date what we know).</summary>
public static class ProcessLiveness
{
    public static unsafe bool? IsAlive(int? pid, long? expectedStartFileTime, DateTimeOffset? sessionStartedAt)
    {
        if (pid is null or <= 0) return null;
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid.Value);
        if (h == 0)
        {
            var err = Marshal.GetLastPInvokeError();
            return err == 5 ? null : false; // access denied → can't tell; otherwise gone
        }
        try
        {
            uint code;
            if (NativeMethods.GetExitCodeProcess(h, &code) && code != NativeMethods.STILL_ACTIVE) return false;
            long c, x, k, u;
            if (!NativeMethods.GetProcessTimes(h, &c, &x, &k, &u)) return true;
            if (expectedStartFileTime is { } exp) return Math.Abs(c - exp) < TimeSpan.TicksPerSecond * 2;
            if (sessionStartedAt is { } started)
                return DateTimeOffset.FromFileTime(c) <= started.AddSeconds(30); // PID reused by a newer process?
            return true;
        }
        finally { NativeMethods.CloseHandle(h); }
    }
}

/// <summary>Opens a project in the preferred editor. Cursor/VS Code reuse an existing window for an open folder.</summary>
public static class EditorLauncher
{
    public static string? FindCursor()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Path.Combine(local, "Programs", "cursor", "Cursor.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Cursor", "Cursor.exe"),
        };
        return candidates.FirstOrDefault(File.Exists) ?? FindOnPath("cursor.cmd");
    }

    public static string? FindVsCode()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft VS Code", "Code.exe"),
        };
        return candidates.FirstOrDefault(File.Exists) ?? FindOnPath("code.cmd");
    }

    public static bool Open(string folder, EditorPreference pref, ILog log)
    {
        if (!Directory.Exists(folder)) return false;
        try
        {
            var exe = pref switch
            {
                EditorPreference.Cursor => FindCursor(),
                EditorPreference.VSCode => FindVsCode(),
                _ => null,
            };
            if (exe is null)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
                return true;
            }
            var psi = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", exe, folder } }
                : new ProcessStartInfo(exe) { ArgumentList = { folder } };
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            log.Warn("Could not open editor", ex);
            return false;
        }
    }

    /// <summary>True when the foreground window is an editor window whose title mentions the project.</summary>
    public static bool EditorFocusedOn(string projectName)
    {
        try
        {
            var hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == 0) return false;
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            using var p = Process.GetProcessById((int)pid);
            if (!p.ProcessName.Equals("Cursor", StringComparison.OrdinalIgnoreCase) && !p.ProcessName.Equals("Code", StringComparison.OrdinalIgnoreCase))
                return false;
            var buf = new char[512];
            var n = NativeMethods.GetWindowText(hwnd, buf, buf.Length);
            return new string(buf, 0, n).Contains(projectName, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static string? FindOnPath(string file)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var full = Path.Combine(dir.Trim(), file);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }
}
