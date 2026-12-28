using System.Text.Json;
using System.Text.Json.Serialization;

namespace StatusDock.Core.Common;

public interface IClock
{
    DateTimeOffset Now { get; }
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();
    public DateTimeOffset Now => DateTimeOffset.Now;
}

/// <summary>Well-known per-user locations. Nothing here is machine- or user-name specific.</summary>
public sealed class AppPaths
{
    public AppPaths(string root) => Root = root;

    /// <summary>%LOCALAPPDATA%\StatusDock (shared with the installer root; data lives in sub-folders).</summary>
    /// <summary>
    /// The real per-user data root, %LOCALAPPDATA%\StatusDock.Data. Deliberately not configurable through the
    /// environment: an alternative folder alone does not isolate an instance (credentials, Claude Code settings and
    /// the network stay real). Isolated runs use <see cref="Runtime.DemoEnvironment"/> (<c>--demo</c>).
    /// </summary>
    public static string ProductionRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StatusDock.Data");

    public static AppPaths Default { get; } = new(ProductionRoot);

    public string Root { get; }
    public string DataDir => Path.Combine(Root, "data");
    public string LogsDir => Path.Combine(Root, "logs");
    public string BinDir => Path.Combine(Root, "bin");
    public string BackupDir => Path.Combine(DataDir, "backups");
    public string SettingsFile => Path.Combine(DataDir, "settings.json");
    public string SessionsFile => Path.Combine(DataDir, "sessions.json");
    public string ActivityFile => Path.Combine(DataDir, "activity.jsonl");
    public string UsageCacheFile => Path.Combine(DataDir, "claude-usage.json");
    public string HrmCacheFile => Path.Combine(DataDir, "hrm-cache.json");
    public string IntegrationManifestFile => Path.Combine(DataDir, "claude-integration.json");
    public string StatusLineChainFile => Path.Combine(DataDir, "statusline-chain.json");
    public string BridgeExe => Path.Combine(BinDir, "statusdock-bridge.exe");

    public void EnsureCreated()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(BinDir);
        Directory.CreateDirectory(BackupDir);
    }
}

public static class AtomicFile
{
    /// <summary>Write via temp file + replace, so readers never see a partial file.</summary>
    public static void WriteAllText(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>For state files nobody edits by hand (about 30 % smaller).</summary>
    public static readonly JsonSerializerOptions Compact = new(Options) { WriteIndented = false };

    public static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}

/// <summary>Bounded exponential backoff. Never retries faster than <see cref="Min"/> or slower than <see cref="Max"/>.</summary>
public sealed class Backoff(TimeSpan min, TimeSpan max)
{
    public TimeSpan Min { get; } = min;
    public TimeSpan Max { get; } = max;
    public int Failures { get; private set; }

    public TimeSpan NextDelay()
    {
        Failures++;
        var ms = Min.TotalMilliseconds * Math.Pow(2, Math.Min(Failures - 1, 16));
        return TimeSpan.FromMilliseconds(Math.Min(ms, Max.TotalMilliseconds));
    }

    public void Reset() => Failures = 0;
}

/// <summary>Minimal logging abstraction; the app supplies a file logger. Never log secrets.</summary>
public interface ILog
{
    void Info(string message);
    void Warn(string message, Exception? ex = null);
    void Error(string message, Exception? ex = null);
}

public sealed class NullLog : ILog
{
    public static readonly NullLog Instance = new();
    public void Info(string message) { }
    public void Warn(string message, Exception? ex = null) { }
    public void Error(string message, Exception? ex = null) { }
}

public static class TimeFormat
{
    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalMinutes < 1) return $"{(int)t.TotalSeconds}s";
        if (t.TotalHours < 1) return $"{(int)t.TotalMinutes}m";
        if (t.TotalDays < 1) return $"{(int)t.TotalHours}h {t.Minutes:D2}m";
        return $"{(int)t.TotalDays}d {t.Hours}h";
    }

    /// <summary>Elapsed time for something ongoing, with seconds under an hour so it visibly ticks ("2m 05s").</summary>
    public static string Elapsed(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalMinutes < 1) return $"{(int)t.TotalSeconds}s";
        if (t.TotalHours < 1) return $"{(int)t.TotalMinutes}m {t.Seconds:D2}s";
        return Duration(t);
    }

    public static string Minutes(int minutes) => $"{minutes / 60}h {Math.Abs(minutes % 60):D2}m";
    /// <summary>Clock-style duration for the taskbar: 5 → "0:05", 225 → "3:45", 615 → "10:15".</summary>
    public static string Clock(int minutes) => minutes < 0 ? "0:00" : $"{minutes / 60}:{minutes % 60:D2}";

    public static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var d = now - at;
        if (d.TotalSeconds < 45) return "just now";
        return Duration(d) + " ago";
    }
}

