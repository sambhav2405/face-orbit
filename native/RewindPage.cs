using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace FaceOrbit;

/// <summary>Choose a folder, pick photos yourself (or let the app), choose a look, make a poster or a video.</summary>
public sealed class RewindPage : DockPanel
{
    readonly Shell shell;
    string folder, music;
    Look look = Rewind.Looks[0];
    List<(string Path, DateTime Taken)> all = new();
    readonly List<string> chosen = new();
    readonly Dictionary<string, DateTime> when = new();
    readonly ComboBox who = new() { MinWidth = 140, Margin = new Thickness(0, 0, 8, 0) };
    readonly ComboBox month = new() { MinWidth = 150, Margin = new Thickness(0, 0, 8, 0) }, size = Ui.Combo(0, "Story / Reel 1080×1920", "4K story 2160×3840", "Square 1080", "Wide 1920×1080");
    readonly TextBox words = new() { Text = "REWIND", Width = 190, Padding = new Thickness(10, 8, 10, 8), Background = Ui.Res("Card"), Foreground = Ui.Res("Ink"), CaretBrush = Ui.Res("Ink"), BorderThickness = new Thickness(0), MaxLength = 16, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 8, 0) };
    readonly WrapPanel tiles = new();
    readonly TextBlock status = Ui.Text("Choose a folder of photos to begin.", mute: true);
    readonly ProgressBar bar = new() { Height = 6, Maximum = 1, Background = Ui.Res("Line"), Foreground = Ui.Res("Amber"), BorderThickness = new Thickness(0), Margin = new Thickness(0, 8, 0, 8) };
    readonly Button video, poster, auto;
    readonly StackPanel looks = new() { Orientation = Orientation.Horizontal };
    CancellationTokenSource making;

    public RewindPage(Shell owner)
    {
        shell = owner;
        video = Ui.Button("Make video", () => _ = Make(true), true);
        poster = Ui.Button("Make poster", () => _ = Make(false));
        auto = Ui.Button("Auto pick", AutoPick);
        video.IsEnabled = poster.IsEnabled = auto.IsEnabled = false;

        var head = new StackPanel { Margin = new Thickness(32, 24, 24, 0) };
        head.Children.Add(Ui.Text("Year rewind", 26, true));
        head.Children.Add(Ui.Text("Pick up to 12 photos, choose a look, and make a video or a poster for your status.", mute: true));
        foreach (var l in Rewind.Looks)
        {
            var swatch = new Border { Height = 46, CornerRadius = new CornerRadius(10), Background = new LinearGradientBrush(l.Top, l.Bottom, 45), Child = new TextBlock { Text = "2026", FontFamily = new FontFamily(l.Font), FontSize = 20, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(l.Ink), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            var card = new Border { Width = 168, Padding = new Thickness(8), Margin = new Thickness(0, 14, 10, 12), CornerRadius = new CornerRadius(16), Background = Ui.Res("Panel"), BorderThickness = new Thickness(2), Cursor = Cursors.Hand, Tag = l, Child = new StackPanel { Children = { swatch, Ui.Text(l.Name, 13.5, true), Ui.Text(l.Note, 11, mute: true) } } };
            card.MouseLeftButtonUp += (_, _) => { look = l; Outline(); };
            looks.Children.Add(card);
        }
        head.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = looks });
        Outline();
        var options = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        foreach (FrameworkElement e in new FrameworkElement[] { Ui.Button("Choose folder", Choose), who, month, words, size, Ui.Button("Select, share or save", Pick), Ui.Button("Add music", Music), auto, Ui.Button("Clear", () => { chosen.Clear(); Marks(); }) }) { e.VerticalAlignment = VerticalAlignment.Center; e.Margin = new Thickness(0, 0, 8, 8); options.Children.Add(e); }
        head.Children.Add(options);
        month.Items.Add("All months"); month.SelectedIndex = 0; month.SelectionChanged += (_, _) => Show_();
        who.Items.Add("Everyone"); who.SelectedIndex = 0;
        who.DropDownOpened += (_, _) => People();
        who.SelectionChanged += (_, _) => { if (who.SelectedIndex >= 0 && !filling) { Months(); Show_(); } };
        SetDock(head, Dock.Top); Children.Add(head);

        var foot = new StackPanel { Margin = new Thickness(32, 0, 24, 18) };
        foot.Children.Add(bar);
        var line = new DockPanel { LastChildFill = false };
        var buttons = Ui.Row(poster, video, Ui.Button("Open videos folder", () => { Directory.CreateDirectory(Out); Process.Start(new ProcessStartInfo(Out) { UseShellExecute = true }); }));
        SetDock(buttons, Dock.Right); line.Children.Add(buttons); line.Children.Add(status);
        foot.Children.Add(line);
        SetDock(foot, Dock.Bottom); Children.Add(foot);
        Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = tiles, Margin = new Thickness(28, 0, 14, 8) });
    }

    static string Out => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Face Orbit Rewind");
    void Outline() { foreach (Border b in looks.Children) b.BorderBrush = (Look)b.Tag == look ? Ui.Res("Amber") : Brushes.Transparent; }
    void Music() { var f = new OpenFileDialog { Filter = "Music|*.mp3;*.m4a;*.wav;*.aac" }; if (f.ShowDialog(shell) == true) { music = f.FileName; status.Text = "Music: " + Path.GetFileName(music); } }

    void Choose()
    {
        var f = new OpenFolderDialog { Title = "Choose the folder with your photos" };
        if (f.ShowDialog(shell) != true) return;
        folder = f.FolderName;
        var library = new Library();
        try { library.Open(folder); } catch (Exception ex) { status.Text = ex.Message; return; }
        all = library.Shots.Select(s => (s.Path, s.Taken)).ToList();
        chosen.Clear(); who.SelectedIndex = 0;
        Months(); Show_();
    }

    bool filling;
    /// <summary>Names come from the folder sorted on the first page.</summary>
    void People()
    {
        var list = shell.Library.People.OrderByDescending(p => p.Photos.Count).ToList();
        if (who.Items.Count == list.Count + 1 && list.Select(p => p.Name).SequenceEqual(who.Items.OfType<ComboBoxItem>().Select(i => ((Person)i.Tag).Name))) return;
        var named = (who.SelectedItem as ComboBoxItem)?.Tag;
        filling = true;
        who.Items.Clear(); who.Items.Add("Everyone");
        foreach (var p in list) who.Items.Add(new ComboBoxItem { Content = $"{p.Name}  ({p.Photos.Count})", Tag = p, Foreground = Brushes.Black });
        who.SelectedItem = who.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag == named) ?? who.Items[0];
        filling = false;
        if (list.Count == 0) status.Text = "To pick by person, first sort your folder on the first page.";
    }
    /// <summary>The chosen person's photos, or everything in the folder opened here.</summary>
    List<(string Path, DateTime Taken)> Source() =>
        (who.SelectedItem as ComboBoxItem)?.Tag is Person p ? p.Photos.Select(s => (s.Path, s.Taken)).OrderByDescending(s => s.Taken).ToList() : all;
    static bool InPeriod(DateTime taken, string period) =>
        period == null || period == "All months" || (period.StartsWith("All of ") ? period.EndsWith(taken.Year.ToString()) : taken.ToString("MMMM yyyy") == period);
    List<(string Path, DateTime Taken)> Pool() => Source().Where(s => InPeriod(s.Taken, month.SelectedItem as string)).ToList();
    void Months()
    {
        var from = Source();
        month.Items.Clear(); month.Items.Add("All months");
        foreach (var y in from.Select(s => s.Taken.Year).Distinct().OrderByDescending(y => y)) month.Items.Add($"All of {y}");
        foreach (var m in from.Select(s => new DateTime(s.Taken.Year, s.Taken.Month, 1)).Distinct().OrderByDescending(d => d)) month.Items.Add(m.ToString("MMMM yyyy"));
        month.SelectedIndex = 0; auto.IsEnabled = from.Count > 0;
    }
    void Pick()
    {
        var list = Pool();
        if (list.Count == 0) { status.Text = "Choose a folder or a person first."; return; }
        var name = (who.SelectedItem as ComboBoxItem)?.Tag is Person p ? p.Name : "Everyone";
        var period = month.SelectedIndex > 0 ? ((string)month.SelectedItem).Replace("All of ", "") : "all";
        SelectPhotos.Show(shell, $"{name} {period}", list.OrderBy(s => s.Taken).ToList());
    }

    void Show_()
    {
        tiles.Children.Clear();
        var list = Pool().Take(300).ToList();
        foreach (var s in Source()) when[s.Path] = s.Taken;
        foreach (var s in list)
        {
            var mark = new TextBlock { FontWeight = FontWeights.Bold, FontSize = 13, Foreground = Brushes.Black, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var badge = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = Ui.Res("Amber"), Child = mark, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8) };
            var box = new Border { Width = 148, Height = 148, Margin = new Thickness(4), CornerRadius = new CornerRadius(12), Background = Ui.Res("Card"), BorderThickness = new Thickness(3), Cursor = Cursors.Hand, Tag = s.Path, Child = badge, ToolTip = s.Taken.ToString("d MMM yyyy") };
            box.MouseLeftButtonUp += (_, _) => Toggle(s.Path);
            tiles.Children.Add(box);
            _ = Fill(box, s.Path);
        }
        Marks();
    }
    static async Task Fill(Border box, string path) { var img = await Ui.Thumb(path, 320); if (img != null) box.Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill }; }

    void Toggle(string path)
    {
        if (!chosen.Remove(path)) { if (chosen.Count >= 12) { status.Text = "12 photos at most. Click one to take it out."; return; } chosen.Add(path); }
        Marks();
    }
    void Marks()
    {
        var order = chosen.OrderBy(p => when[p]).ToList();
        foreach (Border b in tiles.Children)
        {
            int i = order.IndexOf((string)b.Tag);
            b.BorderBrush = i >= 0 ? Ui.Res("Amber") : Brushes.Transparent;
            var badge = (Border)b.Child; badge.Visibility = i >= 0 ? Visibility.Visible : Visibility.Collapsed; ((TextBlock)badge.Child).Text = $"{i + 1}";
        }
        video.IsEnabled = poster.IsEnabled = chosen.Count >= 3 && making == null;
        if (folder != null || who.SelectedIndex > 0) status.Text = $"{chosen.Count} of 12 chosen" + (chosen.Count < 3 ? "  ·  choose at least 3" : "");
    }
    /// <summary>Faces in one photo, as fractions of its width and height. None if the face finder cannot run.</summary>
    static List<System.Windows.Rect> FacesIn(FaceEngine engine, BitmapSource img)
    {
        try
        {
            var pixels = Images.Pixels(img);
            return engine.Detect(pixels).Select(f => new System.Windows.Rect(new System.Windows.Point(f.X1 / pixels.W, f.Y1 / pixels.H), new System.Windows.Point(f.X2 / pixels.W, f.Y2 / pixels.H))).ToList();
        }
        catch { return new(); }
    }
    FaceEngine Finder_() { try { return shell.Library.FastEngine(); } catch { return null; } }

    /// <summary>Spread over the months (or the days of the chosen month); in each, the sharpest photos with faces.
    /// Screenshots are left out, and of two near-identical photos only one is taken.</summary>
    async void AutoPick()
    {
        auto.IsEnabled = false; status.Text = "Looking for the best photos…";
        var period = month.SelectedItem as string; bool oneMonth = month.SelectedIndex > 0 && !period.StartsWith("All of "); var from = (folder, who.SelectedItem, period);
        var source = Source(); var pool = source.Where(s => InPeriod(s.Taken, period) && !s.Path.Contains("screenshot", StringComparison.OrdinalIgnoreCase)).ToList();
        try
        {
            var picked = await Task.Run(() =>
            {
                var engine = Finder_();
                var groups = pool.GroupBy(s => oneMonth ? s.Taken.Date : new DateTime(s.Taken.Year, s.Taken.Month, 1)).OrderByDescending(g => g.Key).ToList();
                if (!oneMonth) groups = groups.Take(12).ToList();
                if (groups.Count > 12) groups = Enumerable.Range(0, 12).Select(i => groups[i * groups.Count / 12]).ToList();
                var ranked = groups.Select(g =>
                {
                    var list = g.ToList(); int n = Math.Min(list.Count, groups.Count < 4 ? 40 : 10);
                    var shots = Enumerable.Range(0, n).Select(i => list[i * list.Count / n].Path).Select(p =>
                    {
                        var shot = new Shot { Path = p };
                        if (engine != null) try { shot.Boxes = FacesIn(engine, Images.Load(p, 640)).Select(r => new[] { (float)r.Left, (float)r.Top, (float)r.Right, (float)r.Bottom }).ToList(); } catch { }
                        return shot;
                    }).ToList();
                    var best = Features.Best(shots, shots.Count);
                    // of near-identical photos only the best one (the first met) stays
                    var kept = new List<(string Path, ulong? Hash)>();
                    foreach (var s in best)
                    {
                        var hash = Features.Hash(s.Path);
                        if (kept.All(k => hash == null || k.Hash == null || System.Numerics.BitOperations.PopCount(hash.Value ^ k.Hash.Value) > 8)) kept.Add((s.Path, hash));
                    }
                    return kept.Select(s => s.Path).ToList();
                }).ToList();
                var result = new List<string>();
                for (int round = 0; result.Count < 12 && ranked.Any(r => r.Count > round); round++)
                    foreach (var r in ranked) if (r.Count > round && result.Count < 12) result.Add(r[round]);
                // a video needs three: a folder of look-alikes is topped up
                foreach (var s in pool) if (result.Count < 3 && !result.Contains(s.Path)) result.Add(s.Path);
                return result;
            });
            if (Equals(from, (folder, who.SelectedItem, month.SelectedItem as string))) { chosen.Clear(); chosen.AddRange(picked); Marks(); }
        }
        catch (Exception ex) { status.Text = "Could not pick: " + ex.Message; }
        auto.IsEnabled = Source().Count > 0;
    }

    static string Ffmpeg() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Select(d => Path.Combine(d, "ffmpeg.exe")).Append(Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe")).FirstOrDefault(File.Exists);

    async Task Make(bool wantVideo)
    {
        if (making != null) { making.Cancel(); return; }
        var ff = Ffmpeg();
        if (wantVideo && ff == null) { status.Text = "Making a video needs the free tool ffmpeg, which is not installed. The poster works without it."; return; }
        making = new CancellationTokenSource(); video.Content = "Stop"; poster.IsEnabled = false; bar.Value = 0; status.Text = "Preparing photos…";
        var list = chosen.Select(p => (Path: p, Taken: when[p])).OrderBy(a => a.Taken).ToList();
        var (w, h) = size.SelectedIndex switch { 1 => (2160, 3840), 2 => (1080, 1080), 3 => (1920, 1080), _ => (1080, 1920) };
        var chosenLook = look; var headline = words.Text.Trim().ToUpperInvariant(); var year = list.Max(a => a.Taken.Year);
        var token = making.Token; var tune = music;
        IProgress<double> report = new Progress<double>(p => { bar.Value = p; status.Text = $"Making the video… {p:P0}"; });
        var done = new TaskCompletionSource<string>();
        var worker = new Thread(() =>                      // drawing needs a thread of its own
        {
            try
            {
                var photos = list.Select(a => (Images.Load(a.Path, Math.Max(w, h)), a.Taken)).ToList();
                var engine = Finder_();
                var faces = photos.Select(p => engine == null ? new() : FacesIn(engine, p.Item1)).ToList();
                var rewind = new Rewind(chosenLook, w, h, year, headline, photos, faces);
                Directory.CreateDirectory(Out);
                var file = Path.Combine(Out, $"Rewind_{year}_{chosenLook.Name}_{DateTime.Now:HHmmss}" + (wantVideo ? ".mp4" : ".jpg"));
                if (wantVideo) rewind.SaveVideo(ff, file, tune, report.Report, token); else rewind.SavePoster(file);
                done.SetResult(file);
            }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA); worker.Start();
        try
        {
            var file = await done.Task;
            if (!token.IsCancellationRequested) { bar.Value = 1; status.Text = "Saved: " + Path.GetFileName(file); Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }); }
            else status.Text = "Stopped";
        }
        catch (Exception ex) { status.Text = "Could not make it: " + ex.Message; }
        making.Dispose(); making = null; video.Content = "Make video"; video.IsEnabled = poster.IsEnabled = chosen.Count >= 3;
    }
}
