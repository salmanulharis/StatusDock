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

    public static string HrmTarget(string origin) => Core.Runtime.HrmCredentials.Target(origin);
}

/// <summary>Production secret storage: Windows Credential Manager (per user, DPAPI-protected).</summary>
public sealed class WindowsCredentialStore : Core.Runtime.ICredentialStore
{
    public string? Read(string target) => CredentialStore.Read(target);
    public void Write(string target, string secret) => CredentialStore.Write(target, secret);
    public void Delete(string target) => CredentialStore.Delete(target);
}

/// <summary>Per-user "launch at sign-in" via HKCU\...\Run. No admin rights needed.</summary>
/// <summary>
/// Read-only check of whether Windows shows StatusDock's tray icon on the taskbar or hides it behind the ^ overflow.
/// Windows 11 records this per executable under HKCU\Control Panel\NotifyIconSettings (IsPromoted = 1 when visible).
/// StatusDock never writes these values: the user decides where the icon goes.
/// </summary>
public static class TrayVisibility
{
    /// <returns>true = visible on the taskbar, false = hidden in the overflow, null = unknown (e.g. Windows 10).</returns>
    public static bool? IsIconOnTaskbar()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) return null;
            using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (root is null) return null;
            foreach (var name in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(name);
                if (k?.GetValue("ExecutablePath") is not string path) continue;
                if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)) continue;
                return k.GetValue("IsPromoted") is int promoted && promoted == 1;
            }
            return null; // not registered yet
        }
        catch { return null; }
    }

    public static void OpenTaskbarSettings()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true }); }
        catch { /* settings app unavailable */ }
    }
}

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

    /// <param name="name">"StatusDock" for the real app; demo mode uses its own name so it never touches the real instance.</param>
    public static SingleInstance? TryAcquire(bool popupRequest = false, string name = "StatusDock")
    {
        var user = Environment.UserName.Replace('\\', '_');
        var mutex = new Mutex(true, $@"Local\{name}.Instance.{user}", out var created);
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.Show.{user}");
        var popup = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.Popup.{user}");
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
