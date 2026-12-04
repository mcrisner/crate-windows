using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Crate.Core;

public sealed record ProcessResult(int ExitCode, string Stdout, string Stderr)
{
    public bool Succeeded => ExitCode == 0;
    public string Combined => Stdout + (Stderr.Length == 0 ? "" : "\n" + Stderr);
}

public sealed class ProcessError(string command, ProcessResult result)
    : Exception($"{command} exited with {result.ExitCode}\n{Text.Tail(result.Combined, 6)}")
{
    public ProcessResult Result { get; } = result;
}

/// Pause, resume and cancel for one queue item or scan. Reaches the whole
/// process tree so ffmpeg and yt-dlp children stop too.
public sealed class ProcessHandle
{
    readonly CancellationTokenSource cts = new();
    readonly object gate = new();
    Process? process;
    bool paused;

    public CancellationToken Token => cts.Token;
    public bool IsCancelled => cts.IsCancellationRequested;

    internal void Attach(Process? p)
    {
        lock (gate) { process = p; if (p != null && paused) Tree(p, true); }
    }
    public void Pause() { lock (gate) { paused = true; if (process is { } p) Tree(p, true); } }
    public void Resume() { lock (gate) { paused = false; if (process is { } p) Tree(p, false); } }
    public void Cancel() { try { cts.Cancel(); } catch { } }

    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr h);
    [DllImport("ntdll.dll")] static extern int NtResumeProcess(IntPtr h);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32
    {
        public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID; public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] static extern bool Process32First(IntPtr h, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] static extern bool Process32Next(IntPtr h, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static void Tree(Process root, bool suspend)
    {
        if (!OperatingSystem.IsWindows()) return;
        var kids = new Dictionary<uint, List<uint>>();
        var snap = CreateToolhelp32Snapshot(2, 0);
        try
        {
            var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            for (bool ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
            {
                if (!kids.TryGetValue(e.th32ParentProcessID, out var l)) kids[e.th32ParentProcessID] = l = [];
                l.Add(e.th32ProcessID);
            }
        }
        finally { CloseHandle(snap); }
        var seen = new HashSet<uint>();
        void Visit(uint pid)
        {
            if (!seen.Add(pid)) return;
            try
            {
                using var p = Process.GetProcessById((int)pid);
                // A reused pid can make an old process look like a child.
                if (pid != root.Id && p.StartTime < root.StartTime) return;
                if (suspend) NtSuspendProcess(p.Handle); else NtResumeProcess(p.Handle);
            }
            catch { }
            foreach (var c in kids.GetValueOrDefault(pid) ?? []) Visit(c);
        }
        try { Visit((uint)root.Id); } catch { }
    }
}

public static class ProcessRunner
{
    static readonly ConcurrentDictionary<Process, byte> live = new();

    /// Called when Crate quits or updates: nothing may keep its files open.
    public static void KillAll()
    {
        foreach (var p in live.Keys) try { p.Kill(true); } catch { }
    }
    internal static void Track(Process p) => live[p] = 0;
    internal static void Untrack(Process p) => live.TryRemove(p, out _);

    internal static ProcessStartInfo StartInfo(string exe, IEnumerable<string> args, string? cwd)
    {
        var utf8 = new UTF8Encoding(false);
        var i = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
        };
        if (cwd != null) i.WorkingDirectory = cwd;
        foreach (var a in args) i.ArgumentList.Add(a);
        var env = i.Environment;
        env["PATH"] = Paths.ChildPath;
        env["PYTHONUTF8"] = "1";
        env["PYTHONDONTWRITEBYTECODE"] = "1";
        env["NO_COLOR"] = "1";
        env["TERM"] = "dumb";
        if (Engines.Overlay is { } o) env["CRATE_ENGINES"] = o; else env.Remove("CRATE_ENGINES");
        return i;
    }

    /// Reads a stream line by line. A carriage return ends a line too, because
    /// progress bars redraw with it.
    static async Task<string> Pump(StreamReader r, Action<string>? onLine)
    {
        var all = new StringBuilder(); var line = new StringBuilder(); var buf = new char[4096];
        int n;
        while ((n = await r.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
        {
            all.Append(buf, 0, n);
            if (onLine == null) continue;
            for (int i = 0; i < n; i++)
            {
                if (buf[i] is '\n' or '\r') { Emit(); continue; }
                line.Append(buf[i]);
            }
        }
        Emit();
        return all.ToString();
        void Emit()
        {
            if (line.Length == 0) return;
            var s = line.ToString(); line.Clear();
            if (onLine != null && !string.IsNullOrWhiteSpace(s)) onLine(s);
        }
    }

    public static Task<ProcessResult> Run(string exe, IEnumerable<string> args, string? cwd = null, string? stdin = null, ProcessHandle? handle = null, Action<string, bool>? onLine = null)
        // Starting a process is slow on Windows; keep it off the UI thread.
        => Task.Run(() => RunCore(exe, args, cwd, stdin, handle, onLine));

    static async Task<ProcessResult> RunCore(string exe, IEnumerable<string> args, string? cwd, string? stdin, ProcessHandle? handle, Action<string, bool>? onLine)
    {
        handle?.Token.ThrowIfCancellationRequested();
        using var p = new Process { StartInfo = StartInfo(exe, args, cwd) };
        p.Start();
        Track(p);
        handle?.Attach(p);
        try
        {
            using var reg = handle?.Token.Register(() => { try { handle.Resume(); p.Kill(true); } catch { } });
            var o = Pump(p.StandardOutput, onLine == null ? null : l => onLine(l, false));
            var e = Pump(p.StandardError, onLine == null ? null : l => onLine(l, true));
            try
            {
                if (stdin != null) await p.StandardInput.WriteAsync(stdin).ConfigureAwait(false);
                p.StandardInput.Close();
            }
            catch (IOException) { }
            await p.WaitForExitAsync().ConfigureAwait(false);
            var r = new ProcessResult(p.ExitCode, await o.ConfigureAwait(false), await e.ConfigureAwait(false));
            handle?.Token.ThrowIfCancellationRequested();
            return r;
        }
        finally { handle?.Attach(null); Untrack(p); }
    }

    public static async Task<ProcessResult> RunChecked(string exe, IEnumerable<string> args, string? cwd = null, string? stdin = null, ProcessHandle? handle = null, Action<string, bool>? onLine = null)
    {
        var r = await Run(exe, args, cwd, stdin, handle, onLine).ConfigureAwait(false);
        return r.Succeeded ? r : throw new ProcessError(Path.GetFileNameWithoutExtension(exe), r);
    }
}

/// spotDL, scdl, yt-dlp and mutagen, run inside the bundled Python.
public static class Engines
{
    public static readonly string[] Pins = ["spotdl==4.6.0", "scdl==3.0.6", "yt-dlp[default,curl-cffi]==2026.10.26", "mutagen==1.47.0"];

    static readonly string[] py = ["-I", "-u", "-X", "utf8"];
    public static string[] Script(string path, params string[] args) => [.. py, path, .. args];
    public static string[] Spotdl(params string[] args) => [.. py, "-m", "spotdl", .. args];
    public static string[] YtDlp(params string[] args) => [.. py, "-m", "yt_dlp", .. args];
    public static string[] Scdl(params string[] args) => [.. py, "-c", "import sys; sys.argv[0]='scdl'; from scdl.scdl import _main; sys.exit(_main())", .. args];

    /// Newer engines installed by Update Engines. Tied to the bundled pins, so
    /// an app update with its own engines is never shadowed by older ones.
    static string OverlayRoot => Path.Combine(Paths.AppData, "engines");
    static string Marker => Path.Combine(OverlayRoot, "current.txt");
    static string PinKey => string.Join(' ', Pins);

    public static string? Overlay
    {
        get
        {
            try
            {
                var l = File.ReadAllLines(Marker);
                return l.Length >= 2 && l[0] == PinKey && Directory.Exists(l[1]) ? l[1] : null;
            }
            catch { return null; }
        }
    }

    public static async Task Update(Action<string> log)
    {
        var dir = Path.Combine(OverlayRoot, DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
        Directory.CreateDirectory(dir);
        try
        {
            await ProcessRunner.RunChecked(Paths.Python, ["-I", "-X", "utf8", "-m", "pip", "install", "--upgrade", "--no-input", "--disable-pip-version-check", "--target", dir,
                "spotdl", "scdl", "yt-dlp[default,curl-cffi]", "mutagen"], onLine: (l, _) => log(l)).ConfigureAwait(false);
            Paths.WriteAtomic(Marker, PinKey + "\n" + dir + "\n");
        }
        catch { try { Directory.Delete(dir, true); } catch { } throw; }
    }

    /// Removes engine folders nothing uses any more.
    public static void CleanUp()
    {
        try
        {
            var keep = Overlay;
            foreach (var d in Directory.EnumerateDirectories(OverlayRoot))
                if (!Paths.Same(d, keep)) try { Directory.Delete(d, true); } catch { }
        }
        catch { }
    }

    public static async Task<string> Versions()
    {
        const string code = "import importlib.metadata as m\nprint(' · '.join(n+' '+m.version(n) for n in ('spotdl','scdl','yt-dlp','mutagen')))";
        try { return (await ProcessRunner.RunChecked(Paths.Python, [.. py, "-c", code]).ConfigureAwait(false)).Stdout.Trim(); } catch { return ""; }
    }

    /// Bundled files that aren't where they should be.
    public static List<string> Missing()
    {
        var m = new List<string>();
        if (!File.Exists(Paths.Python)) m.Add("Download engines");
        foreach (var (n, t) in new[] { ("ffmpeg", "FFmpeg"), ("ffprobe", "FFprobe"), ("deno", "Deno"), ("fpcalc", "Chromaprint (fpcalc)") })
            if (Paths.Tool(n) == null) m.Add(t);
        return m;
    }
}

/// Keeps a search script running between searches, so only the first one pays
/// for starting Python and opening a session. Requests run one at a time; a
/// cancelled request that hasn't been sent is skipped.
public sealed class SearchHelper(Func<string> script, double timeout = 25, string? executable = null)
{
    public static readonly SearchHelper Spotify = new(() => Scripts.Install("crate_spotify.py"));
    public static readonly SearchHelper SoundCloud = new(() => Scripts.Install("crate_sc.py"));

    readonly SemaphoreSlim turn = new(1, 1);
    Process? child;
    int nextID;
    DateTime lastUsed = DateTime.MinValue;

    public async Task<JsonObject> Call(string[] args, CancellationToken ct = default)
    {
        await turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            // Sessions go stale; start over after a long pause.
            if (child != null && (DateTime.UtcNow - lastUsed).TotalSeconds > 1200) Stop();
            bool reused = child != null;
            try { return await Send(args).ConfigureAwait(false); }
            catch (Exception)
            {
                Stop();
                if (!reused) throw;
                return await Send(args).ConfigureAwait(false);
            }
        }
        finally { lastUsed = DateTime.UtcNow; turn.Release(); }
    }

    /// Opens the session ahead of the first search.
    public async Task Warm() { try { await Call(["warm"]).ConfigureAwait(false); } catch { } }

    async Task<JsonObject> Send(string[] args)
    {
        var p = child ?? await Task.Run(Launch).ConfigureAwait(false);
        int id = ++nextID;
        var req = new JsonObject { ["id"] = id, ["args"] = new JsonArray(args.Select(a => (JsonNode)a!).ToArray()) };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        try
        {
            await p.StandardInput.WriteLineAsync(req.ToJsonString().AsMemory(), cts.Token).ConfigureAwait(false);
            await p.StandardInput.FlushAsync(cts.Token).ConfigureAwait(false);
            while (await p.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false) is { } line)
            {
                if (!line.StartsWith("CRATE ", StringComparison.Ordinal) || Json.Obj(line[6..]) is not { } j || j.Int("id") != id) continue;
                if (j.Obj("out") is { } o) return o;
                throw new AnswerError(j.Str("error") ?? "Search failed");
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
        catch (AnswerError) { throw; }
        throw ResolveError.Engine("The search stopped responding. Try again.");
    }

    sealed class AnswerError(string m) : ResolveError(m);

    Process Launch()
    {
        var info = ProcessRunner.StartInfo(executable ?? Paths.Python, Engines.Script(script(), "serve"), null);
        var p = Process.Start(info)!;
        ProcessRunner.Track(p);
        p.ErrorDataReceived += (_, _) => { };
        p.BeginErrorReadLine();
        return child = p;
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref child, null) is not { } p) return;
        try { p.StandardInput.Close(); } catch { }
        try { if (!p.HasExited) p.Kill(true); } catch { }
        ProcessRunner.Untrack(p);
        p.Dispose();
    }
}
