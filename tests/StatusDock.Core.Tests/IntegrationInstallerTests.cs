using System.Text.Json.Nodes;
using StatusDock.Core.Common;
using StatusDock.Core.Integration;
using StatusDock.Core.Settings;

namespace StatusDock.Core.Tests;

public class IntegrationInstallerTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly AppPaths _paths;
    private readonly string _settings;
    private readonly string _bridge;

    public IntegrationInstallerTests()
    {
        _paths = new AppPaths(_tmp.Combine("appdata"));
        _paths.EnsureCreated();
        _settings = _tmp.Combine(".claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_settings)!);
        _bridge = _tmp.Combine("appdata", "bin", "statusdock-bridge.exe");
    }

    public void Dispose() => _tmp.Dispose();

    private ClaudeSettingsIntegration Sut() => new(_settings, _paths);
    private JsonObject Read() => JsonNode.Parse(File.ReadAllText(_settings))!.AsObject();

    private const string UserSettings = """
    {
      // user comment
      "theme": "dark",
      "permissions": { "allow": ["Bash(npm test)"] },
      "hooks": {
        "Stop": [ { "hooks": [ { "type": "command", "command": "my-own-hook.sh" } ] } ],
        "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "guard.ps1" } ] } ]
      },
    }
    """;

    [Fact]
    public void Install_preserves_unrelated_settings_and_user_hooks()
    {
        File.WriteAllText(_settings, UserSettings);
        var r = Sut().Install(_bridge);
        Assert.True(r.Success, r.Message);
        Assert.NotNull(r.BackupPath);
        Assert.Equal(UserSettings, File.ReadAllText(r.BackupPath!));

        var s = Read();
        Assert.Equal("dark", s["theme"]!.GetValue<string>());
        Assert.Equal("Bash(npm test)", s["permissions"]!["allow"]![0]!.GetValue<string>());
        var stop = s["hooks"]!["Stop"]!.AsArray();
        Assert.Equal(2, stop.Count);
        Assert.Equal("my-own-hook.sh", stop[0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal("guard.ps1", s["hooks"]!["PreToolUse"]![0]!["hooks"]![0]!["command"]!.GetValue<string>());

        var ours = stop[1]!["hooks"]![0]!.AsObject();
        Assert.True(ours["async"]!.GetValue<bool>());
        Assert.Equal("hook", ours["args"]![0]!.GetValue<string>());
        Assert.Equal(_bridge, ours["command"]!.GetValue<string>());
        Assert.Contains("statusline", s["statusLine"]!["command"]!.GetValue<string>());

        var status = Sut().GetStatus(_bridge);
        Assert.True(status.FullyInstalled);
        Assert.Equal(ClaudeSettingsIntegration.HookEvents.Length, status.OurHookEvents);
    }

    [Fact]
    public void Preview_writes_nothing_and_matches_what_install_writes()
    {
        const string withStatusLine = """{ "theme": "dark", "statusLine": { "type": "command", "command": "my-status.sh" } }""";
        File.WriteAllText(_settings, withStatusLine);
        var before = Directory.GetFiles(_tmp.Combine("appdata"), "*", SearchOption.AllDirectories);

        var p = Sut().PreviewInstall(_bridge);

        Assert.True(p.Success && p.Changed, p.Message);
        Assert.Equal(withStatusLine, File.ReadAllText(_settings));                                   // settings untouched
        Assert.Equal(before, Directory.GetFiles(_tmp.Combine("appdata"), "*", SearchOption.AllDirectories)); // no backup/chain file
        Assert.Contains("\"hook\"", p.AddedJson);
        Assert.Contains("statusline --chain", p.AddedJson);
        Assert.Contains(p.Kept, k => k.Contains("my-status.sh"));   // conflict explained
        Assert.Contains(p.Kept, k => k.Contains("theme"));
        Assert.DoesNotContain("theme", p.AddedJson);                 // only our additions are listed as added

        var r = Sut().Install(_bridge, expectedOriginalHash: p.OriginalHash);
        Assert.True(r.Success && r.Changed, r.Message);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(p.ResultJson), Read()));                     // exactly what was shown
    }

    [Fact]
    public void Install_refuses_when_settings_changed_after_review()
    {
        File.WriteAllText(_settings, """{ "theme": "dark" }""");
        var p = Sut().PreviewInstall(_bridge);
        File.WriteAllText(_settings, """{ "theme": "light" }""");   // edited while the dialog was open

        var r = Sut().Install(_bridge, expectedOriginalHash: p.OriginalHash);

        Assert.False(r.Success);
        Assert.Equal("""{ "theme": "light" }""", File.ReadAllText(_settings));
    }

    [Fact]
    public void Preview_of_missing_file_says_it_will_be_created_and_writes_nothing()
    {
        var p = Sut().PreviewInstall(_bridge);
        Assert.True(p.Success && p.Changed);
        Assert.False(p.FileExists);
        Assert.False(File.Exists(_settings));
        Assert.Contains(p.Changes, c => c.Contains("Create"));
    }

    [Fact]
    public void Preview_when_already_installed_reports_no_change()
    {
        File.WriteAllText(_settings, UserSettings);
        Assert.True(Sut().Install(_bridge).Success);
        var p = Sut().PreviewInstall(_bridge);
        Assert.True(p.Success);
        Assert.False(p.Changed);
    }

    [Fact]
    public void Install_is_idempotent()
    {
        File.WriteAllText(_settings, UserSettings);
        Sut().Install(_bridge);
        var after1 = File.ReadAllText(_settings);
        var r2 = Sut().Install(_bridge);
        Assert.False(r2.Changed);
        Assert.Equal(after1, File.ReadAllText(_settings));
    }

    [Fact]
    public void Reinstall_with_new_path_replaces_only_our_entries()
    {
        File.WriteAllText(_settings, UserSettings);
        Sut().Install(_bridge);
        var newBridge = _tmp.Combine("other", "statusdock-bridge.exe");
        Sut().Install(newBridge);
        var stop = Read()["hooks"]!["Stop"]!.AsArray();
        Assert.Equal(2, stop.Count);
        Assert.Equal(newBridge, stop[1]!["hooks"]![0]!["command"]!.GetValue<string>());
    }

    [Fact]
    public void Uninstall_removes_only_our_entries()
    {
        File.WriteAllText(_settings, UserSettings);
        Sut().Install(_bridge);
        var r = Sut().Uninstall();
        Assert.True(r.Success && r.Changed);
        var s = Read();
        Assert.Null(s["statusLine"]);
        Assert.Single(s["hooks"]!["Stop"]!.AsArray());
        Assert.Equal("my-own-hook.sh", s["hooks"]!["Stop"]![0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.NotNull(s["hooks"]!["PreToolUse"]);
        Assert.Null(s["hooks"]!["SessionStart"]);
        Assert.False(Sut().GetStatus(_bridge).HooksInstalled);
    }

    [Fact]
    public void Uninstall_with_nothing_of_ours_leaves_file_byte_identical()
    {
        File.WriteAllText(_settings, UserSettings);
        var r = Sut().Uninstall();
        Assert.False(r.Changed);
        Assert.Equal(UserSettings, File.ReadAllText(_settings));
    }

    [Fact]
    public void Existing_user_statusline_is_chained_and_restored()
    {
        File.WriteAllText(_settings, """{ "statusLine": { "type": "command", "command": "bash ~/my-status.sh", "padding": 1 } }""");
        Sut().Install(_bridge);
        var sl = Read()["statusLine"]!;
        Assert.EndsWith("statusline --chain", sl["command"]!.GetValue<string>());
        Assert.Equal(1, sl["padding"]!.GetValue<int>());
        Assert.Equal(StatusLineMode.OursChained, Sut().GetStatus(_bridge).StatusLine);
        Assert.True(File.Exists(_paths.StatusLineChainFile));

        Sut().Uninstall();
        var restored = Read()["statusLine"]!;
        Assert.Equal("bash ~/my-status.sh", restored["command"]!.GetValue<string>());
        Assert.False(File.Exists(_paths.StatusLineChainFile));
    }

    [Fact]
    public void Unparseable_settings_are_never_overwritten()
    {
        const string broken = "{ \"theme\": \"dark\", ";
        File.WriteAllText(_settings, broken);
        var r = Sut().Install(_bridge);
        Assert.False(r.Success);
        Assert.Equal(broken, File.ReadAllText(_settings));
        Assert.False(Sut().GetStatus(_bridge).SettingsParseable);
    }

    [Fact]
    public void Unexpected_hooks_shape_is_refused()
    {
        const string odd = """{ "hooks": ["not", "an", "object"] }""";
        File.WriteAllText(_settings, odd);
        Assert.False(Sut().Install(_bridge).Success);
        Assert.Equal(odd, File.ReadAllText(_settings));
    }

    [Fact]
    public void Missing_settings_file_is_created_and_rollback_removes_our_entries()
    {
        File.Delete(_settings);
        Assert.True(Sut().Install(_bridge).Success);
        Assert.True(File.Exists(_settings));
        var r = Sut().RollbackToLastBackup();
        Assert.True(r.Success);
        var s = Read();
        Assert.Null(s["hooks"]);
        Assert.Null(s["statusLine"]);
    }

    [Fact]
    public void Rollback_restores_exact_previous_bytes()
    {
        File.WriteAllText(_settings, UserSettings);
        Sut().Install(_bridge);
        Assert.True(Sut().RollbackToLastBackup().Success);
        Assert.Equal(UserSettings, File.ReadAllText(_settings));
    }

    [Fact]
    public void Shell_path_is_forward_slashed_and_quoted_only_with_spaces()
    {
        Assert.Equal("C:/Users/a/x.exe", ClaudeSettingsIntegration.ShellPath(@"C:\Users\a\x.exe"));
        Assert.Equal("\"C:/Users/John Doe/x.exe\"", ClaudeSettingsIntegration.ShellPath(@"C:\Users\John Doe\x.exe"));
    }

    [Fact]
    public void Settings_load_defaults_on_corruption_and_normalize()
    {
        var p = _tmp.Combine("s.json");
        File.WriteAllText(p, "{not json");
        var s = AppSettings.Load(p);
        Assert.Equal(480, s.HrmTargetMinutes);
        Assert.True(File.Exists(p + ".corrupt"));

        s.HrmSyncMinutes = 0;
        s.Widgets.Clear();
        s.Normalize();
        Assert.Equal(1, s.HrmSyncMinutes);
        Assert.Equal(3, s.Widgets.Count);
        s.Save(p);
        Assert.Equal(1, AppSettings.Load(p).HrmSyncMinutes);
    }
}
