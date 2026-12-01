namespace StatusDock.Core.Sessions;

public sealed record ProjectIdentity(string Key, string Name, string Path, bool IsWorktree);

public interface IProjectResolver
{
    ProjectIdentity Resolve(string? directory);
}

/// <summary>
/// Maps a session directory to a project. Linked git worktrees (a ".git" FILE pointing at
/// "&lt;main&gt;/.git/worktrees/&lt;name&gt;") are grouped under their main repository. Results are cached.
/// </summary>
public sealed class GitAwareProjectResolver : IProjectResolver
{
    private readonly Dictionary<string, ProjectIdentity> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public ProjectIdentity Resolve(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return new ProjectIdentity("(unknown)", "Unknown project", "", false);

        var dir = Normalize(directory);
        lock (_gate)
        {
            if (_cache.TryGetValue(dir, out var cached)) return cached;
            var id = Compute(dir);
            _cache[dir] = id;
            return id;
        }
    }

    public static string Normalize(string path)
    {
        try { path = System.IO.Path.GetFullPath(path.Replace('/', '\\')); } catch { /* keep as-is */ }
        path = path.TrimEnd('\\', '/');
        if (path.Length == 2 && path[1] == ':') path += "\\";
        // Uppercase drive letter for stable display; key comparison is case-insensitive anyway.
        if (path.Length >= 2 && path[1] == ':') path = char.ToUpperInvariant(path[0]) + path[1..];
        return path;
    }

    private static ProjectIdentity Compute(string dir)
    {
        try
        {
            // Walk up to find the git root (if any).
            var cur = new DirectoryInfo(dir);
            for (var depth = 0; cur is not null && depth < 32; depth++, cur = cur.Parent)
            {
                var gitPath = System.IO.Path.Combine(cur.FullName, ".git");
                if (Directory.Exists(gitPath))
                    return Make(cur.FullName, worktree: false);
                if (File.Exists(gitPath))
                {
                    var main = MainRepoFromGitFile(gitPath);
                    return main is not null ? Make(main, worktree: true) : Make(cur.FullName, worktree: false);
                }
            }
        }
        catch { /* inaccessible path: fall through */ }
        return Make(dir, worktree: false);
    }

    private static string? MainRepoFromGitFile(string gitFile)
    {
        var line = File.ReadLines(gitFile).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase));
        if (line is null) return null;
        var gitdir = line["gitdir:".Length..].Trim();
        if (!System.IO.Path.IsPathRooted(gitdir))
            gitdir = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(gitFile)!, gitdir));
        gitdir = gitdir.Replace('/', '\\');
        var marker = "\\.git\\worktrees\\";
        var idx = gitdir.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return idx > 0 ? gitdir[..idx] : null;
    }

    private static ProjectIdentity Make(string root, bool worktree)
    {
        root = Normalize(root);
        var name = System.IO.Path.GetFileName(root);
        if (string.IsNullOrEmpty(name)) name = root;
        return new ProjectIdentity(root.ToLowerInvariant(), name, root, worktree);
    }
}
