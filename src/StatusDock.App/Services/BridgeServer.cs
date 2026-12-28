using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using StatusDock.Core.Common;
using StatusDock.Core.Ipc;

namespace StatusDock.App.Services;

public sealed record BridgeEnvelope(string Kind, DateTimeOffset At, int? Pid, long? PidStart, JsonObject Data);

/// <summary>
/// Receives envelopes from statusdock-bridge.exe on a per-user named pipe (CurrentUserOnly ACL).
/// Several concurrent server instances absorb bursts of hook events. Malformed input is ignored.
/// </summary>
public sealed class BridgeServer : IDisposable
{
    private const int Listeners = 4;
    private readonly CancellationTokenSource _cts = new();
    private readonly ILog _log;
    private readonly string _pipeName;

    public BridgeServer(ILog log)
    {
        _log = log;
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        _pipeName = BridgeProtocol.PipeName(sid);
    }

    public event Action<BridgeEnvelope>? Received;
    public long MessagesReceived => Interlocked.Read(ref _count);
    private long _count;

    public void Start()
    {
        for (var i = 0; i < Listeners; i++) _ = Task.Run(() => ListenLoop(_cts.Token));
        _log.Info("Bridge pipe listening");
    }

    private async Task ListenLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 64 * 1024, 64 * 1024);
                await server.WaitForConnectionAsync(ct);
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(2));
                using var ms = new MemoryStream();
                var buf = new byte[8192];
                int n;
                while ((n = await server.ReadAsync(buf, readCts.Token)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > 1024 * 1024) break;
                }
                foreach (var line in Encoding.UTF8.GetString(ms.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    Dispatch(line);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.Warn("Bridge pipe error", ex);
                try { await Task.Delay(250, ct); } catch { return; }
            }
        }
    }

    private void Dispatch(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is not JsonObject o) return;
            if (o["v"] is not JsonValue v || !v.TryGetValue<int>(out var ver) || ver != BridgeProtocol.Version) return;
            var kind = o["kind"]?.GetValue<string>();
            if (kind is not (BridgeProtocol.KindHook or BridgeProtocol.KindStatusLine or BridgeProtocol.KindCodexHook)) return;
            if (o["data"] is not JsonObject data) return;
            var at = o["ts"] is JsonValue ts && ts.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, out var t) ? t.ToLocalTime() : DateTimeOffset.Now;
            int? pid = JsonNum.TryGet(o["pid"], out var p) ? (int)p : null;
            long? start = JsonNum.TryGet(o["pidStart"], out var st) ? (long)st : null;
            Interlocked.Increment(ref _count);
            Received?.Invoke(new BridgeEnvelope(kind, at, pid, start, data));
        }
        catch (Exception ex)
        {
            _log.Warn("Ignored malformed bridge message", ex);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}

/// <summary>
/// Keeps a stable copy of the bridge at %LOCALAPPDATA%\StatusDock\bin so Claude Code settings never point
/// into a versioned install folder or a portable exe location that may move.
/// </summary>
public static class BridgeDeployer
{
    public static string? SourcePath()
    {
        var p = Path.Combine(AppContext.BaseDirectory, "statusdock-bridge.exe");
        return File.Exists(p) ? p : null;
    }

    public static bool Deploy(AppPaths paths, ILog log)
    {
        lock (Gate) return DeployCore(paths, log);
    }

    private static readonly object Gate = new();

    /// <summary>The file shipped next to StatusDock.exe (installer), or the embedded copy (single-file portable).</summary>
    private static Stream? OpenSource() => SourcePath() is { } p
        ? new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read)
        : typeof(BridgeDeployer).Assembly.GetManifestResourceStream("statusdock-bridge.exe");

    private static bool SameContent(Stream source, string file)
    {
        if (!File.Exists(file)) return false;
        using var other = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (other.Length != source.Length) return false;
        byte[] a = new byte[32 * 1024], b = new byte[32 * 1024];
        int n;
        while ((n = source.ReadAtLeast(a, a.Length, throwOnEndOfStream: false)) > 0)
            if (other.ReadAtLeast(b, n, throwOnEndOfStream: false) < n || !a.AsSpan(0, n).SequenceEqual(b.AsSpan(0, n))) return false;
        return true;
    }

    private static bool DeployCore(AppPaths paths, ILog log)
    {
        try
        {
            using var source = OpenSource();
            if (source is null) { log.Warn("Bridge executable not available in this build"); return File.Exists(paths.BridgeExe); }
            var dst = paths.BridgeExe;
            if (SameContent(source, dst)) return true;
            Directory.CreateDirectory(paths.BinDir);
            var tmp = dst + ".new";
            source.Position = 0;
            using (var file = File.Create(tmp)) source.CopyTo(file);
            File.Move(tmp, dst, true); // atomic replace; a running bridge keeps its old image
            log.Info("Bridge deployed to " + dst);
            return true;
        }
        catch (Exception ex)
        {
            log.Warn("Bridge deploy failed (a hook may be running it right now; will retry next start)", ex);
            return File.Exists(paths.BridgeExe);
        }
    }
}
