using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace FaceOrbit;

/// <summary>Choose a folder, watch the photos orbit while they are read, then browse them by person.</summary>
public sealed class LibraryPage : DockPanel
{
    const int Tile = 176;
    readonly Window owner;
    readonly Share share;
    FaceEngine fast;
    readonly Library library = new();
    readonly Orbit orbit = new();
    FaceEngine engine;
    CancellationTokenSource sorting;
    readonly List<Person> picked = new();
    List<Shot> shown = new();
    int columns;
    string mode = "All";

    readonly TextBlock title = Ui.Text("Your photos, sorted by who is in them", 24, true), sub = Ui.Text("Choose a folder, or drop one on the window.", 13, mute: true);
    readonly ComboBox period = Ui.Combo(0, "Any time", "Last 30 days", "This year", "Last year", "Choose dates"), months = new() { MinWidth = 150 };
    readonly DatePicker from = new() { Margin = new Thickness(0, 0, 6, 0), Width = 130 }, to = new() { Margin = new Thickness(0, 0, 8, 0), Width = 130 };
    readonly Button choose, sort;
    readonly ProgressBar bar = new() { Height = 4, Background = Ui.Res("Line"), Foreground = Ui.Res("Amber"), BorderThickness = new Thickness(0), Visibility = Visibility.Collapsed };
    readonly Grid body = new();
    readonly StackPanel hero = new() { VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 28) };
    readonly DockPanel results = new() { Visibility = Visibility.Collapsed };
    readonly StackPanel people = new() { Orientation = Orientation.Horizontal };
    readonly TextBox name = new() { MinWidth = 180, FontSize = 20, FontWeight = FontWeights.SemiBold, Background = Brushes.Transparent, Foreground = Ui.Res("Ink"), CaretBrush = Ui.Res("Ink"), BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Ui.Res("Line"), ToolTip = "Type a name and press Enter" };
    readonly TextBlock count = Ui.Text("", 13, mute: true);
    readonly ListBox grid = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(24, 0, 10, 10) };
    readonly Button merge;

    public LibraryPage(Window window)
    {
        owner = window;
        share = new Share(() => library.People, Engine);
        choose = Ui.Button("Choose folder", Choose);
        sort = Ui.Button("Sort photos", () => { if (sorting != null) sorting.Cancel(); else _ = SortAsync(); }, true);
        sort.IsEnabled = false; sort.MinWidth = 130;
        from.Visibility = to.Visibility = Visibility.Collapsed;
        period.SelectionChanged += (_, _) => from.Visibility = to.Visibility = period.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;

        var head = new DockPanel { Margin = new Thickness(28, 22, 20, 14) };
        strict = new Slider { Minimum = 0.30, Maximum = 0.55, Value = 0.40, Width = 90, TickFrequency = 0.01, IsSnapToTickEnabled = true, Margin = new Thickness(0, 0, 10, 0), ToolTip = "Strictness: higher keeps look-alikes apart, lower joins more photos into one person" };
        model = Ui.Combo(0, "Fast", "Accurate"); model.MinWidth = 100; model.ToolTip = "Accurate finds people more reliably but is much slower";
        model.SelectionChanged += (_, _) => _ = UseModel(model.SelectedIndex == 1);
        var menu = new ContextMenu();
        void Entry(string label, Action run) { var m = new MenuItem { Header = label, Foreground = Brushes.Black }; m.Click += (_, _) => run(); menu.Items.Add(m); }
        Entry("Find me (selfie)", () => _ = FindMe());
        Entry("Share over Wi-Fi…", ShareWifi);
        Entry("Copy photos for WhatsApp", ToClipboard);
        Entry("Make album PDF…", () => _ = Album());
        Entry("Make reel…", () => _ = Reel());
        Entry("Who is missing", Missing);
        Entry("Best profile pictures (DP)", () => _ = Pictures(Features.Use.Dp));
        Entry("Status pictures 9:16", () => _ = Pictures(Features.Use.Status));
        Entry("Post pictures 4:5", () => _ = Pictures(Features.Use.Post));
        Entry("Check for update", () => Process.Start(new ProcessStartInfo("https://github.com/sambhav2405/face-orbit/releases/latest") { UseShellExecute = true }));
        Entry("About Face Orbit", () => MessageBox.Show(owner, "Face Orbit 2.0\nMade by Sambhav Jain\njainsambhav877@gmail.com\nsambhav2405.github.io/apps\n\nFace models: InsightFace (non-commercial research use). ONNX Runtime and QRCoder are open source. Photos stay on this laptop.", "About"));
        var more = Ui.Button("More  ▾", () => { });
        more.Click += (_, _) => { menu.PlacementTarget = more; menu.IsOpen = true; };
        var actions = Ui.Row(model, strict, period, from, to, more, choose, sort);
        actions.VerticalAlignment = VerticalAlignment.Center;
        SetDock(actions, Dock.Right); head.Children.Add(actions);
        head.Children.Add(new StackPanel { Children = { title, sub } });
        SetDock(head, Dock.Top); Children.Add(head);
        SetDock(bar, Dock.Top); Children.Add(bar);

        var big = Ui.Button("Choose a photo folder", Choose, true);
        big.Padding = new Thickness(28, 14, 28, 14); big.FontSize = 15; big.Margin = new Thickness(0);
        hero.Children.Add(big);

        // people, filters, photos
        var strip = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = people, Margin = new Thickness(22, 4, 14, 0) };
        strip.PreviewMouseWheel += (_, e) => { strip.ScrollToHorizontalOffset(strip.HorizontalOffset - e.Delta); e.Handled = true; };
        SetDock(strip, Dock.Top); results.Children.Add(strip);
        merge = Ui.Button("Merge people", Merge);
        merge.ToolTip = "Ctrl+click two or more faces first";
        var tools = Ui.Row(merge, Ui.Button("Copy to folder", () => _ = Export()), Ui.Button("ZIP", () => _ = Zip()), Ui.Button("Folders for everyone", () => _ = Everyone(), true));
        var line = new DockPanel { Margin = new Thickness(30, 10, 14, 8), LastChildFill = false };
        SetDock(tools, Dock.Right); line.Children.Add(tools);
        count.Margin = new Thickness(14, 0, 0, 0);
        line.Children.Add(Ui.Row(name, count));
        SetDock(line, Dock.Top); results.Children.Add(line);
        var filters = new DockPanel { Margin = new Thickness(30, 0, 22, 12), LastChildFill = false };
        var chips = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var m in new[] { "All", "Single", "Together", "Group", "Best", "Similar" })
        {
            var chip = new RadioButton { Content = m, Style = Ui.Style_("Chip"), GroupName = "mode", IsChecked = m == "All" };
            chip.ToolTip = m switch { "Single" => "Only that person in the photo", "Together" => "All chosen people in one photo", "Group" => "Three or more faces", "Best" => "The 20 clearest photos", "Similar" => "Near-identical shots, such as bursts", _ => "Every photo of the chosen people" };
            chip.Checked += (_, _) => { mode = m; Apply(); };
            chips.Children.Add(chip);
        }
        search.ToolTip = "Search: a name, single, together, group, best  /  अकेली, साथ, ग्रुप, बेस्ट";
        search.GotFocus += (_, _) => { if (search.Text == SearchHint) search.Text = ""; };
        search.TextChanged += (_, _) => Find();
        chips.Children.Add(search);
        filters.Children.Add(chips);
        SetDock(months, Dock.Right); filters.Children.Add(months);
        SetDock(filters, Dock.Top); results.Children.Add(filters);
        months.SelectionChanged += (_, _) => Apply();
        ScrollViewer.SetHorizontalScrollBarVisibility(grid, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetScrollUnit(grid, ScrollUnit.Pixel);
        var container = new Style(typeof(ListBoxItem));
        var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        container.Setters.Add(new Setter(Control.TemplateProperty, template));
        container.Setters.Add(new Setter(UIElement.FocusableProperty, false));
        grid.ItemContainerStyle = container;
        grid.SizeChanged += (_, _) => Layout_(false);
        results.Children.Add(grid);

        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Rename(); Keyboard.ClearFocus(); } };
        name.LostFocus += (_, _) => Rename();
        body.Children.Add(orbit); body.Children.Add(hero); body.Children.Add(results);
        Children.Add(body);
    }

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
        title.Text = Path.GetFileName(folder.TrimEnd('\\')) is { Length: > 0 } n ? n : folder;
        sub.Text = $"{library.Shots.Count} photos  ·  {folder}";
        sort.IsEnabled = library.Shots.Count > 0;
        results.Visibility = Visibility.Collapsed; hero.Visibility = Visibility.Collapsed; orbit.Visibility = Visibility.Visible;
        orbit.Clear();
        _ = FillOrbit(library.Shots.Take(60).Select(s => s.Path).ToList());
    }

    async Task FillOrbit(List<string> paths) { foreach (var p in paths) orbit.Add(await Ui.Thumb(p, 160)); }

    (DateTime?, DateTime?) Range()
    {
        var today = DateTime.Today;
        return period.SelectedIndex switch
        {
            1 => (today.AddDays(-30), today),
            2 => (new DateTime(today.Year, 1, 1), today),
            3 => (new DateTime(today.Year - 1, 1, 1), new DateTime(today.Year - 1, 12, 31)),
            4 => (from.SelectedDate, to.SelectedDate),
            _ => (null, null),
        };
    }

    public async Task SortAsync()
    {
        if (sorting != null) return;
        sorting = new CancellationTokenSource();
        sort.Content = "Stop"; choose.IsEnabled = false; bar.Visibility = Visibility.Visible; bar.Value = 0;
        results.Visibility = Visibility.Collapsed; orbit.Visibility = Visibility.Visible; hero.Visibility = Visibility.Collapsed;
        sub.Text = "Getting ready…";
        var (a, b) = Range();
        IProgress<(int, int)> report = new Progress<(int, int)>(p => { bar.Maximum = p.Item2; bar.Value = p.Item1; sub.Text = $"Reading faces  {p.Item1} of {p.Item2}"; });
        var token = sorting.Token;
        var strictness = (float)strict.Value;
        try
        {
            await Task.Run(() =>
            {
                Engine();
                int last = Environment.TickCount;
                library.Strictness = strictness;
                library.Sort(engine, a, b, (d, n) => { if (d == n || Environment.TickCount - last > 100) { last = Environment.TickCount; report.Report((d, n)); } }, token);
            });
            ShowPeople();
            sub.Text = $"{library.People.Count} people" + (token.IsCancellationRequested ? "  ·  stopped early" : "  ·  Ctrl+click faces to see them together");
        }
        catch (Exception ex) { sub.Text = "Could not sort"; MessageBox.Show(owner, ex.Message, "Face Orbit"); }
        finally { sorting.Dispose(); sorting = null; sort.Content = "Sort photos"; choose.IsEnabled = true; bar.Visibility = Visibility.Collapsed; }
    }

    void ShowPeople()
    {
        people.Children.Clear(); picked.Clear();
        if (library.People.Count == 0) { sub.Text = "No faces found in these photos."; return; }
        orbit.Visibility = Visibility.Collapsed; results.Visibility = Visibility.Visible; Ui.FadeIn(results);
        foreach (var p in library.People)
        {
            var face = new Ellipse { Width = 82, Height = 82, Fill = Ui.Res("Card"), StrokeThickness = 3, Stroke = Brushes.Transparent };
            var label = Ui.Text(p.Name, 12.5, true); label.TextWrapping = TextWrapping.NoWrap; label.TextTrimming = TextTrimming.CharacterEllipsis; label.MaxWidth = 96; label.HorizontalAlignment = HorizontalAlignment.Center; label.Margin = new Thickness(0, 6, 0, 0);
            var n = Ui.Text($"{p.Photos.Count}", 11, mute: true); n.HorizontalAlignment = HorizontalAlignment.Center;
            var card = new StackPanel { Width = 104, Margin = new Thickness(4, 0, 4, 8), Cursor = Cursors.Hand, Background = Brushes.Transparent, Tag = p, Children = { face, label, n } };
            card.MouseLeftButtonUp += (_, _) => Pick(p, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
            people.Children.Add(card);
            var cover = p;
            _ = Ui.Thumb(cover.Cover.Path, 0, cover.CoverBox).ContinueWith(t => { if (t.Result != null) face.Fill = new ImageBrush(t.Result) { Stretch = Stretch.UniformToFill }; }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        Pick(library.People[0], false);
    }

    void Pick(Person p, bool add)
    {
        if (!add) { picked.Clear(); picked.Add(p); }
        else if (!picked.Remove(p)) picked.Add(p);
        if (picked.Count == 0) picked.Add(p);
        foreach (StackPanel card in people.Children) ((Ellipse)card.Children[0]).Stroke = picked.Contains((Person)card.Tag) ? Ui.Res("Amber") : Brushes.Transparent;
        name.Text = picked.Count == 1 ? picked[0].Name : string.Join(" + ", picked.Select(x => x.Name));
        name.IsReadOnly = picked.Count != 1;
        merge.IsEnabled = picked.Count > 1;
        var keys = picked.SelectMany(x => x.Photos).Select(s => new DateTime(s.Taken.Year, s.Taken.Month, 1)).Distinct().OrderByDescending(d => d).ToList();
        months.Items.Clear(); months.Items.Add("All months");
        foreach (var d in keys) months.Items.Add(d.ToString("MMMM yyyy"));
        months.SelectedIndex = 0;
        Apply();
    }

    async void Apply()
    {
        if (picked.Count == 0) return;
        var serial = ++applied;
        IEnumerable<Shot> list = picked.SelectMany(p => p.Photos).Distinct();
        list = mode switch
        {
            "Single" => list.Where(s => s.Faces.Count == 1),
            "Together" => list.Where(s => picked.All(p => p.Photos.Contains(s)) && s.Faces.Count > 1),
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
        int n = Math.Max(1, (int)((grid.ActualWidth > 0 ? grid.ActualWidth - 24 : 900) / (Tile + 8)));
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
            var box = new Border { Width = Tile, Height = Tile, Margin = new Thickness(4), CornerRadius = new CornerRadius(14), Background = Ui.Res("Card"), Cursor = Cursors.Hand, Tag = s, ToolTip = $"{Path.GetFileName(s.Path)}  ·  {s.Taken:d MMM yyyy}\nClick to open, right-click to show in folder", RenderTransformOrigin = new Point(.5, .5), RenderTransform = new ScaleTransform(1, 1) };
            box.MouseEnter += (_, _) => Grow(box, 1.035);
            box.MouseLeave += (_, _) => Grow(box, 1);
            box.MouseLeftButtonUp += (_, _) => View(shown.IndexOf(s));
            box.MouseRightButtonUp += (_, _) => Process.Start("explorer.exe", $"/select,\"{s.Path}\"");
            row.Children.Add(box);
        }
        bool loaded = false;
        row.Loaded += async (_, _) =>                       // pictures are read only for rows that come on screen
        {
            if (loaded) return;
            loaded = true;
            foreach (Border box in row.Children) { var img = await Ui.Thumb(((Shot)box.Tag).Path, 420); if (img != null) box.Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill }; }
        };
        return row;
    }

    static void Grow(Border b, double to) => ((ScaleTransform)b.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty, new System.Windows.Media.Animation.DoubleAnimation(to, TimeSpan.FromMilliseconds(120))) ;

    void Rename()
    {
        var n = name.Text.Trim();
        if (picked.Count != 1 || n.Length == 0 || n == picked[0].Name) return;
        library.Rename(picked[0], n);
        foreach (StackPanel card in people.Children) if (card.Tag == picked[0]) ((TextBlock)card.Children[1]).Text = n;
    }

    void Merge()
    {
        if (picked.Count < 2) return;
        if (MessageBox.Show(owner, $"Join {picked.Count} people into one?", "Face Orbit", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var keep = picked.OrderByDescending(p => p.Photos.Count).First();
        foreach (var other in picked.Where(p => p != keep).ToList()) library.Merge(keep, other);
        ShowPeople();
    }

    static string Safe(string n) => string.Join("_", n.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.');

    static void Copy(IEnumerable<Shot> shots, string target)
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
    readonly Slider strict; readonly ComboBox model;
    readonly TextBox search = Shell.Input(230, SearchHint);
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
        foreach (var chip in ((StackPanel)search.Parent).Children.OfType<RadioButton>()) if ((string)chip.Content == wanted && (q.Length > 0 || wanted == "All")) chip.IsChecked = true;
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
        var panel = new DockPanel(); SetDock(bar_, Dock.Bottom); panel.Children.Add(bar_); panel.Children.Add(picture);
        w.Content = panel;
        w.KeyDown += (_, e) => { if (e.Key == Key.Escape) w.Close(); else if (e.Key == Key.Right) Show_(at + 1); else if (e.Key == Key.Left) Show_(at - 1); };
        Show_(at); w.ShowDialog();
    }

}
