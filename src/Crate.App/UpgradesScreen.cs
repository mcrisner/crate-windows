namespace CrateUI;

sealed class UpgradesScreen : Screen
{
    enum Filter { All, Waiting, Replaced, Skipped }

    readonly TextBlock head = W.Text("", 13, bold: true, digits: true), sub = W.Text("", 12, Theme.Secondary);
    readonly ProgressBar bar = new() { Foreground = Theme.Accent };
    readonly Border controls = new(), filterBar = new(), message = new();
    readonly Grid header = W.Grid_("*,auto", "auto,auto", 12, 10), filterRow;
    readonly Button clear;
    readonly RowList list = new();
    readonly StackPanel status;
    Filter filter;
    string controlSig = "", messageSig = "";
    bool setting;

    static UpgradeScanner S => C.Upgrades;

    public UpgradesScreen()
    {
        foreach (var r in new[] { "auto", "auto", "*" }) RowDefinitions.Add(new() { Height = r == "*" ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        status = W.Col(4, head, sub, bar);
        status.MinWidth = 240;
        status.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(status);
        header.Children.Add(controls.At(1));
        // Controls drop below the status when the window is narrow.
        header.SizeChanged += (_, e) => Wrap(e.NewSize.Width < 660);
        Children.Add(W.Panel(header));
        clear = W.Button("Clear", () => S.Clear(), help: "Remove replaced and skipped rows. Scan memory and ignored files are kept.");
        filterRow = W.Grid_("*,auto", kids: [filterBar, clear.At(1)]);
        filterRow.Margin = new Thickness(16, 0, 16, 4);
        Children.Add(filterRow.At(0, 1));
        Children.Add(list.At(0, 2));
        Children.Add(message.At(0, 2));
    }

    public override string Title => "Upgrades";

    void Wrap(bool narrow)
    {
        Grid.SetRow(controls, narrow ? 1 : 0);
        Grid.SetColumn(controls, narrow ? 0 : 1);
        header.RowSpacing = narrow ? 10 : 0;
    }

    static List<UpgradeCandidate> Listed => S.Candidates.Where(c => c.Status != UpgradeStatus.ignored).ToList();
    static int Pending => S.Candidates.Count(c => c.Status == UpgradeStatus.found);

    bool Includes(UpgradeCandidate c) => filter switch
    {
        Filter.Waiting => c.Status is UpgradeStatus.found or UpgradeStatus.replacing, Filter.Replaced => c.Status == UpgradeStatus.replaced, Filter.Skipped => c.Status == UpgradeStatus.failed, _ => true,
    };

    public override void Refresh()
    {
        var listed = Listed;
        int pending = Pending, replaced = listed.Count(c => c.Status == UpgradeStatus.replaced), failed = listed.Count(c => c.Status == UpgradeStatus.failed);
        var totals = Text.Dots($"{listed.Count} found", pending > 0 ? $"{pending} waiting" : null, replaced > 0 ? $"{replaced} replaced" : null, failed > 0 ? $"{failed} skipped" : null);
        var slowed = S.WaitingUntil is { } w ? $"SoundCloud asked Crate to slow down. Continues at {Text.Time(w)}." : null;
        if (S.ReplacingAll)
        {
            var (done, total) = S.ReplaceAllProgress;
            head.Text = $"Replacing {Math.Min(done + 1, total)} of {total}…";
            sub.Text = slowed ?? "";
            bar.Maximum = Math.Max(total, 1);
            bar.Value = done;
        }
        else if (S.Scanning)
        {
            head.Text = $"Scanned {S.Scanned} of {S.Total} · {totals}";
            sub.Text = slowed ?? S.Current ?? " ";
            bar.Maximum = Math.Max(S.Total, 1);
            bar.Value = S.Scanned;
        }
        else
        {
            head.Text = S.Notice ?? totals;
            sub.Text = S.LastScan is { } d ? $"Last scan {d.ToLocalTime():MMM d, yyyy} at {Text.Time(d.ToLocalTime())}" : "";
        }
        sub.Show(sub.Text.Length > 0);
        bar.Show(S.ReplacingAll || S.Scanning);

        var sig = $"{S.ReplacingAll}|{pending}|{S.AutoReplace}|{S.Scanning}|{S.CanResume}|{C.Ready}|{S.Starting}";
        if (sig != controlSig) { controlSig = sig; controls.Child = Controls(pending); }

        filterRow.Show(listed.Count > 0);
        clear.Show(S.Clearable.Count > 0);
        if (filterBar.Tag as string != filter.ToString())
        {
            filterBar.Tag = filter.ToString();
            filterBar.Child = W.FilterBar(Enum.GetValues<Filter>().Select(f => (f, f.ToString())), filter, f => { filter = f; Refresh(); });
        }
        var rows = listed.Where(Includes).ToList();
        list.Show(rows.Count > 0);
        message.Show(rows.Count == 0);
        sig = $"{listed.Count == 0}|{S.Scanning}";
        if (rows.Count == 0 && sig != messageSig)
        {
            messageSig = sig;
            message.Child = listed.Count == 0 ? W.TopMessage(S.Scanning ? "Scanning…" : "No upgrades listed", G.Up, "Crate looks for the same recording in higher quality.") : W.TopMessage("Nothing here", G.Filter);
        }
        list.Update(rows.Select(Line).ToList());
    }

    StackPanel Controls(int pending)
    {
        var s = W.Row(12);
        if (S.ReplacingAll) s.Children.Add(W.Button("Stop Replacing", () => S.StopReplaceAll()));
        else if (pending > 0) s.Children.Add(W.Button($"Replace All ({pending})", AskAll, accent: true, help: "Replace every waiting file, with the same checks as Replace"));
        var auto = new ToggleSwitch { IsOn = S.AutoReplace, OnContent = "", OffContent = "", MinWidth = 0, MinHeight = 0, VerticalAlignment = VerticalAlignment.Center }.Name("Auto-replace");
        auto.Toggled += async (_, _) =>
        {
            if (setting || auto.IsOn == S.AutoReplace) return;
            if (!auto.IsOn) { S.AutoReplace = false; return; }
            if (await Ask.Confirm("Replace files automatically while scanning?", "Each upgrade the scan finds is checked (same length and same audio fingerprint as yours). If it passes, it replaces your file right away, and your old file goes to the Recycle Bin. Every replacement is listed here and logged.\n\nrekordbox: when the file type changes (MP3 to M4A), cues, loops, beat grids and play history on that track won't carry over.", "Turn On Auto-replace")) S.AutoReplace = true;
            else { setting = true; auto.IsOn = false; setting = false; }
        };
        s.Children.Add(W.Row(6, W.Text("Auto-replace"), auto).Help("Replace each upgrade as soon as the scan finds it, with the same checks as Replace"));
        if (S.Scanning) s.Children.Add(W.Button("Stop Scan", () => S.Stop()));
        else
        {
            var scan = new SplitButton { Content = S.CanResume ? "Resume Scan" : "Scan Library", FontSize = 13, IsEnabled = C.Ready && !S.Starting, Flyout = W.Menu(W.Item("Rescan Everything", () => S.Start(true))), VerticalAlignment = VerticalAlignment.Center };
            scan.Click += (_, _) => S.Start();
            s.Children.Add(scan);
        }
        return s;
    }

    async void AskAll()
    {
        int n = Pending;
        if (await Ask.Confirm($"Replace {n} files?", "Each file is checked first (same length and same audio fingerprint as yours). Files that pass get your tags and artwork, and the old file goes to the Recycle Bin. Files that fail a check are left alone.\n\nrekordbox: when the file type changes (MP3 to M4A), it's a new file path, so cues, loops, beat grids and play history on those tracks won't carry over.", $"Replace {n} Files")) S.ReplaceAll();
    }

    static async void AskReplace(UpgradeCandidate c)
    {
        // Lengths or audio differ: a plain Replace would only fail again.
        if (c.WasMismatch) { await Redownload(c); return; }
        if (await Ask.Confirm("Replace this file?", $"Crate checks that the new audio is the same recording, keeps your tags and artwork, and moves {Path.GetFileName(c.Path)} to the Recycle Bin.\n\nrekordbox: if the file type changes (for example MP3 to M4A), it's a new file path, so cues, loops, beat grids and play history on the old file won't carry over. Re-import it and redo cues.", $"Replace with {c.Pick.Label}")) await S.Replace(c);
    }

    static string? Link(string s) => Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u!.Host.Length > 0 ? u.AbsoluteUri : null;

    /// Replace a file even though the new audio didn't match it.
    static async Task Redownload(UpgradeCandidate c)
    {
        var field = new TextBox { PlaceholderText = "Use another link instead (optional)", FontSize = 13 };
        var source = W.Text($"Source: {c.Pick.Label}");
        var listen = W.Button("Listen", () => { if (field.Text.Trim() is { Length: 0 }) Shell.OpenUrl(c.Pick.Url); else if (Link(field.Text.Trim()) is { } u) Shell.OpenUrl(u); });
        var d = new ContentDialog { Title = $"Redownload {c.Title}?", PrimaryButtonText = "Redownload and Replace", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
        d.PrimaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
        field.TextChanged += (_, _) =>
        {
            var t = field.Text.Trim();
            source.Text = $"Source: {(t.Length == 0 ? c.Pick.Label : "your link")}";
            listen.IsEnabled = d.IsPrimaryButtonEnabled = t.Length == 0 || Link(t) != null;
        };
        var body = W.Col(14, W.Grid_("auto,*", colGap: 6, kids: [W.Icon(G.Warning, 13, Theme.Orange).With(i => i.VerticalAlignment = VerticalAlignment.Top), W.Wrap(c.Message ?? "The new audio didn't pass the checks.", 13, Theme.Orange).At(1)]),
            W.Wrap($"This skips the length and fingerprint match, so you may get a different recording. Crate downloads and checks the new file first, copies your tags and artwork, then moves {Path.GetFileName(c.Path)} to the Recycle Bin."),
            W.Wrap("rekordbox: cues, loops, beat grids and play history may not carry over or line up.", 13, Theme.Secondary),
            W.Grid_("*,auto", colGap: 8, kids: [source, listen.At(1)]), field);
        body.Width = 432;
        d.Content = body;
        if (!await Ask.Show(d)) return;
        var pasted = field.Text.Trim();
        await S.Replace(c, true, pasted.Length == 0 ? null : Link(pasted));
    }

    static Row Line(UpgradeCandidate c) => new(c.Path, $"{c.Status}|{c.Message}|{c.Note}|{c.Pick}|{c.Current}", () =>
    {
        var text = W.Col(2, W.Text(c.Title, 13, medium: true).Help(c.NewFileName ?? c.Title), W.Text(c.DisplayArtist, 12, Theme.Secondary));
        if (c.Status != UpgradeStatus.replaced && c.Message is { } m) text.Children.Add(W.Text(m, 11, c.Status == UpgradeStatus.failed ? Theme.Red : Theme.Secondary, lines: 2).Help(m));
        if (c.Note is { } note) text.Children.Add(W.Text(note, 11, Theme.Orange, lines: 2).Help(note));
        text.VerticalAlignment = VerticalAlignment.Center;
        FrameworkElement end = c.Status switch
        {
            UpgradeStatus.found or UpgradeStatus.failed => W.Row(8, W.Button("Listen", () => Shell.OpenUrl(c.Pick.Url), small: true), W.Button("Replace…", () => AskReplace(c), true, true),
                W.MoreButton(() => W.Menu(W.Item("Reveal Current File", () => Shell.Reveal(c.Path)), c.Status == UpgradeStatus.failed ? W.Item("Redownload…", () => _ = Redownload(c)) : null, W.Item("Ignore", () => S.Ignore(c))))),
            UpgradeStatus.replacing => W.Spinner(),
            UpgradeStatus.replaced => W.Pill("Replaced", G.Check, Theme.Green, c.NewFileName),
            _ => new Border(),
        };
        return W.Grid_("*,auto,auto,auto,auto", colGap: 12, kids: [text, W.Pill(c.Current).At(1), W.Icon(G.Right, 12, Theme.Tertiary).At(2),
            W.Pill(c.Pick.Label.Replace("SoundCloud ", ""), G.Cloud, Theme.SoundCloud).At(3), end.At(4)]);
    })
    {
        Padding = new Thickness(16, 4, 16, 4),
        Menu = () => c.NewFilePath is { } p ? W.Menu(W.Item("Reveal New File", () => Shell.Reveal(p)), W.Item("Open Recycle Bin", Shell.OpenRecycleBin)) : W.Menu(W.Item("Reveal Current File", () => Shell.Reveal(c.Path))),
    };
}
