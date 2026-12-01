using StatusDock.Core.Common;
using StatusDock.Core.Sessions;

namespace StatusDock.Core.Tests;

public sealed class FakeClock(DateTimeOffset start) : IClock
{
    public DateTimeOffset Now { get; set; } = start;
    public void Advance(TimeSpan t) => Now += t;
}

/// <summary>Resolver that maps directories to projects without touching the file system.</summary>
public sealed class FakeResolver : IProjectResolver
{
    public Dictionary<string, ProjectIdentity> Map { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ProjectIdentity Resolve(string? directory)
    {
        if (directory is not null && Map.TryGetValue(directory, out var id)) return id;
        var name = directory is null ? "Unknown project" : Path.GetFileName(directory.TrimEnd('\\'));
        return new ProjectIdentity((directory ?? "(unknown)").ToLowerInvariant(), name, directory ?? "", false);
    }
}

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sd-tests-" + Guid.NewGuid().ToString("N")[..8]);
    public TempDir() => Directory.CreateDirectory(Path);
    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(respond(request));
    }
}
