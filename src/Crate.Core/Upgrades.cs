using System.Globalization;
using System.Text.Json.Serialization;

namespace Crate.Core;

/// Remembers which files a scan has already checked (path + modification
/// time), across restarts.
public sealed class ScanMemory
{
    Dictionary<string, double> seen = new(Paths.Comparer);
    HashSet<string> left = new(Paths.Comparer);

    public Dictionary<string, double> Checked { get => seen; set { seen = new(Paths.Comparer); foreach (var (k, v) in value ?? []) seen[k] = v; } }
    /// Files a Rescan Everything still has to re-check. Empty otherwise.
    public HashSet<string> RescanLeft { get => left; set => left = new(value ?? [], Paths.Comparer); }
    /// The last scan was stopped (or Crate quit) before it finished.
    public bool Interrupted { get; set; }

    public bool IsScanned(string path, double mtime) => !left.Contains(path) && seen.TryGetValue(path, out var m) && Math.Abs(m - mtime) < 0.01;
    public void Begin(IEnumerable<string>? rescan = null) { Interrupted = true; if (rescan != null) left = new(rescan, Paths.Comparer); }
    /// The search for this file succeeded.
    public void Mark(string path, double mtime) { seen[path] = mtime; left.Remove(path); }
    /// The search failed: the next scan tries the file again.
    public void SearchFailed(string path) { seen.Remove(path); left.Remove(path); }
    /// A replaced file counts as scanned under its new path.
    public void Replaced(string old, string now, double mtime)
    {
        if (old != now) { seen.Remove(old); left.Remove(old); }
        Mark(now, mtime);
    }
    public void Finish() { Interrupted = false; left.Clear(); }
}

public enum UpgradeStatus { found, replacing, replaced, failed, ignored }

public sealed record UpgradeCandidate
{
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    /// "MP3 128"
    public string Current { get; set; } = "";
    public int CurrentScore { get; set; }
    public Pick Pick { get; set; } = new("", "", "", 0);
    public UpgradeStatus Status { get; set; }
    public string? Message { get; set; }
    /// Extra warning after a replacement (playlist not updated).
    public string? Note { get; set; }

    /// Skipped because it isn't the same audio; a plain Replace would only fail again.
    [JsonIgnore] public bool WasMismatch => Status == UpgradeStatus.failed && Message is { } m
        && (m.StartsWith("Lengths differ", StringComparison.Ordinal) || m.StartsWith("Audio doesn't match", StringComparison.Ordinal));

    /// File name of the replacement, if there is one.
    [JsonIgnore] public string? NewFileName => Status == UpgradeStatus.replaced && Message is { } m && m.IndexOf("New file: ", StringComparison.Ordinal) is >= 0 and var i ? m[(i + 10)..] : null;
    [JsonIgnore] public string? NewFilePath => NewFileName is { } n ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path) ?? "", n) : null;

    /// "A, B" instead of a tag's "A/B", only where the file name shows it's
    /// several artists (so AC/DC stays AC/DC). Tags are never changed.
    [JsonIgnore] public string DisplayArtist
    {
        get
        {
            var commas = Artist.Replace("/", ", ");
            return System.IO.Path.GetFileName(Path).StartsWith(commas, StringComparison.Ordinal) ? commas : Artist;
        }
    }
}

/// Swaps one library file for a better download. The old file goes to the
/// Recycle Bin. Steps are replaceable, so tests run on temp copies.
public sealed class FileReplacer
{
    internal Func<Pick, string, ProcessHandle?, Task<string>> Download = async (pick, dir, h) =>
        (await QualityScout.Download(pick, dir, h, _ => { }, _ => { }).ConfigureAwait(false)).File;
    internal Action<string> Recycle = RecycleBin.Send;
    internal Action<string, string> Move = LibraryMover.MoveExclusive;
    internal string StagingRoot = Paths.Staging;

    public async Task<string> Replace(string old, string title, string artist, Pick pick, bool matchAudio, ProcessHandle? handle)
    {
        var staging = Path.Combine(StagingRoot, $"upgrade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            var file = await Download(pick, staging, handle).ConfigureAwait(false);
            var probe = await Audio.Probe(file).ConfigureAwait(false);
            var oldProbe = await Audio.Probe(old).ConfigureAwait(false);
            if (probe.Codec is "opus" or "vorbis")
            {
                if (matchAudio) throw ResolveError.NotFound("Upgrade came as Opus; skipped");
                file = await Audio.FromOpus(file, AppSettings.OpusFallback, handle, _ => { }).ConfigureAwait(false);
                probe = await Audio.Probe(file).ConfigureAwait(false);
            }
            await Audio.CheckPlayable(file, handle).ConfigureAwait(false);
            if (probe.Duration < 35 && oldProbe.Duration > 60) throw ResolveError.NotFound($"The download is only a {(int)probe.Duration}-second preview");
            if (matchAudio)
            {
                if (Math.Abs(probe.Duration - oldProbe.Duration) > AppSettings.DurationTolerance)
                    throw ResolveError.NotFound($"Lengths differ ({Text.F0(probe.Duration)} s vs your {Text.F0(oldProbe.Duration)} s); not the same edit");
                if (Paths.Tool("fpcalc") == null) throw ResolveError.Engine("fpcalc is missing, so the audio can't be compared");
                var sim = Fingerprint.Similarity(await Fingerprint.Compute(file).ConfigureAwait(false), await Fingerprint.Compute(old).ConfigureAwait(false));
                if (sim < 0.82) throw ResolveError.NotFound($"Audio doesn't match your file ({Text.F0(sim * 100)}% similar)");
            }

            // Carry over tags and artwork.
            var rec = (await Tagger.Read([old]).ConfigureAwait(false)).FirstOrDefault();
            if (rec == null || rec.Error != null) throw ResolveError.Engine("Couldn't read your file's tags, so nothing was replaced");
            static int? I(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
            var meta = new TrackMetadata
            {
                Title = rec.Title ?? title, Artists = [rec.Artist ?? artist], SourceURL = pick.Url, Source = SourceKind.soundcloud, Album = rec.Album,
                AlbumArtist = rec.AlbumArtist, Genre = rec.Genre, Date = rec.Date, Isrc = rec.Isrc, TrackNumber = I(rec.Track), DiscNumber = I(rec.Disc),
            };
            var art = Path.Combine(staging, "cover.jpg");
            if (rec.HasArt && Paths.Tool("ffmpeg") is { } ff)
                try { await ProcessRunner.Run(ff, ["-nostdin", "-loglevel", "error", "-y", "-i", Paths.ForTool(old), "-an", "-frames:v", "1", Paths.ForTool(art)]).ConfigureAwait(false); } catch { }
            bool hasArt = File.Exists(art);
            if (rec.HasArt && !hasArt) throw ResolveError.Engine("Couldn't copy your file's artwork, so nothing was replaced");
            var comment = (string.IsNullOrEmpty(rec.Comment) ? "" : rec.Comment + " | ") + $"Upgraded to {pick.Label} from {pick.Url} by Crate";
            var check = await Tagger.Write(meta, comment, hasArt ? art : null, file).ConfigureAwait(false);
            if (check.Title != meta.TaggedTitle || check.Artist != meta.DisplayArtist) throw ResolveError.Engine("Tags didn't save on the new file, so nothing was replaced");

            // Last chance to stop before touching the library.
            handle?.Token.ThrowIfCancellationRequested();
            return Swap(old, file);
        }
        finally { try { Directory.Delete(staging, true); } catch { } }
    }

    /// Windows doesn't say where a recycled file went, so a copy is kept until
    /// the new file is in place.
    internal string Swap(string old, string file)
    {
        var dst = Path.ChangeExtension(old, Path.GetExtension(file).ToLowerInvariant());
        bool sameName = string.Equals(dst, old, StringComparison.OrdinalIgnoreCase);
        if (!sameName && File.Exists(dst)) throw ResolveError.NotFound($"{Path.GetFileName(dst)} already exists in your library, so nothing was replaced");
        var backupDir = Path.Combine(StagingRoot, $"backup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(backupDir);
        var backup = Path.Combine(backupDir, Path.GetFileName(old));
        bool keep = false;
        try
        {
            File.Copy(old, backup);
            Recycle(old);
            try { Move(file, dst); }
            catch
            {
                try { LibraryMover.MoveExclusive(backup, old); }
                catch (Exception restore)
                {
                    keep = true;
                    throw ResolveError.Engine($"The new file couldn't be added and your old file couldn't be put back. It's in the Recycle Bin, and here: {backup} ({restore.Message})");
                }
                throw;
            }
            return dst;
        }
        finally { if (!keep) try { Directory.Delete(backupDir, true); } catch { } }
    }
}

/// Scans the library for files that have a clearly better source: the same
/// recording on the artist's SoundCloud at a higher quality. Lives on the UI thread.
public sealed class UpgradeScanner : Observed
{
    public static double Seconds(DateTime utc) => (utc - DateTime.UnixEpoch).TotalSeconds;
    internal static double? Mtime(string path) { try { return File.Exists(path) ? Seconds(File.GetLastWriteTimeUtc(path)) : null; } catch { return null; } }

    sealed class State
    {
        public List<UpgradeCandidate> Candidates { get; set; } = [];
        /// Read from older versions only.
        public Dictionary<string, double>? Checked { get; set; }
        public ScanMemory? Memory { get; set; }
        public DateTime? LastScan { get; set; }
    }

    public List<UpgradeCandidate> Candidates { get; private set; } = [];
    public bool Scanning { get; private set; }
    public int Scanned { get; private set; }
    public int Total { get; private set; }
    public string? Current { get; private set; }
    public DateTime? LastScan { get; private set; }
    public ScanMemory Memory { get; private set; } = new();
    /// Shown for a few seconds when a scan has nothing to do.
    public string? Notice { get; private set; }
    /// Shown while waiting out a rate limit.
    public DateTime? WaitingUntil { get; private set; }
    public bool ReplacingAll { get; private set; }
    public (int Done, int Total) ReplaceAllProgress { get; private set; }
    public string? ReplaceAllSummary { get; private set; }
    /// Set when this version is too old to download.
    public string? Blocked { get; set; }

    bool starting, auto;
    /// Replace each upgrade as soon as the scan finds it. Remembered across launches.
    public bool AutoReplace { get => auto; set { if (auto == value) return; auto = value; AppSettings.Set("upgradesAutoReplace", value ? "true" : "false"); Raise(); } }
    /// Told about every replaced file, so playlists can follow it.
    internal Func<string, string, Task>? OnReplaced;

    /// Files at or above this many kbps aren't worth checking.
    internal const int SkipAbove = 256;
    internal double WaitScale = 1, NoticeTime = 6;
    internal Func<TrackMetadata, int, int, ProcessHandle, Task<Pick?>> Find = (m, score, margin, h) => QualityScout.Search(m, score, margin, false, h, _ => { });
    internal Func<IReadOnlyCollection<string>, Task<Dictionary<string, TagRecord>>> ReadTags = Tagger.ReadMap;
    internal Func<FileReplacer> Replacer = () => new FileReplacer();

    readonly LibraryIndex index;
    readonly string statePath, logPath;
    readonly Backoff backoff = new();
    ProcessHandle? scanHandle, allHandle;
    internal Task? Task;
    int noticeID;

    public UpgradeScanner(LibraryIndex index, string? statePath = null)
    {
        this.index = index;
        this.statePath = statePath ?? Paths.Upgrades;
        logPath = Path.ChangeExtension(this.statePath, ".log");
        auto = AppSettings.Get("upgradesAutoReplace") == "true";
        if (Json.Load<State>(this.statePath) is not { } s) return;
        Candidates = s.Candidates ?? [];
        // A replace interrupted by quitting goes back to waiting.
        foreach (var c in Candidates.Where(c => c.Status == UpgradeStatus.replacing)) { c.Status = UpgradeStatus.found; c.Message = null; }
        Memory = s.Memory ?? new ScanMemory { Checked = s.Checked ?? [] };
        LastScan = s.LastScan;
    }

    public List<UpgradeCandidate> Found => Candidates.Where(c => c.Status is not (UpgradeStatus.ignored or UpgradeStatus.replaced)).ToList();
    /// Rows Clear removes.
    public List<UpgradeCandidate> Clearable => Candidates.Where(c => c.Status is UpgradeStatus.replaced or UpgradeStatus.failed).ToList();
    public bool CanResume => Memory.Interrupted;
    public bool Starting => starting;
    public bool Busy => Scanning || starting || ReplacingAll || Candidates.Any(c => c.Status == UpgradeStatus.replacing);

    /// Removes finished rows. Waiting rows, ignored files and scan memory stay.
    public void Clear()
    {
        Candidates.RemoveAll(c => c.Status is UpgradeStatus.replaced or UpgradeStatus.failed);
        ReplaceAllSummary = null;
        Save();
    }

    public void Start(bool rescanAll = false)
    {
        if (Scanning || starting) return;
        starting = true;
        SetNotice(null);
        scanHandle = new ProcessHandle();
        Task = Run(rescanAll, scanHandle);
    }

    public void Stop() => scanHandle?.Cancel();

    async void SetNotice(string? text)
    {
        int id = ++noticeID;
        Notice = text;
        Raise();
        if (text == null) return;
        await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(NoticeTime));
        if (id == noticeID) { Notice = null; Raise(); }
    }

    /// Runs work; on a rate limit or bot check, waits and tries the same file
    /// again, so it's never marked failed or scanned.
    internal async Task<T> WaitingOutLimits<T>(Func<Task<T>> work, ProcessHandle? handle = null)
    {
        while (true)
        {
            RateLimited limit;
            try
            {
                var r = await work();
                backoff.Ok(1);
                return r;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) when (RateLimit.From(e) is not null) { limit = RateLimit.From(e)!; }
            var wait = backoff.Hit(limit.RetryAfter, 1) * WaitScale;
            WaitingUntil = DateTime.Now.AddSeconds(wait);
            Raise();
            try { await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(wait), handle?.Token ?? default); }
            finally { WaitingUntil = null; Raise(); }
        }
    }

    /// Seconds between files; slower for a while after SoundCloud pushes back.
    double Pause => AppSettings.ScanPause * (backoff.Hits == 0 ? 1 : 1 + backoff.Hits * 2) * WaitScale;

    async Task Sleep(ProcessHandle h) { try { await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(Pause), h.Token); } catch (OperationCanceledException) { } }

    async Task Run(bool rescanAll, ProcessHandle handle)
    {
        try
        {
            // Every file counts; ones already good enough pass without a search.
            var all = await System.Threading.Tasks.Task.Run(index.AllFiles);
            var files = all.Where(f => (f.Codec ?? "").ToLowerInvariant() is not ("flac" or "alac" or "aiff" or "wav") && (f.Bitrate ?? 0) / 1000 < SkipAbove).ToList();
            Memory.Begin(rescanAll ? files.Select(f => f.Path) : null);
            Save();
            var ignored = Candidates.Where(c => c.Status == UpgradeStatus.ignored).Select(c => c.Path).ToHashSet(Paths.Comparer);
            var times = await System.Threading.Tasks.Task.Run(() => files.Select(f => Mtime(f.Path)).ToList());
            // Ignored files are only looked at again by Rescan Everything.
            var todo = files.Where((f, i) => times[i] is { } m && !Memory.IsScanned(f.Path, m) && (Memory.RescanLeft.Contains(f.Path) || !ignored.Contains(f.Path))).ToList();
            if (todo.Count == 0)
            {
                // Nothing to do: no progress flash, just say so.
                Memory.Finish();
                LastScan = DateTime.UtcNow;
                SetNotice(all.Count == 0 ? "No files to scan" : $"All {all.Count} files already scanned");
                Save();
                return;
            }
            Scanning = true;
            Total = all.Count;
            Scanned = all.Count - todo.Count;
            Raise();
            Dictionary<string, TagRecord> tags = [];
            try { tags = await ReadTags(todo.Select(f => f.Path).ToList()); } catch { }
            foreach (var f in todo)
            {
                if (handle.IsCancelled) break;
                // Read before searching, so a file edited meanwhile is scanned again.
                if (Mtime(f.Path) is not { } mtime) { Memory.SearchFailed(f.Path); Scanned++; continue; }
                tags.TryGetValue(f.Path, out var rec);
                var fileName = Path.GetFileNameWithoutExtension(f.Path);
                var title = rec?.Title ?? fileName;
                var artists = (rec?.Artist ?? "").Split(',').Select(a => a.Trim()).Where(a => a.Length > 0).ToList();
                Current = $"{artists.FirstOrDefault() ?? ""} – {title}";
                Raise();
                int score = (f.Bitrate ?? 0) / 1000;
                var meta = new TrackMetadata { Title = title, Artists = artists.Count == 0 ? [fileName] : artists, Source = SourceKind.soundcloud, Duration = f.Duration };
                // Lossless always counts; lossy must be at least ~25% better.
                int margin = Math.Max(24, score / 4);
                try
                {
                    var pick = await WaitingOutLimits(() => Find(meta, score, margin, handle), handle);
                    Memory.Mark(f.Path, mtime);
                    if (pick != null && !Candidates.Any(c => Paths.Same(c.Path, f.Path) && c.Status == UpgradeStatus.replacing))
                    {
                        var c = new UpgradeCandidate { Path = f.Path, Title = title, Artist = string.Join(", ", artists), Current = $"{(f.Codec ?? "?").ToUpperInvariant()} {score}", CurrentScore = score, Pick = pick };
                        Candidates.RemoveAll(x => Paths.Same(x.Path, f.Path));
                        Candidates.Add(c);
                        Save();
                        if (AutoReplace && !handle.IsCancelled) await Replace(c, handle: handle);
                    }
                }
                catch (Exception)
                {
                    // Only Stop Scan ends the scan. A timeout or any other failure on one file
                    // (its own cancellation included) moves on to the next file.
                    if (handle.IsCancelled) break;
                    Memory.SearchFailed(f.Path);
                }
                Scanned++;
                Save();
                await Sleep(handle);
            }
            if (!handle.IsCancelled) Memory.Finish();
            LastScan = DateTime.UtcNow;
        }
        finally
        {
            starting = false;
            Scanning = false;
            Current = null;
            Save();
        }
    }

    /// The same checks as Replace, one file at a time with a pause between
    /// downloads. Files that fail a check are left untouched.
    public void ReplaceAll()
    {
        if (ReplacingAll) return;
        var todo = Candidates.Where(c => c.Status == UpgradeStatus.found).ToList();
        if (todo.Count == 0) return;
        ReplacingAll = true;
        ReplaceAllSummary = null;
        ReplaceAllProgress = (0, todo.Count);
        Raise();
        allHandle = new ProcessHandle();
        Task = Go(allHandle);

        async Task Go(ProcessHandle h)
        {
            try
            {
                foreach (var c in todo)
                {
                    if (h.IsCancelled) break;
                    await Replace(c, handle: h);
                    ReplaceAllProgress = (ReplaceAllProgress.Done + 1, todo.Count);
                    Raise();
                    await Sleep(h);
                }
                var paths = todo.Select(c => c.Path).ToHashSet(Paths.Comparer);
                var mine = Candidates.Where(c => paths.Contains(c.Path)).ToList();
                int N(UpgradeStatus s) => mine.Count(c => c.Status == s);
                var t = $"Replaced {N(UpgradeStatus.replaced)} of {todo.Count}";
                if (N(UpgradeStatus.failed) is > 0 and var failed) t += $" · {failed} skipped (failed a check; your files are unchanged)";
                if (N(UpgradeStatus.found) is > 0 and var left) t += $" · {left} not run (stopped)";
                ReplaceAllSummary = t;
            }
            finally { ReplacingAll = false; Raise(); }
        }
    }

    public void StopReplaceAll() => allHandle?.Cancel();

    public void Ignore(UpgradeCandidate c) { Update(c.Path, x => x.Status = UpgradeStatus.ignored); Save(); }

    /// Replaces one file you approved. With anyway, the length and fingerprint
    /// match is skipped (Redownload); everything else still applies. If
    /// anything fails, your file is left exactly as it was.
    public async Task Replace(UpgradeCandidate candidate, bool anyway = false, string? link = null, ProcessHandle? handle = null)
    {
        if (Candidates.FirstOrDefault(c => Paths.Same(c.Path, candidate.Path)) is not { Status: UpgradeStatus.found or UpgradeStatus.failed } cur) return;
        var before = cur with { };
        if (Blocked is { } why) { cur.Status = UpgradeStatus.failed; cur.Message = why; Save(); return; }
        var pick = link != null ? new Pick(link, "download/bestaudio[ext=m4a]", "pasted link", 0) : candidate.Pick;
        Update(cur.Path, c => { c.Status = UpgradeStatus.replacing; c.Message = anyway ? "Downloading…" : "Downloading and checking…"; });
        try
        {
            var dst = await WaitingOutLimits(() => System.Threading.Tasks.Task.Run(() => Replacer().Replace(before.Path, before.Title, before.Artist, pick, !anyway, handle)), handle);
            Update(before.Path, c => { c.Status = UpgradeStatus.replaced; c.Pick = pick; c.Message = $"Replaced. New file: {Path.GetFileName(dst)}"; });
            Memory.Replaced(before.Path, dst, Mtime(dst) ?? 0);
            Save();
            try { if (OnReplaced is { } f) await f(before.Path, dst); }
            catch (Exception e) { Update(before.Path, c => c.Note = $"rekordbox playlist not updated: {e.Message}"); }
            Log($"{(anyway ? "Redownloaded" : "Replaced")} {Path.GetFileName(before.Path)} ({before.Current}) with {Path.GetFileName(dst)} ({pick.Label}) from {pick.Url}; original in Recycle Bin");
        }
        catch (Exception e)
        {
            if (handle?.IsCancelled == true || e is OperationCanceledException) Update(before.Path, c => { c.Status = before.Status; c.Message = before.Message; });
            else Update(before.Path, c => { c.Status = UpgradeStatus.failed; c.Message = e.Message; });
        }
        Save();
    }

    /// Every replacement is appended to upgrades.log in Crate's folder.
    void Log(string line) { try { File.AppendAllText(logPath, $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {line}\n"); } catch { } }

    void Update(string path, Action<UpgradeCandidate> f)
    {
        if (Candidates.FirstOrDefault(c => Paths.Same(c.Path, path)) is not { } c) return;
        f(c);
        Raise();
    }

    void Save()
    {
        try { Paths.WriteAtomic(statePath, Json.Write(new State { Candidates = Candidates, Memory = Memory, LastScan = LastScan })); } catch { }
        Raise();
    }
}
