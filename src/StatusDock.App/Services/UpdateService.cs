using System.Windows;
using StatusDock.Core.Common;
using Velopack;

namespace StatusDock.App.Services;

/// <summary>
/// Optional updates via Velopack. Disabled until an update feed (URL or folder with Velopack releases)
/// is configured. Nothing is downloaded or applied without the user's confirmation.
/// </summary>
public static class UpdateService
{
    /// <summary>
    /// The installer keeps a copy of the package it installed (about as large as the download). It only serves as the base for
    /// delta updates, which StatusDock doesn't publish, so the copy of the running version is removed. Newer, not yet applied
    /// packages are never touched.
    /// </summary>
    public static void RemoveInstalledPackageCopy(ILog log)
    {
        try
        {
            var locator = Velopack.Locators.VelopackLocator.Current;
            if (locator.CurrentlyInstalledVersion is not { } current || locator.PackagesDir is not { } dir) return;
            foreach (var p in locator.GetLocalPackages().Where(p => p.Version == current))
            {
                var path = System.IO.Path.Combine(dir, p.FileName);
                if (!System.IO.File.Exists(path)) continue;
                System.IO.File.Delete(path);
                log.Info($"Removed the installer's copy of {p.FileName}");
            }
        }
        catch (Exception ex) { log.Info("Couldn't remove the installer's package copy: " + ex.Message); }
    }

    public static async Task<string> CheckAndOfferAsync(string? feed, ILog log)
    {
        if (string.IsNullOrWhiteSpace(feed)) return "Updates are disabled: no update feed is configured.";
        try
        {
            var mgr = new UpdateManager(feed.Trim());
            if (!mgr.IsInstalled) return "This copy is portable (not installed), so it can't update itself. Download the new version instead.";
            var info = await mgr.CheckForUpdatesAsync();
            if (info is null) return $"You're up to date ({mgr.CurrentVersion}).";
            var version = info.TargetFullRelease.Version;
            var answer = MessageBox.Show($"StatusDock {version} is available. Download and restart now?", "StatusDock update",
                MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No); // a stray Enter or Space must not update
            if (answer != MessageBoxResult.Yes) return $"Update {version} available.";
            await mgr.DownloadUpdatesAsync(info);
            log.Info($"Applying update {version}");
            mgr.ApplyUpdatesAndRestart(info.TargetFullRelease);
            return "Restarting…";
        }
        catch (Exception ex)
        {
            log.Warn("Update check failed", ex);
            return "Update check failed: " + ex.Message;
        }
    }
}
