using Windows.ApplicationModel.DataTransfer;

namespace CrateUI;

/// A pasted link after Enter: loading, then what it points to (or why not).
sealed class StagedLink(DetectedLink link)
{
    public Guid Id { get; } = Guid.NewGuid();
    public DetectedLink Link { get; } = link;
    public LinkPreview? Preview;
    public string? Error;
    public bool Loading = true;
}

sealed class QueueScreen : Screen
{
    readonly TextBox editor = W.Bare("", 15);
    readonly Button paste, add, pasteLink;
    readonly StackPanel cards = W.Col(6), actions;
    readonly ScrollViewer cardScroll = new() { MaxHeight = 190 };
    readonly TextBlock hint = W.Text("", 12, Theme.Secondary), notice = W.Text("", 12, lines: 2), completed = W.Text("", 12, Theme.Secondary, digits: true);
    readonly Border noticeBar, panel;
    readonly SidePanel inspector;
    /// Groups folded with their arrow, by key.
    readonly HashSet<string> folded = [];
    readonly Grid completedRow;
    readonly RowList list = new(true);
    readonly StackPanel empty = W.TopMessage("Nothing queued", G.List, "Paste Spotify, SoundCloud, or Apple Music links above.");
    readonly Inspector inspect;
    readonly List<StagedLink> staged = [];
    bool clipboardHasLink;
    string? selected, cardSig;

    public QueueScreen()
    {
        ColumnDefinitions.Add(new());
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var main = W.Grid_(rows: "auto,auto,auto,*");

        noticeBar = new Border { Background = Theme.OrangeBar, Padding = new Thickness(16, 8, 16, 8), Child = W.Grid_("auto,*,auto", colGap: 8, kids: [W.Icon(G.Hourglass), notice.At(1), W.Button("Resume Now", () => C.ResumeQueueNow()).At(2)]) };
        main.Children.Add(noticeBar);

        editor.AcceptsReturn = true;
        editor.IsSpellCheckEnabled = false;
        editor.MaxHeight = 110;
        editor.PreviewKeyDown += EditorKey;
        editor.TextChanged += (_, _) =>
        {
            // A paste that ends in a newline stages right away.
            if (editor.Text.EndsWith('\r') || editor.Text.EndsWith('\n')) StageText();
            Refresh();
        };
        paste = W.Button("Paste", PasteFromClipboard, help: "Add the link on the clipboard");
        add = W.Button("Add to Queue", Submit, accent: true);
        cardScroll.Content = cards;
        // The hint starts under the typed text, not under the icon.
        hint.Margin = new Thickness(30, 0, 0, 2);
        var line = W.Grid_("24,*,auto,auto", colGap: 6, kids: [W.Icon(G.Link, 16, Theme.Secondary), editor.At(1), paste.At(2), add.At(3).Pad(4, 0, 0, 0)]);
        panel = W.Panel(W.Col(8, line, cardScroll, hint));
        main.Children.Add(panel.At(0, 1));

        completedRow = W.Grid_("*,auto", kids: [completed, W.Button("Clear Completed", () => C.ClearFinished(), help: "Remove finished tracks from this page. Files and rekordbox playlists aren't affected.").At(1)]);
        // Clear Completed's right edge lines up with Add to Queue's.
        completedRow.Margin = new Thickness(16, 0, 27, 6);
        completedRow.MinHeight = 32;
        main.Children.Add(completedRow.At(0, 2));
        main.Children.Add(list.At(0, 3));
        main.Children.Add(empty.At(0, 3));
        Children.Add(main);

        inspect = new Inspector(() => { selected = null; list.Select(null); Refresh(); });
        inspector = new SidePanel(inspect);
        Children.Add(inspector.At(1));
        list.Selected += k => { selected = k; Refresh(); };

        pasteLink = W.Labeled(G.Paste, "Paste Link", PasteFromClipboard, help: "Add the link on the clipboard");
        actions = W.Row(6, pasteLink, W.Labeled(G.Folder, "Library", Shell.OpenLibrary, help: "Show the library folder in Explorer"),
            W.Labeled(G.List, "rekordbox", () => _ = RekordboxGuide.Show(), help: "How to bring Crate playlists into rekordbox"));

        AllowDrop = true;
        Background = Theme.Clear;
        DragOver += (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.WebLink) && !e.DataView.Contains(StandardDataFormats.Text)) return;
            e.AcceptedOperation = DataPackageOperation.Copy;
            Target(true);
        };
        DragLeave += (_, _) => Target(false);
        Drop += OnDrop;
        Clipboard.ContentChanged += (_, _) => DispatcherQueue.TryEnqueue(CheckClipboard);
        App.Window.Activated += (_, _) => CheckClipboard();
        CheckClipboard();
    }

    public override string Title => "Queue";
    public override UIElement? Actions => actions;
    public override void Shown() => CheckClipboard();
    public override void FocusSearch() => editor.Focus(FocusState.Programmatic);

    void Target(bool on) { panel.BorderBrush = on ? Theme.Accent : Theme.Stroke; panel.BorderThickness = new Thickness(on ? 2 : 1); panel.Padding = on ? new Thickness(15, 9, 9, 9) : new Thickness(16, 10, 10, 10); }

    async void OnDrop(object s, DragEventArgs e)
    {
        Target(false);
        var d = e.GetDeferral();
        try
        {
            editor.Text = e.DataView.Contains(StandardDataFormats.WebLink) ? (await e.DataView.GetWebLinkAsync()).AbsoluteUri : await e.DataView.GetTextAsync();
            StageText();
        }
        catch { }
        finally { d.Complete(); }
    }

    static bool Down(VirtualKey k) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    void EditorKey(object s, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || Down(VirtualKey.Shift)) return;
        // Enter stages the links as cards; Shift+Enter types a new line.
        if (Down(VirtualKey.Control)) { e.Handled = true; Submit(); return; }
        if (StageText()) e.Handled = true;
    }

    List<DetectedLink> Detected => LinkDetector.Detect(editor.Text);
    /// Links waiting to be queued: staged when you press Enter.
    List<DetectedLink> Pending => [.. staged.Select(s => s.Link), .. Detected.Where(d => staged.All(s => s.Link != d))];

    /// Moves the links in the text field into cards and starts loading what
    /// each one points to. False if there were no links.
    bool StageText()
    {
        var links = Detected;
        if (links.Count == 0) return false;
        foreach (var link in links.Where(l => staged.All(s => s.Link != l)).ToList())
        {
            var s = new StagedLink(link);
            staged.Add(s);
            Load(s);
        }
        editor.Text = "";
        C.LastNotice = null;
        Refresh();
        return true;
    }

    async void Load(StagedLink s)
    {
        try { s.Preview = await Task.Run(() => LinkPreviewer.Fetch(s.Link)); } catch (Exception e) { s.Error = e.Message; }
        s.Loading = false;
        Refresh();
    }

    void Submit()
    {
        C.LastNotice = null;
        var links = Pending;
        if (links.Count == 0 || !C.Ready || staged.Any(s => s.Error != null)) return;
        var previews = new Dictionary<string, LinkPreview>();
        foreach (var s in staged) if (s.Preview is { } p) previews[s.Link.Canonical] = p;
        if (C.Add(links, previews) > 0) { editor.Text = ""; staged.Clear(); }
        Refresh();
    }

    async void PasteFromClipboard()
    {
        var s = await Shell.Pasted();
        if (s.Length == 0) return;
        editor.Text = s;
        StageText();
    }

    async void CheckClipboard()
    {
        var s = await Shell.Pasted();
        bool has = s.Length is > 0 and < 100_000 && LinkDetector.Detect(s).Count > 0;
        if (has == clipboardHasLink) return;
        clipboardHasLink = has;
        Refresh();
    }

    FrameworkElement Card(StagedLink s)
    {
        var text = W.Col(1);
        if (s.Preview is { } p) { text.Children.Add(W.Text(p.Title, 13, medium: true)); text.Children.Add(W.Text(Text.Dots(p.Subtitle, p.Detail), 12, Theme.Secondary)); }
        else if (s.Error is { } e) { text.Children.Add(W.Text(s.Link.Url, 12)); text.Children.Add(W.Text(e, 12, Theme.Red)); }
        else { text.Children.Add(W.Text($"{s.Link.Source.Label()} {s.Link.Kind}", 13, medium: true)); text.Children.Add(W.Text("Loading…", 12, Theme.Secondary)); }
        text.VerticalAlignment = VerticalAlignment.Center;
        FrameworkElement state = s.Loading ? W.Spinner() : s.Error != null ? W.Icon(G.Warning, 14, Theme.Red) : W.Icon(G.Check, 14, Theme.Green);
        var box = new Grid { Width = 18, Children = { state } };
        return new Border
        {
            CornerRadius = new CornerRadius(10), Padding = new Thickness(8), Background = Theme.Card,
            Child = W.Grid_("auto,*,auto,auto,auto", colGap: 10, kids: [W.Art(s.Preview?.ArtworkURL, 36), text.At(1), W.Pill(s.Link.Source.Label(), G.Of(s.Link.Source), Theme.Tint(s.Link.Source)).At(2), box.At(3),
                W.IconButton(G.X, "Remove this link", () => { staged.Remove(s); Refresh(); }, 11, Theme.Secondary).At(4)]),
        };
    }

    public override void Refresh()
    {
        noticeBar.Show(C.QueueNotice != null);
        notice.Text = C.QueueNotice ?? "";
        var pending = Pending;
        var detected = Detected;
        editor.PlaceholderText = staged.Count == 0 ? "Paste or drop Spotify, SoundCloud, or Apple Music links" : "Add another link";
        paste.Show(clipboardHasLink && editor.Text.Length == 0 && staged.Count == 0);
        pasteLink.Show(clipboardHasLink);
        add.Content = pending.Count > 1 ? $"Add {pending.Count} to Queue" : "Add to Queue";
        add.IsEnabled = pending.Count > 0 && C.Ready && staged.All(s => s.Error == null);
        var h = C.LastNotice is { } n && pending.Count == 0 ? n : detected.Count > 0 ? $"Press Enter to check {(detected.Count == 1 ? "this link" : "these links")}" : "";
        hint.Text = h;
        hint.Show(h.Length > 0);
        var sig = string.Join('|', staged.Select(s => $"{s.Id}{s.Loading}"));
        if (sig != cardSig)
        {
            cardSig = sig;
            cards.Children.Clear();
            foreach (var s in staged) cards.Children.Add(Card(s));
            cardScroll.Show(staged.Count > 0);
        }

        int done = C.CompletedItems.Count;
        completedRow.Show(done > 0);
        completed.Text = $"{done} completed";
        var rows = new List<Row>();
        foreach (var b in C.Batches)
        {
            var visible = C.VisibleItems(b);
            if (visible.Count == 0) continue;
            var members = C.ItemsIn(b);
            var key = $"b{b.Id}";
            bool open = !folded.Contains(key);
            int N(params Stage[] s) => members.Count(m => s.Contains(m.Stage));
            var bsig = $"{N(Stage.ready)}|{N(Stage.alreadyInLibrary)}|{N(Stage.needsAttention, Stage.needsDecision)}|{members.Count(m => m.Stage.IsActive())}|{N(Stage.cancelled)}|{b.XmlWritten}|{b.PlaylistName}|{b.Notes.Count}|{open}";
            rows.Add(new(key, bsig, () => BatchHeader(b, members, open)) { Heading = true, Click = () => Fold(key), Padding = new Thickness(16, 6, 16, 6) });
            if (open) rows.AddRange(visible.Select(ItemRow));
        }
        var singles = C.Items.Where(i => i.BatchID == null && i.Stage != Stage.needsAttention).ToList();
        if (singles.Count > 0 && rows.Count > 0)
        {
            bool open = !folded.Contains("h:Tracks");
            int attention = singles.Count(i => i.Stage == Stage.needsDecision);
            rows.Add(new("h:Tracks", $"{open}|{attention}|{singles.Count}", () => TracksHeader(singles.Count, attention, open)) { Heading = true, Click = () => Fold("h:Tracks"), Padding = new Thickness(16, 8, 16, 4) });
            if (open) rows.AddRange(singles.Select(ItemRow));
        }
        else rows.AddRange(singles.Select(ItemRow));
        empty.Show(rows.Count == 0);
        list.Show(rows.Count > 0);
        list.Update(rows);

        var item = selected == null ? null : C.Items.FirstOrDefault(i => i.Id.ToString() == selected);
        if (item == null) selected = null;
        inspector.Show(item != null);
        inspect.Update(item);
    }

    void Fold(string key)
    {
        if (!folded.Remove(key)) folded.Add(key);
        Refresh();
    }

    /// The small arrow that folds a group: down when open, right when folded.
    static FontIcon Arrow(bool open) => W.Icon(open ? "\ue70d" : "\ue76c", 10, Theme.Secondary);

    static FrameworkElement TracksHeader(int count, int attention, bool open) =>
        W.Grid_("auto,auto,auto,*", colGap: 8, kids: [Arrow(open), W.Text("Tracks", 13, Theme.Secondary, bold: true).At(1), W.Text($"{count}", 12, Theme.Tertiary, digits: true).At(2),
            (attention > 0 ? W.Pill($"{attention} need{(attention == 1 ? "s" : "")} attention", null, Theme.Orange) : null)?.With(p => p.HorizontalAlignment = HorizontalAlignment.Left).At(3)]);

    static Row ItemRow(QueueItem i) => new(i.Id.ToString(), QueueRow.Sig(i), () => new QueueRow(i)) { Refresh = v => ((QueueRow)v).Update(), Menu = () => Menu(i), Padding = new Thickness(16, 6, 16, 6) };

    internal static MenuFlyout Menu(QueueItem i)
    {
        var m = new MenuFlyout();
        if (i.Stage.IsActive() || i.Stage == Stage.queued)
        {
            m.Items.Add(i.Paused ? W.Item("Resume", () => C.Resume(i)) : W.Item("Pause", () => C.Pause(i)));
            m.Items.Add(W.Item("Cancel", () => C.Cancel(i)));
        }
        if (i.Stage is Stage.needsAttention or Stage.cancelled) m.Items.Add(W.Item("Retry", () => C.Retry(i, true)));
        if ((i.FinalPath ?? i.ExistingFile?.Path) is { } p) m.Items.Add(W.Item("Reveal in Explorer", () => Shell.Reveal(p)));
        m.Items.Add(W.Item("Copy Diagnostics", () => Shell.Copy(i.Diagnostics)));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(W.Item("Remove from Queue", () => C.Remove(i)));
        return m;
    }

    static FrameworkElement BatchHeader(Batch b, List<QueueItem> members, bool open)
    {
        int done = members.Count(m => m.Stage == Stage.ready), already = members.Count(m => m.Stage == Stage.alreadyInLibrary);
        int attention = members.Count(m => m.Stage is Stage.needsAttention or Stage.needsDecision), working = members.Count(m => m.Stage.IsActive());
        int finished = done + already + attention + members.Count(m => m.Stage == Stage.cancelled);
        var name = W.Text(b.Title, 13, bold: true).Help(b.Title);
        var top = W.Grid_("auto,auto,auto,*,auto", colGap: 8, kids: [Arrow(open), W.Icon(b.Link.Kind == LinkKind.album ? G.Stack : G.List, 14, Theme.Tint(b.Link.Source)).At(1), name.At(2),
            W.Text($"{b.Link.Source.Label()} {b.Link.Kind} · {members.Count} tracks", 12, Theme.Secondary).At(3), (b.XmlWritten ? W.Pill("In rekordbox Inbox", G.Check, Theme.Green) : null)?.At(4)]);
        var pills = W.Row(6, done > 0 ? W.Pill($"{done} downloaded", null, Theme.Green) : null, already > 0 ? W.Pill($"{already} already in library") : null,
            working > 0 ? W.Pill($"{working} in progress", null, Theme.Accent) : null, attention > 0 ? W.Pill($"{attention} need{(attention == 1 ? "s" : "")} attention", null, Theme.Orange) : null);
        var col = W.Col(6, top, W.Grid_("*,auto", kids: [pills, W.Text($"{finished} of {members.Count}", 11, Theme.Secondary, digits: true).At(1)]));
        foreach (var n in b.Notes) col.Children.Add(W.Grid_("auto,*", colGap: 4, kids: [W.Icon(G.Warning, 11, Theme.Orange), W.Wrap(n, 11, Theme.Orange).At(1)]));
        col.Children.Add(W.Bar(finished, members.Count, attention > 0));
        return col;
    }
}

/// One track. The artwork stays put while the rest updates.
sealed class QueueRow : Grid
{
    readonly QueueItem item;
    readonly Border art = new(), stage = new();
    readonly StackPanel text = W.Col(2), pills = W.Row(6);
    string? artURL = "-", textSig, pillSig, stageSig;
    ProgressBar? bar;
    // Engines report little until audio actually flows, so the bar creeps up on its own at first
    // (about a fifth in half a minute, never past 30%) and real progress takes over once it's ahead.
    DispatcherQueueTimer? creep;
    DateTime barStart;
    double shown;

    internal static string Sig(QueueItem i) => $"{i.Stage}|{i.Progress:0.000}|{i.Message}|{i.Title}|{i.Subtitle}|{i.ArtworkURL}|{i.Paused}|{i.KeptDespiteCheck}|{i.Probe?.Badge}|{i.Flags.Count}|{i.Decision?.GetType().Name}";

    public QueueRow(QueueItem item)
    {
        this.item = item;
        ColumnSpacing = 12;
        // Fixed columns, so pills and stages line up from row to row.
        foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), new GridLength(200), new GridLength(150) }) ColumnDefinitions.Add(new() { Width = w });
        text.VerticalAlignment = pills.VerticalAlignment = stage.VerticalAlignment = VerticalAlignment.Center;
        stage.HorizontalAlignment = pills.HorizontalAlignment = HorizontalAlignment.Left;
        foreach (var k in new FrameworkElement[] { art, text.At(1), pills.At(2), stage.At(3) }) Children.Add(k);
        Update();
    }

    public void Update()
    {
        var i = item;
        if (artURL != i.ArtworkURL) { artURL = i.ArtworkURL; art.Child = W.Art(artURL, 42); }
        var sig = $"{i.Title}|{i.Subtitle}|{i.Message}|{i.Stage == Stage.ready}|{string.Join('·', i.Flags)}";
        if (sig != textSig)
        {
            textSig = sig;
            text.Children.Clear();
            text.Children.Add(W.Text(i.Title, 13, medium: true).Help(i.Title));
            var line = i.Message is { } m && i.Stage != Stage.ready ? $"{i.Subtitle} · {m}" : i.Subtitle;
            text.Children.Add(W.Text(line, 12, Theme.Secondary).Help(line));
            if (i.Flags.Count > 0) text.Children.Add(W.Row(4, W.Icon(G.Warning, 11, Theme.Orange), W.Text(Text.Dots([.. i.Flags]), 11, Theme.Orange)));
        }
        sig = i.Probe?.Badge ?? "";
        if (sig != pillSig)
        {
            pillSig = sig;
            pills.Children.Clear();
            pills.Children.Add(W.Pill(i.Link.Source.Label(), G.Of(i.Link.Source), Theme.Tint(i.Link.Source)));
            if (i.Probe is { } p) pills.Children.Add(W.Pill(p.Badge, p.IsLossless ? G.Wave : null, (p.Kbps ?? 999) < 120 && !p.IsLossless ? Theme.Orange : Theme.Secondary, p.Badge));
        }
        bool progress = i.Stage == Stage.downloading || i.Stage == Stage.resolving && i.Progress != null;
        sig = $"{i.Stage}|{i.Paused}|{i.KeptDespiteCheck}|{progress}|{i.Decision?.GetType().Name}";
        if (sig != stageSig)
        {
            stageSig = sig;
            bar = null;
            if (i.Stage == Stage.needsDecision) stage.Child = Decision(i);
            else if (progress)
            {
                var b = W.Bar(i.Progress ?? 0, 1, width: 110);
                bar = (ProgressBar)b.Children[0];
                barStart = DateTime.UtcNow;
                shown = 0;
                stage.Child = W.Col(3, Label(i), b);
            }
            else stage.Child = Label(i);
        }
        ShowProgress();
    }

    void ShowProgress()
    {
        if (bar == null) { creep?.Stop(); return; }
        double v = item.Progress ?? 0;
        if (item.Stage == Stage.downloading && !item.Paused)
        {
            v = Math.Max(v, 0.3 * (1 - Math.Exp(-(DateTime.UtcNow - barStart).TotalSeconds / 25)));
            if (creep == null)
            {
                creep = DispatcherQueue.CreateTimer();
                creep.Interval = TimeSpan.FromMilliseconds(250);
                creep.Tick += (_, _) => ShowProgress();
                Unloaded += (_, _) => creep?.Stop();
                Loaded += (_, _) => ShowProgress();
            }
            if (!creep.IsRunning) creep.Start();
        }
        else creep?.Stop();
        shown = Math.Max(shown, v);
        bar.Value = shown;
    }

    static StackPanel Label(QueueItem i)
    {
        bool kept = i.Stage == Stage.ready && i.KeptDespiteCheck;
        var glyph = kept ? G.Warning : i.Paused ? G.Pause : i.Stage switch
        {
            Stage.ready or Stage.alreadyInLibrary => G.Check, Stage.needsAttention => G.Warning, Stage.cancelled => G.X, Stage.queued => G.Clock, _ => G.Dots,
        };
        return W.Row(6, i.Stage.IsActive() && !i.Paused ? W.Spinner(12) : null,
            W.Pill(i.Paused ? "Paused" : i.Stage.Label(), glyph, i.Paused ? Theme.Secondary : kept ? Theme.Orange : Theme.Tint(i.Stage), kept ? $"Kept despite a check: {string.Join("; ", i.Flags)}" : null));
    }

    internal static FrameworkElement Decision(QueueItem i)
    {
        var c = App.Window.Controller;
        return i.Decision switch
        {
            PendingDecision.DifferentLength => W.Row(6, W.Button("Skip", () => c.SkipAsDuplicate(i), small: true), W.Button("Download", () => c.DownloadAnyway(i), true, true)),
            PendingDecision.Verification => W.Row(6, W.Button("Discard", () => c.DiscardStaged(i), small: true), W.Button("Keep", () => c.KeepStaged(i), true, true)),
            PendingDecision.BetterVersion => W.Row(6, W.Button("Keep Mine", () => c.KeepExisting(i), small: true), W.Button("Add Copy", () => c.AddBetterCopy(i), true, true))
                .Help("Adding a copy never replaces your file. If you swap it in rekordbox, the new file has a new path and won't carry your cues."),
            PendingDecision.PickCandidate p => W.Text($"{p.Candidates.Count} sources to pick from", 11, Theme.Secondary),
            _ => new Border(),
        };
    }
}

/// Details of the selected track. No logs: Copy Diagnostics has them.
sealed class Inspector : Grid
{
    readonly ScrollViewer scroll = new() { HorizontalScrollMode = ScrollMode.Disabled };
    readonly Action close;
    string sig = "";

    public Inspector(Action close) { this.close = close; Children.Add(scroll); }

    public void Update(QueueItem? i)
    {
        var s = i == null ? "" : $"{i.Id}|{i.Stage}|{i.Title}|{i.Subtitle}|{i.ArtworkURL}|{i.FailureStep}|{i.FinalPath}|{i.Decision?.GetHashCode()}|{(i.Stage == Stage.needsAttention ? i.Message : "")}|{i.SearchingSources}|{i.Candidates?.GetHashCode()}|{i.Running}";
        if (s == sig) return;
        sig = s;
        scroll.Content = i == null ? null : Build(i);
    }

    StackPanel Build(QueueItem i)
    {
        var text = W.Col(3, W.Text(i.Title, 13, bold: true, lines: 3), W.Text(i.Subtitle, 13, Theme.Secondary, lines: 2));
        if (i.Metadata?.Album is { } album) text.Children.Add(W.Text(album, 11, Theme.Secondary, lines: 2));
        var s = W.Col(12, W.Grid_("auto,*,auto", colGap: 12, kids: [W.Art(i.ArtworkURL, 72).With(a => a.VerticalAlignment = VerticalAlignment.Top), text.At(1),
            W.IconButton(G.X, "Close", close, 11, Theme.Secondary).With(b => b.VerticalAlignment = VerticalAlignment.Top).At(2)]));
        s.Margin = new Thickness(16);
        if (i.Decision is PendingDecision.DifferentLength d)
        {
            var box = W.Col(6, W.Text($"This link: {Text.Clock(i.Metadata?.Duration)}", 12));
            foreach (var f in d.Existing) box.Children.Add(W.Grid_("*,auto", colGap: 8, kids: [W.Text(Path.GetFileName(f.Path), 12).Help(f.Path), W.Text(Text.Clock(f.Duration), 12, Theme.Secondary, digits: true).At(1)]));
            box.Children.Add(QueueRow.Decision(i));
            s.Children.Add(W.Group("Already in your library", box));
        }
        if (i.Decision is PendingDecision.BetterVersion b)
            s.Children.Add(W.Group("Better version available", W.Col(6, W.Text($"New: {b.NewBadge}", 12), W.Text($"Yours: {Path.GetFileName(b.Existing.Path)}", 12),
                W.Grid_("auto,*", colGap: 6, kids: [W.Icon(G.Warning, 11, Theme.Orange).With(x => x.VerticalAlignment = VerticalAlignment.Top),
                    W.Wrap("Crate never replaces your file. If you add the copy and switch to it in rekordbox, it's a new file path, so its cues, loops, and analysis won't carry over.", 11, Theme.Orange).At(1)]),
                QueueRow.Decision(i))));
        if (Flagged(i)) s.Children.Add(Recovery_(i));
        var buttons = W.Row(8, W.Button("Copy Diagnostics", () => Shell.Copy(i.Diagnostics)));
        if ((i.FinalPath ?? i.ExistingFile?.Path) is { } p) buttons.Children.Add(W.Button("Reveal in Explorer", () => Shell.Reveal(p)));
        s.Children.Add(buttons);
        return s;
    }

    /// Needs attention, or held because a check failed: other sources can be tried.
    internal static bool Flagged(QueueItem i) => i.Stage == Stage.needsAttention || i.Decision is PendingDecision.Verification;

    internal static void SearchOn(string address, QueueItem i)
    {
        var q = $"{i.Metadata?.DisplayArtist} {i.Metadata?.TaggedTitle}".Trim();
        Shell.OpenUrl(address + Uri.EscapeDataString(q.Length == 0 ? i.Link.Url : q));
    }
    internal const string Bandcamp = "https://bandcamp.com/search?q=", Beatport = "https://www.beatport.com/search?q=";

    static StackPanel Recovery_(QueueItem i)
    {
        var c = App.Window.Controller;
        var box = W.Col(8);
        if (i.FailureStep is { } step && i.Stage == Stage.needsAttention) box.Children.Add(W.Text($"Reached step {step} of 6 in failure handling", 11, Theme.Secondary));
        // YouTube and SoundCloud are searched here; Bandcamp and Beatport open in your browser.
        var search = W.Labeled(G.Search, "YouTube and SoundCloud", () => _ = c.FindSources(i), help: "Search YouTube and SoundCloud for this track and list what's found here");
        search.IsEnabled = i.Metadata != null && !i.SearchingSources && !i.Running;
        box.Children.Add(W.Row(6, search, W.Button("Bandcamp", () => SearchOn(Bandcamp, i), help: "Search Bandcamp in your browser"),
            W.Button("Beatport", () => SearchOn(Beatport, i), help: "Search Beatport in your browser")).With(r => r.Margin = new Thickness(0, 0, 0, 2)));
        if (i.SearchingSources) box.Children.Add(W.Row(6, W.Spinner(12), W.Text("Searching YouTube and SoundCloud…", 12, Theme.Secondary)));
        var found = i.Candidates ?? (i.Decision as PendingDecision.PickCandidate)?.Candidates;
        if (found is { Count: > 0 })
        {
            foreach (var x in found)
                box.Children.Add(W.Grid_("*,auto,auto", colGap: 6, kids: [W.Col(1, W.Text(x.Title).Help(x.Title), W.Text(Text.Dots(x.Origin, x.Channel, x.Duration is { } t ? Text.Clock(t) : null), 11, Theme.Secondary)),
                    W.Button("Open", () => Shell.OpenUrl(x.Url), small: true).At(1), W.Button("Use", () => c.UseSource(x.Url, i), true, true).With(u => u.IsEnabled = !i.Running).At(2)]));
            if (i.Metadata?.Duration is { } d) box.Children.Add(W.Wrap($"The original is {Text.Clock(d)}. The artist's own uploads come first, then the closest length.", 11, Theme.Secondary));
        }
        else if (found != null && !i.SearchingSources) box.Children.Add(W.Text("Nothing found on YouTube or SoundCloud.", 12, Theme.Secondary));
        var field = new TextBox { PlaceholderText = "Paste any link to use instead", FontSize = 13 };
        var use = W.Button("Use Link", Use);
        use.IsEnabled = false;
        void Use() { if (field.Text.Length > 0) c.UseSource(field.Text, i); }
        field.TextChanged += (_, _) => use.IsEnabled = field.Text.Length > 0 && !i.Running;
        field.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; Use(); } };
        box.Children.Add(W.Grid_("*,auto", colGap: 8, kids: [field, use.At(1)]));
        if (i.Stage == Stage.needsAttention)
            box.Children.Add(W.Button("Resolve", () => c.Resolve(i), help: "You've dealt with this track yourself: take it off the list").With(r => r.HorizontalAlignment = HorizontalAlignment.Left));
        return W.Group("Search other sources", box);
    }
}

sealed class AttentionScreen : Screen
{
    readonly RowList list = new(true);
    readonly StackPanel empty = W.TopMessage("All clear", G.Check, "Tracks Crate couldn't finish show up here.");
    readonly SidePanel inspector;
    readonly Inspector inspect;
    readonly StackPanel actions;
    readonly Button update, copy;
    readonly TextBlock updateText = W.Text("Update Engines");
    string? selected;

    public AttentionScreen()
    {
        ColumnDefinitions.Add(new());
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Children.Add(list);
        Children.Add(empty);
        inspect = new Inspector(() => { selected = null; list.Select(null); Refresh(); });
        inspector = new SidePanel(inspect);
        Children.Add(inspector.At(1));
        list.Selected += k => { selected = k; Refresh(); };
        update = W.Button(W.Row(6, W.Icon(G.Sync), updateText), () => _ = C.UpdateEngines(), help: "Upgrade spotDL, scdl and yt-dlp in Crate's environment");
        copy = W.Labeled(G.Copy, "Copy as Text", () => Shell.Copy(string.Join("\n\n", C.AttentionItems.Select(i => $"{i.Subtitle} – {i.Title}\n  {i.Link.Url}\n  {i.Message ?? ""}"))), help: "Copy this list as plain text");
        actions = W.Row(6, update, copy);
    }

    public override string Title => "Needs attention";
    public override UIElement? Actions => actions;

    public override void Refresh()
    {
        var items = C.AttentionItems;
        updateText.Text = C.UpdatingEngines ? "Updating…" : "Update Engines";
        update.IsEnabled = !C.UpdatingEngines;
        copy.IsEnabled = items.Count > 0;
        empty.Show(items.Count == 0);
        list.Show(items.Count > 0);
        list.Update(items.Select(i => new Row(i.Id.ToString(), $"{i.Title}|{i.Subtitle}|{i.Message}|{i.FailureStep}|{i.Decision?.GetHashCode()}|{i.SearchingSources}|{i.Candidates?.Count}", () =>
        {
            var text = W.Col(2, W.Text(i.Title, 13, bold: true), W.Text(i.Subtitle, 13, Theme.Secondary), W.Text(i.Message, 11, Theme.Secondary, lines: 2));
            if (i.FailureStep is { } n) text.Children.Add(W.Text($"Step {n} of 6", 11, Theme.Tertiary));
            int sources = (i.Candidates ?? (i.Decision as PendingDecision.PickCandidate)?.Candidates)?.Count ?? 0;
            FrameworkElement? pill = i.SearchingSources ? W.Row(6, W.Spinner(12), W.Text("Searching…", 12, Theme.Secondary)) : sources > 0 ? W.Pill($"{sources} sources", G.List, Theme.Accent) : null;
            return W.Grid_("auto,*,auto,auto,auto", colGap: 12, kids: [W.Art(i.Metadata?.ArtworkURL, 44), text.At(1), pill?.At(2),
                W.Button("Resolve", () => C.Resolve(i), small: true, help: "You've dealt with this track yourself: take it off the list").At(3), W.MoreButton(() => W.Menu(
                W.Item("Retry", () => C.Retry(i, true)), W.Item("Search YouTube and SoundCloud", () => _ = C.FindSources(i)), new MenuFlyoutSeparator(),
                W.Item("Search Bandcamp", () => Inspector.SearchOn(Inspector.Bandcamp, i)), W.Item("Search Beatport", () => Inspector.SearchOn(Inspector.Beatport, i)))).At(4)]);
        }) { Menu = () => QueueScreen.Menu(i), Padding = new Thickness(16, 6, 16, 6) }).ToList());
        var item = selected == null ? null : C.Items.FirstOrDefault(i => i.Id.ToString() == selected);
        if (item == null) selected = null;
        inspector.Show(item != null);
        inspect.Update(item);
    }
}
