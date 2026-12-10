using System.Text.RegularExpressions;

namespace Crate.Core;

public enum LibraryMatch { none, possible, inLibrary }

/// The queue and everything it needs. Lives on the UI thread: awaits here
/// return to it, so state is only ever changed from one thread.
public sealed class QueueController : Observed
{
    public List<QueueItem> Items { get; } = [];
    public List<Batch> Batches { get; } = [];
    /// Album/playlist tracks cleared from view. Their playlist still needs them.
    readonly Dictionary<Guid, QueueItem> cleared = [];
    /// Called once per album/playlist when every track has finished.
    public Action<Batch>? OnBatchFinished;
    public RekordboxXml Xml { get; }
    public List<HistoryEntry> History { get; private set; }
    /// Raised only when History changes, so a long list isn't rebuilt for progress.
    public event Action? HistoryChanged;
    public List<string> MissingTools { get; private set; } = [];
    public int LibraryCount { get; private set; }
    public string IndexStatus { get; private set; } = "Not indexed yet";
    public bool Ready { get; internal set; }
    /// Set when a service asks Crate to back off.
    public DateTime? QueuePausedUntil { get; private set; }
    public string? QueueNotice { get; private set; }
    public bool UpdatingEngines { get; private set; }
    public List<string> EngineLog { get; } = [];
    public string EngineVersions { get; private set; } = "";
    public string? LastNotice { get; set; }
    /// Set when this version is too old to download. The queue still accepts links.
    public string? Blocked { get; private set; }

    public LibraryIndex Index { get; }
    public UpgradeScanner Upgrades { get; }
    readonly Backoff backoff = new();
    readonly string attentionPath, historyPath;
    FolderWatcher? watcher;
    bool fingerprinting, libraryStarted;
    int resumeID;

    public QueueController(string? attention = null, string? history = null, RekordboxXml? xml = null, UpgradeScanner? upgrades = null, LibraryIndex? index = null)
    {
        attentionPath = attention ?? Paths.Attention;
        historyPath = history ?? Paths.History;
        Xml = xml ?? new RekordboxXml();
        Index = index ?? new LibraryIndex(AppSettings.LibraryFolder);
        Upgrades = upgrades ?? new UpgradeScanner(Index);
        History = Json.Load<List<HistoryEntry>>(historyPath) ?? [];
        Upgrades.OnReplaced = LibraryFileMoved;
    }

    /// Tests only: shows a batch without downloading anything.
    internal void Load(Batch batch, IEnumerable<QueueItem> members)
    {
        Batches.Add(batch);
        foreach (var m in members) { m.BatchID = batch.Id; Insert(Items.Count, m); }
    }

    void Insert(int i, QueueItem item)
    {
        item.Changed += Raise;
        Items.Insert(i, item);
    }

    // MARK: Setup

    public async Task Bootstrap()
    {
        Paths.EnsureDirectories();
        await Task.Run(() => { try { Engines.CleanUp(); } catch { } CleanStaging(); });
        LoadAttention();
        await RefreshDependencies();
        if (MissingTools.Count == 0) await StartLibrary();
    }

    /// Downloads left half-done by a crash. Backups from a failed swap stay.
    static void CleanStaging()
    {
        try
        {
            foreach (var d in Directory.EnumerateDirectories(Paths.Staging))
                if (!Path.GetFileName(d).StartsWith("backup-", StringComparison.Ordinal)) try { Directory.Delete(d, true); } catch { }
        }
        catch { }
    }

    public async Task RefreshDependencies()
    {
        MissingTools = await Task.Run(Engines.Missing);
        Raise();
        if (MissingTools.Count == 0) { EngineVersions = await Engines.Versions(); Raise(); }
    }

    public async Task StartLibrary()
    {
        if (libraryStarted) return;
        libraryStarted = true;
        try
        {
            await Task.Run(() => Index.Open());
            Index.SetFolder(AppSettings.LibraryFolder);
            Status("Indexing library…");
            await Task.Run(() => Index.Scan(m => Ui.Post(() => Status(m))));
        }
        catch (Exception e) { libraryStarted = false; Status(e.Message); return; }
        LibraryCount = Index.Count;
        Status(Text.Tracks(LibraryCount));
        Ready = true;
        StartFingerprinting();
        watcher = new FolderWatcher(() => Ui.Post(() => _ = Rescan()));
        watcher.Start(AppSettings.LibraryFolder);
        Pump();
    }

    void Status(string s) { IndexStatus = s; Raise(); }

    public async Task Rescan()
    {
        try { await Task.Run(() => Index.Scan()); } catch (Exception e) { Status(e.Message); return; }
        LibraryCount = Index.Count;
        Status(Text.Tracks(LibraryCount));
        StartFingerprinting();
    }

    public async Task LibraryFolderChanged()
    {
        Index.SetFolder(AppSettings.LibraryFolder);
        watcher?.Start(AppSettings.LibraryFolder);
        await Rescan();
    }

    /// Nothing downloads while this version is older than the minimum.
    public void SetBlocked(string? why)
    {
        if (Blocked == why) return;
        Blocked = why;
        Upgrades.Blocked = why;
        Raise();
        Pump();
    }

    // MARK: Queue

    /// Queues every supported link in the text. Returns how many were added.
    public int Add(string text) => Add(LinkDetector.Detect(text));

    public int Add(IEnumerable<DetectedLink> links, IReadOnlyDictionary<string, LinkPreview>? previews = null)
    {
        int added = 0, seen = 0;
        foreach (var link in links)
        {
            seen++;
            // Don't queue the same link twice while it is still pending.
            if (Items.Any(i => i.Link.Canonical == link.Canonical && !i.Stage.IsTerminal() && i.Stage != Stage.needsAttention)) continue;
            // A single track already waiting in Needs attention: retry that one.
            if (Items.FirstOrDefault(i => i.Link.Canonical == link.Canonical && i.Stage == Stage.needsAttention && i.BatchID == null && !i.Running) is { } waiting)
            {
                Retry(waiting, true);
                added++;
                continue;
            }
            var item = new QueueItem(link) { Preview = previews?.GetValueOrDefault(link.Canonical) };
            Insert(0, item);
            added++;
        }
        if (added == 0) LastNotice = seen == 0 ? "No supported links found." : "Those links are already in the queue.";
        Raise();
        Pump();
        return added;
    }

    public List<QueueItem> ActiveItems => Items.Where(i => i.Stage != Stage.needsAttention).ToList();
    public List<QueueItem> AttentionItems => Items.Where(i => i.Stage == Stage.needsAttention).ToList();

    internal void Pump()
    {
        if (!Ready || Blocked != null) return;
        if (QueuePausedUntil is { } until)
        {
            if (until > DateTime.Now) return;
            QueuePausedUntil = null;
            QueueNotice = null;
            Raise();
        }
        int limit = backoff.Allowed(AppSettings.Concurrency), running = Items.Count(i => i.Running);
        foreach (var item in Enumerable.Reverse(Items).ToList())
        {
            if (running >= limit) break;
            if (item.Stage != Stage.queued || item.Running || item.Paused) continue;
            running++;
            // Set before starting: a second Pump must not start it again.
            item.Running = true;
            _ = Start(item);
        }
    }

    async Task Start(QueueItem item)
    {
        await Task.Yield();
        try { await Process(item); }
        catch (Exception e) { Fail(item, e.Message, 1); }
        item.Running = false;
        item.Handle = null;
        if (item.Stage == Stage.ready) backoff.Ok(AppSettings.Concurrency);
        await CheckBatch(item);
        Pump();
    }

    public void Pause(QueueItem item) { item.Paused = true; item.Append("Paused"); var h = item.Handle; Task.Run(() => h?.Pause()); }

    public void Resume(QueueItem item)
    {
        item.Paused = false;
        item.Append("Resumed");
        var h = item.Handle;
        Task.Run(() => h?.Resume());
        Pump();
    }

    public void Cancel(QueueItem item)
    {
        var h = item.Handle;
        bool running = item.Running;
        Task.Run(() => h?.Cancel());
        if (!item.Stage.IsTerminal()) item.Stage = Stage.cancelled;
        item.Append("Cancelled");
        if (item.Metadata is { } m) Downloaders.Forget(m);
        // A running item cleans up when it stops: its tools still hold the files.
        if (!running) { CleanupStaging(item); _ = CheckBatch(item); }
        SaveAttention();
        Raise();
    }

    public void Retry(QueueItem item, bool clearOverride = false)
    {
        if (item.Running) return;
        if (clearOverride) item.OverrideURL = null;
        item.Stage = Stage.queued;
        item.Message = null;
        item.Flags = [];
        item.KeptDespiteCheck = false;
        item.Decision = null;
        item.Candidates = null;
        item.Paused = false;
        item.Append("Retrying");
        Pump();
        SaveAttention();
        Raise();
    }

    public void Remove(QueueItem item)
    {
        if (item.Running) Cancel(item);
        Hide([item]);
        SaveAttention();
        if (item.Running) return;
        if (!item.Stage.IsTerminal()) item.Stage = Stage.cancelled;
        _ = CheckBatch(item);
    }

    /// Finished rows that Clear Completed would remove.
    public List<QueueItem> CompletedItems => Items.Where(i => i.Stage.IsTerminal() && !i.Running).ToList();
    public void ClearFinished() => Hide(CompletedItems);

    /// Takes rows off screen. Album/playlist tracks stay known to their batch,
    /// so its rekordbox playlist and totals don't change.
    void Hide(List<QueueItem> gone)
    {
        var ids = gone.Select(g => g.Id).ToHashSet();
        foreach (var i in gone)
        {
            if (i.BatchID != null) cleared[i.Id] = i;
            i.Changed -= Raise;
        }
        Items.RemoveAll(i => ids.Contains(i.Id));
        // A batch with nothing left to finish is done; forget it.
        foreach (var b in Batches.ToList())
            if (b.Summary != null && VisibleItems(b).Count == 0 && ItemsIn(b).All(i => i.Stage.IsTerminal() && !i.Running))
            {
                foreach (var id in b.ItemIDs) cleared.Remove(id);
                Batches.Remove(b);
            }
        Raise();
    }

    /// A library file was replaced: update everything that points at it.
    internal async Task LibraryFileMoved(string old, string now)
    {
        foreach (var i in Items.Concat(cleared.Values).ToList())
        {
            if (Paths.Same(i.FinalPath, old)) i.FinalPath = now;
            if (i.ExistingFile is { } e && Paths.Same(e.Path, old)) i.ExistingFile = e with { Path = now };
        }
        if (History.Any(h => Paths.Same(h.Path, old)))
        {
            foreach (var h in History.Where(h => Paths.Same(h.Path, old))) h.Path = now;
            SaveHistory();
        }
        await Xml.Remap(new() { [old] = now });
    }

    // MARK: Decisions

    public void DownloadAnyway(QueueItem item)
    {
        item.Decision = null;
        item.SkipDedupe = true;
        item.Append("You chose: download anyway");
        Retry(item);
    }

    public void SkipAsDuplicate(QueueItem item)
    {
        item.Decision = null;
        item.Stage = Stage.alreadyInLibrary;
        item.Append("You chose: skip, already in library");
        Record(item);
        _ = CheckBatch(item);
    }

    public async void KeepStaged(QueueItem item)
    {
        if (item.Decision is not PendingDecision.Verification v || item.Metadata is not { } meta) return;
        item.KeptDespiteCheck = true;
        if (item.Flags.Count == 0) item.Flags.Add(v.Issue);
        item.Decision = null;
        item.Append("You chose: keep anyway");
        await Finish(item, v.Staged, meta);
        await CheckBatch(item);
    }

    /// "Better version available": keep the existing file untouched.
    public void KeepExisting(QueueItem item)
    {
        item.Decision = null;
        item.Stage = Stage.alreadyInLibrary;
        item.Message = "Kept your existing copy";
        item.Append("You chose: keep existing file");
        if (item.Metadata is { } m) Downloaders.Forget(m);
        CleanupStaging(item);
        Record(item);
        _ = CheckBatch(item);
    }

    /// "Better version available": add the new file next to the old one. The
    /// old file is never replaced; swapping it in rekordbox is up to you.
    public async void AddBetterCopy(QueueItem item)
    {
        if (item.Decision is not PendingDecision.BetterVersion b || item.Metadata is not { } meta) return;
        item.Decision = null;
        item.Append("You chose: add the better copy alongside the existing file");
        await Finish(item, b.Staged, meta);
        await CheckBatch(item);
    }

    public void DiscardStaged(QueueItem item)
    {
        item.Decision = null;
        item.Append("You chose: discard");
        if (item.Metadata is { } m) Downloaders.Forget(m);
        CleanupStaging(item);
        Fail(item, "Discarded after verification", 1);
        _ = CheckBatch(item);
    }

    // MARK: Pipeline

    static string StagingDir(QueueItem item) => Path.Combine(Paths.Staging, item.Id.ToString("N"));
    static void CleanupStaging(QueueItem item) { try { Directory.Delete(StagingDir(item), true); } catch { } }
    static string FreshStaging(QueueItem item) { CleanupStaging(item); return Directory.CreateDirectory(StagingDir(item)).FullName; }
    static Action<string> Logger(QueueItem item) => line => Ui.Post(() => item.Append(line));

    internal void Fail(QueueItem item, string message, int step)
    {
        item.Stage = Stage.needsAttention;
        item.Message = message;
        item.FailureStep = Math.Max(item.FailureStep ?? 0, step);
        item.Progress = null;
        item.Append($"Needs attention: {message}");
        SaveAttention();
    }

    static readonly Regex foundSongs = new(@"Found (\d+) songs in (.+?) \(");

    async Task<List<TrackMetadata>?> Resolve(QueueItem item, ProcessHandle handle, Action<string> log)
    {
        if (item.Metadata is { Source: SourceKind.spotify, SpotdlJSON: null } pre && item.Link is { Source: SourceKind.spotify, Kind: LinkKind.track })
        {
            // Picked in Search: read Spotify's full details, as for a pasted link.
            item.Append($"Reading full details for {pre.SourceURL}");
            var full = await SpotifyResolver.Resolve(item.Link, handle, log);
            foreach (var m in full) m.ListName = pre.ListName ?? m.ListName;
            return full;
        }
        if (item.Metadata is { } done) return [done];
        item.Append($"Resolving {item.Link.Url}");
        switch (item.Link.Source)
        {
            case SourceKind.spotify:
                var list = await SpotifyResolver.Resolve(item.Link, handle, line =>
                {
                    log(line);
                    if (foundSongs.Match(line) is { Success: true } m)
                        Ui.Post(() => item.Message = m.Value.Replace(" (", "") + ". Reading track details…");
                }, (d, total) => Ui.Post(() =>
                {
                    if (item.Stage != Stage.resolving) return;
                    item.Progress = (double)d / Math.Max(total, 1);
                    item.Message = $"Reading track details: {d} of {total}";
                }));
                item.Progress = null;
                return list;
            case SourceKind.soundcloud:
                if (item.Link.Kind == LinkKind.set) item.Message = "Reading the set…";
                return await SoundCloudResolver.Resolve(item.Link, handle, log);
            case SourceKind.appleMusic: return await AppleMusicResolver.Resolve(item.Link, log, handle.Token);
            default:
                Fail(item, $"{item.Link.Source.Label()} links arrive in a later phase.", 1);
                return null;
        }
    }

    async Task Process(QueueItem item)
    {
        var log = Logger(item);
        // Cancelled between being picked and starting.
        if (item.Stage != Stage.queued) return;
        var handle = new ProcessHandle();
        item.Handle = handle;
        if (item.Paused) handle.Pause();
        try
        {
            // 1. Resolve metadata. No audio is touched yet.
            item.Stage = Stage.resolving;
            if (await Resolve(item, handle, log) is not { } resolved) return;
            handle.Token.ThrowIfCancellationRequested();
            if (item.BatchID == null && (item.Link.Kind.IsCollection() || resolved.Count > 1)) { Expand(item, resolved); return; }
            if (resolved.FirstOrDefault() is not { } meta) { Fail(item, "No tracks found", 1); return; }
            item.Metadata = meta;
            item.Append($"Resolved: {meta.DisplayArtist} – {meta.TaggedTitle} [ISRC {meta.Isrc ?? "none"}, {(meta.Duration is { } len ? Text.F0(len) + " s" : "?")}]");

            // 2. Check the library and this batch.
            item.Stage = Stage.checkingLibrary;
            if (!item.SkipDedupe)
            {
                if (BatchDuplicate(item, meta) is { } dup)
                {
                    item.Stage = Stage.alreadyInLibrary;
                    item.SameAs = dup.Id;
                    item.Message = "Same track is earlier in this batch";
                    item.Append(item.Message);
                    Record(item);
                    return;
                }
                var tolerance = AppSettings.DurationTolerance;
                switch (await Task.Run(() => Index.Check(meta, tolerance)))
                {
                    case DuplicateVerdict.Duplicate d:
                        handle.Token.ThrowIfCancellationRequested();
                        item.ExistingFile = d.File;
                        item.Stage = Stage.alreadyInLibrary;
                        item.Message = d.Reason;
                        item.Append($"Already in library ({d.Reason}): {d.File.Path}");
                        Record(item);
                        return;
                    case DuplicateVerdict.Ambiguous a:
                        handle.Token.ThrowIfCancellationRequested();
                        item.ExistingFile = a.Files.FirstOrDefault();
                        item.Decision = new PendingDecision.DifferentLength(a.Files);
                        item.Stage = Stage.needsDecision;
                        item.Message = a.Reason;
                        item.Append($"{a.Reason}. Waiting for your choice.");
                        return;
                    default: item.Append("Not in library"); break;
                }
            }
            handle.Token.ThrowIfCancellationRequested();

            // 3. Download into staging.
            item.Stage = Stage.downloading;
            item.Progress = 0;
            item.Message = null;
            var dir = FreshStaging(item);
            Action<double> progress = p => Ui.Post(() => { if (item.Stage == Stage.downloading) item.Progress = p; });
            DownloadResult? result = null;
            Pick? scout = null;
            if (item.OverrideURL is { } chosen)
            {
                item.Append($"Downloading the chosen source: {chosen}");
                result = await Recovery.DownloadURL(chosen, dir, handle, progress, log);
            }
            else
            {
                Pick? backup = null;
                if (AppSettings.PreferBestQuality && meta.TrustArtists) (result, backup, scout) = await BetterSource(meta, dir, handle, progress, log);
                if (result == null)
                {
                    dir = FreshStaging(item);
                    result = await Acquire(item, meta, dir, handle, progress, log);
                    // YouTube Music gave less than the artist's SoundCloud upload (cookies that
                    // aren't Premium, for one): take the SoundCloud copy instead.
                    if (backup != null && await Audio.Probe(result.File) is { IsLossless: false } got && (got.Kbps ?? 0) < backup.Score)
                    {
                        item.Append($"Quality: YouTube Music gave {got.Badge}; {backup.Label} from the artist's SoundCloud is better, using it");
                        try
                        {
                            var better = await QualityScout.Download(backup, Directory.CreateDirectory(Path.Combine(dir, "better")).FullName, handle, progress, log);
                            try { File.Delete(result.File); } catch { }
                            result = better;
                            scout = backup;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception e) when (RateLimit.From(e) is null) { item.Append($"Quality: SoundCloud download failed ({e.Message}); keeping the YouTube Music copy"); }
                    }
                }
            }
            item.Progress = null;
            if (result.MatchedURL is { } mu) item.Append($"Audio source: {mu}");
            item.AudioFrom = scout?.Label ?? DownloadResult.Origin(result.MatchedURL ?? item.OverrideURL, meta.Source);
            handle.Token.ThrowIfCancellationRequested();

            // 4. Probe; Opus/Vorbis become AIFF (or M4A) because rekordbox can't play them.
            var file = result.File;
            var probe = await Audio.Probe(file);
            item.Append($"Downloaded {Path.GetFileName(file)}: {probe.Badge}, {Text.F1(probe.Duration)} s");
            bool transcoded = false;
            if (probe.Codec is "opus" or "vorbis")
            {
                var fmt = AppSettings.OpusFallback;
                item.Append($"Source is {probe.Codec}; converting to {fmt.ToString().ToUpperInvariant()} for rekordbox");
                file = await Audio.FromOpus(file, fmt, handle, log);
                var lossyRate = probe.Bitrate;
                probe = await Audio.Probe(file);
                if (fmt == OpusFallback.m4a) probe = probe with { Bitrate = probe.Bitrate ?? lossyRate };
                probe = probe with { TranscodedFromOpus = true };
                transcoded = true;
            }
            item.Probe = probe;
            handle.Token.ThrowIfCancellationRequested();

            // 5. Tag + artwork.
            item.Stage = Stage.tagging;
            var (art, note) = await Artwork.Fetch(meta, dir);
            if (note != null) { item.Append(note); if (art == null) item.Flags.Add("No artwork"); }
            var comment = meta.SourceURL;
            if (meta.MatchURL is { } match) comment += $" | matched via {match}";
            if (transcoded) comment += $" | Transcoded from {(probe.Codec == "pcm_s16be" ? "Opus to AIFF" : "Opus to M4A")} by Crate";
            var tags = await Tagger.Write(meta, comment, art, file);
            item.Append($"Tagged: {tags.Artist ?? "?"} – {tags.Title ?? "?"}");
            handle.Token.ThrowIfCancellationRequested();

            // 6. Verify before anything reaches the library.
            item.Stage = Stage.verifying;
            bool picked = item.OverrideURL != null;
            if (Verify(meta, probe, tags, comment, item.Flags, picked) is { } blocking)
            {
                item.Decision = new PendingDecision.Verification(blocking, file);
                item.Stage = Stage.needsDecision;
                item.Message = blocking;
                item.Append($"Held in staging: {blocking}");
                return;
            }
            if (picked && item.Flags.Any(f => f.StartsWith("Length off", StringComparison.Ordinal))) { item.KeptDespiteCheck = true; item.Append("You picked this source, so it's kept despite its length"); }
            // 7. Same audio already in the library under other metadata?
            if (!item.SkipDedupe && Paths.Tool("fpcalc") != null)
            {
                uint[] fp = [];
                try { fp = await Fingerprint.Compute(file); } catch { }
                item.Fingerprint = fp;
                var length = probe.Duration;
                if (fp.Length > 0 && await Task.Run(() => Index.FingerprintMatch(fp, length)) is { } hit)
                {
                    handle.Token.ThrowIfCancellationRequested();
                    item.ExistingFile = hit.File;
                    item.Append($"Same audio as {Path.GetFileName(hit.File.Path)} ({Text.F0(hit.Similarity * 100)}% similar)");
                    if (IsClearlyBetter(probe, hit.File))
                    {
                        item.Decision = new PendingDecision.BetterVersion(hit.File, file, probe.Badge);
                        item.Stage = Stage.needsDecision;
                        item.Message = $"Better version available: {probe.Badge} vs your {Badge(hit.File)}";
                        item.Append(item.Message);
                        return;
                    }
                    item.Stage = Stage.alreadyInLibrary;
                    item.Message = "Same audio as a file you have";
                    Downloaders.Forget(meta);
                    CleanupStaging(item);
                    Record(item);
                    return;
                }
            }
            handle.Token.ThrowIfCancellationRequested();
            await Finish(item, file, meta);
        }
        catch (Exception error)
        {
            if (error is OperationCanceledException && handle.IsCancelled || item.Stage == Stage.cancelled || handle.IsCancelled)
            {
                item.Stage = Stage.cancelled;
                item.Progress = null;
                if (item.Metadata is { } m) Downloaders.Forget(m);
                CleanupStaging(item);
            }
            else if (RateLimit.From(error) is { } limit) { CleanupStaging(item); WaitAndRetry(item, limit); }
            else if (error is ResolveError) { Fail(item, error.Message, Math.Max(item.FailureStep ?? 1, 1)); CleanupStaging(item); }
            else
            {
                if (item.Metadata is { } m) Downloaders.Forget(m);
                CleanupStaging(item);
                await Recover(item, error);
            }
        }
    }

    /// The artist's SoundCloud, if it's better. A rate limit there waits
    /// instead of settling for lower quality; any other problem falls back.
    /// The artist's SoundCloud upload when it beats what YouTube Music should give. When it
    /// doesn't, it comes back as a backup, in case YouTube Music gives less than expected.
    static async Task<(DownloadResult?, Pick?, Pick?)> BetterSource(TrackMetadata meta, string dir, ProcessHandle handle, Action<double> progress, Action<string> log)
    {
        // A check that fails for another reason (several downloads searching at once, a
        // hiccup) gets one more try, so a track never misses an upload a later Upgrades scan would find.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (await QualityScout.Best(meta, true, handle, log) is not { } pick) return (null, null, null);
                int ceiling = QualityScout.YouTubeMusicCeiling;
                if (pick.Score <= ceiling)
                {
                    log($"Quality: SoundCloud upload is {pick.Label}; YouTube Music should give {ceiling} kbps, so trying that first");
                    return (null, pick, null);
                }
                log($"Quality: {pick.Label} from the artist's SoundCloud beats {ceiling} kbps; using it");
                return (await QualityScout.Download(pick, dir, handle, progress, log), null, pick);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                if (RateLimit.From(e) is { } limit) throw limit;
                log($"Quality: couldn't check SoundCloud ({Text.Tail(e.Message, 1)}){(attempt == 1 ? "; trying again" : "; using the usual source")}");
                try { Directory.Delete(dir, true); } catch { }
                Directory.CreateDirectory(dir);
                if (attempt == 2) return (null, null, null);
                await Task.Delay(2000, handle.Token);
            }
        }
    }

    /// A source you picked yourself isn't held for its length: it's kept, flagged.
    internal static string? Verify(TrackMetadata meta, AudioProbe probe, TagRecord tags, string comment, List<string> flags, bool chosen = false)
    {
        string? blocking = null;
        if (!probe.IsLossless && probe.Kbps is < 120 and var k) flags.Add($"Low bitrate ({k} kbps)");
        if (meta.Duration is > 45 and var full && probe.Duration is > 0 and < 35)
            blocking = $"Looks like a {(int)probe.Duration}-second preview clip (track is {(int)full} s)";
        // The same tolerance as duplicate matching, from Settings (default 10 s either way).
        else if (meta.Duration is { } expected && Math.Abs(probe.Duration - expected) > AppSettings.DurationTolerance)
        {
            var diff = probe.Duration - expected;
            flags.Add($"Length off by {(diff >= 0 ? "+" : "")}{Text.F0(diff)} s");
            if (!chosen) blocking = $"Downloaded audio is {Text.F0(probe.Duration)} s; the source says {Text.F0(expected)} s. It may be the wrong match.";
        }
        if (probe.Duration <= 0) blocking = "File has no playable audio";
        if (tags.Title != meta.TaggedTitle || tags.Artist != meta.DisplayArtist) blocking ??= "Tag read-back does not match (title/artist)";
        if ((tags.Comment ?? "") != comment) blocking ??= "Comment tag did not save";
        if (meta.Isrc is { } isrc && tags.Isrc?.ToUpperInvariant() != isrc) blocking ??= "ISRC tag did not save";
        return blocking;
    }

    async Task Finish(QueueItem item, string file, TrackMetadata meta)
    {
        try
        {
            var library = AppSettings.LibraryFolder;
            var dst = await Task.Run(() => LibraryMover.MoveIntoLibrary(file, meta, library));
            item.FinalPath = dst;
            item.Append($"Moved into library: {Path.GetFileName(dst)}");
            try
            {
                foreach (var r in await Tagger.Read([dst])) Index.Add(r);
                if (item.Fingerprint is { Length: > 0 } fp) Index.SetFingerprint(dst, fp);
            }
            catch { }
            LibraryCount = Index.Count;
            Status(Text.Tracks(LibraryCount));
            item.Stage = Stage.ready;
            item.Message = null;
            Record(item);
        }
        catch (Exception e) { Fail(item, e.Message, 1); }
        CleanupStaging(item);
    }

    /// The same track earlier in the queue, still in flight or just finished.
    QueueItem? BatchDuplicate(QueueItem item, TrackMetadata meta)
    {
        var keys = Normalizer.Keys(meta.Title, meta.Artists, meta.TrustArtists);
        return Items.FirstOrDefault(o =>
        {
            if (o.Id == item.Id || o.Metadata is not { } m || !IsEarlier(o, item)
                || o.Stage is not (Stage.checkingLibrary or Stage.downloading or Stage.tagging or Stage.verifying or Stage.ready)) return false;
            if (m.Isrc is { } a && a == meta.Isrc) return true;
            if (m.SourceURL == meta.SourceURL) return true;
            var theirs = Normalizer.Keys(m.Title, m.Artists, m.Source == SourceKind.spotify);
            return keys.Any(k => theirs.Any(k.Matches)) && m.Duration is { } d1 && meta.Duration is { } d2 && Math.Abs(d1 - d2) <= AppSettings.DurationTolerance;
        });
    }

    /// Empties the History list. Files and playlists aren't affected.
    public void ClearHistory() { History = []; SaveHistory(); }

    void SaveHistory()
    {
        try { Paths.WriteAtomic(historyPath, Json.Write(History)); } catch { }
        HistoryChanged?.Invoke();
        Raise();
    }

    internal void Record(QueueItem item)
    {
        if (item.Metadata is not { } m) return;
        var e = new HistoryEntry
        {
            Id = item.Id, Date = DateTime.UtcNow, Title = m.TaggedTitle, Artist = m.DisplayArtist, Source = m.Source, SourceURL = m.SourceURL,
            Stage = item.Stage, Quality = item.Probe?.Badge, Path = item.FinalPath ?? item.ExistingFile?.Path,
            DownloadedFrom = item.Stage == Stage.ready ? item.AudioFrom : null,
        };
        // A track that finished no longer needs attention elsewhere in the list.
        if (item.Stage is Stage.ready or Stage.alreadyInLibrary)
        {
            Items.RemoveAll(i => i.Id != item.Id && i.Stage == Stage.needsAttention && !i.Running && i.Metadata?.SourceURL == m.SourceURL && i.BatchID == null);
            SaveAttention();
        }
        History = [e, .. History.Where(h => h.Id != e.Id).Take(4999)];
        SaveHistory();
    }

    // MARK: Albums and playlists

    /// Replaces a collection link's item with one item per track, in order.
    void Expand(QueueItem parent, List<TrackMetadata> tracks)
    {
        var first = tracks.FirstOrDefault();
        var title = first?.ListName ?? first?.Album ?? parent.Link.Url.TrimEnd('/').Split('/')[^1];
        var children = tracks.Select((meta, i) =>
        {
            var c = new QueueItem(parent.Link) { Metadata = meta, Position = i };
            c.Append($"From {parent.Link.Kind} \"{title}\" (#{i + 1} of {tracks.Count})");
            return c;
        }).ToList();
        var batch = new Batch(parent.Link, title, children.Select(c => c.Id).ToList()) { Notes = parent.Log.Where(l => l.Contains("Warning:") || l.Contains("; skipped")).Select(l => l[Math.Min(9, l.Length)..].Replace("Warning: ", "")).ToList() };
        foreach (var c in children) c.BatchID = batch.Id;
        Batches.Insert(0, batch);
        int idx = Math.Max(0, Items.FindIndex(i => i.Id == parent.Id));
        Items.RemoveAll(i => i.Id == parent.Id);
        for (int i = 0; i < children.Count; i++) Insert(Math.Min(idx + i, Items.Count), children[i]);
        parent.Stage = Stage.cancelled;
        LastNotice = $"Queued {tracks.Count} tracks from \"{title}\"";
        Raise();
    }

    static bool IsEarlier(QueueItem a, QueueItem b) =>
        a.BatchID is { } x && x == b.BatchID && a.Position is { } p && b.Position is { } q ? p < q : a.AddedAt < b.AddedAt;

    QueueItem? Find(Guid id) => Items.FirstOrDefault(i => i.Id == id) ?? cleared.GetValueOrDefault(id);

    /// Every track of the batch, including rows cleared from view.
    public List<QueueItem> ItemsIn(Batch b)
    {
        var byID = Items.Where(i => i.BatchID == b.Id).ToDictionary(i => i.Id);
        return b.ItemIDs.Select(id => byID.GetValueOrDefault(id) ?? cleared.GetValueOrDefault(id)).OfType<QueueItem>().ToList();
    }
    public List<QueueItem> VisibleItems(Batch b)
    {
        var byID = Items.Where(i => i.BatchID == b.Id).ToDictionary(i => i.Id);
        return b.ItemIDs.Select(id => byID.GetValueOrDefault(id)).OfType<QueueItem>().ToList();
    }

    /// When no track of a batch is still queued or running: write its rekordbox
    /// playlist and report the totals. Runs again when a later decision changes the outcome.
    internal async Task CheckBatch(QueueItem item)
    {
        if (item.BatchID is not { } bid || Batches.FirstOrDefault(b => b.Id == bid) is not { } batch) return;
        var members = ItemsIn(batch);
        if (members.Any(m => m.Stage == Stage.queued || m.Stage.IsActive() || m.Running && m.Id != item.Id)) return;
        var paths = members.Select(PathOf).OfType<string>().ToList();
        int done = members.Count(m => m.Stage == Stage.ready), already = members.Count(m => m.Stage == Stage.alreadyInLibrary);
        int attention = members.Count(m => m.Stage is Stage.needsAttention or Stage.needsDecision);
        var summary = $"{done}/{members.Count} done";
        if (already > 0) summary += $", {already} already in library";
        if (attention > 0) summary += $", {attention} need{(attention == 1 ? "s" : "")} attention";
        if (paths.Count > 0)
            try
            {
                batch.PlaylistName = await Xml.Upsert(batch.Id, batch.Title, paths, batch.Link.Canonical + (batch.IsSelection ? "#selection" : ""), batch.IsSelection);
                batch.XmlWritten = true;
                summary += $" · added to rekordbox Inbox as \"{batch.PlaylistName}\"";
            }
            catch (Exception e) { batch.Notes.Add($"Could not write rekordbox XML: {e.Message}"); }
        batch.Summary = summary;
        Raise();
        if (batch.Notified) return;
        batch.Notified = true;
        OnBatchFinished?.Invoke(batch);
    }

    /// The library file a batch member ended up pointing at.
    string? PathOf(QueueItem m)
    {
        if (m.FinalPath is { } f) return f;
        if (m.ExistingFile is { } e && m.Stage == Stage.alreadyInLibrary) return e.Path;
        if (m.SameAs is { } id && Find(id) is { } o) return o.FinalPath ?? (o.Stage == Stage.alreadyInLibrary ? o.ExistingFile?.Path : null);
        return null;
    }

    // MARK: Fingerprints

    /// Fingerprints library files in the background, two at a time.
    async void StartFingerprinting()
    {
        if (fingerprinting || Paths.Tool("fpcalc") == null) return;
        fingerprinting = true;
        try
        {
            var todo = await Task.Run(Index.PathsMissingFingerprint);
            int next = -1;
            async Task Worker()
            {
                int i;
                while ((i = Interlocked.Increment(ref next)) < todo.Count)
                {
                    uint[] fp = [];
                    try { fp = await Fingerprint.Compute(todo[i]).ConfigureAwait(false); } catch { }
                    Index.SetFingerprint(todo[i], fp);
                }
            }
            await Task.WhenAll(Task.Run(Worker), Task.Run(Worker));
        }
        catch { }
        finally { fingerprinting = false; }
    }

    internal static bool IsClearlyBetter(AudioProbe now, IndexedFile old)
    {
        bool oldLossless = old.Codec is "flac" or "alac" or "aiff" or "wav";
        if (now.IsLossless && !now.TranscodedFromOpus && !oldLossless) return true;
        if (oldLossless || now.IsLossless) return false;
        return now.Kbps is { } n && old.Bitrate is { } o && n >= o / 1000 + 96;
    }

    public static string Badge(IndexedFile f)
    {
        var codec = (f.Codec ?? "?").ToUpperInvariant();
        return codec is "FLAC" or "ALAC" or "AIFF" or "WAV" ? codec : $"{codec} {(f.Bitrate is { } b ? (b / 1000).ToString() : "?")}";
    }

    // MARK: Failure handling

    /// Steps 1 and 3a: retries with backoff on network errors, then spotDL's
    /// other audio providers on a bad match.
    async Task<DownloadResult> Acquire(QueueItem item, TrackMetadata meta, string dir, ProcessHandle handle, Action<double> progress, Action<string> log)
    {
        int tries = 0;
        string[]? providers = null;
        while (true)
        {
            Exception error;
            try
            {
                switch (meta.Source)
                {
                    case SourceKind.spotify: return await Downloaders.Spotdl(meta, null, providers, dir, handle, progress, log);
                    case SourceKind.appleMusic:
                        // Apple's streams are never touched: spotDL finds the audio via the
                        // matched Spotify track (or a text search), tagged with Apple's metadata.
                        var query = meta.MatchURL ?? $"{meta.DisplayArtist} - {meta.Title}";
                        item.Append($"Matching audio via spotDL: {query}");
                        return await Downloaders.Spotdl(meta, query, providers, dir, handle, progress, log);
                    case SourceKind.soundcloud: return await Downloaders.Scdl(meta, dir, handle, progress, log);
                    default: throw new DownloadError("Unsupported source");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { error = e; }
            if (RateLimit.From(error) is { } limit) throw limit;
            if (error is ResolveError) throw error;
            var kind = Failure.Classify(error.Message + "\n" + item.RecentLog);
            Downloaders.Forget(meta);
            FreshStaging(item);
            if (kind == FailureKind.network && tries < 3)
            {
                tries++;
                var wait = 5 * Math.Pow(3, tries - 1);
                item.FailureStep = Math.Max(item.FailureStep ?? 0, 1);
                item.Append($"Step 1: network error; retry {tries} of 3 in {(int)wait} s");
                await Task.Delay(TimeSpan.FromSeconds(wait), handle.Token);
                continue;
            }
            if (kind == FailureKind.noMatch && providers == null && meta.TrustArtists)
            {
                providers = ["youtube", "soundcloud", "bandcamp", "piped"];
                item.FailureStep = Math.Max(item.FailureStep ?? 0, 3);
                item.Append($"Step 3: no good match on YouTube Music; trying spotDL's other providers ({string.Join(", ", providers)})");
                continue;
            }
            throw error;
        }
    }

    /// After automatic retries. Nothing is dropped silently.
    async Task Recover(QueueItem item, Exception error)
    {
        var text = error.Message + "\n" + item.RecentLog;
        var kind = Failure.Classify(text);
        item.Append($"Failure type: {kind}");
        switch (kind)
        {
            case FailureKind.engine: Fail(item, $"Engine error. Click Update Engines, then Retry. ({error.Message.Split('\n')[0]})", 2); break;
            case FailureKind.network: Fail(item, "Network error after 3 retries. Check your connection, then Retry.", 1); break;
            case FailureKind.rateLimited: WaitAndRetry(item, new RateLimited(RateLimit.RetryAfter(text), text)); break;
            default:
                if (item.Metadata == null) { Fail(item, error.Message, 1); break; }
                item.Stage = Stage.needsAttention;
                item.Progress = null;
                item.Message = "Looking for other sources…";
                await FindSources(item);
                break;
        }
        SaveAttention();
    }

    /// Steps 3–4: YouTube and SoundCloud uploads (the artist's own first, then
    /// closest length) and song.link alternatives. The track stays where it is
    /// while this runs, so the screen you're on doesn't change.
    public async Task FindSources(QueueItem item)
    {
        if (item.Metadata is not { } meta || item.SearchingSources) return;
        item.SearchingSources = true;
        try
        {
            if (item.Stage == Stage.needsAttention) item.FailureStep = Math.Max(item.FailureStep ?? 0, 3);
            var yt = Recovery.SearchCandidates(meta);
            var sc = Recovery.SoundCloudCandidates(meta);
            var alt = Recovery.Odesli(meta, Logger(item));
            List<Candidate> a = [], b = [], c = [];
            try { b = await yt; } catch { }
            try { c = await sc; } catch { }
            try { a = await alt; } catch { }
            var found = b.Concat(c).Concat(a).DistinctBy(x => x.Url).Where(x => x.Url != item.OverrideURL).ToList();
            item.Append($"Step 3–4: {b.Count} YouTube, {c.Count} SoundCloud, {a.Count} song.link candidates");
            item.Candidates = found;
            if (item.Stage == Stage.needsAttention)
            {
                if (found.Count == 0) Fail(item, "No match found anywhere. Paste a link to use instead, or search Bandcamp or Beatport.", 6);
                else
                {
                    item.Decision = new PendingDecision.PickCandidate(found);
                    item.Message = "No good automatic match. Pick a source, or paste a link.";
                    item.FailureStep = 5;
                }
            }
            else if (found.Count == 0) item.Append("No other sources found");
        }
        finally { item.SearchingSources = false; }
        SaveAttention();
        Raise();
        if (!item.Running && item.Stage == Stage.needsAttention) await CheckBatch(item);
    }

    /// Needs attention: you've dealt with it yourself, so it leaves the list.
    public void Resolve(QueueItem item)
    {
        if (item.Running) return;
        item.Decision = null;
        item.Candidates = null;
        item.Stage = Stage.cancelled;
        item.Message = "Marked resolved";
        item.Append("You marked this resolved");
        CleanupStaging(item);
        if (item.BatchID == null) Hide([item]);
        SaveAttention();
        Raise();
        _ = CheckBatch(item);
    }

    /// Download a picked candidate or a pasted URL, keeping the original link's metadata.
    public void UseSource(string url, QueueItem item)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) { item.Message = "That isn't a link."; return; }
        // A held download is replaced by the one you picked.
        if (item.Decision is PendingDecision.Verification or PendingDecision.BetterVersion) CleanupStaging(item);
        item.OverrideURL = u.AbsoluteUri;
        item.Decision = null;
        item.Candidates = null;
        item.SkipDedupe = true;
        item.Append($"Using {u.AbsoluteUri} with the original metadata");
        Retry(item);
    }

    /// Rate limit or bot check: the track goes back to waiting, the queue
    /// pauses, and fewer run at once when it continues. Never a failure.
    internal void WaitAndRetry(QueueItem item, RateLimited limit)
    {
        var secs = limit.RetryAfter;
        if (item.Metadata is { } m) Downloaders.Forget(m);
        item.Stage = Stage.queued;
        item.Progress = null;
        item.Decision = null;
        item.Message = "Rate limited. Crate will retry it.";
        // Several tracks hit the same limit together; count that once.
        bool already = QueuePausedUntil > DateTime.Now;
        if (!already || secs != null)
        {
            var wait = already ? secs ?? 0 : backoff.Hit(secs, AppSettings.Concurrency);
            var until = DateTime.Now.AddSeconds(wait);
            if (QueuePausedUntil is not { } cur || until > cur) PauseQueue(until);
        }
        item.Append($"Rate limited{(secs is { } s ? $" (asked to wait {s} s)" : "")}; waiting, then {backoff.Allowed(AppSettings.Concurrency)} at a time");
        SaveAttention();
    }

    async void PauseQueue(DateTime until)
    {
        QueuePausedUntil = until;
        var time = until.Date == DateTime.Today ? Text.Time(until) : $"{until:MMM d}, {Text.Time(until)}";
        QueueNotice = $"A music service asked Crate to slow down. Downloads continue at {time}.";
        Raise();
        int id = ++resumeID;
        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, (until - DateTime.Now).TotalSeconds + 0.5)));
        if (id == resumeID) Pump();
    }

    internal int AllowedNow => backoff.Allowed(AppSettings.Concurrency);

    public void ResumeQueueNow()
    {
        resumeID++;
        QueuePausedUntil = null;
        QueueNotice = null;
        Raise();
        Pump();
    }

    /// Newer spotDL, scdl and yt-dlp in Crate's own folder.
    public async Task UpdateEngines()
    {
        if (UpdatingEngines) return;
        UpdatingEngines = true;
        EngineLog.Clear();
        Raise();
        try
        {
            await Engines.Update(l => Ui.Post(() => { EngineLog.Add(l); Raise(); }));
            SearchHelper.Spotify.Stop();
            SearchHelper.SoundCloud.Stop();
            await RefreshDependencies();
            EngineLog.Add($"Updated: {EngineVersions}");
            LastNotice = $"Engines updated: {EngineVersions}";
        }
        catch (Exception e)
        {
            EngineLog.Add($"Update failed: {e.Message}");
            LastNotice = "Engine update failed";
        }
        UpdatingEngines = false;
        Raise();
    }

    // MARK: Needs attention persistence

    sealed class SavedAttention
    {
        public DetectedLink? Link { get; set; }
        public TrackMetadata? Metadata { get; set; }
        public string? Message { get; set; }
        public int? FailureStep { get; set; }
        public List<string> Log { get; set; } = [];
        public List<Candidate>? Candidates { get; set; }
    }

    internal void SaveAttention()
    {
        var saved = AttentionItems.Select(i => new SavedAttention
        {
            Link = i.Link, Metadata = i.Metadata, Message = i.Message, FailureStep = i.FailureStep, Log = i.Log.TakeLast(200).ToList(),
            Candidates = (i.Decision as PendingDecision.PickCandidate)?.Candidates,
        }).ToList();
        try { Paths.WriteAtomic(attentionPath, Json.Write(saved)); } catch { }
    }

    internal void LoadAttention()
    {
        foreach (var s in Json.Load<List<SavedAttention>>(attentionPath) ?? [])
        {
            if (s.Link is not { } link || Items.Any(i => i.Link == link && i.Metadata?.SourceURL == s.Metadata?.SourceURL)) continue;
            var item = new QueueItem(link)
            {
                Metadata = s.Metadata, Stage = Stage.needsAttention, Message = s.Message, FailureStep = s.FailureStep, Log = [.. s.Log, "(restored from last session)"],
            };
            Insert(Items.Count, item);
            if (s.Candidates is { Count: > 0 } c) { item.Decision = new PendingDecision.PickCandidate(c); item.Candidates = c; }
            else if (s.FailureStep >= 3 && s.Metadata != null) _ = FindSources(item);
        }
        Raise();
    }

    // MARK: Search

    /// Queues tracks picked in Search. They are already resolved. Two or more
    /// from one album become a batch, which also writes a rekordbox playlist.
    /// Download All on an album or set: tracks already in the library stay
    /// out of the queue, but still go in its rekordbox playlist.
    public async Task EnqueueMissing(IReadOnlyList<TrackMetadata> tracks, CollectionRef collection)
    {
        var have = new Dictionary<string, IndexedFile>();
        if (Ready)
        {
            var tolerance = AppSettings.DurationTolerance;
            foreach (var t in tracks)
                if (await Task.Run(() => Index.Check(t, tolerance)) is DuplicateVerdict.Duplicate d) have[t.SourceURL] = d.File;
        }
        Enqueue(tracks, collection, tracks.Count, have);
    }

    public void Enqueue(IReadOnlyList<TrackMetadata> tracks, CollectionRef? collection = null, int? total = null, IReadOnlyDictionary<string, IndexedFile>? inLibrary = null)
    {
        if (tracks.Count == 0) return;
        var children = new List<QueueItem>();
        for (int i = 0; i < tracks.Count; i++)
        {
            var meta = tracks[i];
            if (LinkDetector.Parse(meta.SourceURL) is not { } link) continue;
            if (Items.Any(x => x.Metadata?.SourceURL == meta.SourceURL && !x.Stage.IsTerminal() && x.Stage != Stage.needsAttention)) continue;
            var item = new QueueItem(link) { Metadata = meta, Position = i };
            if (inLibrary?.GetValueOrDefault(meta.SourceURL) is { } f) { item.Stage = Stage.alreadyInLibrary; item.ExistingFile = f; item.Message = "Already in library"; }
            item.Append("Queued from Search");
            children.Add(item);
        }
        if (children.Count == 0) { LastNotice = "Already queued."; Raise(); return; }
        if (collection is { } album && children.Count > 1)
        {
            var link = LinkDetector.Parse(album.Url) ?? new DetectedLink(album.Url, children[0].Link.Source, LinkKind.playlist, album.Id);
            bool some = tracks.Count < (total ?? album.TrackCount);
            var batch = new Batch(link, some ? $"{album.Title} (selection)" : album.Title, children.Select(c => c.Id).ToList(), some);
            foreach (var c in children) c.BatchID = batch.Id;
            Batches.Insert(0, batch);
        }
        var have = children.Where(c => c.Stage == Stage.alreadyInLibrary).ToList();
        var get = children.Where(c => c.Stage != Stage.alreadyInLibrary).ToList();
        // Already-owned tracks stay with their batch but out of sight.
        foreach (var c in have) if (c.BatchID != null) cleared[c.Id] = c; else Insert(0, c);
        for (int i = 0; i < get.Count; i++) Insert(i, get[i]);
        if (get.Count == 0)
        {
            LastNotice = $"All {have.Count} tracks are already in your library";
            if (have.FirstOrDefault(c => c.BatchID != null) is { } first) _ = CheckBatch(first);
        }
        else LastNotice = (get.Count == 1 ? $"Queued {get[0].Title}" : $"Queued {get.Count} tracks") + (have.Count == 0 ? "" : $" · {have.Count} already in library");
        Raise();
        Pump();
    }

    /// "In library" only for a definite duplicate; a name match alone is just possible.
    public Task<LibraryMatch> Match(TrackMetadata meta)
    {
        if (!Ready) return Task.FromResult(LibraryMatch.none);
        var tolerance = AppSettings.DurationTolerance;
        return Task.Run(() => Index.Check(meta, tolerance) switch
        {
            DuplicateVerdict.Duplicate => LibraryMatch.inLibrary, DuplicateVerdict.Ambiguous => LibraryMatch.possible, _ => LibraryMatch.none,
        });
    }

    /// Quitting or updating: nothing may keep Crate's files open.
    public void Shutdown()
    {
        Ready = false;
        Upgrades.Stop();
        Upgrades.StopReplaceAll();
        foreach (var i in Items) i.Handle?.Cancel();
        SearchHelper.Spotify.Stop();
        SearchHelper.SoundCloud.Stop();
        watcher?.Dispose();
        ProcessRunner.KillAll();
        Index.Dispose();
    }
}
