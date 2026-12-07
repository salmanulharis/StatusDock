using System.Diagnostics;
using System.Text;
using System.Text.Json;
using StatusDock.Core.Codex;
using StatusDock.Core.Common;

namespace StatusDock.App.Services;

/// <param name="locate">Finds the Codex executable; tests and diagnostics can substitute it.</param>
public sealed class CodexUsageMonitor(string cachePath, Func<string?>? locate = null)
{
    private readonly SemaphoreSlim _wake = new(0, 1);
    private volatile bool _enabled;
    private CancellationTokenSource? _attempt;
    private readonly object _gate = new();

    public event Action? Changed;
    public CodexUsage? Usage { get; private set; }
    public string Status { get; private set; } = "Disabled";
    public DateTimeOffset? LastSuccess { get; private set; }
    public DateTimeOffset? LastAttempt { get; private set; }
    public DateTimeOffset? NextAttempt { get; private set; }
    /// <summary>The Codex executable used for the App Server, and the version it reported (diagnostics only).</summary>
    public string? Executable { get; private set; }
    public string? ServerVersion { get; private set; }

    public void Configure(bool enabled)
    {
        lock (_gate)
        {
            if (_enabled == enabled) return;
            _enabled = enabled;
            if (!enabled) _attempt?.Cancel();
        }
        Refresh();
    }

    public void Refresh()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            try
            {
                if (File.Exists(cachePath))
                    Usage = JsonSerializer.Deserialize<CodexUsage>(File.ReadAllText(cachePath));
            }
            catch (IOException) { }
            catch (JsonException) { }
            catch (UnauthorizedAccessException) { }

            var failures = 0;
            var next = DateTimeOffset.MinValue;
            Client? client = null;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    if (!_enabled)
                    {
                        client?.Dispose();
                        client = null;
                        Status = "Disabled";
                        next = DateTimeOffset.MinValue;
                        Changed?.Invoke();
                        await _wake.WaitAsync(stop);
                        continue;
                    }

                    NextAttempt = next == DateTimeOffset.MinValue ? null : next;
                    var delay = next - DateTimeOffset.UtcNow;
                    if (delay > TimeSpan.Zero)
                        await _wake.WaitAsync(delay, stop);
                    var cooldown = LastAttempt?.AddSeconds(15) - DateTimeOffset.UtcNow;
                    if (cooldown is { } remaining && remaining > TimeSpan.Zero)
                        await Task.Delay(remaining, stop);
                    _wake.Wait(0);

                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    lock (_gate)
                    {
                        if (!_enabled) continue;
                        _attempt = attempt;
                    }
                    attempt.CancelAfter(TimeSpan.FromSeconds(25));
                    try
                    {
                        LastAttempt = DateTimeOffset.UtcNow;
                        Status = "Syncing";
                        Changed?.Invoke();
                        if (client is null)
                        {
                            var executable = (locate ?? FindExecutable)();
                            Executable = executable;
                            if (string.IsNullOrWhiteSpace(executable))
                                throw new InvalidOperationException("Codex not found. Install the Codex extension in Cursor or VS Code, the Codex CLI, or the Codex app.");
                            client = new Client(executable, PublishNotification);
                            ServerVersion = await client.Initialize(attempt.Token);
                        }

                        var result = await client.Request("account/rateLimits/read", null, attempt.Token);
                        var snapshot = CodexUsage.Read(result, DateTimeOffset.UtcNow)
                            ?? throw new InvalidOperationException("Codex returned no quota data");
                        Publish(snapshot);
                        failures = 0;
                        next = DateTimeOffset.UtcNow.AddMinutes(3);
                        var reset = snapshot.Windows.Select(w => w.Reset)
                            .Where(t => t > DateTimeOffset.UtcNow).Min();
                        if (reset is { } due && due.AddSeconds(3) < next)
                            next = due.AddSeconds(3);
                    }
                    catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or
                        OperationCanceledException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
                    {
                        client?.Dispose();
                        client = null;
                        if (_enabled && !stop.IsCancellationRequested)
                        {
                            Status = ex switch
                            {
                                InvalidOperationException => ex.Message,
                                OperationCanceledException => "Codex request timed out",
                                _ => "Codex App Server unavailable"
                            };
                            next = DateTimeOffset.UtcNow.AddSeconds(Math.Min(300, 30 * Math.Pow(2, Math.Min(failures++, 4))));
                            Changed?.Invoke();
                        }
                    }
                    finally
                    {
                        lock (_gate) _attempt = null;
                    }
                }
            }
            finally { client?.Dispose(); }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private void PublishNotification(JsonElement payload)
    {
        var previous = Usage;
        var snapshot = CodexUsage.Read(payload, DateTimeOffset.UtcNow, previous);
        if (snapshot is null) return;
        if (previous is not null && previous.Credits == snapshot.Credits && previous.ResetCredits == snapshot.ResetCredits &&
            previous.Windows.Select(w => w with { Observed = default }).ToHashSet()
                .SetEquals(snapshot.Windows.Select(w => w with { Observed = default })))
            return;
        Publish(snapshot);
    }

    private void Publish(CodexUsage snapshot)
    {
        lock (_gate)
        {
            if (!_enabled || LastSuccess > snapshot.Observed) return;
            Usage = snapshot;
            LastSuccess = snapshot.Observed;
            Status = "Connected";
            try { AtomicFile.WriteAllText(cachePath, JsonSerializer.Serialize(snapshot)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        Changed?.Invoke();
    }

    public static string? FindExecutable()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
            System.Runtime.InteropServices.Architecture.Arm64 ? "windows-aarch64" : "windows-x86_64";

        foreach (var editor in new[] { ".cursor", ".vscode", ".vscode-insiders" })
        {
            var directory = Path.Combine(home, editor, "extensions");
            if (!Directory.Exists(directory)) continue;
            foreach (var extension in Directory.EnumerateDirectories(directory, "openai.chatgpt-*")
                         .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.Combine(extension, "bin", arch, "codex.exe");
                if (File.Exists(path)) return path;
            }
        }

        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(entry)) continue;
            var path = Path.Combine(entry, "codex.exe");
            if (File.Exists(path)) return path;
        }

        var windowsApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        foreach (var process in Process.GetProcessesByName("codex"))
        {
            using (process)
            {
                try
                {
                    var executable = process.MainModule?.FileName;
                    if (executable is not null &&
                        executable.StartsWith(Path.Combine(windowsApps, "OpenAI.Codex_"), StringComparison.OrdinalIgnoreCase) &&
                        executable.EndsWith(@"\app\resources\codex.exe", StringComparison.OrdinalIgnoreCase))
                        return executable;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        return null;
    }

    private sealed class Client : IDisposable
    {
        private readonly Process _process;
        private readonly Action<JsonElement> _notification;
        private readonly CancellationTokenSource _exit = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        private int _id;

        public Client(string executable, Action<JsonElement> notification)
        {
            _notification = notification;
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            start.ArgumentList.Add("app-server");
            start.ArgumentList.Add("--disable");
            start.ArgumentList.Add("plugins");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("analytics.enabled=false");
            _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Codex App Server");
            _process.ErrorDataReceived += (_, _) => { };
            _process.BeginErrorReadLine();
            _ = ReadAsync(_exit.Token);
        }

        /// <summary>Returns the server's user agent (it names the Codex version) when reported.</summary>
        public async Task<string?> Initialize(CancellationToken token)
        {
            var result = await Request("initialize", new { clientInfo = new { name = "statusdock", title = "StatusDock", version = AppHost.AppVersion } }, token);
            await Send(new { method = "initialized" }, token);
            // e.g. "statusdock/0.174.0-alpha.17 (Windows ...)": the version follows the first slash.
            var agent = result.Field("userAgent").String();
            var version = agent?.Split(' ', 2)[0].Split('/') is [_, { Length: > 0 and <= 40 } v] ? v : null;
            return version is null ? null : "Codex " + version;
        }

        public async Task<JsonElement> Request(string method, object? parameters, CancellationToken token)
        {
            var id = ++_id;
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = completion;
            try
            {
                if (_process.HasExited || _exit.IsCancellationRequested)
                    throw new IOException("Codex closed its stdio connection");
                if (parameters is null) await Send(new { id, method }, token);
                else await Send(new { id, method, @params = parameters }, token);
                return await completion.Task.WaitAsync(token);
            }
            finally { _pending.TryRemove(id, out _); }
        }

        private async Task Send(object payload, CancellationToken token)
        {
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(payload).AsMemory(), token);
            await _process.StandardInput.FlushAsync(token);
        }

        private async Task ReadAsync(CancellationToken token)
        {
            try
            {
                while (await _process.StandardOutput.ReadLineAsync(token) is { } line)
                {
                    using var document = JsonDocument.Parse(line);
                    var message = document.RootElement;
                    var id = message.Field("id");
                    var method = message.Field("method").String();
                    if (id.ValueKind == JsonValueKind.Undefined && method == "account/rateLimits/updated")
                        _notification(message.Field("params"));
                    if (method is not null || id.ValueKind != JsonValueKind.Number ||
                        !id.TryGetInt32(out var number) || !_pending.TryGetValue(number, out var completion))
                        continue;

                    var error = message.Field("error");
                    if (error.ValueKind == JsonValueKind.Object)
                    {
                        var codeField = error.Field("code");
                        var code = codeField.ValueKind == JsonValueKind.Number ? codeField.GetRawText() : "";
                        var detail = error.Field("message").String() ?? "";
                        var status = code == "-32601" ? "Installed Codex does not support account rate limits" :
                            detail.Contains("sign in", StringComparison.OrdinalIgnoreCase) ||
                            detail.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
                            detail.Contains("ChatGPT", StringComparison.OrdinalIgnoreCase)
                                ? "Codex usage unavailable. Check ChatGPT sign-in and connectivity."
                                : "Codex could not read account usage";
                        completion.TrySetException(new InvalidOperationException(status));
                    }
                    else completion.TrySetResult(message.Field("result").Clone());
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or OperationCanceledException) { }
            finally
            {
                foreach (var request in _pending.Values)
                    request.TrySetException(new IOException("Codex closed its stdio connection"));
            }
        }

        public void Dispose()
        {
            _exit.Cancel();
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            _process.Dispose();
            _exit.Dispose();
        }
    }
}
