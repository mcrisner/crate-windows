using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Crate.Core;

/// Source metadata, resolved before any audio is downloaded.
public sealed record TrackMetadata
{
    public string Title { get; set; } = "";
    public List<string> Artists { get; set; } = [];
    public string? Album { get; set; }
    public string? AlbumArtist { get; set; }
    public int? TrackNumber { get; set; }
    public int? TrackTotal { get; set; }
    public int? DiscNumber { get; set; }
    public int? DiscTotal { get; set; }
    public string? Year { get; set; }
    public string? Date { get; set; }
    public string? Genre { get; set; }
    public string? Isrc { get; set; }
    public double? Duration { get; set; }
    [JsonPropertyName("artworkURL")] public string? ArtworkURL { get; set; }
    [JsonPropertyName("sourceURL")] public string SourceURL { get; set; } = "";
    public SourceKind Source { get; set; }
    /// Platform track ID for archive files.
    [JsonPropertyName("sourceID")] public string? SourceID { get; set; }
    /// Spotify track Crate downloads through when the source has no audio of its own (Apple Music).
    [JsonPropertyName("matchURL")] public string? MatchURL { get; set; }
    /// spotDL's own JSON for this song, so downloads skip a second Spotify lookup.
    [JsonPropertyName("spotdlJSON")] public string? SpotdlJSON { get; set; }
    /// Album or playlist name when this track came from a collection link.
    public string? ListName { get; set; }

    [JsonIgnore] public string DisplayArtist => string.Join(", ", Artists);
    [JsonIgnore] public bool TrustArtists => Source is SourceKind.spotify or SourceKind.appleMusic;

    /// Spotify writes "Song - Extended Mix"; Crate tags "Song (Extended Mix)".
    [JsonIgnore]
    public string TaggedTitle
    {
        get
        {
            if (!TrustArtists) return Title;
            int i = Title.LastIndexOf(" - ", StringComparison.Ordinal);
            return i <= 0 || i + 3 >= Title.Length ? Title : $"{Title[..i]} ({Title[(i + 3)..]})";
        }
    }
}

/// What ffprobe says the file really is.
public sealed record AudioProbe(string Codec, int? Bitrate, int? SampleRate, int? BitsPerSample, double Duration)
{
    public bool TranscodedFromOpus { get; init; }
    public bool IsLossless => new[] { "flac", "alac", "pcm", "aiff", "wav" }.Any(c => Codec.StartsWith(c, StringComparison.Ordinal));
    public int? Kbps => Bitrate / 1000;

    /// "AAC 128", "MP3 320", "FLAC 24/48", "AIFF/WAV 16/44.1 · from Opus".
    public string Badge
    {
        get
        {
            var name = Codec.StartsWith("pcm", StringComparison.Ordinal) ? "AIFF/WAV" : Codec.ToUpperInvariant();
            string s;
            if (IsLossless)
            {
                var rate = SampleRate is { } r ? (r % 1000 == 0 ? (r / 1000).ToString() : (r / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)) : "?";
                s = $"{name} {BitsPerSample?.ToString() ?? "?"}/{rate}";
            }
            else s = $"{name} {(Bitrate is { } b ? Math.Round(b / 1000.0, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) : "?")}";
            return s + (TranscodedFromOpus ? " · from Opus" : "");
        }
    }
}

public static class Audio
{
    public static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".m4a", ".aac", ".mp4", ".flac", ".aif", ".aiff", ".wav", ".ogg", ".opus", ".alac", ".webm" };
    public static bool IsAudio(string path) => Extensions.Contains(Path.GetExtension(path)) && !Path.GetFileName(path).StartsWith('.');

    static string Need(string tool) => Paths.Tool(tool) ?? throw ResolveError.Engine($"{tool} is not installed");

    public static async Task<AudioProbe> Probe(string file)
    {
        var r = await ProcessRunner.RunChecked(Need("ffprobe"), ["-v", "error", "-select_streams", "a:0", "-show_entries",
            "stream=codec_name,bit_rate,sample_rate,bits_per_raw_sample,bits_per_sample,sample_fmt:format=duration,bit_rate", "-of", "json", Paths.ForTool(file)]).ConfigureAwait(false);
        var j = Json.Obj(r.Stdout);
        var s = j.Objs("streams").FirstOrDefault() ?? throw ResolveError.Engine($"ffprobe found no audio stream in {Path.GetFileName(file)}");
        var f = j.Obj("format");
        static int? I(JsonObject? o, string k) => int.TryParse(o.Str(k), out var v) ? v : o.Int(k);
        var bits = I(s, "bits_per_raw_sample") ?? I(s, "bits_per_sample");
        // ffprobe writes "0" for raw bits on some codecs; fall back to the plain field.
        if (bits == 0) bits = I(s, "bits_per_sample");
        if (bits == 0) bits = null;
        double.TryParse(f.Str("duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d);
        return new(s.Str("codec_name") ?? "unknown", I(s, "bit_rate") ?? I(f, "bit_rate"), I(s, "sample_rate"), bits, d);
    }

    /// rekordbox can't play Opus/Vorbis. AIFF keeps it at one lossy
    /// generation; M4A is an opt-in second generation.
    public static async Task<string> FromOpus(string src, OpusFallback format, ProcessHandle? handle, Action<string> log)
    {
        var dst = Path.ChangeExtension(src, format == OpusFallback.aiff ? ".aiff" : ".m4a");
        string[] codec = format == OpusFallback.aiff ? ["-c:a", "pcm_s16be"] : ["-c:a", "aac", "-b:a", "256k"];
        await ProcessRunner.RunChecked(Need("ffmpeg"), ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-i", Paths.ForTool(src), "-map", "0:a:0", "-map_metadata", "-1", .. codec, Paths.ForTool(dst)],
            handle: handle, onLine: (l, _) => log(l)).ConfigureAwait(false);
        try { File.Delete(src); } catch { }
        return dst;
    }

    /// Decodes the whole file; a broken download fails here.
    public static async Task CheckPlayable(string file, ProcessHandle? handle = null)
    {
        var r = await ProcessRunner.Run(Need("ffmpeg"), ["-nostdin", "-v", "error", "-xerror", "-i", Paths.ForTool(file), "-map", "0:a:0", "-f", "null", "-"], handle: handle).ConfigureAwait(false);
        if (!r.Succeeded || (await Probe(file).ConfigureAwait(false)).Duration <= 1) throw ResolveError.NotFound("The download isn't playable audio");
    }
}

public static class Artwork
{
    internal static string LargestSpotify(string url)
    {
        foreach (var small in new[] { "ab67616d0000b273", "ab67616d00001e02", "ab67616d00004851" })
            if (url.Contains(small)) return url.Replace(small, "ab67616d000082c1");
        return url;
    }
    static readonly Regex sc = new(@"-(large|t\d+x\d+|crop|t500x500)\.");
    internal static string LargestSoundCloud(string url) => sc.Replace(url, "-original.", 1);

    /// Downloads the best artwork and writes a JPEG at least 1000 px on its
    /// short side. Returns the file and a note if it had to be upscaled.
    public static async Task<(string? File, string? Note)> Fetch(TrackMetadata meta, string dir)
    {
        if (meta.ArtworkURL is not { } b) return (null, "No artwork available from the source");
        string[] tries = meta.Source switch
        {
            SourceKind.spotify => [LargestSpotify(b), b], SourceKind.soundcloud => [LargestSoundCloud(b), b], _ => [b],
        };
        foreach (var url in tries)
        {
            try
            {
                var (code, data) = await Http.Get(url).ConfigureAwait(false);
                if (code != 200) continue;
                var raw = Path.Combine(dir, "cover.src");
                await File.WriteAllBytesAsync(raw, data).ConfigureAwait(false);
                var p = await ProcessRunner.RunChecked(Paths.Tool("ffprobe")!, ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "json", Paths.ForTool(raw)]).ConfigureAwait(false);
                var s = Json.Obj(p.Stdout).Objs("streams").FirstOrDefault();
                if (s.Int("width") is not > 0 || s.Int("height") is not > 0) continue;
                int w = s.Int("width")!.Value, h = s.Int("height")!.Value, shortSide = Math.Min(w, h);
                double scale = shortSide < 1000 ? 1000.0 / shortSide : shortSide > 3000 ? 3000.0 / shortSide : 1;
                int nw = (int)Math.Round(w * scale), nh = (int)Math.Round(h * scale);
                var dst = Path.Combine(dir, "cover.jpg");
                await ProcessRunner.RunChecked(Paths.Tool("ffmpeg")!, ["-nostdin", "-loglevel", "error", "-y", "-i", Paths.ForTool(raw), "-frames:v", "1", "-vf", $"scale={nw}:{nh}:flags=lanczos", "-pix_fmt", "yuvj420p", "-q:v", "2", Paths.ForTool(dst)]).ConfigureAwait(false);
                return (dst, shortSide < 1000 ? $"Artwork was {w}×{h}; upscaled to {nw}×{nh}" : null);
            }
            catch { }
        }
        return (null, "Could not download artwork");
    }
}

/// Tag record as read back by the mutagen helper.
public sealed class TagRecord
{
    public string Path { get; set; } = "";
    public long? Size { get; set; }
    public double? Mtime { get; set; }
    public double? Duration { get; set; }
    public int? Bitrate { get; set; }
    public int? SampleRate { get; set; }
    public string? Codec { get; set; }
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    public string? Isrc { get; set; }
    public string? Comment { get; set; }
    public bool HasArt { get; set; }
    public string? Genre { get; set; }
    public string? Date { get; set; }
    public string? Track { get; set; }
    public string? Disc { get; set; }
    public string? AlbumArtist { get; set; }
    public List<string> Urls { get; set; } = [];
    public string? Error { get; set; }

    internal static TagRecord? From(string line) => Json.Obj(line) is not { } j || j.Str("path") is not { } p ? null : new TagRecord
    {
        Path = Paths.FromTool(p), Size = j.Long("size"), Mtime = j.Dbl("mtime"), Duration = j.Dbl("duration"), Bitrate = j.Int("bitrate"),
        SampleRate = j.Int("sample_rate"), Codec = j.Str("codec"), Title = j.Str("title"), Artist = j.Str("artist"), Album = j.Str("album"),
        Isrc = j.Str("isrc"), Comment = j.Str("comment"), HasArt = j.Bool("has_art"), Genre = j.Str("genre"), Date = j.Str("date"),
        Track = j.Str("track"), Disc = j.Str("disc"), AlbumArtist = j.Str("album_artist"), Urls = j.Strs("urls") ?? [], Error = j.Str("error"),
    };
}

public static class Tagger
{
    /// Writes tags and returns what the file says afterwards (read-back).
    public static async Task<TagRecord> Write(TrackMetadata m, string comment, string? artwork, string file)
    {
        var d = new JsonObject
        {
            ["title"] = m.TaggedTitle, ["artist"] = m.DisplayArtist, ["comment"] = comment, ["album"] = m.Album, ["album_artist"] = m.AlbumArtist,
            ["track"] = m.TrackNumber, ["track_total"] = m.TrackTotal, ["disc"] = m.DiscNumber, ["disc_total"] = m.DiscTotal, ["date"] = m.Date,
            ["year"] = m.Year, ["genre"] = m.Genre, ["isrc"] = m.Isrc, ["artwork_path"] = artwork == null ? null : Paths.ForTool(artwork),
        };
        var r = await ProcessRunner.RunChecked(Paths.Python, Engines.Script(Scripts.Install("crate_tags.py"), "write", Paths.ForTool(file)), stdin: d.ToJsonString()).ConfigureAwait(false);
        return TagRecord.From(r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "")
            ?? throw ResolveError.Engine($"Tag read-back failed for {Path.GetFileName(file)}");
    }

    /// Reads tags for many files in one Python process.
    public static async Task<List<TagRecord>> Read(IReadOnlyCollection<string> paths)
    {
        if (paths.Count == 0) return [];
        var input = string.Join('\n', paths.Select(Paths.ForTool)) + "\n";
        var r = await ProcessRunner.RunChecked(Paths.Python, Engines.Script(Scripts.Install("crate_tags.py"), "read"), stdin: input).ConfigureAwait(false);
        return r.Stdout.Split('\n').Select(l => TagRecord.From(l.Trim())).OfType<TagRecord>().ToList();
    }

    public static async Task<Dictionary<string, TagRecord>> ReadMap(IReadOnlyCollection<string> paths)
    {
        var d = new Dictionary<string, TagRecord>(Paths.Comparer);
        foreach (var r in await Read(paths).ConfigureAwait(false)) d[r.Path] = r;
        return d;
    }
}

/// Chromaprint fingerprints via fpcalc, compared by bit error rate across
/// small time offsets.
public static class Fingerprint
{
    public static async Task<uint[]> Compute(string file)
    {
        var fpcalc = Paths.Tool("fpcalc") ?? throw ResolveError.Engine("fpcalc (Chromaprint) is not installed");
        var r = await ProcessRunner.RunChecked(fpcalc, ["-raw", "-json", "-length", "120", Paths.ForTool(file)]).ConfigureAwait(false);
        var a = Json.Obj(r.Stdout)?["fingerprint"] as JsonArray ?? throw ResolveError.Engine("fpcalc returned no fingerprint");
        return a.Select(n => unchecked((uint)long.Parse(n!.ToJsonString(), CultureInfo.InvariantCulture))).ToArray();
    }

    public static string Encode(uint[] fp) { var b = new byte[fp.Length * 4]; Buffer.BlockCopy(fp, 0, b, 0, b.Length); return Convert.ToBase64String(b); }
    public static uint[] Decode(string s)
    {
        try { var b = Convert.FromBase64String(s); var o = new uint[b.Length / 4]; Buffer.BlockCopy(b, 0, o, 0, o.Length * 4); return o; } catch (FormatException) { return []; }
    }

    /// 1.0 = identical, ~0.5 = unrelated.
    public static double Similarity(uint[] a, uint[] b, int maxShift = 80)
    {
        if (a.Length < 40 || b.Length < 40) return 0;
        double best = 0;
        for (int shift = -maxShift; shift <= maxShift; shift++)
        {
            int x = Math.Max(0, shift), y = Math.Max(0, -shift), n = Math.Min(a.Length - x, b.Length - y);
            if (n < 40) continue;
            int bits = 0;
            for (int i = 0; i < n; i++) bits += System.Numerics.BitOperations.PopCount(a[x + i] ^ b[y + i]);
            best = Math.Max(best, 1.0 - bits / (n * 32.0));
        }
        return best;
    }

    /// Very similar audio and nearly the same length, which keeps radio edits
    /// and extended mixes apart.
    public static bool IsSameRecording(double similarity, double? a, double? b)
    {
        if (similarity < 0.82) return false;
        if (a is not > 0 || b is not > 0) return similarity >= 0.9;
        return Math.Abs(a.Value - b.Value) <= Math.Max(5, 0.03 * Math.Max(a.Value, b.Value));
    }
}
