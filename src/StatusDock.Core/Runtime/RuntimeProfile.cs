using StatusDock.Core.Common;
using StatusDock.Core.Sessions;
using StatusDock.Core.Settings;

namespace StatusDock.Core.Runtime;

/// <summary>Secret storage. Production: Windows Credential Manager. Demo: in memory only, never touching Windows.</summary>
public interface ICredentialStore
{
    string? Read(string target);
    void Write(string target, string secret);
    void Delete(string target);
}

/// <summary>Process-local secrets (demo mode and tests). Nothing is persisted or shared with Windows.</summary>
public sealed class InMemoryCredentialStore : ICredentialStore
{
    private readonly Dictionary<string, string> _secrets = new(StringComparer.OrdinalIgnoreCase);
    public string? Read(string target) { lock (_secrets) return _secrets.GetValueOrDefault(target); }
    public void Write(string target, string secret) { lock (_secrets) _secrets[target] = secret; }
    public void Delete(string target) { lock (_secrets) _secrets.Remove(target); }
}

public static class HrmCredentials
{
    /// <summary>Credential target for an HRM origin: <c>StatusDock/HRM/&lt;host&gt;</c>.</summary>
    public static string Target(string origin)
    {
        var host = Uri.TryCreate(origin, UriKind.Absolute, out var u) ? u.Host : origin;
        return $"StatusDock/HRM/{host}";
    }
}

/// <summary>
/// Everything that differs between the real app and demo mode, decided once at startup. Production and demo are
/// built by separate factories; there is no code path that turns a failed demo into a production profile.
/// </summary>
public sealed class RuntimeProfile
{
    private RuntimeProfile() { }

    public required bool IsDemo { get; init; }
    public required AppPaths Paths { get; init; }
    public required ICredentialStore Credentials { get; init; }
    /// <summary>Claude Code settings file used by the integration (demo: a dummy file inside the demo folder).</summary>
    public required string ClaudeSettingsPath { get; init; }
    /// <summary>HTTP handler for HRM. Null = real network (production only). Demo: <see cref="DemoHttpHandler"/>.</summary>
    public HttpMessageHandler? HrmHandler { get; init; }
    /// <summary>Demo: fixed session list; no Claude Code process is ever started.</summary>
    public Func<IReadOnlyList<AgentEntry>>? SessionSource { get; init; }
    public bool AllowAutostart { get; init; }
    public bool AllowBridge { get; init; }
    public bool AllowUpdates { get; init; }
    public bool AllowClaudeIntegrationChanges { get; init; }
    /// <summary>Single-instance name suffix, so a demo never interferes with (or replaces) the real instance.</summary>
    public required string InstanceName { get; init; }
    /// <summary>Demo folder to delete on exit (null in production).</summary>
    public string? DeleteOnExit { get; init; }

    public static RuntimeProfile Production(ICredentialStore windowsCredentials, string claudeSettingsPath) => new()
    {
        IsDemo = false,
        Paths = AppPaths.Default,
        Credentials = windowsCredentials,
        ClaudeSettingsPath = claudeSettingsPath,
        AllowAutostart = true,
        AllowBridge = true,
        AllowUpdates = true,
        AllowClaudeIntegrationChanges = true,
        InstanceName = "StatusDock",
    };

    internal static RuntimeProfile Demo(AppPaths paths, bool deleteOnExit) => new()
    {
        IsDemo = true,
        Paths = paths,
        Credentials = DemoData.CreateCredentialStore(),
        ClaudeSettingsPath = Path.Combine(paths.Root, "claude-settings.demo.json"),
        HrmHandler = new DemoHttpHandler(),
        SessionSource = DemoData.Sessions,
        AllowAutostart = false,
        AllowBridge = false,
        AllowUpdates = false,
        AllowClaudeIntegrationChanges = false,
        InstanceName = "StatusDock.Demo",
        DeleteOnExit = deleteOnExit ? paths.Root : null,
    };

    /// <summary>Settings for this profile. Demo never reads or writes the production settings file.</summary>
    public AppSettings LoadSettings() => IsDemo ? DemoData.LoadSettings(Paths.SettingsFile) : AppSettings.Load(Paths.SettingsFile);
}

public sealed class DemoInitializationException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class DemoIsolationException(string message) : InvalidOperationException(message);

/// <summary>Creates the isolated demo environment, or throws. It never returns, or falls back to, production.</summary>
public static class DemoEnvironment
{
    public const string MarkerFile = ".statusdock-demo";

    /// <param name="folder">Demo data folder; default: a fresh folder under %TEMP%\StatusDock.Demo (deleted on exit).</param>
    /// <param name="productionRoot">The real data root, which the demo folder must not be, contain, or be inside.</param>
    public static RuntimeProfile Create(string? folder = null, string? productionRoot = null)
    {
        productionRoot = Path.GetFullPath(productionRoot ?? AppPaths.ProductionRoot);
        var autoFolder = string.IsNullOrWhiteSpace(folder);
        string root;
        try
        {
            root = Path.GetFullPath(autoFolder
                ? Path.Combine(Path.GetTempPath(), "StatusDock.Demo", Guid.NewGuid().ToString("N")[..12])
                : folder!);
        }
        catch (Exception ex) { throw new DemoInitializationException("Invalid demo folder.", ex); }

        if (Overlaps(root, productionRoot))
            throw new DemoInitializationException("The demo folder must be separate from StatusDock's real data folder.");

        try
        {
            if (!autoFolder && Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any()
                && !File.Exists(Path.Combine(root, MarkerFile)))
                throw new DemoInitializationException("The demo folder already contains files that aren't StatusDock demo data.");
            var paths = new AppPaths(root);
            paths.EnsureCreated();
            File.WriteAllText(Path.Combine(root, MarkerFile), "StatusDock demo data — safe to delete.");
            return RuntimeProfile.Demo(paths, deleteOnExit: autoFolder);
        }
        catch (DemoInitializationException) { throw; }
        catch (Exception ex) { throw new DemoInitializationException("Could not prepare the demo folder: " + ex.Message, ex); }
    }

    private static bool Overlaps(string a, string b)
    {
        static string N(string p) => p.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var x = N(a); var y = N(b);
        return x.StartsWith(y, StringComparison.OrdinalIgnoreCase) || y.StartsWith(x, StringComparison.OrdinalIgnoreCase);
    }
}
