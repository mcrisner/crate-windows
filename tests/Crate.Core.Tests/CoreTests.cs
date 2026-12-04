using Crate.Core;

namespace Crate.Core.Tests;

public class NormalizerTests
{
    static bool Same((string, string[], bool) a, (string, string[], bool) b)
    {
        var kb = Normalizer.Keys(b.Item1, b.Item2, b.Item3);
        return Normalizer.Keys(a.Item1, a.Item2, a.Item3).Any(x => kb.Any(x.Matches));
    }

    [Fact] public void FeaturingAndOrderIgnored()
    {
        Assert.True(Same(("Song (feat. B)", ["A"], true), ("Song", ["B", "A"], false)));
        Assert.True(Same(("Song ft. B", ["A"], true), ("song!", ["A & B"], false)));
        Assert.True(Same(("Café", ["Ä"], true), ("cafe", ["a"], false)));
    }
    [Fact] public void VersionsAreDistinct()
    {
        Assert.False(Same(("Song", ["A"], true), ("Song (Extended Mix)", ["A"], false)));
        Assert.False(Same(("Song - VIP", ["A"], true), ("Song", ["A"], false)));
        Assert.False(Same(("Song (Sped Up)", ["A"], true), ("Song (Slowed)", ["A"], false)));
        Assert.False(Same(("Song (X Remix)", ["A"], true), ("Song (Y Remix)", ["A"], false)));
    }
    [Fact] public void SpotifyDashVersionMatchesParenthesized()
    {
        Assert.True(Same(("Song - Extended Mix", ["A"], true), ("Song (Extended Mix)", ["A"], false)));
        Assert.True(Same(("Song - Original Mix", ["A"], true), ("Song", ["A"], false)));
    }
    [Fact] public void SoundCloudArtistDashTitle() =>
        Assert.True(Same(("Ipod Touch (Maymung Remix)", ["Ninajirachi"], true), ("Ninajirachi - Ipod Touch (Maymung Remix)", ["Maymung"], false)));

    [Theory]
    [InlineData("X (Letch Hard Edit) [FREE DL]", "X (Letch Hard Edit)")]
    [InlineData("X (Y Remix) Free DL", "X (Y Remix)")]
    [InlineData("[PREMIERE] A - B", "A - B")]
    [InlineData("X (OFFICIAL MUSIC VIDEO)", "X")]
    [InlineData("X (Y Remix) [SUPPORTED BY Z]", "X (Y Remix)")]
    [InlineData("X (Out Now)", "X")]
    [InlineData("X (feat. A) [VIP]", "X (feat. A) [VIP]")]
    [InlineData("Free Download", "Free Download")]
    [InlineData("Out Now", "Out Now")]
    [InlineData("II. Zealots of Stockholm [Free Information]", "II. Zealots of Stockholm [Free Information]")]
    public void PromoRemovedVersionsKept(string a, string b) => Assert.Equal(b, Normalizer.WithoutPromo(a));

    [Fact] public void SetLinksAndMissingNote()
    {
        var l = LinkDetector.Detect("https://soundcloud.com/a/sets/b/s-XyZ?si=1 https://soundcloud.com/a/sets/b");
        Assert.All(l, x => Assert.Equal(LinkKind.set, x.Kind));
        Assert.Equal(["https://soundcloud.com/a/sets/b/s-XyZ", "https://soundcloud.com/a/sets/b"], l.Select(x => x.Url));
        Assert.Null(SoundCloudResolver.MissingNote(5, 5));
        Assert.Contains("2 couldn't", SoundCloudResolver.MissingNote(5, 3));
    }
    [Fact] public void SetReadsInOrderWithItsName()
    {
        var j = Json.Obj("""{"title":"My Set","total":3,"tracks":[{"id":2,"title":"B","user":"u","permalink_url":"https://soundcloud.com/u/b"},{"id":9},{"id":1,"title":"A","user":"u","permalink_url":"https://soundcloud.com/u/a"}]}""")!;
        var (t, total) = SoundCloudSearch.ReadSet(j);
        Assert.Equal(["B", "A"], t.Select(x => x.Title));
        Assert.Equal(3, total);
        Assert.All(t, x => Assert.Equal("My Set", x.ListName));
    }
    [Fact] public void LinkDetection()
    {
        var l = LinkDetector.Detect("""
            https://open.spotify.com/intl-de/track/4uLU6hMCjMI75M1A2tKUQC?si=abc
            https://soundcloud.com/maymung/ninajirachiipodtouchmaymungremix?utm_source=x
            https://soundcloud.com/someone/sets/my-set
            https://music.apple.com/us/album/foo/123?i=456
            """);
        Assert.Equal([SourceKind.spotify, SourceKind.soundcloud, SourceKind.soundcloud, SourceKind.appleMusic], l.Select(x => x.Source));
        Assert.Equal([LinkKind.track, LinkKind.track, LinkKind.set, LinkKind.track], l.Select(x => x.Kind));
        Assert.Equal("https://open.spotify.com/track/4uLU6hMCjMI75M1A2tKUQC", l[0].Canonical);
        Assert.Equal("https://soundcloud.com/maymung/ninajirachiipodtouchmaymungremix", l[1].Canonical);
    }
}

public class FileNameTests : TempTest
{
    [Theory]
    [InlineData("AC/DC - What?: \"Live\"", "AC-DC - What-- -Live-")]
    [InlineData("a<b>c|d*e\\f", "a-b-c-d-e-f")]
    [InlineData("Artist - Wait...", "Artist - Wait")]
    [InlineData("CON", "_CON")]
    [InlineData("com1.x", "_com1.x")]
    [InlineData("Console - Song", "Console - Song")]
    [InlineData("...", "Untitled")]
    public void Sanitize(string a, string b) => Assert.Equal(b, LibraryMover.Sanitize(a));

    [Fact] public void LongNamesFit()
    {
        foreach (var s in new[] { new string('é', 400), string.Concat(Enumerable.Repeat("🎵", 300)) })
        {
            var n = LibraryMover.Sanitize(s);
            Assert.True(n.Length <= 230);
            Assert.False(char.IsHighSurrogate(n[^1]));
        }
    }
    [Fact] public void NeverOverwrites()
    {
        var meta = new TrackMetadata { Title = "T", Artists = ["A"] };
        File.WriteAllText(P("lib", "A - T.mp3"), "mine");
        File.WriteAllText(P("new.mp3"), "new");
        var dst = LibraryMover.MoveIntoLibrary(P("new.mp3"), meta, P("lib"));
        Assert.Equal("A - T (2).mp3", Path.GetFileName(dst));
        Assert.Equal("mine", File.ReadAllText(P("lib", "A - T.mp3")));
    }
    [Fact] public void PercentInFolderIsEscapedForYtDlp() => Assert.Contains("100%% x", Downloaders.Template(Path.Combine("C:", "100% x")));
    [Fact] public void WindowsPathsIgnoreCase()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(Paths.Same(@"C:\Music\A.mp3", @"c:\music\a.MP3"));
        Assert.StartsWith(@"\\?\", Paths.ForTool(@"C:\" + new string('a', 250)));
        Assert.Equal(@"C:\x", Paths.FromTool(@"\\?\C:\x"));
    }
}

public class RekordboxTests : TempTest
{
    RekordboxXml Make() => new(P("x.xml"), P("s.json"), _ => Task.FromResult(new Dictionary<string, TagRecord>()));
    static Playlist List(params string[] p) => new() { Id = Guid.NewGuid(), Name = "L", Paths = [.. p], Created = DateTime.UtcNow };

    [Theory]
    [InlineData(@"C:\Users\m\Music\library\$uicideboy$ - Avalon (Remix) #1 & Co.mp3", "file://localhost/C:/Users/m/Music/library/%24uicideboy%24%20-%20Avalon%20%28Remix%29%20%231%20%26%20Co.mp3")]
    [InlineData(@"D:\a\Café 100%.m4a", "file://localhost/D:/a/Caf%C3%A9%20100%25.m4a")]
    [InlineData(@"\\?\C:\a\b.mp3", "file://localhost/C:/a/b.mp3")]
    [InlineData("/a/Café.m4a", "file://localhost/a/Caf%C3%A9.m4a")]
    public void Location(string a, string b) => Assert.Equal(b, RekordboxXml.Location(a));

    [Fact] public void Escape()
    {
        Assert.Equal("A &amp; &quot;B&quot; &lt;C&gt;", RekordboxXml.Escape("A & \"B\" <C>"));
        Assert.Equal("ab", RekordboxXml.Escape("a\u0001b"));
    }
    [Fact] public void RemapFollowsChainsKeepsOrderAndUnresolved()
    {
        Assert.Equal(["/c", "/x", "/c", "/gone"], RekordboxXml.Remapped([List("/a", "/x", "/a", "/gone")], new Dictionary<string, string> { ["/a"] = "/b", ["/b"] = "/c" })[0].Paths);
        Assert.Equal(["/b"], RekordboxXml.Remapped([List("/a")], new Dictionary<string, string> { ["/a"] = "/b", ["/b"] = "/a" })[0].Paths);
    }
    [Fact] public async Task RemapWritesStateAndXMLAndKeepsUnresolved()
    {
        File.WriteAllText(P("n.m4a"), "");
        File.WriteAllText(P("s.json"), Json.Write(new[] { List("/old.mp3", "/gone.mp3") }));
        await Make().Remap(new() { ["/old.mp3"] = P("n.m4a") });
        Assert.Equal([P("n.m4a"), "/gone.mp3"], Json.Read<List<Playlist>>(File.ReadAllText(P("s.json")))![0].Paths);
        var x = File.ReadAllText(P("x.xml"));
        Assert.Contains("n.m4a", x);
        Assert.DoesNotContain("gone.mp3", x);
        System.Xml.Linq.XDocument.Parse(x);
    }
    [Fact] public async Task NamesAndReimports()
    {
        var r = Make();
        Assert.Equal("afters", await r.Upsert(Guid.NewGuid(), "afters", ["/1"], "L1"));
        Assert.Equal("afters", await r.Upsert(Guid.NewGuid(), "afters", ["/1", "/2"], "L1"));
        Assert.Equal("afters (2)", await r.Upsert(Guid.NewGuid(), "afters", ["/9"], "L2"));
        Assert.Equal("afters 2", await r.Upsert(Guid.NewGuid(), "afters 2", ["/2"], "L1"));
        Assert.Equal([["/2"], ["/9"]], r.Saved().Select(p => p.Paths));
        // A restart sees the same playlists.
        Assert.Equal([["/2"], ["/9"]], Make().Saved().Select(p => p.Paths));
    }
    [Fact] public async Task SelectionsAdd()
    {
        var r = Make();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        foreach (var (id, p) in new[] { (a, new[] { "/1" }), (a, ["/1", "/2"]), (b, ["/2", "/3"]), (b, ["/2", "/3"]) })
            await r.Upsert(id, "A (selection)", p, "L#selection", true);
        Assert.Equal(["/1", "/2", "/3"], r.Saved().Single().Paths);
    }
    [Fact] public async Task OldSaveAdoptedOnlyWithSharedTracks()
    {
        File.WriteAllText(P("s.json"), $$"""[{"id":"{{Guid.NewGuid().ToString().ToUpperInvariant()}}","name":"afters","paths":["/1"],"created":0}]""");
        var r = Make();
        Assert.Equal("afters (2)", await r.Upsert(Guid.NewGuid(), "afters", ["/9"], "L2"));
        Assert.Equal("afters", await r.Upsert(Guid.NewGuid(), "afters", ["/1", "/2"], "L1"));
        Assert.Equal(MacDate.Reference, r.Saved()[0].Created);
    }
    [Fact] public async Task UnreadableStateIsNeverOverwritten()
    {
        File.WriteAllText(P("s.json"), "junk");
        await Assert.ThrowsAnyAsync<Exception>(() => Make().Upsert(Guid.NewGuid(), "n", ["/a"]));
        Assert.Equal("junk", File.ReadAllText(P("s.json")));
    }
}

public class HistorySortTests : TempTest
{
    static HistoryEntry E(string t, double d, Stage s = Stage.ready, string? q = null) =>
        new() { Id = Guid.NewGuid(), Date = DateTime.UnixEpoch.AddSeconds(d), Title = t, Artist = "z" + t, Stage = s, Quality = q };

    [Fact] public void EveryColumnBothWays()
    {
        var rows = new[] { E("b", 1, Stage.ready, "AAC 128"), E("a", 3, Stage.alreadyInLibrary), E("C", 2, Stage.cancelled, "AAC 160") };
        string T(HistoryColumn c, bool asc) => string.Concat(new HistorySort(c, asc).Sorted(rows).Select(e => e.Title));
        Assert.Equal("aCb", T(HistoryColumn.date, false));
        Assert.Equal("bCa", T(HistoryColumn.date, true));
        Assert.Equal("abC", T(HistoryColumn.title, true));
        Assert.Equal("Cba", T(HistoryColumn.artist, false));
        Assert.Equal("abC", T(HistoryColumn.quality, true));
        Assert.Equal("aCb", T(HistoryColumn.result, true));
        Assert.Equal("aCb", T(HistoryColumn.source, true));
    }
    [Fact] public void NumbersSortByValue() =>
        Assert.Equal(["Track 2", "Track 10"], new HistorySort(HistoryColumn.title, true).Sorted([E("Track 10", 1), E("Track 2", 2)]).Select(e => e.Title));
    [Fact] public void Fast()
    {
        var rows = Enumerable.Range(0, 5000).Select(i => E($"Track {i * 7919L % 5000}", i)).ToList();
        var w = System.Diagnostics.Stopwatch.StartNew();
        new HistorySort(HistoryColumn.title, true).Sorted(rows);
        Assert.True(w.Elapsed.TotalSeconds < 1);
    }
    [Fact] public void Remembered()
    {
        Assert.Equal(new HistorySort(), HistorySort.Load());
        foreach (var c in Enum.GetValues<HistoryColumn>())
            foreach (var a in new[] { true, false })
            {
                new HistorySort(c, a).Save();
                AppSettings.Reset();
                Assert.Equal(new HistorySort(c, a), HistorySort.Load());
            }
    }
}

public class UpdatePolicyTests : TempTest
{
    [Theory]
    [InlineData("Fixes.\n\nmin-version: 1.2.0\n", "1.1.9", true)]
    [InlineData("<!-- min-version: v1.2 -->", "1.2.0", false)]
    [InlineData("Min-Version: 2.0.0", "1.99.99", true)]
    [InlineData("min-version: 1.2.0", "1.10.0", false)]
    [InlineData("min-version: 1.2.0", "1.2.0-beta.1", false)]
    [InlineData("no flag here", "0.0.1", false)]
    [InlineData("the old min-version: 9.0.0 is gone", "0.0.1", false)]
    [InlineData(null, "0.0.1", false)]
    public void Gate(string? notes, string current, bool tooOld) => Assert.Equal(tooOld, UpdatePolicy.IsTooOld(current, UpdatePolicy.MinVersion(notes)));

    [Fact] public void RememberedOffline()
    {
        UpdatePolicy.Remembered = new Version(1, 2, 0);
        AppSettings.Reset();
        Assert.Equal(new Version(1, 2, 0), UpdatePolicy.Remembered);
        UpdatePolicy.Remembered = null;
        Assert.Null(UpdatePolicy.Remembered);
    }
}

public class ResolverTests
{
    [Fact] public void SoundCloudTitles()
    {
        TrackMetadata M(string json) => SoundCloudResolver.Map(Json.Obj(json)!, "https://soundcloud.com/u/t");
        var m = M("""{"title":"A - B (X Remix) [FREE DL]","uploader":"X","duration":200.5,"id":"1","upload_date":"20260102"}""");
        Assert.Equal(("A", "B (X Remix)", "2026-01-02"), (m.DisplayArtist, m.Title, m.Date));
        Assert.Equal("U", M("""{"title":"Solo","uploader":"U"}""").DisplayArtist);
    }
    [Fact] public void TaggedTitle()
    {
        Assert.Equal("Song (Extended Mix)", new TrackMetadata { Title = "Song - Extended Mix", Source = SourceKind.spotify }.TaggedTitle);
        Assert.Equal("A - B", new TrackMetadata { Title = "A - B", Source = SourceKind.soundcloud }.TaggedTitle);
    }
    [Fact] public void QualityMatchNeedsSameRecording()
    {
        var wanted = Normalizer.Keys("Song", ["A"], true);
        var tokens = Normalizer.ArtistTokens(["A"]);
        bool Ok(string json) => QualityScout.BestMatch([Json.Obj(json)!], 200, wanted, tokens) != null;
        Assert.True(Ok("""{"title":"Song","uploader":"A","duration":202,"url":"u"}"""));
        Assert.False(Ok("""{"title":"Song","uploader":"A","duration":204,"url":"u"}"""));
        Assert.False(Ok("""{"title":"Song","uploader":"B","duration":200,"url":"u"}"""));
        Assert.False(Ok("""{"title":"Song (VIP)","uploader":"A","duration":200,"url":"u"}"""));
    }
    [Fact] public void BestFormat()
    {
        var j = Json.Obj("""{"formats":[{"format_id":"hls_opus","acodec":"opus","ext":"opus","abr":64},{"format_id":"aac160","acodec":"mp4a.40.2","ext":"m4a","abr":160},{"format_id":"mp3128","acodec":"mp3","ext":"mp3","abr":128}]}""")!;
        Assert.Equal(new Pick("p", "aac160", "SoundCloud AAC 160", 160), QualityScout.BestFormat(j, "p"));
        j["formats"]!.AsArray().Add(Json.Obj("""{"format_id":"download","ext":"wav"}"""));
        Assert.Equal(1411, QualityScout.BestFormat(j, "p")!.Score);
    }
    [Fact] public void EmbeddedScriptsExist()
    {
        foreach (var s in new[] { "crate_tags.py", "crate_spotify.py", "crate_sc.py", "crate_spotdl.py" }) Assert.NotEmpty(Scripts.Source(s));
    }
}
