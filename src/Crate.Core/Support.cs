using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Crate.Core;

/// Every on-disk location Crate uses. Nothing here points inside the library
/// folder except DefaultLibrary, which is only ever read from or moved into.
public static class Paths
{
    public static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    /// Not the folder Velopack installs into: that one is replaced by updates.
    public static string AppData { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Crate");
    /// The bundled tools, next to the app.
    public static string ToolsDir { get; set; } = Path.Combine(AppContext.BaseDirectory, "engines");

    static string Exe(string n) => OperatingSystem.IsWindows() ? n + ".exe" : n;
    public static string Python { get; set; } = Path.Combine(ToolsDir, "python", Exe("python"));

    public static string IndexDB => Path.Combine(AppData, "library-index.sqlite");
    public static string SpotdlArchive => Path.Combine(AppData, "spotdl-archive.txt");
    public static string ScdlArchive => Path.Combine(AppData, "scdl-archive.txt");
    public static string History => Path.Combine(AppData, "history.json");
    public static string Attention => Path.Combine(AppData, "needs-attention.json");
    public static string Upgrades => Path.Combine(AppData, "upgrades.json");
    public static string Playlists => Path.Combine(AppData, "rekordbox-playlists.json");
    public static string SettingsFile => Path.Combine(AppData, "settings.json");
    public static string Staging => Path.Combine(AppData, "staging");
    public static string Scripts => Path.Combine(AppData, "scripts");

    public static string DefaultLibrary => Path.Combine(Home, "Music", "crate");
    /// The default before 0.1.2. Installs that used it keep it.
    public static string OldDefaultLibrary => Path.Combine(Home, "Music", "library");
    public static string RekordboxXml => Path.Combine(Home, "Music", "rekordbox-import.xml");

    public static string? Tool(string name)
    {
        var p = Path.Combine(ToolsDir, "bin", Exe(name));
        return File.Exists(p) ? p : null;
    }

    public static string ChildPath => string.Join(Path.PathSeparator, Path.Combine(ToolsDir, "bin"), Path.Combine(ToolsDir, "python"), Environment.GetEnvironmentVariable("PATH") ?? "");

    public static void EnsureDirectories()
    {
        foreach (var d in new[] { AppData, Staging, Scripts }) try { Directory.CreateDirectory(d); } catch { }
    }

    /// Windows tools need \\?\ for paths past MAX_PATH; .NET itself doesn't.
    public static string ForTool(string path) =>
        OperatingSystem.IsWindows() && path.Length >= 240 && !path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\" + path : path;
    public static string FromTool(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    /// Windows paths ignore case.
    public static readonly StringComparer Comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public static bool Same(string? a, string? b) => Comparer.Equals(a, b);

    public static void WriteAtomic(string path, string text)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        for (int i = 0; ; i++)
        {
            try { File.Move(tmp, path, true); return; }
            catch (Exception e) when (i < 5 && e is IOException or UnauthorizedAccessException && i < 5) { Thread.Sleep(60); }
            catch { try { File.Delete(tmp); } catch { } throw; }
        }
    }
}

public static class Scripts
{
    public static string Source(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// Writes the embedded script next to Crate's data and returns its path.
    public static string Install(string name)
    {
        var path = Path.Combine(Paths.Scripts, name);
        var src = Source(name);
        if (!File.Exists(path) || File.ReadAllText(path) != src) Paths.WriteAtomic(path, src);
        return path;
    }
}

public enum OpusFallback { aiff, m4a }

/// Stored as settings.json. Secrets never go here (Credential Manager only).
public static class AppSettings
{
    static readonly object gate = new();
    static JsonObject? cache;

    static JsonObject Data
    {
        get
        {
            if (cache != null) return cache;
            try { cache = JsonNode.Parse(File.ReadAllText(Paths.SettingsFile)) as JsonObject; } catch { }
            return cache ??= new JsonObject();
        }
    }

    /// Tests only.
    internal static void Reset() { lock (gate) cache = null; }

    public static string? Get(string key) { lock (gate) return Data[key]?.ToString(); }
    public static void Set(string key, string? value)
    {
        lock (gate)
        {
            if (value == null) Data.Remove(key); else Data[key] = value;
            try { Paths.WriteAtomic(Paths.SettingsFile, Data.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); } catch { }
        }
    }
    static double Num(string key, double fallback) => double.TryParse(Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v != 0 ? v : fallback;
    static void Num(string key, double v, bool _) => Set(key, v.ToString(CultureInfo.InvariantCulture));

    public static string LibraryFolder
    {
        get
        {
            if (Get("libraryFolder") is { } f) return f;
            // An install from before 0.1.2 (it has an index) that used the old default keeps its folder.
            if (File.Exists(Paths.IndexDB) && Directory.Exists(Paths.OldDefaultLibrary)) { Set("libraryFolder", Paths.OldDefaultLibrary); return Paths.OldDefaultLibrary; }
            return Paths.DefaultLibrary;
        }
        set => Set("libraryFolder", value);
    }
    public static string? CookiesFile { get { var s = Get("cookiesFile"); return string.IsNullOrEmpty(s) ? null : s; } set => Set("cookiesFile", value); }
    public static string? ExistingCookies => CookiesFile is { } c && File.Exists(c) ? c : null;
    /// Downloads at once. Fixed: no longer a setting. 12 searches at once drew no
    /// throttling from SoundCloud or YouTube, so 6 leaves room; each rate limit drops one.
    public static int Concurrency => 6;
    /// Opus-only sources become AIFF: rekordbox plays it, and decoding to
    /// uncompressed audio adds no second round of lossy compression.
    public static OpusFallback OpusFallback => OpusFallback.aiff;
    public static string Label(OpusFallback f) => f == OpusFallback.aiff ? "AIFF (lossless container)" : "M4A (AAC 256 kbps)";
    /// Check the artist's SoundCloud for a better-sounding upload before using spotDL's YouTube Music match.
    public static bool PreferBestQuality { get => Get("preferBestQuality") != "false"; set => Set("preferBestQuality", value ? "true" : "false"); }
    /// Seconds between Upgrades lookups. Fixed: no longer a setting.
    public static double ScanPause => 0.5;
    /// Seconds within which two same-name tracks count as the same recording.
    public static double DurationTolerance { get => Math.Max(1, Num("durationTolerance", 10)); set => Num("durationTolerance", Math.Max(1, value), true); }
}

/// Windows Credential Manager, under "Crate/…".
public static class Secrets
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CREDENTIAL
    {
        public uint Flags, Type; public string TargetName; public string? Comment; public long LastWritten;
        public uint CredentialBlobSize; public IntPtr CredentialBlob; public uint Persist, AttributeCount;
        public IntPtr Attributes; public string? TargetAlias; public string? UserName;
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredReadW(string target, uint type, uint flags, out IntPtr cred);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredWriteW(ref CREDENTIAL cred, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredDeleteW(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr p);

    public static string? Get(string account)
    {
        if (!OperatingSystem.IsWindows() || !CredReadW("Crate/" + account, 1, 0, out var p)) return null;
        try
        {
            var c = Marshal.PtrToStructure<CREDENTIAL>(p);
            return c.CredentialBlobSize == 0 ? null : Marshal.PtrToStringUni(c.CredentialBlob, (int)c.CredentialBlobSize / 2);
        }
        finally { CredFree(p); }
    }

    public static void Set(string account, string? value)
    {
        if (!OperatingSystem.IsWindows()) return;
        CredDeleteW("Crate/" + account, 1, 0);
        if (string.IsNullOrEmpty(value)) return;
        var blob = Marshal.StringToCoTaskMemUni(value);
        try
        {
            var c = new CREDENTIAL { Type = 1, TargetName = "Crate/" + account, CredentialBlob = blob, CredentialBlobSize = (uint)value.Length * 2, Persist = 2, UserName = account };
            CredWriteW(ref c, 0);
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
    }
}

/// Dates are stored the way the Mac app stores them: seconds since 2001-01-01 UTC.
public sealed class MacDate : JsonConverter<DateTime>
{
    public static readonly DateTime Reference = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public override DateTime Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => Reference.AddSeconds(r.GetDouble());
    public override void Write(Utf8JsonWriter w, DateTime v, JsonSerializerOptions o) => w.WriteNumberValue((v.ToUniversalTime() - Reference).TotalSeconds);
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new MacDate(), new JsonStringEnumConverter() },
    };
    public static string Write<T>(T v) => JsonSerializer.Serialize(v, Options);
    public static T? Read<T>(string s) => JsonSerializer.Deserialize<T>(s, Options);
    public static T? Load<T>(string path) where T : class { try { return Read<T>(File.ReadAllText(path)); } catch { return null; } }

    public static JsonObject? Obj(string s) { try { return JsonNode.Parse(s) as JsonObject; } catch { return null; } }
    public static JsonObject? Obj(this JsonNode? n, string k) => (n as JsonObject)?[k] as JsonObject;
    public static string? Str(this JsonNode? n, string k) => (n as JsonObject)?[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    public static double? Dbl(this JsonNode? n, string k) =>
        (n as JsonObject)?[k] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    public static int? Int(this JsonNode? n, string k) => n.Dbl(k) is { } d && Math.Abs(d) < int.MaxValue ? (int)d : null;
    public static long? Long(this JsonNode? n, string k) => n.Dbl(k) is { } d ? (long)d : null;
    public static bool Bool(this JsonNode? n, string k) => (n as JsonObject)?[k] is JsonValue v && v.GetValueKind() == JsonValueKind.True;
    public static IEnumerable<JsonObject> Objs(this JsonNode? n, string k) => ((n as JsonObject)?[k] as JsonArray)?.OfType<JsonObject>() ?? [];
    public static List<string>? Strs(this JsonNode? n, string k) =>
        ((n as JsonObject)?[k] as JsonArray)?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList();
}

public static class Http
{
    public const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    static readonly HttpClient client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    }) { Timeout = TimeSpan.FromSeconds(60) };

    public static async Task<(int Code, byte[] Data)> Get(string url, double timeout = 60, bool browser = false, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeout));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (browser) req.Headers.TryAddWithoutValidation("User-Agent", Browser);
        try
        {
            using var resp = await client.SendAsync(req, cts.Token).ConfigureAwait(false);
            return ((int)resp.StatusCode, await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The request timed out."); }
    }
    public static async Task<(int Code, string Text)> GetText(string url, double timeout = 60, bool browser = false, CancellationToken ct = default)
    {
        var (c, d) = await Get(url, timeout, browser, ct).ConfigureAwait(false);
        return (c, Encoding.UTF8.GetString(d));
    }
}

/// Runs work on the UI thread. Set by the app; tests run it inline.
public static class Ui
{
    public static Action<Action> Post { get; set; } = a => a();
}

public class ResolveError(string message) : Exception(message)
{
    public static ResolveError NotFound(string s) => new(s);
    public static ResolveError Engine(string s) => new(s);
}
public sealed class RateLimited(int? retryAfter, string output)
    : ResolveError("Rate limit" + (retryAfter is { } s ? $" (retry after {s} s)" : ""))
{
    public int? RetryAfter { get; } = retryAfter;
    public string Output { get; } = output;
}
public sealed class DownloadError(string message) : Exception(message)
{
    public static DownloadError SkippedByArchive(string e) => new($"{e} skipped this track because its archive says it was downloaded before, but it is not in your library.");
}

public static class Text
{
    public static string Tail(string s, int n) => string.Join("\n", s.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).TakeLast(n));
    public static string Clock(double? d) => d is { } v ? $"{(int)v / 60}:{(int)v % 60:00}" : "unknown length";
    public static string F0(double d) => d.ToString("0", CultureInfo.InvariantCulture);
    public static string F1(double d) => d.ToString("0.0", CultureInfo.InvariantCulture);
    public static string Time(DateTime d) => d.ToString("t");
    public static string Tracks(int n) => n == 1 ? "1 track" : $"{n:N0} tracks";
    public static string Dots(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));
}

/// Like Finder's and Explorer's name order: case-insensitive, numbers by value.
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();
    public int Compare(string? a, string? b)
    {
        a ??= ""; b ??= "";
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            bool da = char.IsAsciiDigit(a[i]), db = char.IsAsciiDigit(b[j]);
            int si = i, sj = j;
            if (da && db)
            {
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                var x = a.AsSpan(si, i - si).TrimStart('0'); var y = b.AsSpan(sj, j - sj).TrimStart('0');
                int c = x.Length != y.Length ? x.Length.CompareTo(y.Length) : x.SequenceCompareTo(y);
                if (c != 0) return c;
            }
            else
            {
                while (i < a.Length && char.IsAsciiDigit(a[i]) == da) i++;
                while (j < b.Length && char.IsAsciiDigit(b[j]) == db) j++;
                int c = string.Compare(a[si..i], b[sj..j], CultureInfo.CurrentCulture, CompareOptions.IgnoreCase);
                if (c != 0) return c;
            }
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }
}
