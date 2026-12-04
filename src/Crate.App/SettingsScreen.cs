using Windows.Storage.Pickers;

namespace CrateUI;

sealed class SettingsScreen : Screen
{
    readonly TextBlock library = W.Text(AppSettings.LibraryFolder, 13, Theme.Secondary), cookies = W.Text("", 13, Theme.Secondary), saved = W.Text("Saved.", 11, Theme.Secondary), status = W.Text("", 11, Theme.Secondary, lines: 2);
    readonly Button clearCookies, check;

    public SettingsScreen()
    {
        clearCookies = W.Button("Clear", () => { AppSettings.CookiesFile = null; Cookies(); });
        check = W.Button("Check for updates", () => _ = App.Window.Updates.Check());
        saved.Show(false);
        var id = new TextBox { Text = Secrets.Get("spotify-client-id") ?? "", Width = 260, FontSize = 13 };
        var secret = new PasswordBox { Password = Secrets.Get("spotify-client-secret") ?? "", Width = 260, FontSize = 13 };
        var key = new PasswordBox { Password = Secrets.Get("odesli-api-key") ?? "", Width = 260, FontSize = 13 };
        key.PasswordChanged += (_, _) => Secrets.Set("odesli-api-key", key.Password);
        var best = new ToggleSwitch { IsOn = AppSettings.PreferBestQuality, OnContent = "", OffContent = "", MinWidth = 0 };
        best.Toggled += (_, _) => AppSettings.PreferBestQuality = best.IsOn;
        var opus = new ComboBox { FontSize = 13 };
        foreach (var f in Enum.GetValues<OpusFallback>()) opus.Items.Add(AppSettings.Label(f));
        opus.SelectedIndex = (int)AppSettings.OpusFallback;
        opus.SelectionChanged += (_, _) => AppSettings.OpusFallback = (OpusFallback)opus.SelectedIndex;

        var form = W.Col(18,
            Section("Library", null,
                Line("Library folder", W.Row(8, Short(library), W.Button("Choose…", ChooseLibrary))),
                Line("Duplicate length tolerance", Number(AppSettings.DurationTolerance, 0.5, 10, 0.5, v => AppSettings.DurationTolerance = v, "seconds"))),
            Section("Downloads", null,
                Line("YouTube Music cookies", W.Row(8, Short(cookies), W.Button("Choose…", ChooseCookies), clearCookies)),
                Line("Look for higher-quality sources", best, "Before using YouTube Music (AAC 128, or 256 with cookies), check the artist's own SoundCloud upload for AAC 160 or a downloadable original."),
                Line("Opus fallback format", opus),
                Line("Simultaneous downloads", Number(AppSettings.Concurrency, 1, 6, 1, v => AppSettings.Concurrency = (int)v)),
                Line("Pause between Upgrades scans", Number(AppSettings.ScanPause, 0.5, 10, 0.5, v => AppSettings.ScanPause = v, "seconds"))),
            Section("Spotify developer app", "Only used when spotDL's default mode can't read a link. Stored in Windows Credential Manager.",
                Line("Client ID", id), Line("Client secret", secret),
                Line("", W.Row(8, saved, W.Button("Save to Credential Manager", () =>
                {
                    Secrets.Set("spotify-client-id", id.Text.Trim());
                    Secrets.Set("spotify-client-secret", secret.Password.Trim());
                    saved.Show(true);
                })))),
            Section("Cross-platform lookup", "Optional. Finds the same track on other platforms when a match fails. Stored in Windows Credential Manager.", Line("song.link API key (optional)", key)),
            Section("Updates", null, Line($"Crate {App.Window.Updates.Version}", W.Row(8, status, check))));
        form.MaxWidth = 560;
        form.Margin = new Thickness(16, 12, 16, 24);
        Children.Add(new ScrollViewer { Content = form, HorizontalScrollMode = ScrollMode.Disabled });
        Cookies();
    }

    public override string Title => "Settings";

    static TextBlock Short(TextBlock t) { t.MaxWidth = 220; return t; }

    static FrameworkElement Section(string title, string? footer, params FrameworkElement[] lines)
    {
        var rows = new StackPanel();
        for (int i = 0; i < lines.Length; i++)
            rows.Children.Add(new Border { Child = lines[i], Padding = new Thickness(0, 7, 0, 7), BorderBrush = Theme.Divider, BorderThickness = new Thickness(0, i == 0 ? 0 : 1, 0, 0) });
        var s = W.Group(title, rows);
        if (footer != null) s.Children.Add(W.Wrap(footer, 11, Theme.Secondary));
        return s;
    }

    static FrameworkElement Line(string label, FrameworkElement control, string? note = null)
    {
        var text = W.Col(2, W.Text(label));
        if (note != null) text.Children.Add(W.Wrap(note, 11, Theme.Secondary));
        text.VerticalAlignment = control.VerticalAlignment = VerticalAlignment.Center;
        control.HorizontalAlignment = HorizontalAlignment.Right;
        return W.Grid_("*,auto", colGap: 12, kids: [text, control.At(1)]);
    }

    static FrameworkElement Number(double value, double min, double max, double step, Action<double> set, string? unit = null)
    {
        var n = new NumberBox { Value = value, Minimum = min, Maximum = max, SmallChange = step, LargeChange = step, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 130, FontSize = 13 };
        n.ValueChanged += (_, e) => { if (double.IsNaN(e.NewValue)) n.Value = e.OldValue; else set(e.NewValue); };
        return unit == null ? n : W.Row(8, n, W.Text(unit, 12, Theme.Secondary));
    }

    void Cookies()
    {
        var c = AppSettings.CookiesFile;
        cookies.Text = c == null ? "None (expect 128 kbps)" : AppSettings.ExistingCookies == null ? $"Not found: {c}" : c;
        cookies.Help(c);
        clearCookies.Show(c != null);
    }

    static T Own<T>(T picker) { WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.Window)); return picker; }

    async void ChooseLibrary()
    {
        try
        {
            var p = Own(new FolderPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary });
            p.FileTypeFilter.Add("*");
            if (await p.PickSingleFolderAsync() is not { } f || string.IsNullOrEmpty(f.Path)) return;
            AppSettings.LibraryFolder = f.Path;
            library.Text = f.Path;
            await C.LibraryFolderChanged();
        }
        catch { Shell.Beep(); }
    }

    async void ChooseCookies()
    {
        try
        {
            var p = Own(new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads });
            p.FileTypeFilter.Add(".txt");
            p.FileTypeFilter.Add("*");
            if (await p.PickSingleFileAsync() is not { } f) return;
            AppSettings.CookiesFile = f.Path;
            Cookies();
        }
        catch { Shell.Beep(); }
    }

    public override void Refresh()
    {
        var u = App.Window.Updates;
        status.Text = u.Status ?? "";
        check.IsEnabled = !u.Checking && !u.Ready;
    }
}

/// How Crate's playlists get into rekordbox.
static class RekordboxGuide
{
    static FrameworkElement Step(int n, string text)
    {
        var t = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap };
        // **bold** parts.
        var parts = text.Split("**");
        for (int i = 0; i < parts.Length; i++) t.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = parts[i], FontWeight = i % 2 == 1 ? FontWeights.SemiBold : FontWeights.Normal });
        var dot = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = Theme.AccentSoft, VerticalAlignment = VerticalAlignment.Top, Child = W.Text(n.ToString(), 11, bold: true).With(x => x.HorizontalAlignment = HorizontalAlignment.Center) };
        return W.Grid_("auto,*", colGap: 10, kids: [dot, t.At(1)]);
    }

    public static Task Show()
    {
        var xml = Paths.RekordboxXml;
        var path = W.Wrap(xml, 12);
        path.FontFamily = new FontFamily("Consolas");
        path.IsTextSelectionEnabled = true;
        var reveal = W.Button("Reveal in Explorer", () => Shell.Reveal(xml));
        reveal.IsEnabled = File.Exists(xml);
        var body = W.Col(18,
            W.Group("One-time setup", W.Col(8, Step(1, "Open rekordbox › Preferences › View › Layout, and turn on **rekordbox xml** in the tree view list."),
                Step(2, "Open Preferences › Advanced › Database. Under **rekordbox xml**, click Browse next to **Imported Library** and choose the file below."),
                W.Grid_("*,auto", colGap: 8, kids: [path, reveal.At(1)]).Pad(28, 0, 0, 0))),
            W.Group("After each album or playlist", W.Col(8, Step(1, "In rekordbox's tree view, click the refresh button on the **rekordbox xml** node."),
                Step(2, "Open **Inbox**, right-click the playlist, and choose **Import Playlist**."))),
            W.Group("Single tracks", W.Wrap("Import the library folder in rekordbox (drag it onto Collection, or File › Import › Import Folder); rekordbox only adds files it doesn't already have.")),
            W.Button("Reveal Library Folder", Shell.OpenLibrary));
        body.Width = 552;
        var d = new ContentDialog { Title = "Bring Crate playlists into rekordbox", Content = new ScrollViewer { Content = body }, CloseButtonText = "Done", DefaultButton = ContentDialogButton.Close };
        d.Resources["ContentDialogMaxWidth"] = 620d;
        return Ask.Show(d);
    }
}
