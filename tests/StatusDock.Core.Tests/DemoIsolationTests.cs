using StatusDock.Core.Common;
using StatusDock.Core.Hrm;
using StatusDock.Core.Runtime;
using StatusDock.Core.Settings;

namespace StatusDock.Core.Tests;

/// <summary>
/// Regression tests for the demo-mode data leak: a demo must never read real settings, real credentials or
/// real HRM data, and must never fall back to production when something goes wrong.
/// </summary>
public class DemoIsolationTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private string FakeProductionRoot => _tmp.Combine("production", "StatusDock.Data");
    public void Dispose() => _tmp.Dispose();

    private RuntimeProfile NewDemo() => DemoEnvironment.Create(_tmp.Combine("demo"), FakeProductionRoot);

    [Fact]
    public void Production_data_root_ignores_the_old_environment_override()
    {
        Environment.SetEnvironmentVariable("STATUSDOCK_DATA_DIR", _tmp.Combine("elsewhere"));
        try
        {
            var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StatusDock.Data");
            Assert.Equal(expected, AppPaths.ProductionRoot);
            Assert.Equal(expected, AppPaths.Default.Root);
        }
        finally { Environment.SetEnvironmentVariable("STATUSDOCK_DATA_DIR", null); }
    }

    [Fact]
    public void Demo_profile_is_isolated_from_every_real_resource()
    {
        var p = NewDemo();
        Assert.True(p.IsDemo);
        Assert.IsType<InMemoryCredentialStore>(p.Credentials);         // never Windows Credential Manager
        Assert.IsType<DemoHttpHandler>(p.HrmHandler);                   // never the real network
        Assert.NotNull(p.SessionSource);                                // never starts Claude Code
        Assert.StartsWith(p.Paths.Root, p.ClaudeSettingsPath);          // never ~/.claude/settings.json
        Assert.False(p.AllowAutostart);
        Assert.False(p.AllowBridge);                                    // no hook pipe: real hooks can't arrive
        Assert.False(p.AllowUpdates);
        Assert.False(p.AllowClaudeIntegrationChanges);
        Assert.NotEqual("StatusDock", p.InstanceName);                  // runs beside, never replaces, the real app
        Assert.NotEqual(Path.GetFullPath(FakeProductionRoot), p.Paths.Root);
        Assert.True(File.Exists(Path.Combine(p.Paths.Root, DemoEnvironment.MarkerFile)));
    }

    [Fact]
    public void Default_demo_folder_is_a_fresh_temporary_folder_that_is_deleted_on_exit()
    {
        var p = DemoEnvironment.Create(null, FakeProductionRoot);
        try
        {
            Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), p.Paths.Root, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(p.Paths.Root, p.DeleteOnExit);
        }
        finally { Directory.Delete(p.Paths.Root, true); }
    }

    [Theory]
    [InlineData("")]               // the production root itself
    [InlineData("data")]           // inside it
    [InlineData("..")]             // a parent of it
    public void Demo_refuses_any_folder_overlapping_the_real_data_folder(string relative)
    {
        Directory.CreateDirectory(FakeProductionRoot);
        var folder = relative.Length == 0 ? FakeProductionRoot : Path.GetFullPath(Path.Combine(FakeProductionRoot, relative));
        Assert.Throws<DemoInitializationException>(() => DemoEnvironment.Create(folder, FakeProductionRoot));
    }

    [Fact]
    public void Demo_initialization_failure_throws_instead_of_falling_back_to_production()
    {
        // A file where the demo folder should be: setup fails → exception, never a production profile.
        var blocked = _tmp.Combine("blocked");
        File.WriteAllText(blocked, "not a folder");
        Assert.Throws<DemoInitializationException>(() => DemoEnvironment.Create(blocked, FakeProductionRoot));
        Assert.Throws<DemoInitializationException>(() => DemoEnvironment.Create("bad\0path", FakeProductionRoot));
    }

    [Fact]
    public void Demo_refuses_a_non_demo_folder_that_already_has_files()
    {
        var foreign = _tmp.Combine("someone-elses");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "settings.json"), "{}");
        Assert.Throws<DemoInitializationException>(() => DemoEnvironment.Create(foreign, FakeProductionRoot));
    }

    [Theory]
    [InlineData(null)]                                                     // missing demo settings
    [InlineData("{ this is not json")]                                     // corrupt demo settings
    [InlineData("""{ "hrmOrigin": "https://hrm.example.com", "launchAtStartup": true, "updateFeed": "https://x", "claudeExecutableOverride": "C:/real/claude.exe" }""")]
    public void Demo_settings_never_point_at_real_systems(string? fileContent)
    {
        var p = NewDemo();
        if (fileContent is not null) File.WriteAllText(p.Paths.SettingsFile, fileContent);
        var s = p.LoadSettings();
        Assert.Equal(DemoData.HrmOrigin, s.HrmOrigin);                 // .invalid host, never the real HRM
        Assert.EndsWith(".invalid", new Uri(s.HrmOrigin).Host);
        Assert.False(s.LaunchAtStartup);
        Assert.Null(s.UpdateFeed);
        Assert.Null(s.ClaudeExecutableOverride);
        Assert.False(File.Exists(Path.Combine(p.Paths.Root, "settings.json.corrupt")) && fileContent is null);
    }

    [Fact]
    public void Demo_credentials_contain_only_the_dummy_key_and_never_a_real_target()
    {
        var store = NewDemo().Credentials;
        Assert.Null(store.Read("StatusDock/HRM/hrm.example.com"));
        Assert.Null(store.Read(HrmCredentials.Target(new AppSettings().HrmOrigin))); // the production default origin
        Assert.StartsWith("hrm_demo_", store.Read(HrmCredentials.Target(DemoData.HrmOrigin)));
    }

    [Fact]
    public void Production_settings_have_no_built_in_hrm_address()
    {
        // The user enters their own HRM site; no organisation's host is baked into the app.
        Assert.Equal("", new AppSettings().HrmOrigin);
        Assert.Equal("", AppSettings.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.json")).HrmOrigin);
    }

    [Fact]
    public async Task Demo_network_handler_blocks_real_hosts_without_sending_anything()
    {
        var handler = new DemoHttpHandler();
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<DemoIsolationException>(() => http.GetAsync("https://hrm.example.com/api/v1/me/status"));
        await Assert.ThrowsAsync<DemoIsolationException>(() => http.GetAsync("https://example.com/"));
        await Assert.ThrowsAsync<DemoIsolationException>(() => http.PostAsync($"{DemoData.HrmOrigin}/api/v1/me/status", null));
        var ok = await http.GetAsync($"{DemoData.HrmOrigin}/api/v1/me/status");
        Assert.True(ok.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Demo_hrm_shows_only_invented_data_even_if_pointed_at_the_real_host()
    {
        var p = NewDemo();
        using var http = new HttpClient(p.HrmHandler!);

        // Correct demo wiring: invented attendance, on shift.
        var demo = new HrmMonitor(() => new HrmClient(http, new Uri(DemoData.HrmOrigin), () => p.Credentials.Read(HrmCredentials.Target(DemoData.HrmOrigin))));
        await demo.RefreshAsync(CancellationToken.None);
        Assert.True(demo.HasData);
        Assert.True(demo.View().IsOnShift);

        // Misconfigured (real host): the request is blocked inside the demo handler → no data, an error, nothing real.
        var real = new HrmMonitor(() => new HrmClient(http, new Uri("https://hrm.example.com"), () => "hrm_any_key"));
        await real.RefreshAsync(CancellationToken.None);
        Assert.False(real.HasData);
        Assert.All(((DemoHttpHandler)p.HrmHandler!).Requests.Where(u => u.Host != DemoData.HrmHost),
            u => Assert.Equal("hrm.example.com", u.Host)); // seen by the handler, but only ever answered with an exception
    }

    [Fact]
    public void Demo_sessions_and_usage_are_predefined()
    {
        var sessions = DemoData.Sessions();
        Assert.NotEmpty(sessions);
        Assert.All(sessions, s => Assert.StartsWith("demo-", s.SessionId));
        Assert.All(sessions, s => Assert.StartsWith(@"C:\Projects\", s.Cwd));
        Assert.Equal(34, (int)DemoData.RateLimits()["seven_day"]!["used_percentage"]!);
    }

    [Fact]
    public void Production_profile_is_the_only_one_with_real_access_and_is_never_returned_by_the_demo_factory()
    {
        var prod = RuntimeProfile.Production(new InMemoryCredentialStore(), "x");
        Assert.False(prod.IsDemo);
        Assert.Null(prod.HrmHandler);
        Assert.Equal(AppPaths.ProductionRoot, prod.Paths.Root);
        Assert.True(NewDemo().IsDemo);
    }
}
