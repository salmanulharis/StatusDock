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
                MessageBoxButton.YesNo, MessageBoxImage.Information);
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
