using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Crate.Core;

public sealed record IndexedFile(string Path, string? Title, string? Artist, string? Isrc, double? Duration, string? Codec, int? Bitrate, string? Fingerprint);

public abstract record DuplicateVerdict
{
    public sealed record Unique : DuplicateVerdict;
    /// Definitely the same track. Reason is shown in the queue.
    public sealed record Duplicate(IndexedFile File, string Reason) : DuplicateVerdict;
    /// Same name, different length: the user decides.
    public sealed record Ambiguous(List<IndexedFile> Files, string Reason) : DuplicateVerdict;
}

/// Read-only index of the library folder: it only reads tags and stats.
public sealed class LibraryIndex(string folder) : IDisposable
{
    readonly object gate = new();
    SqliteConnection? db;
    bool scanning, again;
    readonly Dictionary<string, uint[]> fpCache = new(Paths.Comparer);
    const string Cols = "path,title,artist,isrc,duration,codec,bitrate,fingerprint";
    const string FCols = "f.path,f.title,f.artist,f.isrc,f.duration,f.codec,f.bitrate,f.fingerprint";

    public string Folder { get; private set; } = folder;
    public int Count { get; private set; }
    public void SetFolder(string f) { lock (gate) Folder = f; }

    public void Open(string? path = null)
    {
        lock (gate)
        {
            if (db != null) return;
            Paths.EnsureDirectories();
            db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path ?? Paths.IndexDB, Pooling = false }.ToString());
            db.Open();
            Exec("PRAGMA journal_mode=WAL");
            long wanted = 100 + Normalizer.Version, stored = 0;
            Query("PRAGMA user_version", r => stored = r.GetInt64(0));
            if (stored != wanted)
            {
                Exec("DROP TABLE IF EXISTS files; DROP TABLE IF EXISTS urls; DROP TABLE IF EXISTS names");
                Exec($"PRAGMA user_version={wanted}");
            }
            // Windows file names ignore case.
            var nc = OperatingSystem.IsWindows() ? " COLLATE NOCASE" : "";
            Exec($"""
                CREATE TABLE IF NOT EXISTS files(path TEXT PRIMARY KEY{nc}, size INTEGER, mtime REAL, title TEXT, artist TEXT, album TEXT,
                  isrc TEXT, duration REAL, codec TEXT, bitrate INTEGER, fingerprint TEXT);
                CREATE TABLE IF NOT EXISTS urls(url TEXT, path TEXT{nc});
                CREATE TABLE IF NOT EXISTS names(title_key TEXT, artists TEXT, path TEXT{nc});
                CREATE INDEX IF NOT EXISTS urls_url ON urls(url);
                CREATE INDEX IF NOT EXISTS names_key ON names(title_key);
                CREATE INDEX IF NOT EXISTS files_isrc ON files(isrc);
                CREATE INDEX IF NOT EXISTS urls_path ON urls(path);
                CREATE INDEX IF NOT EXISTS names_path ON names(path)
                """);
            RefreshCount();
        }
    }

    /// Incremental: only files whose size or mtime changed are re-read. Calls
    /// during a scan coalesce into one follow-up scan.
    public async Task Scan(Action<string>? log = null)
    {
        lock (gate) { if (scanning) { again = true; return; } scanning = true; }
        while (true)
        {
            lock (gate) again = false;
            try { await ScanOnce(log).ConfigureAwait(false); }
            catch { lock (gate) scanning = false; throw; }
            lock (gate) { if (!again) { scanning = false; return; } }
        }
    }

    async Task ScanOnce(Action<string>? log)
    {
        var dir = Folder;
        var onDisk = new Dictionary<string, (long, double)>(Paths.Comparer);
        // Flat folder by design: no recursion.
        if (Directory.Exists(dir))
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
                if (Audio.IsAudio(f.Name) && (f.Attributes & FileAttributes.Hidden) == 0) onDisk[f.FullName] = (f.Length, UpgradeScanner.Seconds(f.LastWriteTimeUtc));
        var known = new Dictionary<string, (long, double)>(Paths.Comparer);
        lock (gate) Query("SELECT path,size,mtime FROM files", r => known[r.GetString(0)] = (r.IsDBNull(1) ? -1 : r.GetInt64(1), r.IsDBNull(2) ? 0 : r.GetDouble(2)));
        var removed = known.Keys.Where(p => !onDisk.ContainsKey(p)).ToList();
        lock (gate) foreach (var p in removed) Delete(p);
        var changed = onDisk.Where(e => !known.TryGetValue(e.Key, out var k) || k.Item1 != e.Value.Item1 || Math.Abs(k.Item2 - e.Value.Item2) > 0.5)
            .Select(e => e.Key).Order(StringComparer.Ordinal).ToList();
        if (changed.Count > 0) log?.Invoke($"Indexing {changed.Count} file(s)…");
        foreach (var chunk in changed.Chunk(200))
        {
            List<TagRecord> recs;
            try { recs = await Tagger.Read(chunk).ConfigureAwait(false); } catch { continue; }
            lock (gate)
            {
                Exec("BEGIN");
                foreach (var r in recs) Upsert(r);
                Exec("COMMIT");
            }
        }
        lock (gate) RefreshCount();
        if (changed.Count > 0 || removed.Count > 0) log?.Invoke($"Library index: {Count} files ({changed.Count} updated, {removed.Count} removed)");
    }

    /// Adds a file Crate just moved into the library, without a full scan.
    public void Add(TagRecord r) { lock (gate) { if (db == null) return; Upsert(r); RefreshCount(); } }

    void Upsert(TagRecord r)
    {
        if (r.Error != null) return;
        Delete(r.Path);
        Run("INSERT INTO files VALUES(?,?,?,?,?,?,?,?,?,?,NULL)", r.Path, r.Size, r.Mtime, r.Title, r.Artist, r.Album, r.Isrc?.ToUpperInvariant(), r.Duration, r.Codec, r.Bitrate);
        foreach (var u in r.Urls.Select(LinkDetector.Canonical).Distinct()) Run("INSERT INTO urls VALUES(?,?)", u, r.Path);
        var title = r.Title ?? Path.GetFileNameWithoutExtension(r.Path);
        foreach (var k in Normalizer.Keys(title, r.Artist == null ? [] : [r.Artist], false))
            Run("INSERT INTO names VALUES(?,?,?)", k.TitleKey, string.Join('|', k.Artists.Order(StringComparer.Ordinal)), r.Path);
    }

    void Delete(string path)
    {
        fpCache.Remove(path);
        Run("DELETE FROM files WHERE path=?", path);
        Run("DELETE FROM urls WHERE path=?", path);
        Run("DELETE FROM names WHERE path=?", path);
    }

    void RefreshCount() => Query("SELECT COUNT(*) FROM files", r => Count = r.GetInt32(0));

    public IndexedFile? FileAt(string path) => First($"SELECT {Cols} FROM files WHERE path=?", path);

    IndexedFile? First(string sql, params object?[] args)
    {
        IndexedFile? f = null;
        lock (gate) if (db != null) Query(sql, r => f ??= Row(r), args);
        return f;
    }

    /// Duplicate check against resolved metadata, before any download.
    public DuplicateVerdict Check(TrackMetadata m, double tolerance)
    {
        if (!string.IsNullOrEmpty(m.Isrc) && First($"SELECT {Cols} FROM files WHERE isrc=? LIMIT 1", m.Isrc.ToUpperInvariant()) is { } byIsrc)
            return new DuplicateVerdict.Duplicate(byIsrc, $"Same ISRC ({m.Isrc})");
        foreach (var raw in new[] { m.SourceURL, m.MatchURL })
        {
            if (string.IsNullOrEmpty(raw)) continue;
            if (First($"SELECT {FCols} FROM urls u JOIN files f ON f.path=u.path WHERE u.url=? LIMIT 1", LinkDetector.Canonical(raw)) is { } byUrl)
                return new DuplicateVerdict.Duplicate(byUrl, "Same source URL");
        }
        var found = new Dictionary<string, IndexedFile>(Paths.Comparer);
        lock (gate)
        {
            if (db == null) return new DuplicateVerdict.Unique();
            foreach (var k in Normalizer.Keys(m.Title, m.Artists, m.TrustArtists))
                Query($"SELECT n.artists,{FCols} FROM names n JOIN files f ON f.path=n.path WHERE n.title_key=?", r =>
                {
                    if (!r.GetString(0).Split('|').Any(k.Artists.Contains)) return;
                    var f = Row(r, 1);
                    found[f.Path] = f;
                }, k.TitleKey);
        }
        if (found.Count == 0) return new DuplicateVerdict.Unique();
        var sorted = found.Values.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        if (m.Duration is not { } d) return new DuplicateVerdict.Ambiguous(sorted, "Same artist and title (source has no duration)");
        if (sorted.FirstOrDefault(f => f.Duration is { } x && Math.Abs(x - d) <= tolerance) is { } close)
            return new DuplicateVerdict.Duplicate(close, "Same artist and title, same length");
        return new DuplicateVerdict.Ambiguous(sorted, "Same artist and title, different length");
    }

    public List<IndexedFile> AllFiles()
    {
        var o = new List<IndexedFile>();
        lock (gate) if (db != null) Query($"SELECT {Cols} FROM files ORDER BY path", r => o.Add(Row(r)));
        return o;
    }

    public List<string> PathsMissingFingerprint()
    {
        var o = new List<string>();
        lock (gate) if (db != null) Query("SELECT path FROM files WHERE fingerprint IS NULL ORDER BY path", r => o.Add(r.GetString(0)));
        return o;
    }

    public void SetFingerprint(string path, uint[] fp)
    {
        lock (gate)
        {
            if (db == null) return;
            // An empty marker means "tried, no fingerprint" so it isn't retried forever.
            Run("UPDATE files SET fingerprint=? WHERE path=?", fp.Length == 0 ? "" : Fingerprint.Encode(fp), path);
            fpCache[path] = fp;
        }
    }

    /// Best fingerprint match in the library for a new file. Heavy: call off the UI thread.
    public (IndexedFile File, double Similarity)? FingerprintMatch(uint[] fp, double? duration)
    {
        (IndexedFile, double)? best = null;
        foreach (var f in AllFiles())
        {
            if (string.IsNullOrEmpty(f.Fingerprint)) continue;
            // Cheap pre-filter: lengths must be close before comparing audio.
            if (duration is { } a && f.Duration is { } b && Math.Abs(a - b) > Math.Max(5, 0.03 * Math.Max(a, b))) continue;
            uint[]? other;
            lock (gate) if (!fpCache.TryGetValue(f.Path, out other)) fpCache[f.Path] = other = Fingerprint.Decode(f.Fingerprint);
            var sim = Fingerprint.Similarity(fp, other);
            if (Fingerprint.IsSameRecording(sim, duration, f.Duration) && sim > (best?.Item2 ?? 0)) best = (f, sim);
        }
        return best;
    }

    public int FingerprintedCount()
    {
        int n = 0;
        lock (gate) if (db != null) Query("SELECT COUNT(*) FROM files WHERE fingerprint IS NOT NULL AND fingerprint != ''", r => n = r.GetInt32(0));
        return n;
    }

    static IndexedFile Row(SqliteDataReader r, int o = 0)
    {
        string? S(int i) => r.IsDBNull(o + i) ? null : r.GetString(o + i);
        return new(r.GetString(o), S(1), S(2), S(3), r.IsDBNull(o + 4) ? null : r.GetDouble(o + 4), S(5), r.IsDBNull(o + 6) ? null : r.GetInt32(o + 6), S(7));
    }

    void Exec(string sql) { using var c = db!.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
    SqliteCommand Command(string sql, object?[] args)
    {
        var c = db!.CreateCommand();
        // Named parameters, numbered in order.
        int n = 0;
        c.CommandText = Regex.Replace(sql, @"\?", _ => "$p" + n++);
        for (int i = 0; i < args.Length; i++) c.Parameters.AddWithValue("$p" + i, args[i] ?? DBNull.Value);
        return c;
    }
    void Run(string sql, params object?[] args) { using var c = Command(sql, args); c.ExecuteNonQuery(); }
    void Query(string sql, Action<SqliteDataReader> row, params object?[] args)
    {
        using var c = Command(sql, args);
        using var r = c.ExecuteReader();
        while (r.Read()) row(r);
    }
    public void Dispose() { lock (gate) { db?.Dispose(); db = null; } }
}

/// Calls onChange (debounced) whenever something in the library folder changes.
public sealed class FolderWatcher(Action onChange) : IDisposable
{
    FileSystemWatcher? watcher;
    readonly Timer timer = new(_ => onChange());

    public void Start(string folder)
    {
        watcher?.Dispose();
        watcher = null;
        try
        {
            Directory.CreateDirectory(folder);
            var w = new FileSystemWatcher(folder) { IncludeSubdirectories = false, InternalBufferSize = 65536 };
            w.Created += Fire; w.Changed += Fire; w.Deleted += Fire; w.Renamed += Fire;
            w.Error += (_, _) => Fire(null, null);
            w.EnableRaisingEvents = true;
            watcher = w;
        }
        catch { }
    }
    void Fire(object? s, EventArgs? e) => timer.Change(1000, Timeout.Infinite);
    public void Dispose() { watcher?.Dispose(); timer.Dispose(); }
}

public static partial class LibraryMover
{
    /// "Artist - Title (Version)", safe on Windows, with a sane length.
    public static string BaseName(TrackMetadata m)
    {
        var artist = m.DisplayArtist;
        if (artist.Length > 80) artist = m.Artists.FirstOrDefault() ?? artist;
        return Sanitize($"{artist} - {m.TaggedTitle}");
    }

    static readonly Regex reserved = new(@"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]|conin\$|conout\$)(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Sanitize(string s)
    {
        var o = new StringBuilder();
        foreach (var r in s.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(r);
            bool bad = "/\\:*?\"<>|".Contains(r.ToString()) || Rune.IsControl(r) || r.Value is 0x2028 or 0x2029 || cat == System.Globalization.UnicodeCategory.Format;
            o.Append(bad ? "-" : r.ToString());
        }
        var t = string.Join(' ', o.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).TrimStart('.').Trim();
        if (Encoding.UTF8.GetByteCount(t) > 200)
        {
            var info = new System.Globalization.StringInfo(t);
            if (info.LengthInTextElements > 180) t = info.SubstringByTextElements(0, 180);
            // NTFS allows 255 UTF-16 units per name; leave room for " (999).aiff".
            while (t.Length > 230) t = t[..^(char.IsLowSurrogate(t[^1]) ? 2 : 1)];
        }
        // Windows drops trailing dots and spaces, and refuses device names.
        t = t.TrimEnd('.', ' ').Trim();
        if (reserved.IsMatch(t)) t = "_" + t;
        return t.Length == 0 ? "Untitled" : t;
    }

    /// Moves a verified file into the library. Never overwrites: on a name
    /// collision it tries " (2)", " (3)", …
    public static string MoveIntoLibrary(string src, TrackMetadata meta, string library)
    {
        var ext = Path.GetExtension(src).ToLowerInvariant();
        var name = BaseName(meta);
        Directory.CreateDirectory(library);
        for (int n = 1; n <= 999; n++)
        {
            var dst = Path.Combine(library, n == 1 ? name + ext : $"{name} ({n}){ext}");
            if (File.Exists(dst) || Directory.Exists(dst)) continue;
            try { MoveExclusive(src, dst); return dst; }
            catch (IOException) when (File.Exists(dst) && File.Exists(src)) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { throw new IOException($"Could not move {Path.GetFileName(src)} into the library: {e.Message}", e); }
        }
        throw new IOException($"Too many files named {name}");
    }

    /// Fails instead of overwriting. Across drives, the copy appears under its
    /// final name only once complete.
    public static void MoveExclusive(string src, string dst)
    {
        if (Paths.Same(Path.GetPathRoot(Path.GetFullPath(src)), Path.GetPathRoot(Path.GetFullPath(dst)))) { File.Move(src, dst, false); return; }
        var tmp = dst + ".crate-part";
        try { File.Copy(src, tmp, true); File.Move(tmp, dst, false); }
        catch { try { File.Delete(tmp); } catch { } throw; }
        try { File.Delete(src); } catch { }
    }
}

public static class RecycleBin
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd; public uint wFunc; public string pFrom; public string? pTo; public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted; public IntPtr hNameMappings; public string? lpszProgressTitle;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);
    [StructLayout(LayoutKind.Sequential)] struct SHQUERYRBINFO { public uint cbSize; public long i64Size, i64NumItems; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHQueryRecycleBinW(string root, ref SHQUERYRBINFO info);

    /// Throws unless the file went to the Recycle Bin. A drive without one
    /// (network, some USB) would delete it for good, so that's refused.
    public static void Send(string path)
    {
        if (!OperatingSystem.IsWindows()) throw ResolveError.Engine("The Recycle Bin is only available on Windows");
        var root = Path.GetPathRoot(Path.GetFullPath(path)) ?? "";
        var q = new SHQUERYRBINFO { cbSize = (uint)Marshal.SizeOf<SHQUERYRBINFO>() };
        bool fixedDrive = false;
        try { fixedDrive = new DriveInfo(root).DriveType == DriveType.Fixed; } catch { }
        if (!fixedDrive || SHQueryRecycleBinW(root, ref q) != 0) throw ResolveError.Engine("This drive has no Recycle Bin, so nothing was replaced");
        // FO_DELETE; ALLOWUNDO | NOCONFIRMATION | SILENT | NOERRORUI | WANTNUKEWARNING
        var op = new SHFILEOPSTRUCT { wFunc = 3, pFrom = path + "\0\0", fFlags = 0x40 | 0x10 | 0x4 | 0x400 | 0x4000 };
        int rc = SHFileOperationW(ref op);
        if (rc != 0 || op.fAnyOperationsAborted || File.Exists(path)) throw ResolveError.Engine("Windows couldn't move your file to the Recycle Bin. Is it open in another app?");
    }
}
