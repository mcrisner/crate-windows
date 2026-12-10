namespace CrateUI;

enum SearchShow { all, songs, albums, artists }

/// Search state, kept while other screens are open.
sealed class SearchModel : Observed
{
    /// What results come from. Follows Picked a moment later.
    public SearchSource Source { get; private set; }
    /// The highlighted source, remembered across launches.
    public SearchSource Picked { get; private set; }
    public string Term = "";
    /// Which source the results on screen came from. They stay, dimmed, until
    /// the new source answers, so switching doesn't blank the page.
    public SearchSource ShownSource { get; private set; }
    public SearchResults Results { get; private set; } = new([], [], []);
    public bool Searching { get; private set; }
    public bool Searched { get; private set; }
    public string? Error { get; private set; }
    public HashSet<string> Selected { get; } = [];
    public SearchShow Show = SearchShow.all;
    public Dictionary<string, LibraryMatch> Matches { get; private set; } = [];
    readonly Dictionary<string, (SearchResults R, DateTime At)> cache = [];
    CancellationTokenSource? cts;
    int run, switching;

    public SearchModel()
    {
        Source = Picked = ShownSource = AppSettings.Get("searchSource") switch { "Spotify" => SearchSource.spotify, "SoundCloud" => SearchSource.soundcloud, _ => SearchSource.apple };
    }

    public bool IsEmpty => Results.IsEmpty;
    public bool Stale => ShownSource != Source && !IsEmpty;
    /// A chosen kind with no results falls back to All.
    public SearchShow Shown => Show == SearchShow.songs && Results.Songs.Count == 0 || Show == SearchShow.albums && Results.Collections.Count == 0 || Show == SearchShow.artists && Results.People.Count == 0 ? SearchShow.all : Show;

    /// Saved at once. The highlight moves first and the search follows.
    public async void Pick(SearchSource s, QueueController c)
    {
        if (s == Picked) return;
        Picked = s;
        AppSettings.Set("searchSource", s.Label());
        Raise();
        int id = ++switching;
        await Task.Delay(160);
        if (id != switching || Source == Picked) return;
        Source = Picked;
        Selected.Clear();
        Warm();
        Run(c, true);
        Raise();
    }

    /// Opens the Spotify and SoundCloud sessions in the background as soon as
    /// Search opens, so the first search on either source has no wait.
    public void Warm() { foreach (var s in Enum.GetValues<SearchSource>()) _ = Task.Run(() => Search.Warm(s)); }

    /// After a search, the other sources are searched quietly too, so
    /// switching to one shows its results at once.
    async void Prefetch(SearchSource done, string q, int mine)
    {
        await Task.Delay(800);
        foreach (var s in Enum.GetValues<SearchSource>())
        {
            var key = $"{s}|{q.ToLowerInvariant()}";
            if (s == done || mine != run || cache.ContainsKey(key)) continue;
            try { var r = await Task.Run(() => Search.Run(s, q, CancellationToken.None)); if (cache.Count > 40) cache.Clear(); cache[key] = (r, DateTime.UtcNow); }
            catch { }
        }
    }

    void Clear() { Results = new([], [], []); Selected.Clear(); Matches = []; Error = null; Searched = false; }
    public void Reset() { cts?.Cancel(); run++; Searching = false; Term = ""; Clear(); Raise(); }

    public async void Run(QueueController c, bool now)
    {
        cts?.Cancel();
        cts = new CancellationTokenSource();
        var ct = cts.Token;
        int mine = ++run;
        var src = Source;
        var q = Term.Trim();
        if (q.Length == 0) { Searching = false; Clear(); ShownSource = src; Raise(); return; }
        var key = $"{src}|{q.ToLowerInvariant()}";
        bool hit = cache.TryGetValue(key, out var h) && (DateTime.UtcNow - h.At).TotalSeconds <= 600;
        if (!hit && !now)
        {
            // Apple allows about 20 requests a minute, so it waits longest.
            await Task.Delay(src == SearchSource.apple ? 450 : 350);
            if (mine != run || q.Length < 2) return;
        }
        if (!hit) { Searching = true; Raise(); }
        try
        {
            var r = hit ? h.R : await Task.Run(() => Search.Run(src, q, ct));
            if (mine != run) return;
            if (!hit)
            {
                if (cache.Count > 40) cache.Clear();
                cache[key] = (r, DateTime.UtcNow);
                Prefetch(src, q, mine);
            }
            Clear();
            ShownSource = src;
            Results = r;
            Searched = true;
            Searching = false;
            Raise();
            var found = await MatchAll(c, r.Songs);
            if (mine != run) return;
            Matches = found;
            Raise();
        }
        catch (Exception e)
        {
            if (mine != run || e is OperationCanceledException) return;
            Clear();
            ShownSource = src;
            Searching = false;
            Error = e.Message;
            Raise();
        }
    }

    internal static async Task<Dictionary<string, LibraryMatch>> MatchAll(QueueController c, List<TrackMetadata> songs)
    {
        var d = new Dictionary<string, LibraryMatch>();
        foreach (var m in songs) d[m.SourceURL] = await c.Match(m);
        return d;
    }
}

/// Search Apple Music, Spotify or SoundCloud and download through the normal pipeline.
sealed class SearchScreen : Screen
{
    readonly SearchModel model = new();
    readonly Stack<DetailPage> path = new();
    readonly TextBox field = W.Bare("", 15);
    readonly ProgressRing spinner = W.Spinner();
    readonly Button clear;
    readonly Grid main = W.Grid_(rows: "auto,*"), results = W.Grid_(rows: "auto,*");
    readonly Border filter = new() { Margin = new Thickness(16, 0, 16, 4) }, message = new(), center = new(), actions = new();
    readonly RowList list = new();
    string centerSig = "", filterSig = "", messageSig = "", linkSig = "";
    /// Links typed or pasted into the search box go to the queue, as on the Queue page.
    readonly List<StagedLink> links = [];
    readonly Border linkBox = new() { Margin = new Thickness(16, 8, 16, 8) };
    string? added;

    public SearchScreen()
    {
        clear = W.IconButton(G.X, "Clear search", () => { model.Reset(); links.Clear(); field.Text = ""; Focus_(); }, 12, Theme.Secondary);
        field.AcceptsReturn = false;
        field.IsSpellCheckEnabled = false;
        field.TextChanged += (_, _) =>
        {
            if (field.Text.Length > 0) added = null;
            if (Links()) return;
            if (field.Text == model.Term) return;
            model.Term = field.Text;
            model.Run(C, false);
            Refresh();
        };
        field.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; if (links.Count > 0) AddLinks(); else model.Run(C, true); } };
        main.Children.Add(W.Panel(W.Grid_("24,*,auto,auto", colGap: 6, kids: [W.Icon(G.Search, 16, Theme.Secondary), field.At(1), spinner.At(2), clear.At(3)]).With(g => g.MinHeight = 32)));
        results.Children.Add(filter);
        results.Children.Add(list.At(0, 1));
        results.Children.Add(message.At(0, 1));
        main.Children.Add(results.At(0, 1));
        main.Children.Add(linkBox.At(0, 1));
        linkBox.VerticalAlignment = VerticalAlignment.Top;
        Children.Add(main);
        model.Changed += () => { Refresh(); RaiseHeader(); };
    }

    public override string Title => path.Count > 0 ? path.Peek().Title : "Search";
    public override UIElement? Center => path.Count == 0 ? center : null;
    public override UIElement? Actions => path.Count == 0 ? actions : null;
    public override Action? Back => path.Count > 0 ? Pop : null;
    void Focus_() => field.Focus(FocusState.Programmatic);
    public override void FocusSearch() { while (path.Count > 0) Pop(); Focus_(); }
    public override void Shown() { if (path.Count == 0) DispatcherQueue.TryEnqueue(Focus_); model.Warm(); }

    /// The box holds links instead of words: look up what each one is. False if it has none.
    bool Links()
    {
        var found = LinkDetector.Detect(field.Text);
        if (found.Count == 0)
        {
            if (links.Count == 0) return false;
            links.Clear();
            Refresh();
            return false;
        }
        links.RemoveAll(l => !found.Contains(l.Link));
        foreach (var l in found.Where(l => links.All(s => s.Link != l)))
        {
            var s = new StagedLink(l);
            links.Add(s);
            Load(s);
        }
        if (model.Term.Length > 0) model.Reset();
        Refresh();
        return true;
    }

    async void Load(StagedLink s)
    {
        try { s.Preview = await Task.Run(() => LinkPreviewer.Fetch(s.Link)); } catch (Exception e) { s.Error = e.Message; }
        s.Loading = false;
        Refresh();
    }

    void AddLinks()
    {
        if (links.Count == 0 || !C.Ready || links.Any(s => s.Error != null)) return;
        var previews = new Dictionary<string, LinkPreview>();
        foreach (var s in links) if (s.Preview is { } p) previews[s.Link.Canonical] = p;
        int n = C.Add(links.Select(s => s.Link).ToList(), previews);
        links.Clear();
        field.Text = "";
        added = n > 0 ? $"Added {n} {(n == 1 ? "link" : "links")} to the queue." : C.LastNotice ?? "Those links are already in the queue.";
        Refresh();
    }

    FrameworkElement LinkPanel()
    {
        var col = W.Col(6);
        foreach (var s in links)
        {
            var text = W.Col(1);
            if (s.Preview is { } p) { text.Children.Add(W.Text(p.Title, 13, medium: true)); text.Children.Add(W.Text(Text.Dots(p.Subtitle, p.Detail), 12, Theme.Secondary)); }
            else if (s.Error is { } e) { text.Children.Add(W.Text(s.Link.Url, 12)); text.Children.Add(W.Text(e, 12, Theme.Red)); }
            else { text.Children.Add(W.Text($"{s.Link.Source.Label()} {s.Link.Kind}", 13, medium: true)); text.Children.Add(W.Text("Loading…", 12, Theme.Secondary)); }
            text.VerticalAlignment = VerticalAlignment.Center;
            FrameworkElement state = s.Loading ? W.Spinner() : s.Error != null ? W.Icon(G.Warning, 14, Theme.Red) : W.Icon(G.Check, 14, Theme.Green);
            col.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10), Padding = new Thickness(8), Background = Theme.Card,
                Child = W.Grid_("auto,*,auto,auto", colGap: 10, kids: [W.Art(s.Preview?.ArtworkURL, 36), text.At(1), W.Pill(s.Link.Source.Label(), G.Of(s.Link.Source), Theme.Tint(s.Link.Source)).At(2), new Grid { Width = 18, Children = { state } }.At(3)]),
            });
        }
        var add = W.Button(links.Count > 1 ? $"Add {links.Count} to Queue" : "Add to Queue", AddLinks, accent: true);
        add.IsEnabled = C.Ready && links.All(s => s.Error == null);
        col.Children.Add(W.Grid_("*,auto", kids: [W.Text("Press Enter to add to the queue", 12, Theme.Secondary).With(t => t.VerticalAlignment = VerticalAlignment.Center), add.At(1)]).Pad(0, 4, 0, 0));
        return col;
    }

    internal void Push(CollectionRef r)
    {
        DetailPage p = r.Kind is CollectionKind.spotifyArtist or CollectionKind.appleArtist ? new ArtistPage(r, this) : new CollectionPage(r, this);
        path.Push(p);
        Children.Clear();
        Children.Add(p);
        RaiseHeader();
    }
    void Pop()
    {
        path.Pop();
        Children.Clear();
        Children.Add(path.Count > 0 ? path.Peek() : main);
        Refresh();
        RaiseHeader();
    }

    public override void Refresh()
    {
        if (path.Count > 0) { path.Peek().Refresh(); return; }
        field.PlaceholderText = model.Source == SearchSource.soundcloud ? "Tracks, sets, artists, or a link" : "Songs, artists, albums, or a link";
        spinner.Opacity = model.Searching ? 1 : 0;
        clear.Show(model.Term.Length > 0 || field.Text.Length > 0);
        bool linking = links.Count > 0 || added != null && model.Term.Length == 0;
        linkBox.Show(linking);
        results.Show(!linking);
        var ls = string.Join('|', links.Select(s => $"{s.Id}{s.Loading}{s.Error != null}")) + C.Ready + added;
        if (linking && ls != linkSig)
        {
            linkSig = ls;
            linkBox.Child = links.Count > 0 ? LinkPanel() : W.Row(6, W.Icon(G.Check, 13, Theme.Green), W.Text(added!, 13));
        }
        if (!linking) linkSig = "";
        var sig = $"{model.Picked}|{model.Selected.Count}";
        if (sig != centerSig)
        {
            centerSig = sig;
            center.Child = W.Segments(Enum.GetValues<SearchSource>().Select(s => (s, s.Label())), model.Picked, s => model.Pick(s, C));
            actions.Child = model.Selected.Count == 0 ? null : W.Labeled(G.Download, $"Download {model.Selected.Count} Selected", () =>
            {
                C.Enqueue(model.Results.Songs.Where(s => model.Selected.Contains(s.SourceURL)).ToList());
                model.Selected.Clear();
                Refresh();
            });
        }
        bool sc = model.ShownSource == SearchSource.soundcloud;
        var r = model.Results;
        var shown = model.Shown;
        results.Opacity = model.Stale ? 0.45 : 1;
        results.IsHitTestVisible = !model.Stale;

        sig = $"{shown}|{sc}|{r.Songs.Count}|{r.People.Count}|{r.Collections.Count}";
        if (sig != filterSig)
        {
            filterSig = sig;
            var k = new List<(SearchShow, string)> { (SearchShow.all, "All") };
            if (r.Songs.Count > 0) k.Add((SearchShow.songs, $"{(sc ? "Tracks" : "Songs")} ({r.Songs.Count})"));
            if (r.People.Count > 0) k.Add((SearchShow.artists, $"Artists ({r.People.Count})"));
            if (r.Collections.Count > 0) k.Add((SearchShow.albums, $"{(sc ? "Sets" : "Albums")} ({r.Collections.Count})"));
            filter.Child = r.IsEmpty ? null : W.FilterBar(k, shown, v => { model.Show = v; Refresh(); });
            filter.Show(!r.IsEmpty);
        }

        bool listing = model.Error == null && !r.IsEmpty;
        list.Show(listing);
        message.Show(!listing);
        sig = $"{model.Error}|{model.Searching}|{model.Searched}|{model.Source}";
        if (!listing && sig != messageSig)
        {
            messageSig = sig;
            message.Child = model.Error is { } e ? W.TopMessage("Search failed", G.Offline, e)
                : W.TopMessage(model.Searching ? "Searching…" : model.Searched ? "No results" : $"Search {model.Source.Label()}", model.Source == SearchSource.soundcloud ? G.Cloud : G.Note,
                    model.Searched || model.Searching ? "" : "Find a song, album, or artist.", model.Source == SearchSource.spotify);
        }

        var rows = new List<Row>();
        bool On(SearchShow k) => shown == SearchShow.all || shown == k;
        void Head(string t) { bool first = rows.Count == 0; rows.Add(new("h:" + t, first.ToString(), () => W.Heading(t, first)) { Heading = true }); }
        if (listing)
        {
            if (r.Songs.Count > 0 && On(SearchShow.songs))
            {
                Head(sc ? "Tracks" : "Songs");
                foreach (var s in r.Songs) rows.Add(TrackRow(s, model.Selected, model.Matches, !sc, null, Refresh));
            }
            if (r.Collections.Count > 0 && On(SearchShow.albums))
            {
                Head(sc ? "Sets" : "Albums");
                foreach (var c in r.Collections) rows.Add(CollectionRow(c, Push));
            }
            if (r.People.Count > 0 && On(SearchShow.artists))
            {
                Head("Artists");
                foreach (var c in r.People) rows.Add(CollectionRow(c, Push));
            }
        }
        list.Update(rows);
    }

    internal static Row CollectionRow(CollectionRef c, Action<CollectionRef> open) => new($"{c.Kind}:{c.Id}", "", () =>
    {
        var text = W.Col(2, W.Text(c.Title, 13, medium: true));
        // No empty second line: it pushes a lone name off center.
        if (c.Detail.Length > 0) text.Children.Add(W.Text(c.Detail, 12, Theme.Secondary));
        text.VerticalAlignment = VerticalAlignment.Center;
        UIElement art = c.Kind == CollectionKind.appleArtist ? new Grid { Width = 42, Height = 42, Children = { W.Icon(G.Contact, 34, Theme.Tertiary) } } : W.Art(c.ArtworkURL, 42, c.IsRound);
        return W.Grid_("auto,*,auto", colGap: 12, kids: [art, text.At(1), W.Icon("", 10, Theme.Tertiary).At(2)]);
    }) { Click = () => open(c), Padding = new Thickness(16, 6, 16, 6) };

    internal static Row TrackRow(TrackMetadata t, HashSet<string> selected, Dictionary<string, LibraryMatch> matches, bool showAlbum, int? number, Action changed)
    {
        var match = matches.GetValueOrDefault(t.SourceURL);
        bool on = selected.Contains(t.SourceURL);
        return new Row(t.SourceURL, $"{on}|{match}", () =>
        {
            var check = W.Check(on, v => { if (v) selected.Add(t.SourceURL); else selected.Remove(t.SourceURL); changed(); }, "Select " + t.TaggedTitle);
            FrameworkElement lead = number is { } n ? W.Text(n.ToString(), 13, Theme.Secondary, digits: true).With(x => { x.Width = 20; x.TextAlignment = TextAlignment.Right; })
                : W.Art(t.ArtworkURL?.Replace("3000x3000bb", "200x200bb").Replace("ab67616d0000b273", "ab67616d00001e02"), 36);
            var text = W.Col(2, W.Text(t.TaggedTitle, 13, medium: true), W.Text(Text.Dots(t.DisplayArtist, showAlbum ? t.Album : null), 12, Theme.Secondary));
            text.VerticalAlignment = VerticalAlignment.Center;
            var pill = match switch { LibraryMatch.inLibrary => W.Pill("In library", G.Check, Theme.Green), LibraryMatch.possible => W.Pill("Possible match", G.Question, Theme.Orange), _ => null };
            var time = W.Text(t.Duration is { } d ? Text.Clock(d) : "", 13, Theme.Secondary, digits: true);
            var get = W.IconButton(G.Download, match switch
            {
                LibraryMatch.inLibrary => "Already in your library; Crate will skip it",
                LibraryMatch.possible => "Same name as a file you have, but the length differs or is unknown. Crate will ask.", _ => "Download",
            }, () => C.Enqueue([t]), 15);
            return W.Grid_("auto,auto,*,auto,auto,auto", colGap: 12, kids: [check, lead.At(1), text.At(2), pill?.At(3), time.At(4), get.At(5)]);
        }) { Padding = new Thickness(16, 6, 12, 6) };
    }
}

abstract class DetailPage : Grid
{
    public string Title { get; }
    protected static QueueController C => App.Window.Controller;
    protected DetailPage(string title) { Title = title; RowDefinitions.Add(new() { Height = GridLength.Auto }); RowDefinitions.Add(new()); }
    public abstract void Refresh();
    UIElement? body;
    protected void Body(UIElement e)
    {
        if (body == e) return;
        if (body != null) Children.Remove(body);
        body = e;
        if (e is FrameworkElement f) f.At(0, 1);
        Children.Add(e);
    }
}

/// An album, a SoundCloud set, or a SoundCloud artist's uploads.
sealed class CollectionPage : DetailPage
{
    readonly CollectionRef r;
    readonly RowList list = new();
    readonly TextBlock detail = W.Text("", 12, Theme.Secondary, digits: true);
    readonly Button all, some;
    readonly TextBlock allText;
    bool checkedAll;
    readonly HashSet<string> selected = [];
    List<TrackMetadata> tracks = [];
    Dictionary<string, LibraryMatch> matches = [];
    bool loading = true;

    public CollectionPage(CollectionRef r, SearchScreen owner) : base(r.Title)
    {
        this.r = r;
        allText = W.Text(r.IsAlbum ? "Download Album" : "Download All");
        all = W.Button(W.Row(6, W.Icon(G.Download), allText), () => _ = C.EnqueueMissing(tracks, r), true);
        some = W.Button("", () => { C.Enqueue(tracks.Where(t => selected.Contains(t.SourceURL)).ToList(), r, tracks.Count); selected.Clear(); Refresh(); });
        var text = W.Col(4, W.Text(r.Title, 17, bold: true, lines: 2), W.Text(r.Subtitle, 15, Theme.Secondary), detail, W.Row(8, all, some).Pad(0, 6, 0, 0));
        text.VerticalAlignment = VerticalAlignment.Bottom;
        var head = W.Grid_("auto,*", colGap: 16, kids: [W.Art(r.ArtworkURL, 120), text.At(1)]);
        head.Margin = new Thickness(16);
        Children.Add(head);
        Body(W.BigSpinner());
        Refresh();
        Load();
    }

    async void Load()
    {
        try
        {
            tracks = (await Task.Run(() => Search.Tracks(r))).DistinctBy(t => t.SourceURL).ToList();
            loading = false;
            Body(list);
            Refresh();
            matches = await SearchModel.MatchAll(C, tracks);
            checkedAll = true;
            Refresh();
        }
        catch (Exception e) { loading = false; Body(W.TopMessage("Couldn't load tracks", G.Warning, e.Message)); Refresh(); }
    }

    public override void Refresh()
    {
        detail.Text = Text.Dots(r.Year, loading && r.TrackCount == 0 ? null : $"{(loading ? r.TrackCount : tracks.Count)} tracks");
        int missing = tracks.Count(t => matches.GetValueOrDefault(t.SourceURL) != LibraryMatch.inLibrary);
        all.IsEnabled = tracks.Count > 0 && checkedAll && missing > 0;
        all.Help(checkedAll && missing == 0 ? "Every track is already in your library" : "Tracks you already have stay out of the queue but stay in the playlist");
        some.Show(selected.Count > 0);
        some.Content = $"Download {selected.Count} Selected";
        list.Update(tracks.Select((t, i) => SearchScreen.TrackRow(t, selected, matches, false, r.IsAlbum ? t.TrackNumber ?? i + 1 : null, Refresh)).ToList());
    }
}

/// An artist's albums, newest first.
sealed class ArtistPage : DetailPage
{
    public ArtistPage(CollectionRef artist, SearchScreen owner) : base(artist.Title)
    {
        Body(W.BigSpinner());
        Load(artist, owner);
    }

    async void Load(CollectionRef artist, SearchScreen owner)
    {
        try
        {
            var (albums, total) = await Task.Run(() => Search.Albums(artist));
            if (albums.Count < total)
                Children.Add(W.Row(6, W.Icon(G.Warning, 13, Theme.Orange), W.Text($"Partial list: Spotify returned {albums.Count} of {total} releases.", 12, Theme.Orange)).Pad(16, 16, 16, 16));
            if (albums.Count == 0) { Body(W.TopMessage("No albums found", G.Stack)); return; }
            var list = new RowList();
            list.Update(albums.DistinctBy(a => a.Id).Select(a => SearchScreen.CollectionRow(a, owner.Push)).ToList());
            Body(list);
        }
        catch (Exception e) { Body(W.TopMessage("Couldn't load albums", G.Warning, e.Message)); }
    }
    public override void Refresh() { }
}
