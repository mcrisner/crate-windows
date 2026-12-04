using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Crate.Core;

static class AppleUrl
{
    internal static string Country(string url)
    {
        var first = Uri.TryCreate(url, UriKind.Absolute, out var u) ? LinkDetector.Parts(u).FirstOrDefault() : null;
        return first is { Length: 2 } ? first : "us";
    }
}

/// Apple Music links: metadata only, from Apple's public iTunes Lookup API.
/// Audio is never downloaded from Apple.
public static class AppleMusicResolver
{
    public static async Task<List<TrackMetadata>> Resolve(DetectedLink link, Action<string> log, CancellationToken ct = default)
    {
        if (link.Kind == LinkKind.playlist) return await ResolvePlaylist(link, log, ct).ConfigureAwait(false);
        if (link.Kind is not (LinkKind.track or LinkKind.album)) throw ResolveError.NotFound("Unsupported Apple Music link");
        if (!long.TryParse(link.PlatformID, out var id)) throw ResolveError.NotFound("No Apple Music ID in this link");
        var lookup = $"https://itunes.apple.com/lookup?id={id}&country={AppleUrl.Country(link.Url)}{(link.Kind == LinkKind.album ? "&entity=song" : "")}";
        log($"Apple lookup: {lookup}");
        var (code, text) = await Http.GetText(lookup, ct: ct).ConfigureAwait(false);
        if (code != 200 || Json.Obj(text) is not { } j || j["results"] is not JsonArray) throw ResolveError.Engine("Apple's lookup API did not answer");
        var results = j.Objs("results").ToList();
        var songs = results.Where(r => r.Str("kind") == "song").ToList();
        if (songs.Count == 0) throw ResolveError.NotFound("Apple Music returned no songs for this link");
        var album = results.FirstOrDefault(r => r.Str("wrapperType") == "collection").Str("collectionName");
        var metas = songs.Select(s =>
        {
            var m = Map(s, link);
            if (link.Kind == LinkKind.album) m.ListName = album ?? m.Album;
            return m;
        }).ToList();
        if (metas.Count == 1) metas[0].MatchURL = await SpotifyMatch(link.Url, log, ct).ConfigureAwait(false);
        return metas;
    }

    static readonly Regex data = new(@"id=""serialized-server-data"">(.*?)</script>", RegexOptions.Singleline);
    static readonly Regex titleRE = new(@"<meta name=""apple:title"" content=""([^""]*)""");

    /// The public playlist page embeds every song's Apple ID; Crate reads the
    /// IDs from it and gets each song's metadata from the lookup API.
    static async Task<List<TrackMetadata>> ResolvePlaylist(DetectedLink link, Action<string> log, CancellationToken ct)
    {
        var (_, html) = await Http.GetText(link.Url, browser: true, ct: ct).ConfigureAwait(false);
        var d = data.Match(html);
        if (!d.Success) throw ResolveError.Engine("Could not read this Apple Music playlist page (is it public?)");
        var ids = new List<string>();
        int? declared = null;
        void Walk(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                if (o.Int("trackCount") is { } c) declared = Math.Max(declared ?? 0, c);
                if (o.Obj("contentDescriptor") is { } cd && cd.Str("kind") == "song" && cd.Obj("identifiers").Str("storeAdamID") is { } id)
                {
                    if (!ids.Contains(id)) ids.Add(id);
                    return;
                }
                foreach (var v in o) Walk(v.Value);
            }
            else if (n is JsonArray a) foreach (var v in a) Walk(v);
        }
        JsonNode? root;
        try { root = JsonNode.Parse(d.Groups[1].Value); } catch { throw ResolveError.Engine("Could not read this Apple Music playlist page (is it public?)"); }
        Walk(root);
        if (ids.Count == 0) throw ResolveError.NotFound("This Apple Music playlist page lists no songs");
        var name = titleRE.Match(html) is { Success: true } t ? Html(t.Groups[1].Value) : "Apple Music playlist";
        log($"Apple playlist \"{name}\": {ids.Count} songs on the page{(declared is { } n1 ? $" (playlist says {n1})" : "")}");
        var byID = new Dictionary<string, JsonObject>();
        foreach (var chunk in ids.Chunk(150))
        {
            var (_, text) = await Http.GetText($"https://itunes.apple.com/lookup?id={string.Join(',', chunk)}&country={AppleUrl.Country(link.Url)}", ct: ct).ConfigureAwait(false);
            foreach (var s in Json.Obj(text).Objs("results")) if (s.Long("trackId") is { } id) byID[id.ToString()] = s;
        }
        var metas = new List<TrackMetadata>();
        foreach (var id in ids)
        {
            if (!byID.TryGetValue(id, out var s)) { log($"Apple lookup has no metadata for song {id}; skipped"); continue; }
            var m = Map(s, link);
            m.ListName = name;
            metas.Add(m);
        }
        if (declared > ids.Count) log($"Warning: the page only listed {ids.Count} of {declared} songs");
        return metas;
    }

    internal static string Html(string s) => s.Replace("&amp;", "&").Replace("&#39;", "'").Replace("&quot;", "\"");

    internal static TrackMetadata Map(JsonObject s, DetectedLink link)
    {
        var date = s.Str("releaseDate");
        return new TrackMetadata
        {
            Title = s.Str("trackName") ?? "Unknown", Artists = [s.Str("artistName") ?? "Unknown"],
            SourceURL = s.Str("trackViewUrl") is { } u ? LinkDetector.Canonical(u) : link.Canonical, Source = SourceKind.appleMusic,
            Album = s.Str("collectionName"), AlbumArtist = s.Str("collectionArtistName") ?? s.Str("artistName"),
            TrackNumber = s.Int("trackNumber"), TrackTotal = s.Int("trackCount"), DiscNumber = s.Int("discNumber"), DiscTotal = s.Int("discCount"),
            Date = date?[..Math.Min(10, date.Length)], Year = date?[..Math.Min(4, date.Length)], Genre = s.Str("primaryGenreName"),
            Duration = s.Dbl("trackTimeMillis") / 1000,
            // Apple's image CDN renders any size; 3000 px is the original.
            ArtworkURL = s.Str("artworkUrl100")?.Replace("100x100bb", "3000x3000bb"), SourceID = s.Long("trackId")?.ToString(),
        };
    }

    static async Task<string?> SpotifyMatch(string url, Action<string> log, CancellationToken ct)
    {
        var links = Secrets.Get("odesli-api-key") is { Length: > 0 } ? await Recovery.OdesliLinks(url, ct).ConfigureAwait(false) : null;
        if (Secrets.Get("odesli-api-key") is not { Length: > 0 }) { log("No song.link API key; spotDL will search by artist and title"); return null; }
        if (LinkDetector.Parse(links.Obj("spotify").Str("url")) is { Kind: LinkKind.track } p) { log($"song.link match: {p.Canonical}"); return p.Canonical; }
        log("song.link found no Spotify match; spotDL will search by artist and title");
        return null;
    }
}

public static class SpotdlOptions
{
    public static bool HasCredentials => Secrets.Get("spotify-client-id") is { Length: > 0 } && Secrets.Get("spotify-client-secret") is { Length: > 0 };
    internal static string[] AuthArgs(bool official) => official && Secrets.Get("spotify-client-id") is { } id && Secrets.Get("spotify-client-secret") is { } s
        ? ["--use-official-api", "--client-id", id, "--client-secret", s] : [];
}

public static class SpotifyResolver
{
    static readonly Regex found = new(@"Found (\d+) songs");

    /// `spotdl save` fetches metadata only (no audio).
    public static async Task<List<TrackMetadata>> Resolve(DetectedLink link, ProcessHandle? handle, Action<string> log, Action<int, int>? progress = null)
    {
        Paths.EnsureDirectories();
        var tmp = Path.Combine(Paths.Staging, $"crate-{Guid.NewGuid():N}.spotdl");
        int done = 0, total = 0;
        async Task<ProcessResult> Attempt(bool official)
        {
            try { File.Delete(tmp); } catch { }
            done = total = 0;
            // Several threads read track details in parallel.
            string[] args = ["save", link.Url, "--save-file", tmp, "--log-level", "INFO", "--simple-tui", "--max-retries", "2", "--threads", "6", .. SpotdlOptions.AuthArgs(official)];
            return await ProcessRunner.Run(Paths.Python, Engines.Script(Scripts.Install("crate_spotdl.py"), args), handle: handle, onLine: (line, _) =>
            {
                if (line.StartsWith("CRATE_RESOLVED", StringComparison.Ordinal))
                {
                    int d = Interlocked.Increment(ref done);
                    if (total > 0) progress?.Invoke(d, total);
                    return;
                }
                if (found.Match(line) is { Success: true } m) { total = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); progress?.Invoke(0, total); }
                log(line);
            }).ConfigureAwait(false);
        }
        try
        {
            var r = await Attempt(false).ConfigureAwait(false);
            if (!File.Exists(tmp) && RateLimit.Error(r.Combined) is { } rl) throw rl;
            if (!(r.Succeeded && File.Exists(tmp)) && SpotdlOptions.HasCredentials)
            {
                log("spotDL's default mode failed; retrying with the official Spotify API");
                r = await Attempt(true).ConfigureAwait(false);
                if (!File.Exists(tmp) && RateLimit.Error(r.Combined) is { } rl2) throw rl2;
            }
            if (!r.Succeeded || !File.Exists(tmp))
            {
                var msg = "spotDL could not read this link.";
                if (link.Kind == LinkKind.playlist)
                    msg += SpotdlOptions.HasCredentials
                        ? " The official API only returns playlists you own or collaborate on: save a copy of this playlist to your Spotify library, then retry with the copy's link."
                        : " Add your Spotify developer app in Settings so Crate can fall back to the official API.";
                throw ResolveError.Engine(msg + "\n" + Text.Tail(r.Combined, 5));
            }
            var arr = JsonNode.Parse(await File.ReadAllTextAsync(tmp).ConfigureAwait(false)) as JsonArray;
            if (arr is not { Count: > 0 }) throw ResolveError.NotFound("spotDL returned no tracks for this link.");
            return arr.OfType<JsonObject>().Select(Map).ToList();
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    internal static TrackMetadata Map(JsonObject j)
    {
        var date = j.Str("date");
        static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
        var genre = j.Strs("genres")?.FirstOrDefault(g => g.Length > 0);
        return new TrackMetadata
        {
            Title = j.Str("name") ?? "Unknown", Artists = j.Strs("artists") is { Count: > 0 } a ? a : [j.Str("artist") ?? "Unknown"],
            SourceURL = j.Str("url") ?? "", Source = SourceKind.spotify, Album = j.Str("album_name"), AlbumArtist = j.Str("album_artist"),
            TrackNumber = j.Int("track_number"), TrackTotal = j.Int("tracks_count"), DiscNumber = j.Int("disc_number"), DiscTotal = j.Int("disc_count"),
            Date = date, Year = j.Int("year")?.ToString() ?? date?[..Math.Min(4, date.Length)],
            Genre = genre == null ? null : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(genre.ToLowerInvariant()),
            Isrc = NonEmpty(j.Str("isrc"))?.ToUpperInvariant(), Duration = j.Dbl("duration"), ArtworkURL = NonEmpty(j.Str("cover_url")),
            SourceID = j.Str("song_id"), ListName = NonEmpty(j.Str("list_name")), SpotdlJSON = new JsonArray(j.DeepClone()).ToJsonString(),
        };
    }
}

public static class SoundCloudResolver
{
    /// `yt-dlp -J` (metadata only). scdl has no metadata-only mode.
    public static async Task<List<TrackMetadata>> Resolve(DetectedLink link, ProcessHandle? handle, Action<string> log)
    {
        if (link.Kind == LinkKind.set) return await Set(link.Url, log).ConfigureAwait(false);
        var r = await ProcessRunner.Run(Paths.Python, Engines.YtDlp("-J", "--no-warnings", "--no-progress", "--flat-playlist", link.Url), handle: handle,
            onLine: (l, err) => { if (err) log(l); }).ConfigureAwait(false);
        if (!r.Succeeded && RateLimit.Error(r.Stderr) is { } rl) throw rl;
        if (!r.Succeeded || Json.Obj(r.Stdout) is not { } j) throw ResolveError.Engine("Could not read SoundCloud metadata.\n" + Text.Tail(r.Stderr, 4));
        // A short link that leads to a set.
        if (j.Str("_type") == "playlist") return await Set(j.Str("webpage_url") ?? link.Url, log).ConfigureAwait(false);
        return [Map(j, link.Canonical)];
    }

    /// Every track of a set, read the way Search reads them.
    static async Task<List<TrackMetadata>> Set(string url, Action<string> log)
    {
        var (tracks, total) = await SoundCloudSearch.SetAt(url).ConfigureAwait(false);
        if (tracks.Count == 0) throw ResolveError.NotFound("This SoundCloud set has no tracks Crate can read. They may be private or removed.");
        if (MissingNote(total, tracks.Count) is { } n) log(n);
        return tracks;
    }

    internal static string? MissingNote(int total, int read) =>
        total > read ? $"Warning: SoundCloud lists {total} tracks; {total - read} couldn't be read (private or removed)." : null;

    internal static TrackMetadata Map(JsonObject j, string fallback)
    {
        var raw = Normalizer.WithoutPromo(j.Str("title") ?? "Unknown");
        List<string> artists = [j.Str("uploader") ?? j.Str("channel") ?? "Unknown"];
        var title = raw;
        // Uploads are often titled "Artist - Title". yt-dlp's artist/track
        // fields just mirror uploader/title, so split the title.
        int i = raw.IndexOf(" - ", StringComparison.Ordinal);
        if (i >= 0)
        {
            string left = raw[..i].Trim(), right = raw[(i + 3)..].Trim();
            if (left.Length > 0 && right.Length > 0) { artists = [left]; title = right; }
        }
        else if (j.Str("artist") is { Length: > 0 } a) artists = [a];
        var m = new TrackMetadata
        {
            Title = title, Artists = artists, Source = SourceKind.soundcloud, SourceURL = j.Str("webpage_url") is { } p ? LinkDetector.Canonical(p) : fallback,
            Duration = j.Dbl("duration"), Genre = j.Str("genre") is { Length: > 0 } g ? g : j.Strs("genres")?.FirstOrDefault(),
            SourceID = j.Str("id") ?? j.Long("id")?.ToString(), Album = title, AlbumArtist = artists[0],
        };
        if (j.Str("upload_date") is { Length: 8 } d) { m.Year = d[..4]; m.Date = $"{d[..4]}-{d[4..6]}-{d[6..]}"; }
        var thumbs = j.Objs("thumbnails").ToList();
        // Prefer SoundCloud's "original" artwork, otherwise the widest.
        if (j["thumbnails"] is JsonArray) m.ArtworkURL = (thumbs.FirstOrDefault(t => t.Str("id") == "original") ?? thumbs.MaxBy(t => t.Int("width") ?? 0)).Str("url");
        else m.ArtworkURL = j.Str("thumbnail");
        return m;
    }
}

public enum CollectionKind { appleAlbum, soundcloudSet, soundcloudUser, spotifyAlbum, spotifyArtist, appleArtist }

/// An album, set or artist shown in Search, with a way to load its tracks.
public sealed record CollectionRef(string Id, CollectionKind Kind, string Title, string Subtitle, string? Year, int TrackCount, string? ArtworkURL, string Url)
{
    public bool IsAlbum => Kind is CollectionKind.appleAlbum or CollectionKind.spotifyAlbum;
    public bool IsRound => Kind is CollectionKind.soundcloudUser or CollectionKind.spotifyArtist;
    public string Detail => Text.Dots(Subtitle, Year, TrackCount > 0 ? $"{TrackCount} tracks" : null);
}

public sealed record SearchResults(List<TrackMetadata> Songs, List<CollectionRef> Collections, List<CollectionRef> People)
{
    public bool IsEmpty => Songs.Count == 0 && Collections.Count == 0 && People.Count == 0;
}

public enum SearchSource { apple, spotify, soundcloud }

public static class Search
{
    public static string Label(this SearchSource s) => s switch { SearchSource.apple => "Apple Music", SearchSource.spotify => "Spotify", _ => "SoundCloud" };

    public static Task<SearchResults> Run(SearchSource s, string term, CancellationToken ct = default) => s switch
    {
        SearchSource.apple => AppleSearch.Run(term, ct), SearchSource.spotify => SpotifySearch.Run(term, ct), _ => SoundCloudSearch.Run(term, ct),
    };

    public static Task Warm(SearchSource s) => s switch
    {
        SearchSource.spotify => SearchHelper.Spotify.Warm(), SearchSource.soundcloud => SearchHelper.SoundCloud.Warm(), _ => Task.CompletedTask,
    };

    public static Task<List<TrackMetadata>> Tracks(CollectionRef c) => c.Kind switch
    {
        CollectionKind.appleAlbum => AppleSearch.Tracks(c), CollectionKind.spotifyAlbum => SpotifySearch.Tracks(c), _ => SoundCloudSearch.Tracks(c),
    };

    public static async Task<(List<CollectionRef> Albums, int Total)> Albums(CollectionRef artist)
    {
        if (artist.Kind == CollectionKind.spotifyArtist) return await SpotifySearch.Albums(artist.Id).ConfigureAwait(false);
        // The Mac app shows "No albums found" when Apple can't be reached.
        try { var a = await AppleSearch.Albums(artist.Id).ConfigureAwait(false); return (a, a.Count); } catch { return ([], 0); }
    }
}

/// Apple's public iTunes Search API (no key).
public static class AppleSearch
{
    static string Country { get { try { return RegionInfo.CurrentRegion.TwoLetterISORegionName.ToLowerInvariant() is { Length: 2 } c && char.IsLetter(c[0]) ? c : "us"; } catch { return "us"; } } }

    public static async Task<SearchResults> Run(string term, CancellationToken ct)
    {
        var t = Uri.EscapeDataString(term.Trim());
        var songs = Query($"search?term={t}&media=music&entity=song&limit=25", ct);
        var albums = Query($"search?term={t}&media=music&entity=album&limit=15", ct);
        var artists = Query($"search?term={t}&media=music&entity=musicArtist&limit=5", ct);
        await Task.WhenAll(songs, albums, artists).ConfigureAwait(false);
        return new(songs.Result.Select(Song).OfType<TrackMetadata>().DistinctBy(s => s.SourceURL).ToList(),
            albums.Result.Select(Album).OfType<CollectionRef>().ToList(), artists.Result.Select(Artist).OfType<CollectionRef>().ToList());
    }

    internal static async Task<List<JsonObject>> Query(string path, CancellationToken ct = default)
    {
        var (code, text) = await Http.GetText($"https://itunes.apple.com/{path}&country={Country}", 15, ct: ct).ConfigureAwait(false);
        if (code != 200) throw ResolveError.Engine($"Apple search returned HTTP {code}");
        return Json.Obj(text).Objs("results").ToList();
    }

    public static async Task<List<TrackMetadata>> Tracks(CollectionRef album)
    {
        var res = await Query($"lookup?id={album.Id}&entity=song&limit=200").ConfigureAwait(false);
        var name = res.FirstOrDefault(r => r.Str("wrapperType") == "collection").Str("collectionName");
        return res.Select(Song).OfType<TrackMetadata>().Select(m => { m.ListName = name ?? m.Album; return m; })
            .OrderBy(m => m.DiscNumber ?? 1).ThenBy(m => m.TrackNumber ?? 0).ToList();
    }

    /// Newest first.
    public static async Task<List<CollectionRef>> Albums(string artist) =>
        (await Query($"lookup?id={artist}&entity=album&limit=100").ConfigureAwait(false)).Select(Album).OfType<CollectionRef>().OrderByDescending(a => a.Year ?? "", StringComparer.Ordinal).ToList();

    static TrackMetadata? Song(JsonObject s) => s.Str("kind") == "song" && LinkDetector.Parse(s.Str("trackViewUrl")) is { } link ? AppleMusicResolver.Map(s, link) : null;

    static CollectionRef? Album(JsonObject a) => a.Str("wrapperType") == "collection" && a.Long("collectionId") is { } id && a.Str("collectionViewUrl") is { } url
        ? new(id.ToString(), CollectionKind.appleAlbum, a.Str("collectionName") ?? "Untitled", a.Str("artistName") ?? "", a.Str("releaseDate") is { Length: >= 4 } d ? d[..4] : null,
            a.Int("trackCount") ?? 0, a.Str("artworkUrl100")?.Replace("100x100bb", "600x600bb"), url) : null;

    static CollectionRef? Artist(JsonObject a) => a.Long("artistId") is { } id && a.Str("artistName") is { } name
        ? new(id.ToString(), CollectionKind.appleArtist, name, a.Str("primaryGenreName") ?? "", null, 0, null, "") : null;
}

/// Spotify through spotapi (installed with spotDL), no login.
public static class SpotifySearch
{
    public static async Task<SearchResults> Run(string term, CancellationToken ct)
    {
        var j = await Call(ct, "search", term).ConfigureAwait(false);
        return new(j.Objs("tracks").Select(Track).OfType<TrackMetadata>().DistinctBy(t => t.SourceURL).ToList(),
            Refs(j, "albums", CollectionKind.spotifyAlbum), Refs(j, "artists", CollectionKind.spotifyArtist));
    }

    public static async Task<List<TrackMetadata>> Tracks(CollectionRef album) =>
        (await Call(default, "album", album.Id).ConfigureAwait(false)).Objs("tracks").Select(Track).OfType<TrackMetadata>().Select(m => { m.ListName = album.Title; return m; }).ToList();

    public static async Task<(List<CollectionRef>, int)> Albums(string artist)
    {
        var j = await Call(default, "artist", artist).ConfigureAwait(false);
        var a = Refs(j, "albums", CollectionKind.spotifyAlbum);
        return (a, Math.Max(j.Int("total") ?? a.Count, a.Count));
    }

    static async Task<JsonObject> Call(CancellationToken ct, params string[] args)
    {
        try { return await SearchHelper.Spotify.Call(args, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { throw ResolveError.Engine("Spotify search didn't work. Spotify may have changed something; Update Engines or try Apple Music."); }
    }

    // No SpotdlJSON: the download fetches Spotify's full details itself.
    static TrackMetadata? Track(JsonObject t) => t.Str("id") is { } id && t.Str("title") is { } title ? new TrackMetadata
    {
        Title = title, Artists = t.Strs("artists") ?? [], SourceURL = $"https://open.spotify.com/track/{id}", Source = SourceKind.spotify, SourceID = id,
        Album = t.Str("album"), AlbumArtist = t.Str("album_artist"), TrackNumber = t.Int("track"), TrackTotal = t.Int("track_total"), DiscNumber = t.Int("disc"),
        Year = t.Str("year"), Date = t.Str("date"), Duration = t.Dbl("duration") / 1000, ArtworkURL = t.Str("art"),
    } : null;

    static List<CollectionRef> Refs(JsonObject j, string key, CollectionKind kind) =>
        j.Objs(key).Where(a => a.Str("id") != null && a.Str("title") != null).Select(a => new CollectionRef(a.Str("id")!, kind, a.Str("title")!, a.Str("subtitle") ?? "", a.Str("year"),
            a.Int("tracks") ?? 0, a.Str("art"), $"https://open.spotify.com/{(kind == CollectionKind.spotifyArtist ? "artist" : "album")}/{a.Str("id")}")).ToList();
}

/// SoundCloud through soundcloud-v2 (installed with scdl), no login.
public static class SoundCloudSearch
{
    public static async Task<SearchResults> Run(string term, CancellationToken ct)
    {
        var j = await Call(ct, "search", term).ConfigureAwait(false);
        return new(j.Objs("tracks").Select(Track).OfType<TrackMetadata>().DistinctBy(t => t.SourceURL).ToList(),
            j.Objs("sets").Select(Set).OfType<CollectionRef>().ToList(), j.Objs("users").Select(User).OfType<CollectionRef>().ToList());
    }

    public static async Task<List<TrackMetadata>> Tracks(CollectionRef c) =>
        (await Call(default, c.Kind == CollectionKind.soundcloudUser ? "user" : "set", c.Id).ConfigureAwait(false)).Objs("tracks").Select(Track).OfType<TrackMetadata>()
            .Select(m => { m.ListName = c.Title; return m; }).ToList();

    /// A pasted set: its tracks in order, and how many SoundCloud says it has.
    public static async Task<(List<TrackMetadata> Tracks, int Total)> SetAt(string url)
    {
        JsonObject j;
        try { j = await SearchHelper.SoundCloud.Call(["seturl", url], default).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            if (RateLimit.From(e) is { } rl) throw rl;
            throw ResolveError.Engine($"Couldn't read this SoundCloud set. {e.Message}");
        }
        return ReadSet(j);
    }

    internal static (List<TrackMetadata> Tracks, int Total) ReadSet(JsonObject j)
    {
        var title = j.Str("title") ?? "SoundCloud set";
        var t = j.Objs("tracks").Select(Track).OfType<TrackMetadata>().Select(m => { m.ListName = title; return m; }).ToList();
        return (t, Math.Max(j.Int("total") ?? t.Count, t.Count));
    }

    static async Task<JsonObject> Call(CancellationToken ct, params string[] args)
    {
        try { return await SearchHelper.SoundCloud.Call(args, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { throw ResolveError.Engine($"SoundCloud search didn't work: {e.Message}"); }
    }

    static string? Art(string? s) => s?.Replace("-large.", "-t500x500.");
    static string? Year(string? d) => d is { Length: >= 4 } ? d[..4] : null;

    static TrackMetadata? Track(JsonObject t)
    {
        if (t.Str("permalink_url") is not { } url || t.Str("title") is not { } title) return null;
        var j = new JsonObject { ["title"] = title, ["uploader"] = t.Str("user") ?? "", ["webpage_url"] = url, ["duration"] = (t.Dbl("duration") ?? 0) / 1000, ["id"] = t.Long("id")?.ToString() ?? "" };
        if (t.Str("genre") is { } g) j["genre"] = g;
        if (t.Str("date") is { Length: >= 10 } d) j["upload_date"] = d[..10].Replace("-", "");
        var m = SoundCloudResolver.Map(j, url);
        m.ArtworkURL = Art(t.Str("artwork_url"));
        return m;
    }

    static CollectionRef? Set(JsonObject s) => s.Long("id") is { } id && s.Str("permalink_url") is { } url
        ? new(id.ToString(), CollectionKind.soundcloudSet, s.Str("title") ?? "Set", s.Str("user") ?? "", Year(s.Str("date")), s.Int("track_count") ?? 0, Art(s.Str("artwork_url")), url) : null;

    static CollectionRef? User(JsonObject u) => u.Long("id") is { } id && u.Str("permalink_url") is { } url
        ? new(id.ToString(), CollectionKind.soundcloudUser, u.Str("username") ?? "Artist", $"{u.Int("followers") ?? 0} followers", null, u.Int("track_count") ?? 0, Art(u.Str("avatar_url")), url) : null;
}

/// A quick description of a pasted link, shown before it is queued.
public sealed record LinkPreview(string Title, string? Subtitle, string? Detail, string? ArtworkURL);

public static class LinkPreviewer
{
    public static Task<LinkPreview> Fetch(DetectedLink l) => l.Source switch
    {
        SourceKind.spotify => Spotify(l),
        SourceKind.soundcloud => OEmbed("https://soundcloud.com/oembed?format=json&url=", l, l.Kind == LinkKind.set ? "Set" : "Track"),
        SourceKind.youtube => OEmbed("https://www.youtube.com/oembed?format=json&url=", l, l.Kind == LinkKind.playlist ? "Playlist" : "Video"),
        SourceKind.appleMusic => Apple(l),
        _ => PageMeta(l, l.Kind == LinkKind.album ? "Album" : "Track"),
    };

    static async Task<string> Get(string url)
    {
        var (code, text) = await Http.GetText(url, 10, browser: true).ConfigureAwait(false);
        return code == 200 ? text : throw ResolveError.NotFound(code == 404 ? "Link not found" : $"Couldn't load link (HTTP {code})");
    }

    static readonly Regex next = new(@"<script id=""__NEXT_DATA__"" type=""application/json"">(.*?)</script>", RegexOptions.Singleline);

    /// Spotify's embed page carries the name, artist, cover and up to 100 tracks, without any login.
    static async Task<LinkPreview> Spotify(DetectedLink l)
    {
        if (l.PlatformID == null) throw ResolveError.NotFound("Not a Spotify link");
        var m = next.Match(await Get($"https://open.spotify.com/embed/{l.Kind}/{l.PlatformID}").ConfigureAwait(false));
        if (!m.Success || Json.Obj(m.Groups[1].Value).Obj("props").Obj("pageProps").Obj("state").Obj("data").Obj("entity") is not { } e)
            throw ResolveError.NotFound("Spotify didn't recognise this link");
        var art = e.Obj("coverArt").Objs("sources").FirstOrDefault().Str("url") ?? e.Obj("visualIdentity").Objs("image").MaxBy(i => i.Int("maxWidth") ?? 0).Str("url");
        var artists = e["artists"] is JsonArray ? string.Join(", ", e.Objs("artists").Select(a => a.Str("name")).OfType<string>()) : null;
        var kind = l.Kind.ToString();
        var detail = char.ToUpperInvariant(kind[0]) + kind[1..];
        if (l.Kind != LinkKind.track && e["trackList"] is JsonArray t) detail += $" · {(t.Count >= 100 ? "100+" : t.Count)} tracks";
        else if (e.Dbl("duration") is > 0 and var ms) detail += " · " + Text.Clock(ms / 1000);
        return new(e.Str("name") ?? e.Str("title") ?? $"Spotify {kind}", e.Str("subtitle") ?? artists, detail, art);
    }

    static async Task<LinkPreview> OEmbed(string endpoint, DetectedLink l, string kind)
    {
        var j = Json.Obj(await Get(endpoint + Uri.EscapeDataString(l.Url)).ConfigureAwait(false));
        var t = j.Str("title") ?? throw ResolveError.NotFound("Couldn't read this link");
        var sub = j.Str("author_name");
        // SoundCloud titles read "Track by Uploader".
        if (!string.IsNullOrEmpty(sub) && t.EndsWith(" by " + sub, StringComparison.Ordinal)) t = t[..^(sub.Length + 4)];
        return new(t, string.IsNullOrEmpty(sub) ? null : sub, kind, j.Str("thumbnail_url"));
    }

    static async Task<LinkPreview> Apple(DetectedLink l)
    {
        if (l.Kind == LinkKind.playlist) return await PageMeta(l, "Playlist").ConfigureAwait(false);
        if (l.PlatformID == null) throw ResolveError.NotFound("No Apple Music ID in this link");
        var r = (await AppleSearch.Query($"lookup?id={Uri.EscapeDataString(l.PlatformID)}").ConfigureAwait(false)).FirstOrDefault() ?? throw ResolveError.NotFound("Apple Music has no item with this link");
        bool song = r.Str("kind") == "song";
        var detail = song ? "Song" : "Album";
        if (!song && r.Int("trackCount") is { } n) detail += $" · {n} tracks";
        if (song && r.Dbl("trackTimeMillis") is { } ms) detail += " · " + Text.Clock(ms / 1000);
        return new(r.Str(song ? "trackName" : "collectionName") ?? "Apple Music", r.Str("artistName"), detail, r.Str("artworkUrl100")?.Replace("100x100bb", "300x300bb"));
    }

    /// Open Graph tags from the page itself (Apple playlists, Bandcamp).
    static async Task<LinkPreview> PageMeta(DetectedLink l, string kind)
    {
        var html = await Get(l.Url).ConfigureAwait(false);
        string? Meta(string p) => Regex.Match(html, $@"<meta (property|name)=""{Regex.Escape(p)}"" content=""([^""]*)""") is { Success: true } m ? AppleMusicResolver.Html(m.Groups[2].Value) : null;
        var title = Meta("apple:title") ?? Meta("og:title") ?? throw ResolveError.NotFound("Couldn't read this page");
        string? sub = null;
        if (Meta("og:title") is { } og && og.IndexOf(" by ", StringComparison.Ordinal) is >= 0 and var i) sub = og[(i + 4)..].Replace(" on Apple Music", "");
        return new(title, sub, kind, Meta("og:image"));
    }
}
