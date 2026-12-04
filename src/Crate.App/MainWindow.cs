using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media.Animation;

namespace CrateUI;

/// The frame: title bar, sidebar, and the screen on the right.
public sealed class MainWindow : Window
{
    internal QueueController Controller { get; } = new();
    internal Updates Updates { get; } = new();

    readonly Grid root = W.Grid_(rows: "40,auto,*"), titleBar = new() { Background = Theme.Clear }, header = W.Grid_("*,auto,*", colGap: 12), body = W.Grid_(rows: "auto,*");
    readonly Border updateBar = new(), center = new(), actions = new(), host = new();
    readonly Button back;
    readonly TextBlock title = W.Text("", 17, bold: true), folderName = W.Text("", 12, medium: true), folderStatus = W.Text("", 11, Theme.Secondary, lines: 2);
    readonly NavigationView nav = new()
    {
        PaneDisplayMode = NavigationViewPaneDisplayMode.Left, IsPaneToggleButtonVisible = false, IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, IsPaneOpen = true,
        OpenPaneLength = 200, IsSettingsVisible = true, IsTitleBarAutoPaddingEnabled = false, AlwaysShowHeader = false,
    };
    readonly Dictionary<string, Screen> screens = [];
    readonly Dictionary<string, NavigationViewItem> items = [];
    readonly MenuFlyoutItem clearHistory;
    readonly DispatcherQueueTimer refresh;
    string current = "";
    UIElement? shownCenter, shownActions;

    static readonly (string Key, string Title, string Glyph)[] pages =
        [("search", "Search", G.Search), ("queue", "Queue", G.Download), ("attention", "Needs attention", G.Warning), ("upgrades", "Upgrades", G.Up), ("history", "History", G.History)];

    public MainWindow()
    {
        Title = "Crate";
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        AppWindow.Resize(new(1080, 720));
        try { AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Crate.ico")); } catch { }

        // Title bar: the menu takes clicks, the rest drags the window.
        clearHistory = W.Item("Clear History…", AskClearHistory);
        var file = new MenuBarItem { Title = "File" };
        file.Items.Add(clearHistory);
        var menu = new MenuBar { Height = 32, VerticalAlignment = VerticalAlignment.Center };
        menu.Items.Add(file);
        titleBar.Children.Add(W.Text("Crate", 12).Pad(8, 0, 0, 0));
        var icon = new Image { Width = 16, Height = 16, Margin = new Thickness(14, 0, 0, 0), Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "Crate.ico"))) };
        root.Children.Add(W.Grid_("auto,auto,*", kids: [icon, menu.At(1), titleBar.At(2)]));
        SetTitleBar(titleBar);
        root.Children.Add(updateBar.At(0, 1));

        foreach (var (key, name, glyph) in pages)
        {
            var i = new NavigationViewItem { Content = name, Icon = W.Icon(glyph), Tag = key };
            items[key] = i;
            nav.MenuItems.Add(i);
        }
        nav.PaneFooter = Footer();
        nav.SelectionChanged += (_, e) => Go(e.IsSettingsSelected ? "settings" : (e.SelectedItem as NavigationViewItem)?.Tag as string ?? "search");

        back = W.IconButton(G.Back, "Back", () => Current?.Back?.Invoke());
        header.Margin = new Thickness(16, 10, 16, 0);
        header.MinHeight = 36;
        header.Children.Add(W.Row(6, back, title));
        center.HorizontalAlignment = HorizontalAlignment.Center;
        header.Children.Add(center.At(1));
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        header.Children.Add(actions.At(2));
        body.Children.Add(header);
        body.Children.Add(host.At(0, 1));
        nav.Content = body;
        root.Children.Add(nav.At(0, 2));
        Content = root;

        refresh = DispatcherQueue.CreateTimer();
        refresh.Interval = TimeSpan.FromMilliseconds(120);
        refresh.IsRepeating = false;
        refresh.Tick += (_, _) => Refresh();
        Controller.Changed += Schedule;
        Controller.Upgrades.Changed += Schedule;
        Updates.Changed += Schedule;
        Controller.HistoryChanged += () => { if (current != "history" && screens.TryGetValue("history", out var h)) h.Refresh(); };
        Controller.OnBatchFinished = Notifier.BatchFinished;

        root.ActualThemeChanged += (_, _) => ApplyTheme();
        root.Loaded += async (_, _) =>
        {
            ApplyTheme();
            MinSize();
            Keys();
            nav.SelectedItem = items["search"];
            Notifier.Register();
            _ = Updates.Start(Controller);
            await Controller.Bootstrap();
            if (Controller.MissingTools.Count > 0)
                await Ask.Show(new ContentDialog { Title = "Crate is missing files", Content = W.Wrap($"Not found: {string.Join(", ", Controller.MissingTools)}.\n\nReinstall Crate to fix this. If it happens again, your antivirus may be removing them."), CloseButtonText = "OK" });
        };
        Closed += (_, _) =>
        {
            Controller.Shutdown();
            Updates.ApplyOnExit();
        };
    }

    Screen? Current => screens.GetValueOrDefault(current);

    UIElement Footer()
    {
        var b = new Button
        {
            Content = W.Grid_("auto,*", colGap: 8, kids: [W.Icon(G.Folder, 14, Theme.Secondary).With(i => i.VerticalAlignment = VerticalAlignment.Top), W.Col(2, folderName, folderStatus).At(1)]),
            Background = Theme.Clear, BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(12),
        };
        b.Click += (_, _) => Shell.OpenLibrary();
        return b.Help("Reveal the library folder in Explorer");
    }

    void ApplyTheme()
    {
        Theme.Apply(root.ActualTheme == ElementTheme.Dark);
        try
        {
            var t = AppWindow.TitleBar;
            t.ButtonBackgroundColor = t.ButtonInactiveBackgroundColor = Colors.Transparent;
            t.ButtonForegroundColor = Theme.Dark ? Colors.White : Colors.Black;
        }
        catch { }
    }

    void MinSize()
    {
        var k = root.XamlRoot?.RasterizationScale ?? 1;
        if (AppWindow.Presenter is OverlappedPresenter p) { p.PreferredMinimumWidth = (int)(760 * k); p.PreferredMinimumHeight = (int)(520 * k); }
        if (k > 1) AppWindow.Resize(new((int)(1080 * k), (int)(720 * k)));
    }

    void Keys()
    {
        void Key(VirtualKey k, Action a)
        {
            var x = new KeyboardAccelerator { Key = k, Modifiers = VirtualKeyModifiers.Control };
            x.Invoked += (_, e) => { e.Handled = true; a(); };
            root.KeyboardAccelerators.Add(x);
        }
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        for (int i = 0; i < pages.Length; i++) { var key = pages[i].Key; Key(VirtualKey.Number1 + i, () => Open(key)); }
        Key((VirtualKey)188, () => nav.SelectedItem = nav.SettingsItem);
        Key(VirtualKey.F, () => { if (current != "history") Open("search"); Current?.FocusSearch(); });
    }

    internal void Open(string key)
    {
        if (items[key].Visibility == Visibility.Visible) nav.SelectedItem = items[key];
    }

    void Go(string key)
    {
        if (current == key) return;
        if (!screens.TryGetValue(key, out var s))
        {
            screens[key] = s = key switch
            {
                "queue" => new QueueScreen(), "attention" => new AttentionScreen(), "upgrades" => new UpgradesScreen(), "history" => new HistoryScreen(), "settings" => new SettingsScreen(), _ => new SearchScreen(),
            };
            s.HeaderChanged += () => { if (Current == s) Header(); };
        }
        current = key;
        host.Child = s;
        Header();
        Refresh();
        s.Shown();
    }

    void Header()
    {
        if (Current is not { } s) return;
        title.Text = s.Title;
        back.Show(s.Back != null);
        if (shownCenter != s.Center) center.Child = shownCenter = s.Center;
        if (shownActions != s.Actions) actions.Child = shownActions = s.Actions;
    }

    internal void Schedule()
    {
        if (DispatcherQueue.HasThreadAccess) { if (!refresh.IsRunning) refresh.Start(); }
        else DispatcherQueue.TryEnqueue(() => { if (!refresh.IsRunning) refresh.Start(); });
    }

    void Refresh()
    {
        var c = Controller;
        bool attention = c.AttentionItems.Count > 0;
        items["attention"].Show(attention);
        if (!attention && current == "attention") nav.SelectedItem = items["queue"];
        Badge("queue", c.Items.Count(i => i.Stage != Stage.needsAttention && !i.Stage.IsTerminal()));
        Badge("attention", c.Items.Count(i => i.Stage == Stage.needsAttention));
        Badge("upgrades", c.Upgrades.Candidates.Count(u => u.Status == UpgradeStatus.found));
        clearHistory.IsEnabled = c.History.Count > 0;
        folderName.Text = Path.GetFileName(AppSettings.LibraryFolder.TrimEnd('\\', '/'));
        folderStatus.Text = string.Join("\n", new[] { c.IndexStatus, c.FingerprintStatus }.Where(s => s != null));
        UpdateBar();
        Current?.Refresh();
        Header();
    }

    void Badge(string key, int n)
    {
        var i = items[key];
        if (n == 0) { i.InfoBadge = null; return; }
        i.InfoBadge ??= new InfoBadge { Background = Theme.Quaternary, Foreground = Theme.Secondary };
        i.InfoBadge.Value = n;
    }

    string barSig = "";
    void UpdateBar()
    {
        var sig = $"{Updates.Ready}|{Controller.Blocked}|{Updates.Status}";
        if (sig == barSig) return;
        barSig = sig;
        bool blocked = Controller.Blocked != null;
        if (!Updates.Ready && !blocked) { updateBar.Child = null; return; }
        var text = W.Text(blocked ? Controller.Blocked : "Update available", 12, medium: true);
        var button = Updates.Ready ? W.Button("Restart to update", Updates.Restart, accent: true, small: true) : W.Button(Updates.Checking ? Updates.Status ?? "Checking…" : "Check for updates", () => _ = Updates.Check(), small: true).With(b => b.IsEnabled = !Updates.Checking);
        updateBar.Child = new Border { Background = blocked ? Theme.OrangeBar : Theme.AccentSoft, Padding = new Thickness(16, 6, 16, 6), Child = W.Grid_("auto,*,auto", colGap: 8, kids: [W.Icon(blocked ? G.Warning : G.Sync), text.At(1), button.At(2)]) };
    }

    async void AskClearHistory()
    {
        if (await Ask.Confirm("Clear history?", "This empties the History list and can't be undone. Your files and playlists aren't affected.", $"Clear {Controller.History.Count} Entries")) Controller.ClearHistory();
    }
}
