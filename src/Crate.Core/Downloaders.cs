using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Crate.Core;

/// The file, and the audio URL the engine actually downloaded.
public sealed record DownloadResult(string File, string? MatchedURL)
{
    /// Where the audio itself came from, for History.
    public static string Origin(string? url, SourceKind fallback)
    {
        if (url != null && Uri.TryCreate(url, UriKind.Absolute, out var u))
        {
            var h = u.Host.ToLowerInvariant();
            if (h.StartsWith("music.youtube", StringComparison.Ordinal)) return "YouTube Music";
            if (h.Contains("youtube", StringComparison.Ordinal) || h == "youtu.be") return "YouTube";
            if (h.Contains("soundcloud", StringComparison.Ordinal)) return "SoundCloud";
            if (h.Contains("bandcamp", StringComparison.Ordinal)) return "Bandcamp";
            if (h.Contains("beatport", StringComparison.Ordinal)) return "Beatport";
            return h.StartsWith("www.", StringComparison.Ordinal) ? h[4..] : h;
        }
        // spotDL's default match for Spotify and Apple Music tracks.
        return fallback is SourceKind.spotify or SourceKind.appleMusic ? "YouTube Music" : fallback.Label();
    }
}

public static class Downloaders
{
    static readonly Regex percentRE = new(@"(\d{1,3}(?:\.\d+)?)%");
    internal static double? Percent(string line) =>
        percentRE.Match(line) is { Success: true } m && double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is <= 100 and var v ? v / 100 : null;

    internal static List<string> AudioFiles(string dir) => !Directory.Exists(dir) ? [] : Directory.EnumerateFiles(dir).Where(Audio.IsAudio).Order(StringComparer.Ordinal).ToList();

    /// yt-dlp's -o is a template: a "%" in the user's folder name must be doubled.
    internal static string Template(string dir) => Path.Combine(dir.Replace("%", "%%"), "download.%(ext)s");

    /// M4A, no bitrate conversion, optional YT Music Premium cookies for 256 kbps AAC.
    public static async Task<DownloadResult> Spotdl(TrackMetadata m, string? query, string[]? providers, string dir, ProcessHandle? handle, Action<double> progress, Action<string> log)
    {
        var target = query ?? m.SourceURL;
        if (query == null && m.SpotdlJSON is { } json)
        {
            // Reuse the metadata spotDL already fetched instead of asking Spotify again.
            target = Path.Combine(dir, "song.spotdl");
            await File.WriteAllTextAsync(target, json).ConfigureAwait(false);
        }
        List<string> args = ["download", target, "--output", Path.Combine(dir, "{artists} - {title}.{output-ext}"), "--format", "m4a", "--bitrate", "disable",
            "--overwrite", "skip", "--archive", Paths.SpotdlArchive, "--threads", "1", "--simple-tui", "--log-level", "INFO", "--print-errors", "--max-retries", "2"];
        if (Paths.Tool("ffmpeg") is { } ff) args.AddRange(["--ffmpeg", ff]);
        if (providers != null) args.AddRange(["--audio", .. providers]);
        if (AppSettings.ExistingCookies is { } c) args.AddRange(["--cookie-file", c]);
        string? matched = null;
        var r = await ProcessRunner.Run(Paths.Python, Engines.Spotdl([.. args]), dir, handle: handle, onLine: (line, _) =>
        {
            log(line);
            if (Percent(line) is { } p) progress(p);
            if (LinkDetector.Candidates(line).FirstOrDefault(u => u.Contains("youtube.com") || u.Contains("youtu.be")) is { } u) matched = u;
        }).ConfigureAwait(false);
        if (AudioFiles(dir).FirstOrDefault() is { } f) return new(f, matched);
        if (RateLimit.Error(r.Combined) is { } rl) throw rl;
        var o = r.Combined.ToLowerInvariant();
        if (o.Contains("skipping") && (o.Contains("archive") || o.Contains("already downloaded"))) throw DownloadError.SkippedByArchive("spotDL");
        throw new DownloadError("spotDL finished without producing audio.\n" + Text.Tail(r.Combined, 6));
    }

    /// The original file when the uploader allows downloads, otherwise the best stream.
    public static async Task<DownloadResult> Scdl(TrackMetadata m, string dir, ProcessHandle? handle, Action<double> progress, Action<string> log)
    {
        var r = await ProcessRunner.Run(Paths.Python, Engines.Scdl("-l", m.SourceURL, "--path", dir, "--original-art", "--no-playlist-folder", "--download-archive", Paths.ScdlArchive, "--original-name", "-c"),
            dir, handle: handle, onLine: (line, _) => { log(line); if (Percent(line) is { } p) progress(p); }).ConfigureAwait(false);
        if (AudioFiles(dir).FirstOrDefault() is { } f) return new(f, m.SourceURL);
        if (RateLimit.Error(r.Combined) is { } rl) throw rl;
        var o = r.Combined.ToLowerInvariant();
        if (o.Contains("already downloaded") || (o.Contains("archive") && o.Contains("skip"))) throw DownloadError.SkippedByArchive("scdl");
        throw new DownloadError("scdl finished without producing audio.\n" + Text.Tail(r.Combined, 6));
    }

    /// yt-dlp with an exact format, no re-encoding.
    internal static async Task<DownloadResult> YtDlp(string url, string format, bool cookies, int tail, string dir, ProcessHandle? handle, Action<double> progress, Action<string> log)
    {
        List<string> args = ["-f", format, "--no-playlist", "--no-warnings", "--newline", "-o", Template(dir), url];
        if (Paths.Tool("ffmpeg") is { } ff) args.AddRange(["--ffmpeg-location", ff]);
        if (cookies && AppSettings.ExistingCookies is { } c) args.AddRange(["--cookies", c]);
        var r = await ProcessRunner.Run(Paths.Python, Engines.YtDlp([.. args]), dir, handle: handle, onLine: (line, _) => { log(line); if (Percent(line) is { } p) progress(p); }).ConfigureAwait(false);
        if (AudioFiles(dir).FirstOrDefault() is { } f) return new(f, url);
        if (RateLimit.Error(r.Combined) is { } rl) throw rl;
        throw new DownloadError($"yt-dlp could not download {url}\n" + Text.Tail(r.Combined, tail));
    }

    /// Removes an entry from an engine's archive, so a track Crate discarded
    /// can be downloaded again.
    static readonly object archiveGate = new();
    public static void Forget(TrackMetadata m)
    {
        string file = m.Source == SourceKind.soundcloud ? Paths.ScdlArchive : Paths.SpotdlArchive;
        string?[] keys = m.Source switch { SourceKind.spotify => [m.SourceURL, m.SourceID], SourceKind.soundcloud => [m.SourceID], _ => [m.MatchURL] };
        var k = keys.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToList();
        if (k.Count == 0) return;
        lock (archiveGate)
            try
            {
                if (!File.Exists(file)) return;
                var lines = File.ReadAllLines(file);
                var kept = lines.Where(l => !k.Any(l.Contains)).ToList();
                if (kept.Count != lines.Length) Paths.WriteAtomic(file, string.Concat(kept.Select(l => l + "\n")));
            }
            catch { }
    }
}

public sealed record Pick(string Url, string Format, string Label, int Score);

/// Looks for a better-sounding source than spotDL's YouTube Music match. Crate
/// only switches when the artist's own SoundCloud upload is clearly the same
/// recording and its best format is better. Nothing is ever converted up.
public static class QualityScout
{
    public static int YouTubeMusicCeiling => AppSettings.ExistingCookies != null ? 256 : 128;

    public static async Task<Pick?> Search(TrackMetadata m, int? baseline, int margin, bool trustArtists, ProcessHandle? handle, Action<string> log)
    {
        int ceiling = baseline ?? YouTubeMusicCeiling;
        if (await Best(m, trustArtists, handle, log) is not { } pick) return null;
        if (pick.Score >= ceiling + margin) { log($"Quality: {pick.Label} from the artist's SoundCloud beats {ceiling} kbps; using it"); return pick; }
        log($"Quality: SoundCloud upload is {pick.Label}; not better than {ceiling} kbps");
        return null;
    }

    /// The best format of the artist's own SoundCloud upload of this track, whatever its quality.
    public static async Task<Pick?> Best(TrackMetadata m, bool trustArtists, ProcessHandle? handle, Action<string> log)
    {
        if (m.Duration is not { } duration) return null;
        var wanted = Normalizer.Keys(m.Title, m.Artists, trustArtists);
        var tokens = Normalizer.ArtistTokens(m.Artists);
        var q = $"{m.Artists.FirstOrDefault() ?? m.DisplayArtist} {m.TaggedTitle}";
        var r = await ProcessRunner.RunChecked(Paths.Python, Engines.YtDlp("--flat-playlist", "-J", "--no-warnings", "scsearch8:" + q), handle: handle).ConfigureAwait(false);
        if (Json.Obj(r.Stdout) is not { } j || j["entries"] is not JsonArray) throw ResolveError.Engine("SoundCloud search gave no readable answer");
        var best = BestMatch(j.Objs("entries"), duration, wanted, tokens);
        if (best.Str("url") is not { } url) { log("Quality: no official SoundCloud upload found"); return null; }
        var d = await ProcessRunner.RunChecked(Paths.Python, Engines.YtDlp("-J", "--no-warnings", url), handle: handle).ConfigureAwait(false);
        if (Json.Obj(d.Stdout) is not { } info || info["formats"] is not JsonArray) throw ResolveError.Engine("SoundCloud gave no formats for this track");
        return BestFormat(info, info.Str("webpage_url") ?? url);
    }

    /// Length within 3 s, uploader is one of the artists, and the title (with its version label) matches.
    internal static JsonObject? BestMatch(IEnumerable<JsonObject> entries, double duration, List<NameKey> wanted, HashSet<string> tokens) => entries.FirstOrDefault(e =>
    {
        if (e.Dbl("duration") is not { } d || Math.Abs(d - duration) > 3 || e.Str("title") is not { } title || e.Str("uploader") is not { } up) return false;
        if (!Normalizer.ArtistTokens([up]).Overlaps(tokens)) return false;
        var theirs = Normalizer.Keys(title, [up], false);
        return wanted.Any(w => theirs.Any(w.Matches));
    });

    internal static Pick? BestFormat(JsonObject info, string page)
    {
        Pick? pick = null;
        foreach (var f in info.Objs("formats"))
        {
            string id = f.Str("format_id") ?? "", ext = (f.Str("ext") ?? "").ToLowerInvariant();
            int abr = f.Int("abr") ?? 0;
            Pick? c = null;
            if (id == "download")
                c = new(page, "download", $"SoundCloud original ({ext.ToUpperInvariant()})", ext is "wav" or "aiff" or "aif" or "flac" or "alac" ? 1411 : Math.Max(abr, 192));
            else if (f.Str("acodec")?.StartsWith("mp4a", StringComparison.Ordinal) == true || ext is "m4a" or "mp3")
                c = new(page, id, $"SoundCloud {(ext == "mp3" ? "MP3" : "AAC")} {abr}", abr);
            if (c != null && c.Score > (pick?.Score ?? 0)) pick = c;
        }
        return pick;
    }

    public static Task<DownloadResult> Download(Pick p, string dir, ProcessHandle? handle, Action<double> progress, Action<string> log) =>
        Downloaders.YtDlp(p.Url, p.Format + "/bestaudio[acodec^=mp4a]/bestaudio", false, 4, dir, handle, progress, log);
}

/// An alternative source the user can pick when matching fails.
public sealed record Candidate(string Title, string Channel, double? Duration, string Url, string Origin);

public static class Recovery
{
    /// Top YouTube results for the track, closest length first.
    public static async Task<List<Candidate>> SearchCandidates(TrackMetadata m, int limit = 5)
    {
        // Two searches: the full credit, and just the main artist, which often
        // finds the "Topic" upload YouTube Music missed.
        var entries = new List<JsonObject>();
        foreach (var q in new[] { $"{m.DisplayArtist} - {m.TaggedTitle}", $"{m.Artists.FirstOrDefault() ?? m.DisplayArtist} {m.TaggedTitle}" }.Distinct())
            try
            {
                var r = await ProcessRunner.Run(Paths.Python, Engines.YtDlp("--flat-playlist", "-J", "--no-warnings", $"ytsearch{limit}:{q}")).ConfigureAwait(false);
                if (r.Succeeded) entries.AddRange(Json.Obj(r.Stdout).Objs("entries"));
            }
            catch { }
        var list = entries.Where(e => e.Str("id") != null).DistinctBy(e => e.Str("id"));
        // Uploads from the artist's own channel first, then closest length.
        var artist = Normalizer.ArtistTokens(m.Artists);
        bool Own(JsonObject e)
        {
            var ch = (e.Str("channel") ?? e.Str("uploader") ?? "").Replace(" - Topic", "").Replace("VEVO", "");
            return ch.Length > 0 && Normalizer.ArtistTokens([ch]).Overlaps(artist);
        }
        list = list.OrderByDescending(Own).ThenBy(e => m.Duration is { } d ? Math.Abs((e.Dbl("duration") ?? 1e9) - d) : 0);
        return list.Take(limit).Select(e => new Candidate(e.Str("title") ?? e.Str("id")!, e.Str("channel") ?? e.Str("uploader") ?? "", e.Dbl("duration"),
            "https://www.youtube.com/watch?v=" + e.Str("id"), "YouTube")).ToList();
    }

    /// SoundCloud uploads of the track, the artist's own first, then closest length.
    public static async Task<List<Candidate>> SoundCloudCandidates(TrackMetadata m, int limit = 5)
    {
        SearchResults r;
        try { r = await SoundCloudSearch.Run($"{m.Artists.FirstOrDefault() ?? m.DisplayArtist} {m.TaggedTitle}", CancellationToken.None).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { return []; }
        var artist = Normalizer.ArtistTokens(m.Artists);
        double d = m.Duration ?? 0;
        return r.Songs.OrderByDescending(t => Normalizer.ArtistTokens(t.Artists).Overlaps(artist)).ThenBy(t => m.Duration == null ? 0 : Math.Abs((t.Duration ?? 1e9) - d))
            .Take(limit).Select(t => new Candidate(t.TaggedTitle, t.DisplayArtist, t.Duration, t.SourceURL, "SoundCloud")).ToList();
    }

    internal static async Task<JsonObject?> OdesliLinks(string url, CancellationToken ct = default)
    {
        if (Secrets.Get("odesli-api-key") is not { Length: > 0 } key) return null;
        try
        {
            var (code, text) = await Http.GetText($"https://api.song.link/v1-alpha.1/links?url={Uri.EscapeDataString(url)}&songIfSingle=true&key={Uri.EscapeDataString(key)}", 12, ct: ct).ConfigureAwait(false);
            return code == 200 ? Json.Obj(text).Obj("linksByPlatform") : null;
        }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }

    /// Same track on other platforms via song.link/Odesli.
    public static async Task<List<Candidate>> Odesli(TrackMetadata m, Action<string> log)
    {
        if (Secrets.Get("odesli-api-key") is not { Length: > 0 }) { log("Step 4: song.link now requires an API key; add one in Settings to enable cross-platform lookup"); return []; }
        var links = await OdesliLinks(m.SourceURL).ConfigureAwait(false);
        if (links == null) { log("Step 4: song.link did not answer"); return []; }
        return new[] { ("soundcloud", "SoundCloud"), ("bandcamp", "Bandcamp"), ("youtube", "YouTube"), ("youtubeMusic", "YouTube Music") }
            .Select(p => (Url: links.Obj(p.Item1).Str("url"), Label: p.Item2)).Where(p => p.Url != null)
            .Select(p => new Candidate(m.TaggedTitle, m.DisplayArtist, null, p.Url!, "song.link: " + p.Label)).ToList();
    }

    /// Any URL yt-dlp understands, as the best audio, without re-encoding.
    public static Task<DownloadResult> DownloadURL(string url, string dir, ProcessHandle? handle, Action<double> progress, Action<string> log) =>
        Downloaders.YtDlp(url, "bestaudio[ext=m4a]/bestaudio[acodec^=mp4a]/bestaudio", url.Contains("youtube"), 5, dir, handle, progress, log);
}
