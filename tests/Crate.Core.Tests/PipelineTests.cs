using Crate.Core;

namespace Crate.Core.Tests;

public class RateLimitTests : TempTest
{
    [Fact] public void Detects()
    {
        foreach (var t in new[] { "ERROR: HTTP Error 429: Too Many Requests", "429 Client Error: for url", "Your application has reached a rate/request limit, Too many requests",
            "ERROR: [youtube] x: Sign in to confirm you’re not a bot", "Sign in to confirm you're not a bot", "status code 429", "rate limited" }) Assert.True(RateLimit.Matches(t), t);
        foreach (var t in new[] { "Downloading 429 of 900", "https://x/tracks/1429429", "Sign in to confirm your age", "LookupError: No results found", "HTTP Error 404" }) Assert.False(RateLimit.Matches(t), t);
        Assert.Equal(86400, RateLimit.RetryAfter("Retry-After: 86400"));
        Assert.Equal(FailureKind.noMatch, Failure.Classify("track 429 LookupError"));
        Assert.Equal(FailureKind.network, Failure.Classify("[Errno 11001] getaddrinfo failed"));
        Assert.NotNull(RateLimit.From(new ProcessError("yt-dlp", new ProcessResult(1, "", "HTTP Error 429\n" + string.Concat(Enumerable.Repeat("x\n", 30))))));
    }
    [Fact] public void BackoffSlowsAndRecovers()
    {
        var b = new Backoff();
        Assert.Equal(6, b.Allowed(6));
        Assert.Equal(30, b.Hit(null, 6));
        Assert.Equal(5, b.Allowed(6));
        Assert.Equal(600, b.Hit(600, 6));
        Assert.Equal(4, b.Allowed(6));
        for (int i = 0; i < 20; i++) b.Hit(null, 6);
        Assert.Equal(900, b.Hit(null, 6));
        Assert.Equal(1, b.Allowed(6));
        for (int i = 0; i < 5; i++) b.Ok(6);
        Assert.Equal(2, b.Allowed(6));
        for (int i = 0; i < 200; i++) b.Ok(6);
        Assert.Equal(0, b.Hits);
        Assert.Null(b.Limit);
    }
    [Fact] public async Task ScannerRetriesSameFileAndPassesOtherErrors()
    {
        var s = new UpgradeScanner(new LibraryIndex(Dir), P("u.json")) { WaitScale = 0.001 };
        int n = 0;
        Assert.Equal(4, await s.WaitingOutLimits(() => { n++; if (n < 4) throw ResolveError.Engine("HTTP Error 429"); return Task.FromResult(n); }));
        Assert.Null(s.WaitingUntil);
        await Assert.ThrowsAsync<ResolveError>(() => s.WaitingOutLimits<int>(() => throw ResolveError.NotFound("Lengths differ")));
        s.WaitScale = 100;
        var h = new ProcessHandle();
        var t = s.WaitingOutLimits<int>(() => throw ResolveError.Engine("too many requests"), h);
        await Task.Delay(50);
        Assert.NotNull(s.WaitingUntil);
        h.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t);
    }
    [Fact] public void QueuedTrackWaitsInsteadOfFailing()
    {
        var c = new QueueController();
        var q = new QueueItem(LinkDetector.Parse("https://open.spotify.com/track/abc")!) { Stage = Stage.downloading };
        c.Load(new Batch(q.Link, "t", [q.Id]), [q]);
        c.WaitAndRetry(q, new RateLimited(120, ""));
        Assert.Equal(Stage.queued, q.Stage);
        Assert.Null(q.FailureStep);
        Assert.Empty(c.AttentionItems);
        Assert.InRange((c.QueuePausedUntil!.Value - DateTime.Now).TotalSeconds, 118, 122);
        Assert.Equal(1, c.AllowedNow);
        var first = c.QueuePausedUntil;
        c.WaitAndRetry(q, new RateLimited(null, ""));
        Assert.Equal(first, c.QueuePausedUntil);
        c.ResumeQueueNow();
        Assert.Null(c.QueuePausedUntil);
    }
    [Fact] public void DefaultsMatchTheMac()
    {
        Assert.Equal((6, 0.5, 10.0), (AppSettings.Concurrency, AppSettings.ScanPause, AppSettings.DurationTolerance));
        Assert.EndsWith(Path.Combine("Music", "library"), Paths.DefaultLibrary);
    }
}

public class QueueTests : TempTest
{
    static readonly DetectedLink link = LinkDetector.Parse("https://open.spotify.com/playlist/abc")!;

    [Fact] public void OwnedTracksStayOutOfTheQueueButInThePlaylist()
    {
        var c = new QueueController();
        var t = new[] { "a", "b", "c" }.Select(x => new TrackMetadata { Title = x, Artists = ["X"], SourceURL = $"https://soundcloud.com/x/{x}", Source = SourceKind.soundcloud }).ToList();
        var owned = new IndexedFile("/lib/b.m4a", "b", "X", null, 1, "aac", 160_000, null);
        var r = new CollectionRef("1", CollectionKind.soundcloudSet, "Set", "", null, 3, null, "https://soundcloud.com/x/sets/s");
        c.Enqueue(t, r, 3, new Dictionary<string, IndexedFile> { [t[1].SourceURL] = owned });
        Assert.Equal(["a", "c"], c.Items.Select(i => i.Metadata!.Title));
        var b = c.Batches[0];
        Assert.Equal(["a", "b", "c"], c.ItemsIn(b).Select(i => i.Metadata!.Title));
        Assert.Equal("/lib/b.m4a", c.ItemsIn(b)[1].ExistingFile?.Path);
        Assert.Equal("Set", b.Title);
        Assert.Contains("1 already in library", c.LastNotice);
    }
    [Fact] public void ToleranceHasNoUpperLimit()
    {
        AppSettings.DurationTolerance = 45;
        Assert.Equal(45, AppSettings.DurationTolerance);
        AppSettings.DurationTolerance = 0.5;
        Assert.Equal(1, AppSettings.DurationTolerance);
        AppSettings.Set("durationTolerance", "0.2");
        Assert.Equal(1, AppSettings.DurationTolerance);
    }
    [Fact] public void IndexedCountWording() => Assert.Equal(("1 track", "1,200 tracks"), (Text.Tracks(1), Text.Tracks(1200)));
    [Fact] public void ClearKeepsBatchMembersAndOrder()
    {
        var c = new QueueController();
        var m = Enumerable.Range(0, 3).Select(i => new QueueItem(link) { Position = i }).ToList();
        m[0].Stage = Stage.ready; m[0].FinalPath = "/a"; m[2].Stage = Stage.alreadyInLibrary;
        var b = new Batch(link, "t", m.Select(x => x.Id).ToList());
        c.Load(b, m);
        c.ClearFinished();
        Assert.Equal([m[1].Id], c.VisibleItems(b).Select(x => x.Id));
        Assert.Equal(m.Select(x => x.Id), c.ItemsIn(b).Select(x => x.Id));
        Assert.Empty(c.CompletedItems);
    }
    [Fact] public void FinishedBatchIsForgottenOnceCleared()
    {
        var c = new QueueController();
        var q = new QueueItem(link) { Stage = Stage.ready };
        c.Load(new Batch(link, "t", [q.Id]) { Summary = "1/1 done" }, [q]);
        c.ClearFinished();
        Assert.Empty(c.Batches);
    }
    [Fact] public async Task FinishedBatchWritesPlaylistInOrder()
    {
        var xml = new RekordboxXml(P("x.xml"), P("s.json"), _ => Task.FromResult(new Dictionary<string, TagRecord>()));
        var c = new QueueController(xml: xml);
        var m = Enumerable.Range(0, 3).Select(i => new QueueItem(link) { Position = i, Stage = Stage.ready, FinalPath = P($"{i}.mp3") }).ToList();
        m[1].Stage = Stage.alreadyInLibrary; m[1].FinalPath = null; m[1].SameAs = m[0].Id;
        m[2].Stage = Stage.needsAttention; m[2].FinalPath = null;
        var b = new Batch(link, "Afters", m.Select(x => x.Id).ToList());
        c.Load(b, m);
        await c.CheckBatch(m[0]);
        Assert.Equal([P("0.mp3"), P("0.mp3")], xml.Saved().Single().Paths);
        Assert.Equal("1/3 done, 1 already in library, 1 needs attention · added to rekordbox Inbox as \"Afters\"", b.Summary);
        await c.LibraryFileMoved(P("0.mp3"), P("0.m4a"));
        Assert.Equal(P("0.m4a"), m[0].FinalPath);
        Assert.Equal([P("0.m4a"), P("0.m4a")], xml.Saved().Single().Paths);
    }
    [Fact] public void SameLinkIsNotQueuedTwice()
    {
        var c = new QueueController();
        Assert.Equal(1, c.Add("https://open.spotify.com/track/abc?si=1"));
        Assert.Equal(0, c.Add("https://open.spotify.com/track/abc?si=2"));
        Assert.Equal("Those links are already in the queue.", c.LastNotice);
    }
    [Fact] public void TooOldStillQueuesButNeverStarts()
    {
        var c = new QueueController { Ready = true };
        c.SetBlocked(UpdatePolicy.TooOld);
        c.Add("https://open.spotify.com/track/abc");
        Assert.Single(c.Items);
        Assert.False(c.Items[0].Running);
        Assert.Equal(Stage.queued, c.Items[0].Stage);
    }
    [Fact] public void AttentionSurvivesRestart()
    {
        var c = new QueueController();
        var q = new QueueItem(LinkDetector.Parse("https://soundcloud.com/a/b")!) { Metadata = new() { Title = "T", Artists = ["A"], Source = SourceKind.soundcloud, SourceURL = "https://soundcloud.com/a/b" } };
        c.Items.Add(q);
        c.Fail(q, "broken", 1);
        var d = new QueueController();
        d.LoadAttention();
        Assert.Equal(("T", "broken", Stage.needsAttention), (d.Items.Single().Title, d.Items[0].Message, d.Items[0].Stage));
    }
    [Fact] public void HistoryKeepsOneRowPerTrack()
    {
        var c = new QueueController();
        var q = new QueueItem(link) { Metadata = new() { Title = "T", Artists = ["A"] }, Stage = Stage.ready };
        c.Record(q); c.Record(q);
        Assert.Single(new QueueController().History);
        c.ClearHistory();
        Assert.Empty(new QueueController().History);
    }
    [Fact] public void VerifyHoldsWrongLengthAndPreviews()
    {
        var m = new TrackMetadata { Title = "T", Artists = ["A"], Duration = 200 };
        var tags = new TagRecord { Title = "T", Artist = "A", Comment = "c" };
        string? V(double d, int kbps = 160) => QueueController.Verify(m, new AudioProbe("aac", kbps * 1000, 44100, null, d), tags, "c", []);
        // Default tolerance 10 s, either way.
        Assert.Null(V(202));
        Assert.Null(V(194));
        Assert.Null(V(210));
        Assert.Contains("wrong match", V(211));
        Assert.Contains("wrong match", V(189));
        AppSettings.DurationTolerance = 3;
        Assert.Contains("wrong match", V(194));
        Assert.Contains("preview", V(30));
        // A source you picked is kept, flagged, without asking.
        var flags = new List<string>();
        Assert.Null(QueueController.Verify(m, new AudioProbe("aac", 160_000, 44100, null, 230), tags, "c", flags, chosen: true));
        Assert.Contains(flags, f => f.StartsWith("Length off", StringComparison.Ordinal));
    }
    [Fact] public void HistorySaysWhereTheAudioCameFrom()
    {
        Assert.Equal("YouTube Music", DownloadResult.Origin("https://music.youtube.com/watch?v=x", SourceKind.spotify));
        Assert.Equal("YouTube", DownloadResult.Origin("https://www.youtube.com/watch?v=x", SourceKind.spotify));
        Assert.Equal("SoundCloud", DownloadResult.Origin("https://soundcloud.com/a/b", SourceKind.soundcloud));
        Assert.Equal("YouTube Music", DownloadResult.Origin(null, SourceKind.appleMusic));
        Assert.Equal("SoundCloud AAC 160", new HistoryEntry { DownloadedFrom = "SoundCloud AAC 160", Source = SourceKind.spotify }.SourceName);
        Assert.Equal("Already had", new HistoryEntry { Stage = Stage.alreadyInLibrary }.SourceName);
        Assert.Equal("Spotify", new HistoryEntry { Stage = Stage.ready, Source = SourceKind.spotify }.SourceName);
    }
}

public class LibraryIndexTests : TempTest
{
    readonly LibraryIndex index;
    public LibraryIndexTests() { index = new LibraryIndex(P("lib")); index.Open(P("i.sqlite")); }
    public override void Dispose() { index.Dispose(); base.Dispose(); }

    void Add(string name, string title, string artist, double d, string? isrc = null, params string[] urls) =>
        index.Add(new TagRecord { Path = P("lib", name), Title = title, Artist = artist, Duration = d, Isrc = isrc, Codec = "mp3", Bitrate = 128000, Urls = [.. urls] });

    [Fact] public void TagsDecide()
    {
        Add("a.mp3", "Song (feat. B)", "A", 200, "us123", "https://soundcloud.com/A/Song?x=1");
        TrackMetadata M(string t, double? d, string url = "https://x/y") => new() { Title = t, Artists = ["A"], Duration = d, SourceURL = url, Source = SourceKind.spotify };
        Assert.IsType<DuplicateVerdict.Duplicate>(index.Check(M("Song", 209), 10));
        Assert.IsType<DuplicateVerdict.Ambiguous>(index.Check(M("Song", 211), 10));
        Assert.IsType<DuplicateVerdict.Ambiguous>(index.Check(M("Song", null), 10));
        Assert.IsType<DuplicateVerdict.Unique>(index.Check(M("Song - VIP", 200), 10));
        Assert.Equal("Same source URL", Assert.IsType<DuplicateVerdict.Duplicate>(index.Check(M("Zzz", 1, "https://soundcloud.com/a/song"), 10)).Reason);
        Assert.Equal("Same ISRC (US123)", Assert.IsType<DuplicateVerdict.Duplicate>(index.Check(M("Zzz", 1) with { Isrc = "US123" }, 10)).Reason);
    }
    [Fact] public void FingerprintFindsSameAudioOnly()
    {
        var r = new Random(1);
        uint[] Make() => Enumerable.Range(0, 400).Select(_ => (uint)r.NextInt64(uint.MaxValue)).ToArray();
        var a = Make();
        Add("a.mp3", "x", "y", 200);
        Assert.Single(index.PathsMissingFingerprint());
        index.SetFingerprint(P("lib", "a.mp3"), a);
        Assert.Empty(index.PathsMissingFingerprint());
        Assert.Equal(P("lib", "a.mp3"), index.FingerprintMatch(a[5..], 201)!.Value.File.Path);
        Assert.Null(index.FingerprintMatch(a, 260));
        Assert.Null(index.FingerprintMatch(Make(), 200));
        Assert.Equal(a, Fingerprint.Decode(Fingerprint.Encode(a)));
    }
    [Fact] public void ReAddingReplacesTheRow()
    {
        Add("a.mp3", "x", "y", 1);
        Add("a.mp3", "x2", "y", 1);
        Assert.Equal((1, "x2"), (index.Count, index.AllFiles().Single().Title));
    }
}

public class ScanMemoryTests
{
    [Fact] public void PathAndMtime()
    {
        var m = new ScanMemory();
        m.Mark("/a", 10);
        Assert.True(m.IsScanned("/a", 10)); Assert.False(m.IsScanned("/a", 11)); Assert.False(m.IsScanned("/b", 10));
        m.SearchFailed("/a");
        Assert.False(m.IsScanned("/a", 10));
    }
    [Fact] public void ReplacedCountsUnderNewPath()
    {
        var m = new ScanMemory();
        m.Mark("/a.mp3", 1); m.Replaced("/a.mp3", "/a.m4a", 2);
        Assert.True(m.IsScanned("/a.m4a", 2)); Assert.False(m.IsScanned("/a.mp3", 1));
        m.Replaced("/a.m4a", "/a.m4a", 3);
        Assert.True(m.IsScanned("/a.m4a", 3));
    }
    [Fact] public void RescanKeepsMemoryAndSurvivesRestart()
    {
        var m = new ScanMemory();
        m.Mark("/a", 1); m.Mark("/b", 1);
        m.Begin(["/a", "/b"]);
        Assert.Equal(2, m.Checked.Count);
        Assert.False(m.IsScanned("/a", 1));
        m.Mark("/a", 1);
        var n = Json.Read<ScanMemory>(Json.Write(m))!;
        Assert.True(n.Interrupted); Assert.True(n.IsScanned("/a", 1)); Assert.False(n.IsScanned("/b", 1));
        n.Begin();
        Assert.Equal(["/b"], n.RescanLeft);
        n.Mark("/b", 1); n.Finish();
        Assert.False(n.Interrupted); Assert.True(n.IsScanned("/b", 1));
    }
}

public class UpgradeScannerTests : TempTest
{
    readonly LibraryIndex index;
    public UpgradeScannerTests() { index = new LibraryIndex(P("lib")); index.Open(P("i.sqlite")); }
    public override void Dispose() { index.Dispose(); base.Dispose(); }

    static readonly Pick pick = new("https://soundcloud.com/a/t", "f", "SoundCloud AAC 160", 160);
    readonly List<string> searched = [];
    UpgradeScanner Make() => new(index, P("u.json"))
    {
        WaitScale = 0.0001, NoticeTime = 0.01, ReadTags = _ => Task.FromResult(new Dictionary<string, TagRecord>()),
        Find = (m, _, _, _) => { searched.Add(m.Title); return Task.FromResult<Pick?>(m.Title.StartsWith("up") ? pick : null); },
    };
    void File_(string name, string codec = "mp3", int kbps = 128)
    {
        File.WriteAllText(P("lib", name), "x");
        index.Add(new TagRecord { Path = P("lib", name), Title = name, Artist = "A", Codec = codec, Bitrate = kbps * 1000, Duration = 100 });
    }
    async Task Scan(UpgradeScanner s, bool all = false) { searched.Clear(); s.Start(all); await s.Task!; }

    [Fact] public async Task GoodFilesPassWithoutSearchAndMemoryHolds()
    {
        File_("a.mp3"); File_("b.flac", "flac", 900); File_("c.m4a", "aac", 256); File_("up.mp3");
        var s = Make();
        await Scan(s);
        Assert.Equal(["a", "up"], searched);
        Assert.Equal((4, 4), (s.Scanned, s.Total));
        Assert.Equal("up", s.Found.Single().Title);
        string? notice = null;
        s = Make();
        s.Changed += () => notice ??= s.Notice;
        await Scan(s);
        Assert.Empty(searched);
        Assert.Equal("All 4 files already scanned", notice);
        // A changed file is searched again; Rescan Everything searches all.
        File.SetLastWriteTimeUtc(P("lib", "a.mp3"), DateTime.UtcNow.AddMinutes(-5));
        await Scan(s);
        Assert.Equal(["a"], searched);
        await Scan(s, true);
        Assert.Equal(["a", "up"], searched);
    }
    [Fact] public async Task ScanKeepsGoingPastFindsAndFailures()
    {
        File_("up1.mp3"); File_("x.mp3"); File_("up2.mp3"); File_("y.mp3");
        var s = Make();
        var find = s.Find;
        // A timeout on one file looks like a cancellation; only Stop Scan may end the scan.
        s.Find = (m, a, b, h) => m.Title == "x" ? throw new TaskCanceledException("timed out") : find(m, a, b, h);
        await Scan(s);
        Assert.Equal((4, 4), (s.Scanned, s.Total));
        Assert.Equal(["up1", "up2"], s.Found.Select(c => c.Title).Order());
        Assert.Contains("y", searched);
    }
    [Fact] public async Task IgnoredOnlyOnRescanEverything()
    {
        File_("up.mp3");
        var s = Make();
        await Scan(s);
        s.Ignore(s.Candidates[0]);
        File.SetLastWriteTimeUtc(P("lib", "up.mp3"), DateTime.UtcNow.AddMinutes(-5));
        await Scan(s);
        Assert.Empty(searched);
        await Scan(s, true);
        Assert.Equal(["up"], searched);
        Assert.Equal(UpgradeStatus.found, s.Candidates.Single().Status);
    }
    [Fact] public async Task StoppedScanResumes()
    {
        File_("a.mp3"); File_("b.mp3");
        var s = Make();
        var find = s.Find;
        s.Find = (m, a, b, h) => { s.Stop(); return find(m, a, b, h); };
        await Scan(s);
        Assert.True(s.CanResume);
        s = Make();
        Assert.True(s.CanResume);
        await Scan(s);
        Assert.Equal(["b"], searched);
        Assert.False(s.CanResume);
    }
    [Fact] public async Task RateLimitNeverMarksAFileFailed()
    {
        File_("up.mp3");
        var s = Make();
        int n = 0;
        s.Find = (_, _, _, _) => n++ < 2 ? throw ResolveError.Engine("HTTP Error 429") : Task.FromResult<Pick?>(pick);
        await Scan(s);
        Assert.Equal(3, n);
        Assert.Single(s.Found);
    }
    [Fact] public async Task FailedSearchIsTriedAgain()
    {
        File_("a.mp3");
        var s = Make();
        var find = s.Find;
        s.Find = (_, _, _, _) => throw ResolveError.Engine("no network");
        await Scan(s);
        s.Find = find;
        await Scan(s);
        Assert.Equal(["a"], searched);
    }
    [Fact] public async Task TooOldVersionReplacesNothing()
    {
        File_("up.mp3");
        var s = Make();
        s.Blocked = UpdatePolicy.TooOld;
        await Scan(s);
        await s.Replace(s.Candidates[0]);
        Assert.Equal((UpgradeStatus.failed, UpdatePolicy.TooOld), (s.Candidates[0].Status, s.Candidates[0].Message));
        Assert.True(File.Exists(P("lib", "up.mp3")));
    }
    [Fact] public void OldStateLoadsClearKeepsTheRest()
    {
        var rows = string.Join(',', new[] { "found", "replacing", "replaced", "failed", "ignored" }.Select(s =>
            $$"""{"path":"/{{s}}","title":"t","artist":"a","current":"MP3 128","currentScore":128,"pick":{"url":"u","format":"f","label":"l","score":160},"status":"{{s}}"}"""));
        File.WriteAllText(P("u.json"), $$$"""{"candidates":[{{{rows}}}],"checked":{"/x":5}}""");
        var s = Make();
        Assert.True(s.Memory.IsScanned("/x", 5)); Assert.False(s.CanResume);
        s.Clear();
        Assert.Equal(["/found", "/replacing", "/ignored"], s.Candidates.Select(c => c.Path));
        var again = Make();
        Assert.Equal(3, again.Candidates.Count); Assert.True(again.Memory.IsScanned("/x", 5));
    }
    [Fact] public void AutoReplaceRemembered()
    {
        var s = Make();
        Assert.False(s.AutoReplace);
        s.AutoReplace = true;
        Assert.True(Make().AutoReplace);
        Make().AutoReplace = false;
        Assert.False(Make().AutoReplace);
    }
    [Fact] public void DisplayArtist()
    {
        Assert.Equal("1tbsp, Soltera", new UpgradeCandidate { Path = P("1tbsp, Soltera - Soulseek.mp3"), Artist = "1tbsp/Soltera" }.DisplayArtist);
        Assert.Equal("AC/DC", new UpgradeCandidate { Path = P("AC-DC - X.mp3"), Artist = "AC/DC" }.DisplayArtist);
    }
}

public class FileSwapTests : TempTest
{
    FileReplacer Make()
    {
        Directory.CreateDirectory(P("trash"));
        return new() { StagingRoot = P("staging"), Recycle = p => File.Move(p, P("trash", Path.GetFileName(p))) };
    }
    string Old() { var p = P("lib", "A - T.mp3"); File.WriteAllText(p, "old"); return p; }
    string New(string ext = ".m4a") { var p = P("n" + ext); File.WriteAllText(p, "new"); return p; }

    [Fact] public void SwapsAndRecycles()
    {
        var dst = Make().Swap(Old(), New());
        Assert.Equal(("A - T.m4a", "new", "old"), (Path.GetFileName(dst), File.ReadAllText(dst), File.ReadAllText(P("trash", "A - T.mp3"))));
        Assert.False(File.Exists(P("lib", "A - T.mp3")));
        Assert.Empty(Directory.GetDirectories(P("staging")));
    }
    [Fact] public void SameExtension() => Assert.Equal(Old(), Make().Swap(Old(), New(".mp3")));
    [Fact] public void NeverOverwrites()
    {
        File.WriteAllText(P("lib", "A - T.m4a"), "mine");
        var o = Old();
        Assert.Throws<ResolveError>(() => Make().Swap(o, New()));
        Assert.Equal(("old", "mine"), (File.ReadAllText(o), File.ReadAllText(P("lib", "A - T.m4a"))));
    }
    [Fact] public void RestoresWhenTheMoveFails()
    {
        var r = Make();
        r.Move = (_, _) => throw new IOException("disk full");
        var o = Old();
        Assert.Throws<IOException>(() => r.Swap(o, New()));
        Assert.Equal("old", File.ReadAllText(o));
    }
    [Fact] public void NoRecycleBinLeavesTheFile()
    {
        var r = Make();
        r.Recycle = _ => throw ResolveError.Engine("no bin");
        var o = Old();
        Assert.Throws<ResolveError>(() => r.Swap(o, New()));
        Assert.Equal("old", File.ReadAllText(o));
        Assert.False(File.Exists(P("lib", "A - T.m4a")));
    }
}
