using System.Globalization;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Storage.Pickers;

namespace CrateUI;

sealed class SettingsScreen : Screen
{
    readonly TextBlock library = W.Text(AppSettings.LibraryFolder, 13, Theme.Secondary), cookies = W.Text("", 13, Theme.Secondary), status = W.Text("", 13, lines: 2);
    readonly Button clearCookies, check;

    public SettingsScreen()
    {
        clearCookies = W.Button("Clear", () => { AppSettings.CookiesFile = null; Cookies(); });
        check = W.Button("Check for Updates", () => _ = App.Window.Updates.Check());
        var best = W.Switch(AppSettings.PreferBestQuality, on => AppSettings.PreferBestQuality = on);

        var form = W.Col(20,
            Section("Library",
                Line("Library folder", W.Row(8, Short(library), W.Button("Choose…", ChooseLibrary))),
                Line("Duplicate length tolerance", Number(AppSettings.DurationTolerance, 1, 1, v => AppSettings.DurationTolerance = v, "seconds"))),
            Section("Downloads",
                Line(W.Row(4, W.Text("YouTube Music cookies"), CookieHelp()), W.Row(8, Short(cookies), clearCookies, W.Button("Choose…", ChooseCookies))),
                Line("Look for higher-quality sources", best, "Before using YouTube Music (AAC 128, or 256 with cookies), check the artist's own SoundCloud upload for AAC 160 or a downloadable original.")),
            Section("Updates", Line("Version", W.Text(App.Window.Updates.Version, 13, Theme.Secondary, digits: true, select: true)), Line(status, check)));
        form.MaxWidth = 600;
        form.Margin = new Thickness(16, 8, 16, 24);
        Children.Add(new ScrollViewer { Content = form, HorizontalScrollMode = ScrollMode.Disabled });
        Cookies();
    }

    public override string Title => "Settings";

    static TextBlock Short(TextBlock t) { t.MaxWidth = 240; return t; }

    /// What the cookies file is for, and how to make one.
    static Button CookieHelp()
    {
        Button? b = null;
        var body = W.Col(8, W.Text("YouTube Music cookies", 14, bold: true),
            W.Wrap("Without them, songs from Spotify and Apple Music links come from YouTube Music at AAC 128 kbps. With a YouTube Music Premium account's cookies, they come at AAC 256 kbps."),
            W.Text("How to get them", 13, bold: true).Pad(0, 4, 0, 0),
            W.Wrap("1. Sign in to music.youtube.com in your browser with your Premium account.\n2. Use a cookies.txt export extension to save the site's cookies in Netscape format.\n3. Choose that file here."),
            W.Wrap("Keep the file private: it can sign in to your account. If downloads drop back to 128 kbps, the cookies have expired, so export them again.", 13, Theme.Secondary));
        body.Width = 340;
        b = W.IconButton(G.Info, "What this is and how to get it", () => new Flyout { Content = body }.ShowAt(b), 14, Theme.Secondary);
        b.Padding = new Thickness(3);
        return b;
    }

    /// A titled card of rows, each the same height, divided by hairlines.
    static FrameworkElement Section(string title, params FrameworkElement[] lines)
    {
        var rows = new StackPanel();
        for (int i = 0; i < lines.Length; i++)
            rows.Children.Add(new Border { Child = lines[i], MinHeight = 48, Padding = new Thickness(0, 8, 0, 8), BorderBrush = Theme.Divider, BorderThickness = new Thickness(0, i == 0 ? 0 : 1, 0, 0) });
        return W.Group(title, rows, new Thickness(14, 0, 14, 0));
    }

    static FrameworkElement Line(string label, FrameworkElement control, string? note = null) => Line(W.Text(label), control, note);
    static FrameworkElement Line(FrameworkElement label, FrameworkElement control, string? note = null)
    {
        var text = W.Col(2, label);
        if (note != null) text.Children.Add(W.Wrap(note, 12, Theme.Secondary));
        text.VerticalAlignment = control.VerticalAlignment = VerticalAlignment.Center;
        control.HorizontalAlignment = HorizontalAlignment.Right;
        return W.Grid_("*,auto", colGap: 16, kids: [text, control.At(1)]).With(g => g.VerticalAlignment = VerticalAlignment.Center);
    }

    /// A whole-number box with its own up and down arrows beside it. The arrows step from what
    /// the box shows; typing works too and is kept when the box loses focus.
    static FrameworkElement Number(double value, double min, double step, Action<double> set, string? unit = null)
    {
        var box = new TextBox { Width = 56, MinWidth = 0, FontSize = 13, TextAlignment = TextAlignment.Right, InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } } };
        double current = Math.Max(min, value);
        void Show() => box.Text = current.ToString("0.##", CultureInfo.CurrentCulture);
        void Use(double v) { current = Math.Max(min, Math.Round(v / step) * step); Show(); set(current); }
        double Typed() => double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var v) && double.IsFinite(v) ? v : current;
        box.LostFocus += (_, _) => Use(Typed());
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { Use(Typed()); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Up) { Use(Typed() + step); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Down) { Use(Typed() - step); e.Handled = true; }
        };
        Show();
        RepeatButton Arrow(string glyph, string tip, double by)
        {
            var b = new RepeatButton
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 8 }, Width = 22, Height = 15, Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
                Delay = 400, Interval = 80, CornerRadius = new CornerRadius(3),
            };
            ToolTipService.SetToolTip(b, tip);
            AutomationProperties.SetName(b, tip);
            b.Click += (_, _) => Use(Typed() + by);
            return b;
        }
        var arrows = W.Col(2, Arrow("\ue96d", "Increase", step), Arrow("\ue96e", "Decrease", -step));
        arrows.VerticalAlignment = VerticalAlignment.Center;
        // The same right edge with or without a unit.
        return W.Grid_("auto,auto,64", colGap: 6, kids: [box, arrows.At(1), W.Text(unit ?? "", 13, Theme.Secondary).At(2).With(t => t.VerticalAlignment = VerticalAlignment.Center)]);
    }

    void Cookies()
    {
        var c = AppSettings.CookiesFile;
        cookies.Text = c == null ? "None (expect 128 kbps)" : AppSettings.ExistingCookies == null ? $"Not found: {c}" : Path.GetFileName(c);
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
            library.Help(f.Path);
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
        status.Text = u.Status ?? "Updates install when you close Crate.";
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
