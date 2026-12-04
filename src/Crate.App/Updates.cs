using System.Reflection;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Velopack;
using Velopack.Sources;

namespace CrateUI;

/// Updates from GitHub Releases, through Velopack.
sealed class Updates : Observed
{
    readonly UpdateManager? manager;
    UpdateInfo? found;
    QueueController? controller;
    bool restarting;

    public bool Checking { get; private set; }
    /// Downloaded and waiting for a restart.
    public bool Ready { get; private set; }
    public string? Status { get; private set; }
    public string Version { get; }

    public Updates()
    {
        var a = Assembly.GetExecutingAssembly();
        Version = (a.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];
        var url = a.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == "UpdateUrl")?.Value;
        if (string.IsNullOrEmpty(url)) return;
        try
        {
            // Always the full package: rebuilding the app from a small delta takes minutes on a PC.
            var m = new UpdateManager(new GithubSource(url, null, false), new UpdateOptions { MaximumDeltasBeforeFallback = 0 });
            if (!m.IsInstalled) return;
            manager = m;
            Version = m.CurrentVersion?.ToString() ?? Version;
        }
        catch { }
    }

    /// The launch check: in the background, never in the way.
    public Task Start(QueueController c)
    {
        controller = c;
        if (manager != null) Gate(UpdatePolicy.Remembered);
        return Check();
    }

    void Gate(Version? min) => controller?.SetBlocked(UpdatePolicy.IsTooOld(Version, min) ? UpdatePolicy.TooOld : null);

    void Say(string? s) { Status = s; Raise(); }

    public async Task Check()
    {
        if (Checking || Ready) return;
        if (manager is not { } m) { Say("Updates work in the installed app."); return; }
        Checking = true;
        Say("Checking…");
        try
        {
            found = await Task.Run(() => m.CheckForUpdatesAsync());
            var min = found == null ? null : UpdatePolicy.MinVersion(found.TargetFullRelease.NotesMarkdown);
            UpdatePolicy.Remembered = min;
            Gate(min);
            if (found == null) Say("Crate is up to date.");
            else
            {
                Say("Downloading update…");
                var f = found;
                // Deltas when there are any; Velopack falls back to the full package.
                // With deltas, 0-70% is the download and 70-100% rebuilds the package on this PC, which
                // reports nothing until it's done and can take minutes. If that step fails, Velopack starts
                // over with the full package from 0%.
                int last = 0;
                bool full = true; // deltas are never used (MaximumDeltasBeforeFallback = 0)
                void Progress(int p)
                {
                    if (p < last) full = true;
                    last = p;
                    Say(!full && p >= 70 && p < 100 ? "Preparing update… this can take a few minutes." : $"Downloading update… {p}%");
                }
                await Task.Run(() => m.DownloadUpdatesAsync(f, p => Ui.Post(() => Progress(p))));
                Ready = true;
                Say($"Version {f.TargetFullRelease.Version} is ready.");
            }
        }
        catch (Exception e) { Say($"Couldn't check for updates: {e.Message}"); }
        Checking = false;
        Raise();
    }

    public async void Restart()
    {
        if (!Ready || restarting || manager is not { } m || found is not { } f || controller is not { } c) return;
        if (c.Items.Any(i => i.Running) || c.Upgrades.Busy)
            if (!await Ask.Confirm("Restart now?", "Downloads and scans in progress will stop. Tracks still in the queue need to be added again.", "Restart")) return;
        restarting = true;
        // The engines are replaced too: nothing may be using them.
        c.Shutdown();
        await Task.Delay(500);
        try { m.ApplyUpdatesAndRestart(f.TargetFullRelease, ["--updated"]); }
        catch (Exception e) { restarting = false; Say($"Couldn't install the update: {e.Message}"); }
    }

    /// Ignored the banner? Installed after Crate closes, without a window.
    public void ApplyOnExit()
    {
        if (restarting || !Ready || manager is not { } m || found is not { } f) return;
        try { m.WaitExitThenApplyUpdates(f.TargetFullRelease, true, false); } catch { }
    }
}

static class Notifier
{
    static bool on;
    public static void Register() { try { AppNotificationManager.Default.Register(); on = true; } catch { } }
    public static void BatchFinished(Batch b)
    {
        if (!on) return;
        try { AppNotificationManager.Default.Show(new AppNotificationBuilder().AddText(b.Title).AddText(b.Summary ?? "Finished").BuildNotification()); } catch { }
    }
}
