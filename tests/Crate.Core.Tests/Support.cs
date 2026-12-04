using Crate.Core;

// Settings and paths are shared, so tests run one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Crate.Core.Tests;

/// Every test gets its own data folder; nothing touches the real one.
public abstract class TempTest : IDisposable
{
    protected readonly string Dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "crate-test-" + Guid.NewGuid().ToString("N"))).FullName;
    readonly string oldData = Paths.AppData;

    protected TempTest()
    {
        Paths.AppData = P("data");
        AppSettings.Reset();
        AppSettings.LibraryFolder = P("lib");
        Directory.CreateDirectory(P("lib"));
    }
    protected string P(params string[] parts) => Path.Combine([Dir, .. parts]);

    public virtual void Dispose()
    {
        Paths.AppData = oldData;
        AppSettings.Reset();
        try { Directory.Delete(Dir, true); } catch { }
        GC.SuppressFinalize(this);
    }
}

/// CI points CRATE_ENGINES_DIR at the bundled tools. Without them (a Mac),
/// tests that need real audio are skipped.
public sealed class EngineFact : FactAttribute
{
    static readonly bool ready = Setup();
    static bool Setup()
    {
        if (Environment.GetEnvironmentVariable("CRATE_ENGINES_DIR") is not { Length: > 0 } d) return false;
        Paths.ToolsDir = d;
        Paths.Python = Path.Combine(d, "python", OperatingSystem.IsWindows() ? "python.exe" : "python");
        return Engines.Missing().Count == 0;
    }
    public EngineFact()
    {
        if (ready) return;
        // In CI a missing tool must fail, not skip.
        if (Environment.GetEnvironmentVariable("CRATE_ENGINES_DIR") is not { Length: > 0 }) Skip = "engines not available";
    }
}
