using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace FaceOrbit;

/// <summary>The main screen, laid out like the earlier Face Orbit: tools on top, the orbit in the middle with a deck for
/// each person, progress at the bottom, and a panel that slides in with a person's photos.</summary>
public sealed class LibraryPage : Grid
{
    const int Tile = 148;
    readonly Shell owner;
    readonly Share share;
    FaceEngine fast, engine;
    readonly Library library = new();
    readonly Orbit orbit = new();
    CancellationTokenSource sorting;
    readonly List<Person> picked = new();
    List<Shot> shown = new();
    int columns;
    string mode = "All";

    static Brush Ion => new SolidColorBrush(Color.FromRgb(255, 226, 184));
    readonly TextBlock title = Ui.Text("No folder chosen", 13, mute: true), sub = Ui.Text("Ready", 13);
    readonly ComboBox period = Ui.Combo(0, "Any time", "Last 30 days", "This year", "Last year", "Choose dates"), months = new() { MinWidth = 140 };
    readonly DatePicker from = new() { Width = 120, Margin = new Thickness(0, 0, 6, 0), Visibility = Visibility.Collapsed }, to = new() { Width = 120, Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    readonly Slider strict = new() { Minimum = 0.30, Maximum = 0.55, Value = 0.40, Width = 120, TickFrequency = 0.01, IsSnapToTickEnabled = true, IsMoveToPointEnabled = true, VerticalAlignment = VerticalAlignment.Center };
    readonly ComboBox model = Ui.Combo(0, "Fast", "Accurate");
    readonly Button choose, sort, everyone, wifi, me, find, merge;
    readonly StackPanel empty = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 40) };
    readonly StackPanel decks = new() { Orientation = Orientation.Horizontal };
    readonly ScrollViewer deckScroll;
    readonly Dictionary<Person, (FrameworkElement Card, FrameworkElement Stack, Image Face, TextBlock Name, TextBlock Count)> deck = new();
    readonly Border drawer;
    readonly TranslateTransform slide = new(520, 0);
    readonly TextBox name = new() { FontSize = 19, FontWeight = FontWeights.SemiBold, Background = Brushes.Transparent, Foreground = Ui.Res("Ink"), CaretBrush = Ui.Res("Ink"), BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Ui.Res("Line"), ToolTip = "Type a name and press Enter" };
    readonly TextBlock count = Ui.Text("", 13, mute: true);
    readonly WrapPanel chips = new();
    readonly WrapPanel faceChips = new();
    readonly ListBox grid = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(12, 0, 4, 0) };
    // footer
    readonly List<(TextBlock Text, Border Line, string Label)> stages = new();
    readonly ProgressBar bar = new() { Height = 8, Maximum = 1, Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)), BorderThickness = new Thickness(0), Foreground = new LinearGradientBrush(Color.FromRgb(255, 226, 184), Color.FromRgb(255, 180, 84), 0) };
    readonly TextBlock statRead = Ui.Text("0 / 0", 22, true), statPeople = Ui.Text("0", 22, true), statSpeed = Ui.Text("–", 22, true), statLeft = Ui.Text("–", 22, true), nowName = Ui.Text("Waiting", 12, mute: true);
    readonly StackPanel log = new() { VerticalAlignment = VerticalAlignment.Bottom };
    readonly Image now = new() { Stretch = Stretch.UniformToFill };

    public LibraryPage(Shell window)
    {
        owner = window;
        share = new Share(() => library.People, Engine);
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(176) });

        // ---------------- header
        choose = Ui.Button("Choose folder", Choose);
        sort = Ui.Button("Sort photos", () => { if (sorting != null) sorting.Cancel(); else _ = SortAsync(); }, true); sort.MinWidth = 130; sort.IsEnabled = false;
        everyone = Ui.Button("Folders for everyone", () => _ = Everyone()); wifi = Ui.Button("Wi-Fi share", ShareWifi); me = Ui.Button("Find me", () => _ = FindMe());
        find = Ui.Button("Filter and share", () => Open_(null));
        period.SelectionChanged += (_, _) => from.Visibility = to.Visibility = period.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
        model.MinWidth = 100; model.ToolTip = "Accurate finds people more reliably but is much slower";
        model.SelectionChanged += (_, _) => _ = UseModel(model.SelectedIndex == 1);
        strict.ToolTip = "Strictness: higher keeps look-alikes apart, lower joins more photos into one person";
        var brand = Ui.Row(new Image { Source = owner.Icon, Width = 32, Height = 32, Margin = new Thickness(0, 0, 10, 0) }, Ui.Text("Face Orbit", 18, true));
        title.Margin = new Thickness(18, 0, 0, 0); title.TextWrapping = TextWrapping.NoWrap; title.TextTrimming = TextTrimming.CharacterEllipsis;
        var strictLabel = Ui.Text("Strictness", mute: true); strictLabel.Margin = new Thickness(0, 0, 8, 0);
        var strictValue = Ui.Text("0.40", mute: true); strictValue.Margin = new Thickness(8, 0, 14, 0); strictValue.Width = 30;
        strict.ValueChanged += (_, e) => strictValue.Text = e.NewValue.ToString("0.00");
        #if STORE
        model.Visibility = Visibility.Collapsed;
#endif
        var settings = Ui.Row(strictLabel, strict, strictValue, model, period, from, to);
        var top = new DockPanel(); DockPanel.SetDock(settings, Dock.Right); DockPanel.SetDock(brand, Dock.Left);
        top.Children.Add(settings); top.Children.Add(brand); top.Children.Add(title); title.VerticalAlignment = VerticalAlignment.Center;
        var menu = new ContextMenu();
        void Entry(string label, Action run) { var m = new MenuItem { Header = label, Foreground = Brushes.Black }; m.Click += (_, _) => run(); menu.Items.Add(m); }
        Entry("Setup guide", () => Guide.Show(owner));
        Entry("Copy photos for WhatsApp", ToClipboard);
        Entry("Make album PDF…", () => _ = Album());
        Entry("Make reel…", () => _ = Reel());
        Entry("Who is missing", Missing);
        Entry("Best profile pictures (DP)", () => _ = Pictures(Features.Use.Dp));
        Entry("Status pictures 9:16", () => _ = Pictures(Features.Use.Status));
        Entry("Post pictures 4:5", () => _ = Pictures(Features.Use.Post));
#if STORE
        Entry("About Face Orbit", () => MessageBox.Show(owner, "Face Orbit 2.0\nMade by Sambhav Jain\njainsambhav877@gmail.com\nsambhav2405.github.io/apps\n\nFace models: YuNet (MIT, Shiqi Yu) and SFace (Apache-2.0, OpenCV Zoo). ONNX Runtime (MIT) and QRCoder (MIT) are open source. Photos stay on this computer.", "About"));
        Entry("Privacy policy", () => Process.Start(new ProcessStartInfo("https://faceorbit-groups.jainsambhav877.workers.dev/privacy") { UseShellExecute = true }));
#else
        Entry("Check for update", () => Process.Start(new ProcessStartInfo("https://github.com/sambhav2405/face-orbit/releases/latest") { UseShellExecute = true }));
        Entry("About Face Orbit", () => MessageBox.Show(owner, "Face Orbit 2.0\nMade by Sambhav Jain\njainsambhav877@gmail.com\nsambhav2405.github.io/apps\n\nFace models: InsightFace (non-commercial research use). ONNX Runtime and QRCoder are open source. Photos stay on this laptop.", "About"));
#endif
        var more = Ui.Button("More  ▾", () => { }); more.Click += (_, _) => { menu.PlacementTarget = more; menu.IsOpen = true; };
        var tools = new WrapPanel();
        Border Sep() => new() { Width = 1, Height = 24, Background = Ui.Res("Line"), Margin = new Thickness(4, 0, 12, 0) };
        foreach (FrameworkElement e in new FrameworkElement[] { choose, Ui.Button("Phone", () => owner.Go(1)), Ui.Button("Year rewind", () => owner.Go(2)), Ui.Button("Drive link", () => owner.Go(3)), Sep(), Ui.Button("Text search", () => owner.Go(5)), Ui.Button("Groups", () => owner.Go(4)), Sep(), everyone, wifi, me, find, more })
        { e.VerticalAlignment = VerticalAlignment.Center; if (e is Button) { e.Margin = new Thickness(0, 6, 8, 0); ((Button)e).Padding = new Thickness(14, 8, 14, 8); } tools.Children.Add(e); }
        var toolRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) }; DockPanel.SetDock(sort, Dock.Right); sort.Margin = new Thickness(0, 6, 0, 0); sort.VerticalAlignment = VerticalAlignment.Top; toolRow.Children.Add(sort); toolRow.Children.Add(tools);
        var header = new Border { Background = Ui.Res("Panel"), BorderBrush = Ui.Res("Line"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(20, 12, 20, 12), Child = new StackPanel { Children = { top, toolRow } } };
        Children.Add(header);

        // ---------------- stage: orbit, empty state, decks
        var stage = new Grid { ClipToBounds = true, Background = new RadialGradientBrush { Center = new Point(.5, .4), GradientOrigin = new Point(.5, .4), RadiusX = .7, RadiusY = .62, GradientStops = { new GradientStop(Color.FromRgb(42, 41, 39), 0), new GradientStop(Color.FromRgb(26, 26, 26), .45), new GradientStop(Color.FromRgb(16, 16, 17), 1) } } };
        SetRow(stage, 1); Children.Add(stage);
        stage.Children.Add(orbit);
        var headline = Ui.Text("Your photos, sorted by who is in them", 32, true); headline.HorizontalAlignment = HorizontalAlignment.Center;
        var lead = Ui.Text("Choose a folder. Everything is read on this laptop, and your original photos are never changed.", 14, mute: true); lead.HorizontalAlignment = HorizontalAlignment.Center; lead.Margin = new Thickness(0, 12, 0, 18);
        var big = Ui.Button("Choose a photo folder", Choose, true); big.Padding = new Thickness(26, 14, 26, 14); big.FontSize = 15; big.HorizontalAlignment = HorizontalAlignment.Center; big.Margin = new Thickness(0);
        empty.Children.Add(headline); empty.Children.Add(lead); empty.Children.Add(big);
        stage.Children.Add(empty);
        decks.HorizontalAlignment = HorizontalAlignment.Center;
        deckScroll = new ScrollViewer { VerticalAlignment = VerticalAlignment.Bottom, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = decks, Padding = new Thickness(18, 10, 18, 4) };
        deckScroll.PreviewMouseWheel += (_, e) => { deckScroll.ScrollToHorizontalOffset(deckScroll.HorizontalOffset - e.Delta); e.Handled = true; };
        stage.Children.Add(deckScroll);
        orbit.Target = p => deck.TryGetValue(p, out var x) && x.Stack.IsVisible ? Clamp(x.Stack.TranslatePoint(new Point(42, 42), orbit)) : null;
        orbit.Landed = p => { if (deck.TryGetValue(p, out var x)) Bump(x.Stack); Refresh_(p); };

        // ---------------- drawer
        var side = new DockPanel();
        var head = new DockPanel { Margin = new Thickness(16, 14, 12, 8) };
        var close = Ui.Button("✕", Close_); close.Padding = new Thickness(12, 7, 12, 7); DockPanel.SetDock(close, Dock.Right); head.Children.Add(close); head.Children.Add(name);
        DockPanel.SetDock(head, Dock.Top); side.Children.Add(head);
        var faceScroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = faceRow, Margin = new Thickness(14, 0, 10, 8) };
        DockPanel.SetDock(faceScroll, Dock.Top); side.Children.Add(faceScroll);
        foreach (var m in new[] { "All", "Single", "Together", "Group", "Best", "Similar" })
        {
            var chip = new RadioButton { Content = m, Style = Ui.Style_("Chip"), GroupName = "mode", IsChecked = m == "All", Margin = new Thickness(0, 0, 6, 6) };
            chip.ToolTip = m switch { "Single" => "Only that person in the photo", "Together" => "All chosen people in one photo", "Group" => "Three or more faces", "Best" => "The 20 clearest photos", "Similar" => "Near-identical shots, such as bursts", _ => "Every photo of the chosen people" };
            chip.Checked += (_, _) => { mode = m; Apply(); };
            chips.Children.Add(chip);
        }
        chips.Margin = new Thickness(16, 0, 10, 4); DockPanel.SetDock(chips, Dock.Top); side.Children.Add(chips);
        search.ToolTip = "Search: a name, single, together, group, best  /  अकेली, साथ, ग्रुप, बेस्ट"; search.Margin = new Thickness(16, 0, 16, 8);
        search.GotFocus += (_, _) => { if (search.Text == SearchHint) search.Text = ""; }; search.TextChanged += (_, _) => Find();
        DockPanel.SetDock(search, Dock.Top); side.Children.Add(search);
        var line = new DockPanel { Margin = new Thickness(16, 0, 16, 8), LastChildFill = false };
        merge = Ui.Button("Merge people", Merge); merge.Padding = new Thickness(11, 7, 11, 7); merge.Visibility = Visibility.Collapsed;
        var right = Ui.Row(merge, months); DockPanel.SetDock(right, Dock.Right); line.Children.Add(right); line.Children.Add(count); count.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(line, Dock.Top); side.Children.Add(line);
        months.SelectionChanged += (_, _) => Apply();
        var wa = Ui.Button("WhatsApp", ToClipboard); wa.Background = new SolidColorBrush(Color.FromRgb(37, 168, 98)); wa.Foreground = new SolidColorBrush(Color.FromRgb(4, 33, 15));
        var shareRow = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(16, 10, 8, 14) };
        foreach (var b in new[] { wa, Ui.Button("ZIP", () => _ = Zip()), Ui.Button("Export folder", () => _ = Export(), true) }) shareRow.Children.Add(b);
        DockPanel.SetDock(shareRow, Dock.Bottom); side.Children.Add(shareRow);
        ScrollViewer.SetHorizontalScrollBarVisibility(grid, ScrollBarVisibility.Disabled); VirtualizingPanel.SetScrollUnit(grid, ScrollUnit.Pixel);
        var container = new Style(typeof(ListBoxItem));
        container.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(ListBoxItem)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) }));
        container.Setters.Add(new Setter(UIElement.FocusableProperty, false));
        grid.ItemContainerStyle = container; grid.SizeChanged += (_, _) => Layout_(false);
        side.Children.Add(grid);
        drawer = new Border { Width = 500, HorizontalAlignment = HorizontalAlignment.Right, Background = new SolidColorBrush(Color.FromRgb(29, 29, 31)), BorderBrush = Ui.Res("Line"), BorderThickness = new Thickness(1, 0, 0, 0), RenderTransform = slide, Child = side, Visibility = Visibility.Hidden };
        SetRow(drawer, 1); SetRowSpan(drawer, 2); Panel.SetZIndex(drawer, 5); Children.Add(drawer);
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Rename(); Keyboard.ClearFocus(); } };
        name.LostFocus += (_, _) => Rename();

        // ---------------- footer
        var foot = new Grid { Margin = new Thickness(22, 14, 22, 12) };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        foot.ColumnDefinitions.Add(new ColumnDefinition());
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        var stageRow = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(0, 0, 0, 14) };
        foreach (var label in new[] { "Find photos", "Load models", "Read faces", "Group people" })
        {
            var text = Ui.Text(label, 13, mute: true); var edge = new Border { BorderThickness = new Thickness(0, 3, 0, 0), BorderBrush = Ui.Res("Line"), Padding = new Thickness(0, 8, 0, 0), Margin = new Thickness(0, 0, 8, 0), Child = text };
            stages.Add((text, edge, label)); stageRow.Children.Add(edge);
        }
        var stats = Ui.Row(); stats.Margin = new Thickness(0, 12, 0, 0);
        foreach (var (value, label) in new[] { (statRead, "photos read"), (statPeople, "people"), (statSpeed, "photos per second"), (statLeft, "time left") })
            stats.Children.Add(new StackPanel { Margin = new Thickness(0, 0, 30, 0), Children = { value, Ui.Text(label, 12, mute: true) } });
        foot.Children.Add(new StackPanel { Children = { stageRow, bar, stats } });
        var logs = new Grid { ClipToBounds = true }; var both = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Children = { log, sub } }; logs.Children.Add(both);
        SetColumn(logs, 2); foot.Children.Add(logs);
        var frame = new Border { Width = 112, Height = 112, CornerRadius = new CornerRadius(16), Background = new SolidColorBrush(Color.FromArgb(13, 255, 255, 255)), HorizontalAlignment = HorizontalAlignment.Center };
        var holder = new Grid(); holder.Children.Add(now); now.Clip = new RectangleGeometry(new Rect(0, 0, 112, 112), 16, 16); frame.Child = holder;
        nowName.HorizontalAlignment = HorizontalAlignment.Center; nowName.TextTrimming = TextTrimming.CharacterEllipsis; nowName.TextWrapping = TextWrapping.NoWrap; nowName.MaxWidth = 150; nowName.Margin = new Thickness(0, 8, 0, 0);
        var nowPanel = new StackPanel { Children = { frame, nowName } }; SetColumn(nowPanel, 4); foot.Children.Add(nowPanel);
        var footer = new Border { Background = Ui.Res("Panel"), BorderBrush = Ui.Res("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Child = foot };
        SetRow(footer, 2); Children.Add(footer);
        Enable();
    }

    // ---------------------------------------------------------------- small helpers
    Point? Clamp(Point p) => new Point(Math.Clamp(p.X, 30, Math.Max(31, orbit.ActualWidth - 30)), p.Y);
    static void Bump(FrameworkElement e)
    {
        var s = new ScaleTransform(1, 1); e.RenderTransform = s; e.RenderTransformOrigin = new Point(.5, .5);
        var a = new DoubleAnimation(1.13, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase() };
        s.BeginAnimation(ScaleTransform.ScaleXProperty, a); s.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }
    void Log(string text)
    {
        var line = Ui.Text($"{DateTime.Now:HH:mm:ss}   {text}", 12.5, mute: true); line.TextWrapping = TextWrapping.NoWrap; line.TextTrimming = TextTrimming.CharacterEllipsis;
        log.Children.Add(line); while (log.Children.Count > 5) log.Children.RemoveAt(0);
    }
    void Stage(int at, bool finished = false)
    {
        for (int i = 0; i < stages.Count; i++)
        {
            var (text, edge, label) = stages[i]; bool ok = i < at || (finished && i == at);
            edge.BorderBrush = ok ? Ui.Res("Amber") : i == at ? Ion : Ui.Res("Line");
            text.Text = label + (ok ? "  ✓" : ""); text.Foreground = i <= at ? Ui.Res("Ink") : Ui.Res("Mute");
        }
    }
    /// <summary>The people of the sorted folder, biggest first (Year rewind filters by them).</summary>
    public IReadOnlyList<Person> People => library.People;

    void Enable() { bool some = library.People.Count > 0 && sorting == null; everyone.IsEnabled = wifi.IsEnabled = me.IsEnabled = find.IsEnabled = some; }

    // ---------------------------------------------------------------- folder and sorting
    void Choose()
    {
        var dialog = new OpenFolderDialog { Title = "Choose your photo folder" };
        if (dialog.ShowDialog(owner) == true) Open(dialog.FolderName);
    }

    public void Open(string folder)
    {
        if (sorting != null) return;
        try { library.Open(folder); }
        catch (Exception ex) { MessageBox.Show(owner, ex.Message, "Face Orbit"); return; }
        title.Text = folder; sort.IsEnabled = library.Shots.Count > 0;
        deck.Clear(); decks.Children.Clear(); Close_(); empty.Visibility = library.Shots.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        orbit.Load(library.Shots.Select(s => s.Path).ToList());
        statRead.Text = $"0 / {library.Shots.Count}"; statPeople.Text = "0"; statSpeed.Text = statLeft.Text = "–"; bar.Value = 0; Stage(0, true);
        Log($"Found {library.Shots.Count} photos"); sub.Text = "Press Sort photos"; Enable();
    }

    (DateTime?, DateTime?) Range()
    {
        var today = DateTime.Today;
        return period.SelectedIndex switch { 1 => (today.AddDays(-30), today), 2 => (new DateTime(today.Year, 1, 1), today), 3 => (new DateTime(today.Year - 1, 1, 1), new DateTime(today.Year - 1, 12, 31)), 4 => (from.SelectedDate, to.SelectedDate), _ => (null, null) };
    }

    public async Task SortAsync()
    {
        if (sorting != null) return;
        sorting = new CancellationTokenSource();
        sort.Content = "Stop"; choose.IsEnabled = false; Close_(); deck.Clear(); decks.Children.Clear(); library.People.Clear(); Enable();
        orbit.Load(library.Shots.Select(s => s.Path).ToList()); orbit.Busy = true; Stage(1); sub.Text = "Loading the face models…";
        var (a, b) = Range(); var token = sorting.Token; var strictness = (float)strict.Value;
        var clock = new Stopwatch(); int total = 0;
        IProgress<(int Done, int Total)> report = new Progress<(int Done, int Total)>(p =>
        {
            total = p.Total; if (!clock.IsRunning) clock.Start();
            bar.Value = p.Done / (double)Math.Max(1, p.Total); statRead.Text = $"{p.Done} / {p.Total}";
            double speed = p.Done / Math.Max(0.5, clock.Elapsed.TotalSeconds); statSpeed.Text = speed.ToString("0.0");
            statLeft.Text = p.Done < p.Total && speed > 0 ? TimeSpan.FromSeconds((p.Total - p.Done) / speed).ToString(@"m\:ss") : "0:00";
            sub.Text = $"{p.Done} of {p.Total} photos read";
        });
        int shownAt = 0;
        IProgress<(Shot Shot, Person[] To)> seen = new Progress<(Shot Shot, Person[] To)>(x =>
        {
            foreach (var p in x.To) AddDeck(p);
            statPeople.Text = deck.Count.ToString(); orbit.Fly(x.Shot, x.To);
            if (Environment.TickCount - shownAt > 250) { shownAt = Environment.TickCount; _ = ShowNow(x.Shot.Path); }
        });
        try
        {
            await Task.Run(() =>
            {
                var e = Engine();
                library.Strictness = strictness; library.Seen = (s, to) => seen.Report((s, to));
                Dispatcher.BeginInvoke(() => { Stage(2); Log("Reading faces"); });
                int last = Environment.TickCount;
                library.Sort(e, a, b, (d, n) => { if (d == n || Environment.TickCount - last > 100) { last = Environment.TickCount; report.Report((d, n)); } }, token);
            });
            Stage(3);
            while (orbit.Flying && !token.IsCancellationRequested) await Task.Delay(150);     // let the last photos land
            ShowPeople(); Stage(3, true); statPeople.Text = library.People.Count.ToString();
            sub.Text = library.People.Count == 0 ? "No faces found in these photos." : $"{library.People.Count} people found" + (token.IsCancellationRequested ? " (stopped early)" : ". Click a face to see their photos.");

        }
        catch (Exception ex) { sub.Text = "Could not sort"; MessageBox.Show(owner, ex.Message, "Face Orbit"); }
        finally { orbit.Busy = false; library.Seen = null; sorting.Dispose(); sorting = null; sort.Content = "Sort photos"; choose.IsEnabled = true; Enable(); }
    }

    async Task ShowNow(string path) { var img = await Ui.Thumb(path, 240); if (img != null) { now.Source = img; nowName.Text = Path.GetFileName(path); } }

    // ---------------------------------------------------------------- decks
    void AddDeck(Person p)
    {
        if (deck.ContainsKey(p)) return;
        var stack = new Grid { Width = 84, Height = 84, Margin = new Thickness(0, 0, 0, 8) };
        foreach (var (angle, x, alpha) in new[] { (-9.0, -5.0, .55), (6.0, 4.0, .8) })
            stack.Children.Add(new Border { CornerRadius = new CornerRadius(14), Background = new SolidColorBrush(Color.FromRgb(46, 45, 44)), Opacity = alpha, RenderTransformOrigin = new Point(.5, .5), RenderTransform = new TransformGroup { Children = { new RotateTransform(angle), new TranslateTransform(x, 1) } } });
        var face = new Image { Stretch = Stretch.UniformToFill, Clip = new RectangleGeometry(new Rect(0, 0, 84, 84), 14, 14) };
        stack.Children.Add(face);
        var label = Ui.Text(p.Name ?? "…", 13, true); label.TextWrapping = TextWrapping.NoWrap; label.TextTrimming = TextTrimming.CharacterEllipsis; label.HorizontalAlignment = HorizontalAlignment.Center;
        var n = Ui.Text("", 12); n.Foreground = Ui.Res("Amber"); n.HorizontalAlignment = HorizontalAlignment.Center;
        var lift = new TranslateTransform();
        var card = new StackPanel { Width = 104, Margin = new Thickness(9, 6, 9, 0), Cursor = Cursors.Hand, Background = Brushes.Transparent, RenderTransform = lift, Children = { stack, label, n } };
        card.MouseEnter += (_, _) => lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-4, TimeSpan.FromMilliseconds(150)));
        card.MouseLeave += (_, _) => lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(150)));
        card.MouseLeftButtonUp += (_, _) => { if (sorting == null) Open_(p); };
        decks.Children.Add(card); deck[p] = (card, stack, face, label, n); Ui.FadeIn(card);
        if (p.Cover != null) _ = Cover(p, face);
        Refresh_(p);
    }
    async Task Cover(Person p, Image face) { var img = await Ui.Thumb(p.Cover.Path, 0, p.CoverBox); if (img != null) face.Source = img; }
    void Refresh_(Person p)
    {
        if (!deck.TryGetValue(p, out var x)) return;
        int n; lock (p.Photos) n = p.Photos.Count;
        x.Count.Text = $"{n} photos"; x.Name.Text = p.Name ?? "New face";
        if (x.Face.Source == null && p.Cover != null || n % 6 == 0) _ = Cover(p, x.Face);
    }

    void ShowPeople()
    {
        deck.Clear(); decks.Children.Clear(); faceRow.Children.Clear(); picked.Clear();
        foreach (var p in library.People) AddDeck(p);
        foreach (var p in library.People)
        {
            var dot = new Ellipse { Width = 50, Height = 50, StrokeThickness = 2.5, Stroke = Brushes.Transparent, Fill = Ui.Res("Card"), Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand, Tag = p, ToolTip = p.Name };
            dot.MouseLeftButtonUp += (_, _) => Pick(p, true);
            faceRow.Children.Add(dot);
            var cover = p;
            _ = Ui.Thumb(cover.Cover.Path, 0, cover.CoverBox).ContinueWith(t => { if (t.Result != null) dot.Fill = new ImageBrush(t.Result) { Stretch = Stretch.UniformToFill }; }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        Enable();
    }

    // ---------------------------------------------------------------- drawer
    public void OpenFirst() { if (library.People.Count > 0) Open_(library.People[0]); }
    readonly StackPanel faceRow = new() { Orientation = Orientation.Horizontal };
    void Open_(Person p)
    {
        if (library.People.Count == 0) return;
        picked.Clear();
        if (p != null) picked.Add(p);
        drawer.Visibility = Visibility.Visible;
        slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(280)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        Picked();
    }
    void Close_()
    {
        var a = new DoubleAnimation(520, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        a.Completed += (_, _) => { if (slide.X >= 500) drawer.Visibility = Visibility.Hidden; };
        slide.BeginAnimation(TranslateTransform.XProperty, a);
    }
    void Pick(Person p, bool add)
    {
        if (drawer.Visibility != Visibility.Visible) { Open_(p); return; }
        if (!add) { picked.Clear(); picked.Add(p); }
        else if (!picked.Remove(p)) picked.Add(p);
        Picked();
    }
    void Picked()
    {
        foreach (Ellipse dot in faceRow.Children) { bool on = picked.Contains((Person)dot.Tag); dot.Stroke = on ? Ui.Res("Amber") : Brushes.Transparent; dot.Opacity = on || picked.Count == 0 ? 1 : .6; }
        name.Text = picked.Count == 0 ? "Everyone" : picked.Count == 1 ? picked[0].Name : $"{picked.Count} people";
        name.IsReadOnly = picked.Count != 1;
        merge.Visibility = picked.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        var keys = Chosen().SelectMany(x => x.Photos).Select(s => new DateTime(s.Taken.Year, s.Taken.Month, 1)).Distinct().OrderByDescending(d => d).ToList();
        months.Items.Clear(); months.Items.Add("All months");
        foreach (var d in keys) months.Items.Add(d.ToString("MMMM yyyy"));
        months.SelectedIndex = 0;
        Apply();
    }
    List<Person> Chosen() => picked.Count > 0 ? picked : library.People;

    async void Apply()
    {
        if (library.People.Count == 0) return;
        var serial = ++applied;
        IEnumerable<Shot> list = Chosen().SelectMany(p => p.Photos).Distinct();
        list = mode switch
        {
            "Single" => list.Where(s => s.Faces.Count == 1),
            "Together" => picked.Count > 1 ? list.Where(s => picked.All(p => p.Photos.Contains(s))) : list.Where(s => s.Faces.Count > 1),
            "Group" => list.Where(s => s.Faces.Count >= 3),
            _ => list,
        };
        if (months.SelectedIndex > 0 && months.SelectedItem is string m) list = list.Where(s => s.Taken.ToString("MMMM yyyy") == m);
        var found = list.OrderByDescending(s => s.Taken).ToList();
        if (mode is "Best" or "Similar")
        {
            count.Text = "Looking closely…";
            var which = mode;
            found = await Task.Run(() => which == "Best" ? Features.Best(found) : Features.Similar(found));
            if (serial != applied) return;
        }
        shown = found;
        count.Text = $"{shown.Count} photos";
        Layout_(true);
    }

    void Layout_(bool force)
    {
        int n = Math.Max(1, (int)((grid.ActualWidth > 0 ? grid.ActualWidth - 16 : 470) / (Tile + 6)));
        if (!force && n == columns) return;
        columns = n;
        grid.ItemsSource = shown.Chunk(n).Select(Row).ToList();
        if (grid.Items.Count > 0) grid.ScrollIntoView(grid.Items[0]);
    }

    FrameworkElement Row(Shot[] shots)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var s in shots)
        {
            var box = new Border { Width = Tile, Height = Tile, Margin = new Thickness(3), CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(Color.FromRgb(38, 38, 40)), Cursor = Cursors.Hand, Tag = s, ToolTip = $"{Path.GetFileName(s.Path)}  ·  {s.Taken:d MMM yyyy}", RenderTransformOrigin = new Point(.5, .5), RenderTransform = new ScaleTransform(1, 1) };
            box.MouseEnter += (_, _) => Grow(box, 1.04);
            box.MouseLeave += (_, _) => Grow(box, 1);
            box.MouseLeftButtonUp += (_, _) => View(shown.IndexOf(s));
            box.MouseRightButtonUp += (_, _) => Process.Start("explorer.exe", $"/select,\"{s.Path}\"");
            row.Children.Add(box);
        }
        bool loaded = false;
        row.Loaded += async (_, _) =>
        {
            if (loaded) return;
            loaded = true;
            foreach (Border box in row.Children) { var img = await Ui.Thumb(((Shot)box.Tag).Path, 360); if (img != null) box.Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill }; }
        };
        return row;
    }
    static void Grow(Border b, double to)
    {
        var s = (ScaleTransform)b.RenderTransform; var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(120));
        s.BeginAnimation(ScaleTransform.ScaleXProperty, a); s.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    void Rename()
    {
        var n = name.Text.Trim();
        if (picked.Count != 1 || n.Length == 0 || n == picked[0].Name) return;
        library.Rename(picked[0], n); Refresh_(picked[0]);
    }

    void Merge()
    {
        if (picked.Count < 2) return;
        if (MessageBox.Show(owner, $"Join {picked.Count} people into one?", "Face Orbit", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var keep = picked.OrderByDescending(p => p.Photos.Count).First();
        foreach (var other in picked.Where(p => p != keep).ToList()) library.Merge(keep, other);
        ShowPeople(); Open_(keep);
    }

    static string Safe(string n) => string.Join("_", n.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.');

    internal static void Copy(IEnumerable<Shot> shots, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var s in shots)
        {
            var to = Path.Combine(target, Path.GetFileName(s.Path));
            for (int i = 2; File.Exists(to) && new FileInfo(to).Length != new FileInfo(s.Path).Length; i++) to = Path.Combine(target, $"{Path.GetFileNameWithoutExtension(s.Path)} ({i}){Path.GetExtension(s.Path)}");
            if (!File.Exists(to)) File.Copy(s.Path, to);
        }
    }

    async Task Run(string what, string done, Action work, string open)
    {
        sub.Text = what;
        try { await Task.Run(work); sub.Text = done; if (open != null) Process.Start(new ProcessStartInfo(open) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(owner, ex.Message, "Face Orbit"); }
    }

    async Task Export()
    {
        var dialog = new OpenFolderDialog { Title = "Copy these photos into…" };
        if (shown.Count == 0 || dialog.ShowDialog(owner) != true) return;
        var target = Path.Combine(dialog.FolderName, Safe(name.Text));
        var list = shown.ToList();
        await Run("Copying…", $"{list.Count} photos copied", () => Copy(list, target), target);
    }

    async Task Zip()
    {
        var dialog = new SaveFileDialog { Filter = "ZIP file|*.zip", FileName = Safe(name.Text) + ".zip" };
        if (shown.Count == 0 || dialog.ShowDialog(owner) != true) return;
        var list = shown.ToList(); var path = dialog.FileName;
        await Run("Making the ZIP…", "ZIP saved", () =>
        {
            if (File.Exists(path)) File.Delete(path);
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in list)
            {
                var entry = Path.GetFileName(s.Path);
                for (int i = 2; !used.Add(entry); i++) entry = $"{Path.GetFileNameWithoutExtension(s.Path)} ({i}){Path.GetExtension(s.Path)}";
                zip.CreateEntryFromFile(s.Path, entry, CompressionLevel.NoCompression);
            }
        }, null);
    }

    async Task Everyone()
    {
        var dialog = new OpenFolderDialog { Title = "Make one folder for each person inside…" };
        if (dialog.ShowDialog(owner) != true) return;
        var list = library.People.Select(p => (Safe(p.Name), p.Photos.ToList())).ToList();
        var target = Path.Combine(dialog.FolderName, "Face Orbit people");
        await Run("Making folders…", $"Folders made for {list.Count} people", () => { foreach (var (n, shots) in list) Copy(shots, Path.Combine(target, n)); }, target);
    }

    // ---------------------------------------------------------------- models
    
    readonly TextBox search = Shell.Input(double.NaN, SearchHint);
    const string SearchHint = "Search a name, single, together…";
    int applied;
    static string AccurateModel => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".insightface", "models", "buffalo_l", "w600k_r50.onnx");
    static string Models => Path.Combine(AppContext.BaseDirectory, "Models");
    readonly object making = new();
    public FaceEngine Engine() { lock (making) return engine ??= new FaceEngine(Models, library.Accurate ? AccurateModel : null); }
    /// <summary>Groups always use the small model: everyone in a group must describe faces the same way.</summary>
    public FaceEngine FastEngine() { lock (making) return library.Accurate ? fast ??= new FaceEngine(Models) : engine ??= new FaceEngine(Models); }
    public List<string> ShownPaths() => shown.Select(s => s.Path).ToList();

    async Task UseModel(bool accurate)
    {
        if (accurate == library.Accurate || sorting != null) { model.SelectedIndex = library.Accurate ? 1 : 0; return; }
        if (accurate && !File.Exists(AccurateModel))
        {
            if (MessageBox.Show(owner, "Download the accurate model? About 290 MB, once (use Wi-Fi). It is for non-commercial use.", "Face Orbit", MessageBoxButton.YesNo) != MessageBoxResult.Yes) { model.SelectedIndex = 0; return; }
            try { await Download(); }
            catch (Exception e) { MessageBox.Show(owner, "Could not download: " + e.Message, "Face Orbit"); model.SelectedIndex = 0; return; }
        }
        lock (making) { library.Accurate = accurate; engine?.Dispose(); engine = null; }
        if (library.Folder != null) Open(library.Folder);
    }
    async Task Download()
    {
        var zip = Path.GetTempFileName();
        using (var web = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromHours(1) })
        using (var r = await web.GetAsync("https://github.com/deepinsight/insightface/releases/download/v0.7/buffalo_l.zip", System.Net.Http.HttpCompletionOption.ResponseHeadersRead))
        {
            r.EnsureSuccessStatusCode();
            var total = r.Content.Headers.ContentLength ?? 0; long got = 0; var buffer = new byte[1 << 16];
            using var from_ = await r.Content.ReadAsStreamAsync(); using var f = File.Create(zip);
            for (int n; (n = await from_.ReadAsync(buffer)) > 0;) { await f.WriteAsync(buffer.AsMemory(0, n)); got += n; sub.Text = $"Downloading the model  {got / 1000000} of {total / 1000000} MB"; }
        }
        await Task.Run(() =>
        {
            using var z = ZipFile.OpenRead(zip);
            var entry = z.Entries.First(e => e.Name == "w600k_r50.onnx");
            Directory.CreateDirectory(Path.GetDirectoryName(AccurateModel));
            entry.ExtractToFile(AccurateModel + ".part", true);
            using (var s = File.OpenRead(AccurateModel + ".part"))
                if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s)).Equals("4c06341c33c2ca1f86781dab0e829f88ad5b64be9fba56e56bc9ebdefc619e43", StringComparison.OrdinalIgnoreCase)) throw new IOException("The model file did not match");
            File.Move(AccurateModel + ".part", AccurateModel, true);
        });
        File.Delete(zip); sub.Text = "Accurate model ready";
    }

    // ---------------------------------------------------------------- search, find me
    void Find()
    {
        var q = search.Text == SearchHint ? "" : search.Text.Trim().ToLowerInvariant();
        if (library.People.Count == 0) return;
        bool Has(params string[] words) => words.Any(q.Contains);
        var wanted = Has("best", "बेस्ट", "अच्छी", "achhi", "acchi") ? "Best" : Has("group", "ग्रुप") ? "Group" : Has("single", "alone", "अकेल", "akel") ? "Single" : Has("together", "साथ", "sath", "saath") ? "Together" : "All";
        var named = library.People.Where(p => q.Length > 0 && q.Contains(p.Name.ToLowerInvariant())).ToList();
        if (named.Count == 0 && q.Length >= 2 && wanted == "All") named = library.People.Where(p => p.Name.ToLowerInvariant().Contains(q)).Take(1).ToList();
        if (named.Count > 0) { picked.Clear(); foreach (var p in named.Skip(1)) picked.Add(p); Pick(named[0], picked.Count > 0); }
        foreach (var chip in chips.Children.OfType<RadioButton>()) if ((string)chip.Content == wanted && (q.Length > 0 || wanted == "All")) chip.IsChecked = true;
    }

    async Task FindMe()
    {
        if (library.People.Count == 0) { sub.Text = "Sort a folder first, then find yourself."; return; }
        var file = await Selfie.Ask(owner);
        if (file == null) return;
        try
        {
            var me = await Task.Run(() =>
            {
                var e = Engine(); var pic = Images.Pixels(Images.Load(file, 1280));
                lock (e) { var f = e.Detect(pic).MaxBy(x => x.Width); return f == null ? null : e.Embed(pic, f); }
            });
            var person = me == null ? null : library.People.MaxBy(p => Vec.Dot(me, p.Centre));
            if (person != null && Vec.Dot(me, person.Centre) >= 0.40f) Pick(person, false);
            else sub.Text = me == null ? "No face found in that picture." : "Nobody here matches that face.";
        }
        catch (Exception e) { MessageBox.Show(owner, e.Message, "Face Orbit"); }
        if (file.EndsWith("faceorbit-selfie.jpg")) File.Delete(file);
    }

    // ---------------------------------------------------------------- sharing and making
    void ShareWifi()
    {
        if (library.People.Count == 0) { sub.Text = "Sort a folder first, then share."; return; }
        share.Start();
        using var gen = new QRCoder.QRCodeGenerator().CreateQrCode(share.Url, QRCoder.QRCodeGenerator.ECCLevel.M);
        var image = new System.Windows.Media.Imaging.BitmapImage(); image.BeginInit(); image.StreamSource = new MemoryStream(new QRCoder.PngByteQRCode(gen).GetGraphic(8)); image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; image.EndInit();
        var w = new Window { Title = "Wi-Fi share", Width = 420, SizeToContent = SizeToContent.Height, Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Ui.Res("Panel"), Foreground = Ui.Res("Ink"), ResizeMode = ResizeMode.NoResize };
        var link = Ui.Text(share.Url, 13, true); link.Margin = new Thickness(0, 10, 0, 10);
        var row = Ui.Row(Ui.Button("Copy link", () => Clipboard.SetText(share.Url)), Ui.Button("Stop sharing", () => w.Close(), true));
        w.Content = new StackPanel { Margin = new Thickness(24), Children = { Ui.Text("Guests scan this on the same Wi-Fi", 18, true), Ui.Text("They take a selfie and get only their own photos. If Windows asks, allow Face Orbit on private networks.", 12.5, mute: true), new Image { Source = image, Width = 260, Height = 260, Margin = new Thickness(0, 14, 0, 0) }, link, row } };
        w.Closed += (_, _) => { sub.Text = $"Sharing stopped. {share.Guests} guests received photos."; share.Stop(); };
        w.Show();
    }
    void ToClipboard()
    {
        var files = new System.Collections.Specialized.StringCollection();
        foreach (var s in shown.Take(30)) files.Add(s.Path);
        if (files.Count == 0) return;
        Clipboard.SetFileDropList(files);
        sub.Text = $"{files.Count} photos copied. Open a chat in WhatsApp and press Ctrl+V." + (shown.Count > 30 ? $" First 30 of {shown.Count}." : "");
    }
    string SaveAs(string filter, string file)
    {
        if (shown.Count == 0) { sub.Text = "Sort a folder and choose a person first."; return null; }
        var d = new SaveFileDialog { Filter = filter, FileName = file };
        return d.ShowDialog(owner) == true ? d.FileName : null;
    }
    IProgress<(int, int)> Steps(string what) => new Progress<(int Done, int Total)>(p => sub.Text = $"{what}  {p.Done} of {p.Total}");
    async Task Album()
    {
        var path = SaveAs("PDF|*.pdf", Safe(name.Text) + " album.pdf"); if (path == null) return;
        var list = shown.ToList(); var title_ = name.Text; var steps = Steps("Making the album");
        try { await Features.Sta(() => Features.Album(list, title_, path, (d, n) => steps.Report((d, n)))); sub.Text = "Album saved"; Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception e) { MessageBox.Show(owner, e.Message, "Face Orbit"); }
    }
    async Task Reel()
    {
        var path = SaveAs("Video|*.mp4", Safe(name.Text) + " reel.mp4"); if (path == null) return;
        var list = shown.Take(20).ToList(); var steps = Steps("Making the reel");
        try { await Features.Sta(() => Features.Reel(list, path, (d, n) => steps.Report((d, n)))); sub.Text = "Reel saved"; Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception e) { MessageBox.Show(owner, e.Message, "Face Orbit"); }
    }
    async Task Pictures(Features.Use use)
    {
        if (shown.Count == 0) { sub.Text = "Sort a folder and choose a person first."; return; }
        var d = new OpenFolderDialog { Title = "Save the pictures in" }; if (d.ShowDialog(owner) != true) return;
        var target = Path.Combine(d.FolderName, $"{Safe(name.Text)} {use}");
        var list = shown.ToList(); var person = picked.Count == 1 ? picked[0] : null; var steps = Steps("Making pictures"); int made = 0;
        try { await Features.Sta(() => made = Features.Pictures(list, use, person, target, (a, b) => steps.Report((a, b)))); sub.Text = $"{made} pictures saved"; Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception e) { MessageBox.Show(owner, e.Message, "Face Orbit"); }
    }
    void Missing()
    {
        if (picked.Count == 0) { sub.Text = "Choose the main people first."; return; }
        var lines = library.People.Where(p => !picked.Contains(p)).Select(p => (p.Name, With: picked.Where(m => p.Photos.Overlaps(m.Photos)).ToList())).ToList();
        var never = lines.Where(x => x.With.Count < picked.Count).Select(x => x.With.Count == 0 ? x.Name : $"{x.Name} (only with {string.Join(", ", x.With.Select(m => m.Name))})").Take(30).ToList();
        MessageBox.Show(owner, never.Count == 0 ? "Everyone has a photo with the chosen people." : $"No photo yet with {string.Join(" and ", picked.Select(p => p.Name))}:\n\n" + string.Join("\n", never), "Who is missing");
    }

    // FaceOrbit.exe <folder> --sort --selftest <outdir>: every "make something" feature once, results in selftest.txt
    public async Task SelfTest(string dir)
    {
        Directory.CreateDirectory(dir);
        var log = new List<string> { $"people {library.People.Count}" };
        async Task Try(string what, Func<Task<string>> run) { try { log.Add($"{what}: {await run()}"); } catch (Exception e) { log.Add($"{what}: FAILED {e.Message}"); } File.WriteAllLines(Path.Combine(dir, "selftest.txt"), log); }
        var shots = library.People.SelectMany(p => p.Photos).Distinct().ToList();
        await Try("best", () => Task.Run(() => $"{Features.Best(shots).Count}"));
        await Try("similar", () => Task.Run(() => $"{Features.Similar(shots).Count}"));
        await Try("album", async () => { var f = Path.Combine(dir, "a.pdf"); await Features.Sta(() => Features.Album(shots, "Test", f, (_, _) => { })); return $"{new FileInfo(f).Length} bytes"; });
        await Try("reel", async () => { var f = Path.Combine(dir, "r.mp4"); await Features.Sta(() => Features.Reel(shots, f, (_, _) => { })); return $"{new FileInfo(f).Length} bytes"; });
        foreach (var use in new[] { Features.Use.Dp, Features.Use.Status, Features.Use.Post })
            await Try(use.ToString(), async () => { int n = 0; await Features.Sta(() => n = Features.Pictures(shots, use, library.People[0], Path.Combine(dir, use.ToString()), (_, _) => { })); return $"{n}"; });
        await Try("rewind video", async () =>
        {
            var f = Path.Combine(dir, "w.mp4");
            await Features.Sta(() => { var photos = shots.Take(4).Select(s => (Images.Load(s.Path, 1920), s.Taken)).ToList(); new Rewind(Rewind.Looks[1], 1080, 1920, 2026, "REWIND", photos).SaveVideo(Features.Ffmpeg(), f, null, _ => { }, default); });
            return $"{new FileInfo(f).Length} bytes";
        });
        await Try("wifi share", async () =>
        {
            share.Start();
            using var web = new System.Net.Http.HttpClient();
            var page = await web.GetStringAsync(share.Url);
            var me = await web.PostAsync(share.Url + "/match", new System.Net.Http.ByteArrayContent(await File.ReadAllBytesAsync(shots.First(s => s.Faces.Count == 1).Path)));
            var answer = await me.Content.ReadAsStringAsync();
            share.Stop();
            return $"page {page.Length}, answer {answer[..Math.Min(80, answer.Length)]}";
        });
        await Try("drive link", () => Task.FromResult(DriveFinder.FolderId("https://drive.google.com/drive/folders/1AbCdEfGhIjKlMnOp?usp=sharing") ?? "no id"));
    }

    // ---------------------------------------------------------------- full-screen viewer
    void View(int at)
    {
        if (at < 0) return;
        var list = shown.ToList();
        var picture = new Image { Margin = new Thickness(20) };
        var w = new Window { Owner = owner, WindowStyle = WindowStyle.None, WindowState = WindowState.Maximized, Background = new SolidColorBrush(Color.FromRgb(6, 6, 8)), Foreground = Ui.Res("Ink") };
        async void Show_(int i)
        {
            at = (i + list.Count) % list.Count; var mine = at;
            var img = await Ui.Thumb(list[at].Path, 2600); if (mine == at) picture.Source = img;
        }
        var bar_ = Ui.Row(Ui.Button("‹ Previous", () => Show_(at - 1)), Ui.Button("Next ›", () => Show_(at + 1)),
            Ui.Button("Open", () => Process.Start(new ProcessStartInfo(list[at].Path) { UseShellExecute = true })),
            Ui.Button("Show in folder", () => Process.Start("explorer.exe", $"/select,\"{list[at].Path}\"")), Ui.Button("Close", () => w.Close()));
        bar_.HorizontalAlignment = HorizontalAlignment.Center; bar_.Margin = new Thickness(0, 0, 0, 20);
        var panel = new DockPanel(); DockPanel.SetDock(bar_, Dock.Bottom); panel.Children.Add(bar_); panel.Children.Add(picture);
        w.Content = panel;
        w.KeyDown += (_, e) => { if (e.Key == Key.Escape) w.Close(); else if (e.Key == Key.Right) Show_(at + 1); else if (e.Key == Key.Left) Show_(at - 1); };
        Show_(at); w.ShowDialog();
    }

}
