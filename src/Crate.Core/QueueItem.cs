using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Crate.Core;

public enum Stage
{
    queued, resolving, checkingLibrary, downloading, tagging, verifying, ready,
    alreadyInLibrary, needsDecision, needsAttention, cancelled,
}

public static class StageExtensions
{
    public static string Label(this Stage s) => s switch
    {
        Stage.queued => "Queued", Stage.resolving => "Resolving", Stage.checkingLibrary => "Checking library", Stage.downloading => "Downloading",
        Stage.tagging => "Tagging", Stage.verifying => "Verifying", Stage.ready => "Ready", Stage.alreadyInLibrary => "Already in library",
        Stage.needsDecision => "Needs your choice", Stage.needsAttention => "Needs attention", _ => "Cancelled",
    };
    public static bool IsActive(this Stage s) => s is Stage.resolving or Stage.checkingLibrary or Stage.downloading or Stage.tagging or Stage.verifying;
    public static bool IsTerminal(this Stage s) => s is Stage.ready or Stage.alreadyInLibrary or Stage.cancelled;
}

public abstract record PendingDecision
{
    /// Same artist + title in the library, but a different length.
    public sealed record DifferentLength(List<IndexedFile> Existing) : PendingDecision;
    /// The download finished but failed a check (length off, etc.).
    public sealed record Verification(string Issue, string Staged) : PendingDecision;
    /// Same audio as a library file, but the new copy is clearly better.
    public sealed record BetterVersion(IndexedFile Existing, string Staged, string NewBadge) : PendingDecision;
    /// No good automatic match: pick a candidate or paste a link.
    public sealed record PickCandidate(List<Candidate> Candidates) : PendingDecision;
}

/// Tells whoever is showing this object that something changed.
public abstract class Observed
{
    public event Action? Changed;
    protected internal void Raise() => Changed?.Invoke();
    protected void Set<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Raise();
    }
}

public sealed class QueueItem(DetectedLink link) : Observed
{
    public Guid Id { get; } = Guid.NewGuid();
    public DetectedLink Link { get; } = link;
    public DateTime AddedAt { get; } = DateTime.UtcNow;

    Stage stage; TrackMetadata? metadata; AudioProbe? probe; double? progress; string? message; PendingDecision? decision;
    IndexedFile? existing; string? finalPath; bool paused, kept, running; LinkPreview? preview;

    public Stage Stage { get => stage; internal set => Set(ref stage, value); }
    public TrackMetadata? Metadata { get => metadata; internal set => Set(ref metadata, value); }
    public AudioProbe? Probe { get => probe; internal set => Set(ref probe, value); }
    public double? Progress { get => progress; internal set => Set(ref progress, value); }
    public List<string> Flags { get; internal set; } = [];
    public string? Message { get => message; internal set => Set(ref message, value); }
    public PendingDecision? Decision { get => decision; internal set => Set(ref decision, value); }
    public IndexedFile? ExistingFile { get => existing; internal set => Set(ref existing, value); }
    public string? FinalPath { get => finalPath; internal set => Set(ref finalPath, value); }
    public bool Paused { get => paused; internal set => Set(ref paused, value); }
    /// You kept this download although a check failed.
    public bool KeptDespiteCheck { get => kept; internal set => Set(ref kept, value); }
    public int? FailureStep { get; internal set; }
    public List<string> Log { get; internal set; } = [];
    /// What the link points to, from the paste field's quick lookup.
    public LinkPreview? Preview { get => preview; internal set => Set(ref preview, value); }

    internal ProcessHandle? Handle;
    public bool Running { get => running; internal set => Set(ref running, value); }
    internal bool SkipDedupe;
    internal uint[]? Fingerprint;
    /// Audio URL to download instead of the engine's own match. Metadata still comes from the link.
    public string? OverrideURL { get; internal set; }
    /// Album/playlist this track belongs to, and its position in it.
    public Guid? BatchID { get; internal set; }
    public int? Position { get; internal set; }
    /// Where the audio was downloaded from: "YouTube Music", "SoundCloud AAC 160"…
    public string? AudioFrom { get; internal set; }
    List<Candidate>? candidates; bool searching;
    /// Other sources found for this track (YouTube, SoundCloud, song.link).
    public List<Candidate>? Candidates { get => candidates; internal set => Set(ref candidates, value); }
    public bool SearchingSources { get => searching; internal set => Set(ref searching, value); }
    /// Earlier item in the same batch that is the same track.
    public Guid? SameAs { get; internal set; }

    public string Title => metadata?.TaggedTitle ?? preview?.Title ?? Link.Url;
    public string Subtitle => metadata?.DisplayArtist ?? (preview is { } p ? Text.Dots(p.Subtitle, p.Detail) : Link.Source.Label());
    public string? ArtworkURL => metadata?.ArtworkURL ?? preview?.ArtworkURL;

    internal void Append(string line)
    {
        var entry = $"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} {line}";
        // Progress bars repaint constantly; keep only the latest one.
        if (Log.Count > 0 && Log[^1] is { Length: > 9 } last && Downloaders.Percent(line) != null && Downloaders.Percent(last) != null
            && last[9..Math.Min(last.Length, 21)] == line[..Math.Min(line.Length, 12)]) Log[^1] = entry;
        else Log.Add(entry);
        if (Log.Count > 3000) Log.RemoveRange(0, Log.Count - 3000);
    }

    internal string RecentLog => string.Join('\n', Log.TakeLast(30));

    public string Diagnostics
    {
        get
        {
            var s = new StringBuilder("Crate diagnostics\n");
            s.Append($"Link: {Link.Url} ({Link.Source.Label()} {Link.Kind})\n").Append($"Stage: {stage.Label()}{(paused ? " (paused)" : "")}\n");
            if (FailureStep is { } step) s.Append($"Failure-handling step reached: {step}\n");
            if (metadata is { } m) s.Append($"Metadata: {m.DisplayArtist} – {m.TaggedTitle} | album {m.Album ?? "-"} | ISRC {m.Isrc ?? "-"} | {(m.Duration is { } d ? Text.F1(d) + " s" : "-")}\n");
            if (probe is { } p) s.Append($"Audio: {p.Badge}, {Text.F1(p.Duration)} s\n");
            if (existing is { } e) s.Append($"Existing file: {e.Path}\n");
            if (finalPath is { } f) s.Append($"File: {f}\n");
            if (Flags.Count > 0) s.Append($"Flags: {string.Join("; ", Flags)}\n");
            if (message is { } g) s.Append($"Message: {g}\n");
            s.Append($"Engines: {string.Join(", ", Engines.Pins)}\n").Append($"{Environment.OSVersion.VersionString}\n\n--- Log ---\n");
            return s.Append(string.Join('\n', Log)).ToString();
        }
    }
}

public sealed class Batch(DetectedLink link, string title, List<Guid> itemIDs, bool isSelection = false) : Observed
{
    public Guid Id { get; } = Guid.NewGuid();
    public DetectedLink Link { get; } = link;
    public string Title { get; } = title;
    public string PlaylistName { get; internal set; } = title;
    /// Only some tracks of the album or set were picked.
    internal bool IsSelection { get; } = isSelection;
    public List<Guid> ItemIDs { get; } = itemIDs;
    string? summary;
    public string? Summary { get => summary; internal set => Set(ref summary, value); }
    public List<string> Notes { get; internal set; } = [];
    public bool XmlWritten { get; internal set; }
    internal bool Notified;
}

public sealed record HistoryEntry
{
    public Guid Id { get; set; }
    public DateTime Date { get; set; }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public SourceKind Source { get; set; }
    [JsonPropertyName("sourceURL")] public string SourceURL { get; set; } = "";
    public Stage Stage { get; set; }
    public string? Quality { get; set; }
    public string? Path { get; set; }
    /// Where the audio came from. Empty for entries before 0.1.2.
    public string? DownloadedFrom { get; set; }

    /// Where the audio was downloaded from; tracks you already had say so.
    [JsonIgnore] public string SourceName => DownloadedFrom is { Length: > 0 } d ? d : Stage == Stage.alreadyInLibrary ? "Already had" : Source.Label();
    [JsonIgnore] public string QualityName => Quality ?? "";
    [JsonIgnore] public string ResultName => Stage == Stage.ready ? "Downloaded" : Stage.Label();
}

public enum HistoryColumn { title, artist, source, quality, result, date }

/// History's sort, saved between launches.
public sealed record HistorySort(HistoryColumn Column = HistoryColumn.date, bool Ascending = false)
{
    public static HistorySort Load()
    {
        try { return AppSettings.Get("historySort") is { } s ? Json.Read<HistorySort>(s) ?? new() : new(); } catch { return new(); }
    }
    public void Save() => AppSettings.Set("historySort", Json.Write(this));

    /// Ties are newest first.
    public List<HistoryEntry> Sorted(IEnumerable<HistoryEntry> rows)
    {
        if (Column == HistoryColumn.date) return (Ascending ? rows.OrderBy(e => e.Date) : rows.OrderByDescending(e => e.Date)).ToList();
        Func<HistoryEntry, string> value = Column switch
        {
            HistoryColumn.title => e => e.Title, HistoryColumn.artist => e => e.Artist, HistoryColumn.source => e => e.SourceName,
            HistoryColumn.quality => e => e.QualityName, _ => e => e.ResultName,
        };
        var all = rows.ToList();
        // Compare each distinct text once, then sort plain numbers.
        var distinct = all.Select(value).Distinct().Order(NaturalComparer.Instance).ToList();
        var rank = new Dictionary<string, int>();
        int n = -1;
        for (int i = 0; i < distinct.Count; i++)
        {
            if (i == 0 || NaturalComparer.Instance.Compare(distinct[i - 1], distinct[i]) != 0) n++;
            rank[distinct[i]] = n;
        }
        return (Ascending ? all.OrderBy(e => rank[value(e)]) : all.OrderByDescending(e => rank[value(e)])).ThenByDescending(e => e.Date).ToList();
    }
}
