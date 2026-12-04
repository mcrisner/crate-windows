using System.Globalization;
using System.Text;

namespace Crate.Core;

public sealed record Playlist
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public List<string> Paths { get; set; } = [];
    public DateTime Created { get; set; }
    /// Where the playlist came from; null on older saves.
    public string? Link { get; set; }
}

/// Maintains rekordbox-import.xml. rekordbox reads it as its "Imported
/// Library"; each album/playlist link becomes a playlist under an "Inbox"
/// folder. Crate never touches rekordbox's own database.
public sealed class RekordboxXml
{
    readonly SemaphoreSlim gate = new(1, 1);
    readonly string xmlPath, statePath;
    readonly Func<IReadOnlyCollection<string>, Task<Dictionary<string, TagRecord>>> readTags;
    List<Playlist> playlists = [];
    /// The saved state exists but can't be read: never overwrite it.
    readonly bool unreadable;

    public RekordboxXml(string? xml = null, string? state = null, Func<IReadOnlyCollection<string>, Task<Dictionary<string, TagRecord>>>? tags = null)
    {
        xmlPath = xml ?? Paths.RekordboxXml;
        statePath = state ?? Paths.Playlists;
        readTags = tags ?? Tagger.ReadMap;
        if (!File.Exists(statePath)) return;
        try { playlists = Json.Read<List<Playlist>>(File.ReadAllText(statePath)) ?? throw new FormatException(); } catch { unreadable = true; }
    }

    public List<Playlist> Saved() => playlists;

    void SaveState(List<Playlist> next)
    {
        if (unreadable) throw ResolveError.Engine($"Crate's saved rekordbox playlists can't be read, so they were left untouched ({statePath})");
        Paths.WriteAtomic(statePath, Json.Write(next));
        playlists = next;
    }

    /// Points saved playlists at files that were replaced, then rewrites the
    /// XML. Paths that can't be resolved stay in the saved state.
    public async Task Remap(Dictionary<string, string> moves)
    {
        await gate.WaitAsync();
        try
        {
            var next = Remapped(playlists, moves);
            if (next.Zip(playlists).All(z => z.First.Paths.SequenceEqual(z.Second.Paths))) return;
            SaveState(next);
            await Write();
        }
        finally { gate.Release(); }
    }

    public static List<Playlist> Remapped(IEnumerable<Playlist> lists, IDictionary<string, string> moves)
    {
        var map = new Dictionary<string, string>(Core.Paths.Comparer);
        foreach (var (k, v) in moves) map[k] = v;
        return lists.Select(p => p with
        {
            Paths = p.Paths.Select(path =>
            {
                var cur = path;
                var seen = new HashSet<string>(Core.Paths.Comparer) { path };
                // Follow chains (a → b → c) without looping. A case-only change still counts.
                while (map.TryGetValue(cur, out var next)) { bool isNew = seen.Add(next); if (!isNew) { if (Core.Paths.Same(cur, next)) cur = next; break; } cur = next; }
                return cur;
            }).ToList(),
        }).ToList();
    }

    /// Adds or updates a playlist and rewrites the XML. Returns its name. The
    /// same link always updates its own playlist. A different link with the
    /// same name gets "Name (2)". Picks from one album are added to.
    public async Task<string> Upsert(Guid id, string name, IReadOnlyList<string> paths, string? link = null, bool adding = false)
    {
        await gate.WaitAsync();
        try
        {
            var next = playlists.Select(p => p with { }).ToList();
            int i = next.FindIndex(p => p.Id == id);
            if (i < 0 && link != null) i = next.FindIndex(p => p.Link == link);
            // Saved before links were remembered: same name and shared tracks.
            if (i < 0) i = next.FindIndex(p => p.Link == null && p.Name == name && p.Paths.Intersect(paths, Core.Paths.Comparer).Any());
            var final = UniqueName(name, next.Where((_, n) => n != i).Select(p => p.Name));
            if (i >= 0)
            {
                // The same batch finishing again replaces its own list.
                var keep = adding && next[i].Id != id ? next[i].Paths.Where(p => !paths.Contains(p, Core.Paths.Comparer)).ToList() : [];
                next[i].Paths = [.. keep, .. paths];
                if (keep.Count == 0) next[i].Id = id;
                next[i].Name = final;
                next[i].Link = link ?? next[i].Link;
            }
            else next.Add(new Playlist { Id = id, Name = final, Paths = [.. paths], Created = DateTime.UtcNow, Link = link });
            SaveState(next);
            await Write();
            return final;
        }
        finally { gate.Release(); }
    }

    internal static string UniqueName(string name, IEnumerable<string> taken)
    {
        var t = taken.ToHashSet();
        if (!t.Contains(name)) return name;
        int n = 2;
        while (t.Contains($"{name} ({n})")) n++;
        return $"{name} ({n})";
    }

    async Task Write()
    {
        var live = playlists.Select(p => p with { Paths = p.Paths.Where(File.Exists).ToList() }).ToList();
        var seen = new HashSet<string>(Core.Paths.Comparer);
        var order = live.SelectMany(p => p.Paths).Where(seen.Add).ToList();
        // XML metadata comes from the files' own tags, so the two always match.
        var tags = await readTags(order).ConfigureAwait(false);
        Core.Paths.WriteAtomic(xmlPath, Build(live, order, tags));
    }

    internal static string Build(List<Playlist> live, List<string> order, IReadOnlyDictionary<string, TagRecord> tags)
    {
        var ids = new Dictionary<string, int>(Core.Paths.Comparer);
        var x = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<DJ_PLAYLISTS Version=\"1.0.0\">\n");
        x.Append("  <PRODUCT Name=\"Crate\" Version=\"0.1.0\" Company=\"\"/>\n").Append($"  <COLLECTION Entries=\"{order.Count}\">\n");
        for (int i = 0; i < order.Count; i++)
        {
            var path = order[i];
            ids[path] = i + 1;
            tags.TryGetValue(path, out var t);
            var a = new List<(string, string)>
            {
                ("TrackID", (i + 1).ToString()), ("Name", t?.Title ?? Path.GetFileNameWithoutExtension(path)), ("Artist", t?.Artist ?? ""),
                ("Album", t?.Album ?? ""), ("Genre", t?.Genre ?? ""), ("Kind", Kind(path)), ("Size", t?.Size?.ToString() ?? ""),
                ("TotalTime", t?.Duration is { } d ? ((long)Math.Round(d, MidpointRounding.AwayFromZero)).ToString() : ""),
                ("Year", t?.Date is { } y ? y[..Math.Min(4, y.Length)] : ""), ("BitRate", t?.Bitrate is { } b ? (b / 1000).ToString() : ""),
                ("SampleRate", t?.SampleRate?.ToString() ?? ""), ("Comments", t?.Comment ?? ""), ("Location", Location(path)),
            };
            if (!string.IsNullOrEmpty(t?.Track)) a.Add(("TrackNumber", t.Track));
            if (!string.IsNullOrEmpty(t?.Disc)) a.Add(("DiscNumber", t.Disc));
            x.Append("    <TRACK ").AppendJoin(' ', a.Select(p => $"{p.Item1}=\"{Escape(p.Item2)}\"")).Append("/>\n");
        }
        x.Append("  </COLLECTION>\n  <PLAYLISTS>\n    <NODE Type=\"0\" Name=\"ROOT\" Count=\"1\">\n").Append($"      <NODE Type=\"0\" Name=\"Inbox\" Count=\"{live.Count}\">\n");
        foreach (var p in live.OrderByDescending(p => p.Created))
        {
            x.Append($"        <NODE Name=\"{Escape(p.Name)}\" Type=\"1\" KeyType=\"0\" Entries=\"{p.Paths.Count}\">\n");
            foreach (var path in p.Paths) x.Append($"          <TRACK Key=\"{ids[path]}\"/>\n");
            x.Append("        </NODE>\n");
        }
        return x.Append("      </NODE>\n    </NODE>\n  </PLAYLISTS>\n</DJ_PLAYLISTS>\n").ToString();
    }

    /// rekordbox expects file://localhost/ URLs: percent-encoded UTF-8, with
    /// only unreserved characters, "/" and the drive's ":" left as they are.
    /// C:\Music\a b.mp3 → file://localhost/C:/Music/a%20b.mp3
    public static string Location(string path)
    {
        var p = path;
        string drive = "";
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
        if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':') { drive = "/" + p[..2]; p = p[2..]; }
        if (drive.Length > 0 || p.StartsWith('\\')) p = p.Replace('\\', '/');
        var o = new StringBuilder("file://localhost").Append(drive);
        foreach (var b in Encoding.UTF8.GetBytes(p))
        {
            var c = (char)b;
            if (b < 128 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '/')) o.Append(c);
            else o.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return o.ToString();
    }

    static string Kind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp3" => "MP3 File", ".m4a" or ".mp4" or ".aac" or ".alac" => "M4A File", ".aif" or ".aiff" => "AIFF File",
        ".wav" => "WAV File", ".flac" => "FLAC File", _ => "Audio File",
    };

    internal static string Escape(string s)
    {
        var o = new StringBuilder();
        foreach (var r in s.EnumerateRunes())
            switch (r.Value)
            {
                case '&': o.Append("&amp;"); break;
                case '<': o.Append("&lt;"); break;
                case '>': o.Append("&gt;"); break;
                case '"': o.Append("&quot;"); break;
                case '\'': o.Append("&apos;"); break;
                case '\n': o.Append("&#10;"); break;
                case '\r': o.Append("&#13;"); break;
                case '\t': o.Append("&#9;"); break;
                // XML 1.0 forbids most control characters even when escaped.
                case < 0x20 or 0xFFFE or 0xFFFF: break;
                default: o.Append(r.ToString()); break;
            }
        return o.ToString();
    }
}
