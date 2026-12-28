using StatusDock.App.Services;
using StatusDock.Core.Common;
using StatusDock.Core.Integration;
using StatusDock.Core.Runtime;
using StatusDock.Core.Settings;
using Velopack;

namespace StatusDock.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Velopack install/update/uninstall hooks run here and exit early when invoked by the installer.
        VelopackApp.Build()
            .OnAfterInstallFastCallback(_ => EnableStartupForInstall())
            .OnBeforeUninstallFastCallback(_ => UninstallAll())
            .Run();

        if (args.Contains("--cleanup-integrations") && !args.Contains("--demo")) // a demo never touches real settings
        {
            // Lets a portable user (or support) remove everything StatusDock added to other apps.
            CleanUpForUninstall();
            return 0;
        }

        RuntimeProfile profile;
        if (args.Contains("--demo"))
        {
            // Isolated demo: dummy data only. If it can't be set up, stop — never fall back to the real profile.
            try
            {
                var scenario = Array.IndexOf(args, "--demo-scenario");
                if (scenario >= 0 && scenario + 1 < args.Length && DemoData.Scenarios.Contains(args[scenario + 1]))
                    DemoData.Scenario = args[scenario + 1];
                var i = Array.IndexOf(args, "--demo-dir");
                profile = DemoEnvironment.Create(i >= 0 && i + 1 < args.Length ? args[i + 1] : null);
            }
            catch (DemoInitializationException ex)
            {
                System.Windows.MessageBox.Show("StatusDock demo mode could not start: " + ex.Message +
                                               "\n\nNothing was started; your real StatusDock data was not used.",
                    "StatusDock demo", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return 2;
            }
        }
        else
        {
            profile = RuntimeProfile.Production(new WindowsCredentialStore(), ClaudeSettingsIntegration.DefaultSettingsPath());
        }

        using var instance = SingleInstance.TryAcquire(popupRequest: args.Contains("--popup"), name: profile.InstanceName);
        if (instance is null) return 0; // another instance was asked to show itself

        // StatusDock draws a few small, mostly static windows. Hardware rendering would load the whole graphics driver
        // (about 100 MB and 30 threads) into a background app; software rendering looks identical here.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        // Measure the taskbars while WPF starts, so the strips can appear as soon as the first frame is ready.
        var probe = new Interop.TaskbarProbe();
        probe.MeasureContentAsync(Interop.TaskbarProbe.FindTaskbars());

        try
        {
            var app = new App(instance, background: args.Contains("--background"), profile, probe);
            app.InitializeComponent();
            return app.Run();
        }
        finally
        {
            if (profile.DeleteOnExit is { } demoDir && File.Exists(Path.Combine(demoDir, DemoEnvironment.MarkerFile)))
                try { Directory.Delete(demoDir, recursive: true); } catch { /* temp folder; best effort */ }
        }
    }

    /// <summary>Installed copies launch at sign-in by default (the user can turn it off in Settings).</summary>
    private static void EnableStartupForInstall()
    {
        try
        {
            AppPaths.Default.EnsureCreated();
            var settings = AppSettings.Load(AppPaths.Default.SettingsFile);
            settings.LaunchAtStartup = true;
            settings.Save(AppPaths.Default.SettingsFile);
            AutoStart.Set(true);
        }
        catch { /* never fail the installer */ }
    }

    /// <summary>Remove only what StatusDock added: Claude Code hooks/status line, autostart entry and the stored HRM key.</summary>
    private static void CleanUpForUninstall()
    {
        var log = new FileLog(AppPaths.Default.LogsDir);
        try
        {
            var r = new ClaudeSettingsIntegration(ClaudeSettingsIntegration.DefaultSettingsPath(), AppPaths.Default).Uninstall();
            log.Info("Uninstall: Claude integration — " + r.Message);
        }
        catch (Exception ex) { log.Warn("Uninstall: Claude integration cleanup failed", ex); }
        try
        {
            var hooks = new CodexHooksIntegration(Path.Combine(CodexHooksIntegration.CodexHome(), "hooks.json"),
                AppPaths.Default.BackupDir, AppPaths.Default.BridgeExe);
            hooks.Apply(hooks.Preview(remove: true));
        }
        catch (Exception ex) { log.Warn("Uninstall: Codex integration cleanup failed", ex); }
        try { AutoStart.Set(false); } catch (Exception ex) { log.Warn("Uninstall: autostart cleanup failed", ex); }
        try
        {
            var settings = AppSettings.Load(AppPaths.Default.SettingsFile);
            CredentialStore.Delete(CredentialStore.HrmTarget(settings.HrmOrigin));
        }
        catch (Exception ex) { log.Warn("Uninstall: credential cleanup failed", ex); }
    }

    /// <summary>Full uninstall also removes StatusDock's own per-user data (settings, caches, logs, bridge copy).</summary>
    private static void UninstallAll()
    {
        CleanUpForUninstall();
        try { Directory.Delete(AppPaths.Default.Root, recursive: true); } catch { /* files in use: best effort */ }
    }
}
