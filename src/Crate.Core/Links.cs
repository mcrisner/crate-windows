using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace Crate.Core;

public enum SourceKind { spotify, soundcloud, appleMusic, youtube, bandcamp }
public enum LinkKind { track, album, playlist, set, unknown }

public static class KindExtensions
{
    public static string Label(this SourceKind s) => s switch
    {
        SourceKind.spotify => "Spotify", SourceKind.soundcloud => "SoundCloud", SourceKind.appleMusic => "Apple Music",
        SourceKind.youtube => "YouTube", _ => "Bandcamp",
    };
    public static bool IsCollection(this LinkKind k) => k is LinkKind.album or LinkKind.playlist or LinkKind.set;
}

public sealed record DetectedLink(string Url, SourceKind Source, LinkKind Kind, string? PlatformID)
{
    /// URL with tracking parameters removed, used as the dedupe key.
    [JsonIgnore] public string Canonical => LinkDetector.Canonical(Url);
}

public static class LinkDetector
{
    static readonly Regex linkRE = new(@"(https?://[^\s<>""']+|spotify:(track|album|playlist):[A-Za-z0-9]+)");

    /// Finds every supported music link in free text. Order is preserved and repeats are dropped.
    public static List<DetectedLink> Detect(string text)
    {
        var seen = new HashSet<string>();
        return Candidates(text).Select(Parse).OfType<DetectedLink>().Where(l => seen.Add(l.Canonical)).ToList();
    }

    internal static List<string> Candidates(string text) =>
        linkRE.Matches(text).Select(m => m.Value.TrimEnd(')', '.', ',', ';', ']', '>')).ToList();

    internal static string[] Parts(Uri u) => u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

    internal static string? Query(Uri u, string name)
    {
        foreach (var p in u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int i = p.IndexOf('=');
            if ((i < 0 ? p : p[..i]) == name) return i < 0 ? null : Uri.UnescapeDataString(p[(i + 1)..]);
        }
        return null;
    }

    public static DetectedLink? Parse(string? raw)
    {
        if (raw == null) return null;
        if (raw.StartsWith("spotify:", StringComparison.Ordinal))
        {
            var p = raw.Split(':');
            if (p.Length != 3 || !Enum.TryParse<LinkKind>(p[1], out var k) || !Enum.IsDefined(k)) return null;
            return new($"https://open.spotify.com/{p[1]}/{p[2]}", SourceKind.spotify, k, p[2]);
        }
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        var host = u.Host.ToLowerInvariant();
        var c = Parts(u);

        if (host is "open.spotify.com" or "play.spotify.com")
        {
            if (c.Length > 0 && c[0].StartsWith("intl-", StringComparison.Ordinal)) c = c[1..];
            if (c.Length < 2) return null;
            LinkKind? k = c[0] switch { "track" => LinkKind.track, "album" => LinkKind.album, "playlist" => LinkKind.playlist, _ => null };
            return k == null ? null : new($"https://open.spotify.com/{c[0]}/{c[1]}", SourceKind.spotify, k.Value, c[1]);
        }
        if (host == "on.soundcloud.com") return new(raw, SourceKind.soundcloud, LinkKind.unknown, null);
        if (host.EndsWith("soundcloud.com", StringComparison.Ordinal) && host != "api.soundcloud.com")
        {
            if (c.Length < 2 || c[0] is "discover" or "stream" or "you" or "search" or "charts" or "upload" or "settings" or "messages") return null;
            // Private sets need their share token.
            if (c.Length >= 3 && c[1] == "sets") return new($"https://soundcloud.com/{c[0]}/sets/{c[2]}" + (c.Length >= 4 && c[3].StartsWith("s-", StringComparison.Ordinal) ? "/" + c[3] : ""), SourceKind.soundcloud, LinkKind.set, null);
            if (c[1] is "tracks" or "albums" or "sets" or "reposts" or "likes" or "followers" or "following" or "popular-tracks" or "comments") return null;
            var path = $"https://soundcloud.com/{c[0]}/{c[1]}";
            // Keep private-share secret tokens (soundcloud.com/user/track/s-XXXX).
            if (c.Length >= 3 && c[2].StartsWith("s-", StringComparison.Ordinal)) path += "/" + c[2];
            return new(path, SourceKind.soundcloud, LinkKind.track, null);
        }
        if (host is "music.apple.com" or "geo.music.apple.com")
        {
            if (Query(u, "i") is { } song) return new(raw, SourceKind.appleMusic, LinkKind.track, song);
            LinkKind? k = c.Contains("song") ? LinkKind.track : c.Contains("album") ? LinkKind.album : c.Contains("playlist") ? LinkKind.playlist : null;
            return k == null ? null : new(raw, SourceKind.appleMusic, k.Value, c.LastOrDefault());
        }
        if (host.EndsWith("youtube.com", StringComparison.Ordinal) || host == "youtu.be")
        {
            if (host == "youtu.be" && c.Length > 0) return new($"https://www.youtube.com/watch?v={c[0]}", SourceKind.youtube, LinkKind.track, c[0]);
            if (Query(u, "v") is { } v) return new($"https://{host}/watch?v={v}", SourceKind.youtube, LinkKind.track, v);
            if (Query(u, "list") is { } list) return new($"https://{host}/playlist?list={list}", SourceKind.youtube, LinkKind.playlist, list);
            return null;
        }
        if (host.EndsWith(".bandcamp.com", StringComparison.Ordinal))
        {
            if (c.Length < 2 || c[0] is not ("track" or "album")) return null;
            return new($"https://{host}/{c[0]}/{c[1]}", SourceKind.bandcamp, c[0] == "track" ? LinkKind.track : LinkKind.album, null);
        }
        return null;
    }

    static readonly Regex intl = new("^/intl-[a-z-]+");

    /// Lowercased host, no query (except IDs that matter), no trailing slash.
    public static string Canonical(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return url;
        var host = u.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal) || host.StartsWith("m.", StringComparison.Ordinal)) host = host[(host.IndexOf('.') + 1)..];
        var keep = u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Where(p => p.Split('=')[0] is "v" or "i" or "list").ToList();
        var path = u.AbsolutePath;
        while (path.Length > 1 && path.EndsWith('/')) path = path[..^1];
        if (path == "/" && !url.EndsWith('/')) path = "";
        if (host == "open.spotify.com") path = intl.Replace(path, "");
        // SoundCloud and Bandcamp slugs are case-insensitive; Spotify and YouTube IDs are not.
        if (host.EndsWith("soundcloud.com", StringComparison.Ordinal) || host.EndsWith("bandcamp.com", StringComparison.Ordinal)) path = path.ToLowerInvariant();
        return $"https://{host}{path}{(keep.Count > 0 ? "?" + string.Join('&', keep) : "")}";
    }
}
