using System.Runtime.InteropServices;
using Velopack;

namespace CrateUI;

public partial class App : Application
{
    public static MainWindow Window { get; private set; } = null!;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            // A drawing problem shouldn't end a download run.
            e.Handled = true;
            try { File.AppendAllText(Path.Combine(Paths.AppData, "crash.log"), $"{DateTime.UtcNow:O} {e.Exception}\n"); } catch { }
        };
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        var queue = DispatcherQueue.GetForCurrentThread();
        Ui.Post = a => queue.TryEnqueue(() => a());
        Window = new MainWindow();
        Window.Activate();
    }
}

static class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string? cls, string title);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);

    [STAThread]
    static void Main(string[] args)
    {
        // Must come first: it finishes installs and updates.
        VelopackApp.Build().Run();
        // Two copies would write the same files.
        using var one = new Mutex(true, "Local\\CrateForWindows", out bool first);
        if (!first)
        {
            // Right after an update the old copy may still be closing.
            try { first = one.WaitOne(args.Contains("--updated") ? 15000 : 1500); } catch (AbandonedMutexException) { first = true; }
        }
        if (!first)
        {
            var h = FindWindowW(null, "Crate");
            if (h != IntPtr.Zero) { ShowWindow(h, 9); SetForegroundWindow(h); }
            return;
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });
    }
}
