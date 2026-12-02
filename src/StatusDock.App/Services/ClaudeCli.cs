using System.Diagnostics;
using System.Text.RegularExpressions;
using StatusDock.Core.Claude;
using StatusDock.Core.Common;
using StatusDock.Core.Sessions;

namespace StatusDock.App.Services;

public sealed record ClaudeCliInfo(string Path, Version? Version, string Source);

/// <summary>
/// Locates a Claude Code executable and runs the documented, read-only <c>claude agents --json --all</c>.
/// Candidates: user override, PATH, ~/.local/bin, and the Claude Code extension's bundled binary in
/// Cursor / VS Code (highest version first). Nothing here modifies Claude Code or its configuration.
/// </summary>
public sealed partial class ClaudeCli
{
    private readonly ILog _log;
    private ClaudeCliInfo? _selected;
    private DateTimeOffset _selectedAt;

    public ClaudeCli(ILog log) => _log = log;

    public string? Override { get; set; }
    /// <summary>Demo mode: a fixed session list. When set, no Claude Code executable is ever located or started.</summary>
    public Func<IReadOnlyList<AgentEntry>>? DemoSource { get; init; }
    public ClaudeCliInfo? Selected => _selected;
    public string? LastError { get; private set; }
    public TimeSpan? LastDuration { get; private set; }
    public DateTimeOffset? LastSuccessAt { get; private set; }

    public static IEnumerable<ClaudeCliInfo> Candidates(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            yield return new ClaudeCliInfo(overridePath, null, "Settings override");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var ext = new List<ClaudeCliInfo>();
        foreach (var root in new[] { ".cursor", ".vscode", ".vscode-insiders", ".windsurf" })
        {
            var dir = Path.Combine(home, root, "extensions");
            if (!Directory.Exists(dir)) continue;
            foreach (var d in Directory.EnumerateDirectories(dir, "anthropic.claude-code-*"))
            {
                var exe = Path.Combine(d, "resources", "native-binary", "claude.exe");
                if (!File.Exists(exe)) continue;
                var m = VersionInName().Match(Path.GetFileName(d));
                ext.Add(new ClaudeCliInfo(exe, m.Success && Version.TryParse(m.Groups[1].Value, out var v) ? v : null,
                    $"Claude Code extension ({root.TrimStart('.')})"));
            }
        }

        var cli = new List<ClaudeCliInfo>();
        var local = Path.Combine(home, ".local", "bin", "claude.exe");
        if (File.Exists(local)) cli.Add(new ClaudeCliInfo(local, null, "Claude Code CLI"));
        var onPath = Platform.FindOnPathExe("claude.exe");
        if (onPath is not null && !string.Equals(onPath, local, StringComparison.OrdinalIgnoreCase))
            cli.Add(new ClaudeCliInfo(onPath, null, "Claude Code CLI (PATH)"));

        // Prefer the newest known version; unknown-version CLIs are probed after versioned extension binaries.
        foreach (var c in ext.OrderByDescending(e => e.Version)) yield return c;
        foreach (var c in cli) yield return c;
    }

    /// <summary>Pick the first candidate whose <c>agents --json</c> works. Cached for an hour.</summary>
    public async Task<ClaudeCliInfo?> SelectAsync(CancellationToken ct, bool force = false)
    {
        if (DemoSource is not null) return _selected = new ClaudeCliInfo("(demo)", null, "Demo data");
        if (!force && _selected is not null && DateTimeOffset.Now - _selectedAt < TimeSpan.FromHours(1) && File.Exists(_selected.Path))
            return _selected;
        foreach (var c in Candidates(Override))
        {
            var (ok, _, err) = await RunAgentsAsync(c.Path, ct);
            if (ok)
            {
                _selected = c.Version is null ? c with { Version = await ProbeVersionAsync(c.Path, ct) } : c;
                _selectedAt = DateTimeOffset.Now;
                _log.Info($"Claude CLI selected: {_selected.Source} {_selected.Version}");
                return _selected;
            }
            _log.Warn($"Claude CLI candidate rejected ({c.Source}): {err}");
        }
        _selected = null;
        LastError = "No Claude Code installation with 'claude agents --json' support was found.";
        return null;
    }

    public async Task<IReadOnlyList<AgentEntry>?> ListSessionsAsync(CancellationToken ct)
    {
        if (DemoSource is not null)
        {
            _selected = new ClaudeCliInfo("(demo)", null, "Demo data");
            LastSuccessAt = DateTimeOffset.Now;
            LastError = null;
            return DemoSource();
        }
        var cli = await SelectAsync(ct);
        if (cli is null) return null;
        var sw = Stopwatch.StartNew();
        var (ok, output, err) = await RunAgentsAsync(cli.Path, ct);
        LastDuration = sw.Elapsed;
        if (!ok)
        {
            LastError = err;
            _selected = null; // re-probe next time
            return null;
        }
        try
        {
            var list = AgentEntry.ParseList(output);
            LastError = null;
            LastSuccessAt = DateTimeOffset.Now;
            return list;
        }
        catch (Exception ex)
        {
            LastError = "Unexpected 'claude agents --json' output: " + ex.Message;
            return null;
        }
    }

    private static async Task<(bool ok, string output, string? error)> RunAgentsAsync(string exe, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            foreach (var a in new[] { "agents", "--json", "--all" }) psi.ArgumentList.Add(a);
            psi.Environment["DISABLE_AUTOUPDATER"] = "1";
            psi.Environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
            using var p = Process.Start(psi)!;
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                return (false, "", "timed out");
            }
            var output = (await stdout).Trim();
            if (p.ExitCode != 0) return (false, output, $"exit code {p.ExitCode}: {Clip(await stderr)}");
            if (!output.StartsWith('[')) return (false, output, "output is not a JSON array");
            return (true, output, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, "", ex.Message);
        }
    }

    /// <summary>Process id of a running usage report, so its short-lived session file can be ignored.</summary>
    public int? UsageProbePid { get; private set; }

    /// <summary>
    /// Arguments for the usage check. All constants, passed as an argument list with no shell (a shell can rewrite
    /// "/usage", turning it into an ordinary prompt). <see cref="UsageReport.ProbeArguments"/> explains each safeguard.
    /// </summary>
    public static IReadOnlyList<string> UsageProbeArguments => UsageReport.ProbeArguments;

    /// <summary>
    /// Runs Claude Code's documented local <c>/usage</c> command in print mode and returns only its structured
    /// <c>usage_report</c>. No model turn and no tokens (verified: num_turns 0, cost 0). The output is read line by line:
    /// anything that isn't the local command (a model reply, thinking, a different model, a missing /usage command) stops
    /// the process at once. The output is never logged or stored: besides the report it contains local project paths and
    /// request statistics.
    /// </summary>
    public async Task<(UsageReportResult? result, string? error, TimeSpan duration)> RunUsageReportAsync(string workDir, CancellationToken ct)
    {
        if (DemoSource is not null) return (null, "Not available in demo mode", TimeSpan.Zero);
        var cli = await SelectAsync(ct);
        if (cli is null) return (null, LastError ?? "Claude Code not found", TimeSpan.Zero);
        var sw = Stopwatch.StartNew();
        try
        {
            Directory.CreateDirectory(workDir);
            var psi = new ProcessStartInfo(cli.Path)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                WorkingDirectory = workDir,
            };
            foreach (var a in UsageProbeArguments) psi.ArgumentList.Add(a);
            psi.Environment["DISABLE_AUTOUPDATER"] = "1";
            // Not CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC: reading the plan's usage is the network call we want.
            using var p = Process.Start(psi)!;
            UsageProbePid = p.Id;
            try { p.PriorityClass = ProcessPriorityClass.Idle; } catch { }
            p.StandardInput.Close();
            var stderr = p.StandardError.ReadToEndAsync(ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(45));
            var output = new System.Text.StringBuilder();
            string? stopped = null;
            try
            {
                while (await p.StandardOutput.ReadLineAsync(cts.Token) is { } line)
                {
                    output.Append(line).Append('\n');
                    if (UsageReport.SafetyViolation(line) is { } why)
                    {
                        stopped = why;
                        try { p.Kill(true); } catch { }
                        break;
                    }
                }
                await p.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { p.Kill(true); } catch { }
                return (null, "timed out", sw.Elapsed);
            }
            _ = await stderr; // drained, never surfaced (may echo local details)
            if (stopped is not null)
                return (new UsageReportResult(false, [], $"Stopped Claude Code: {stopped}", UsageReportOutcome.SafetyStop), null, sw.Elapsed);
            var result = UsageReport.Parse(output.ToString(), DateTimeOffset.Now);
            if (!result.Found && result.Outcome == UsageReportOutcome.NoReport && p.ExitCode != 0) return (null, $"exit code {p.ExitCode}", sw.Elapsed);
            return (result, null, sw.Elapsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, ex.Message, sw.Elapsed);
        }
        finally
        {
            UsageProbePid = null;
        }
    }

    private static async Task<Version?> ProbeVersionAsync(string exe, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            psi.Environment["DISABLE_AUTOUPDATER"] = "1";
            using var p = Process.Start(psi)!;
            var o = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            var m = VersionText().Match(o);
            return m.Success && Version.TryParse(m.Value, out var v) ? v : null;
        }
        catch { return null; }
    }

    private static string Clip(string s) => s.Length > 200 ? s[..200] : s.Trim();

    [GeneratedRegex(@"claude-code-(\d+\.\d+\.\d+)")]
    private static partial Regex VersionInName();

    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex VersionText();
}

internal static class Platform
{
    public static string? FindOnPathExe(string file) => EditorLauncher.FindOnPath(file);
}
