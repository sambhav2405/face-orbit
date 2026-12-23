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
        foreach (FrameworkElement e in new FrameworkElement[] { Ui.Button("Choose folder", Choose), month, words, size, Ui.Button("Add music", Music), auto, Ui.Button("Clear", () => { chosen.Clear(); Marks(); }) }) { e.VerticalAlignment = VerticalAlignment.Center; e.Margin = new Thickness(0, 0, 8, 8); options.Children.Add(e); }
        head.Children.Add(options);
        month.Items.Add("All months"); month.SelectedIndex = 0; month.SelectionChanged += (_, _) => Show_();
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
        chosen.Clear(); month.Items.Clear(); month.Items.Add("All months");
        foreach (var m in all.Select(s => new DateTime(s.Taken.Year, s.Taken.Month, 1)).Distinct().OrderByDescending(d => d)) month.Items.Add(m.ToString("MMMM yyyy"));
        month.SelectedIndex = 0; auto.IsEnabled = all.Count > 0;
        Show_();
    }

    void Show_()
    {
        tiles.Children.Clear();
        var list = all.Where(s => month.SelectedIndex <= 0 || s.Taken.ToString("MMMM yyyy") == (string)month.SelectedItem).Take(300).ToList();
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
        var order = chosen.OrderBy(p => all.First(a => a.Path == p).Taken).ToList();
        foreach (Border b in tiles.Children)
        {
            int i = order.IndexOf((string)b.Tag);
            b.BorderBrush = i >= 0 ? Ui.Res("Amber") : Brushes.Transparent;
            var badge = (Border)b.Child; badge.Visibility = i >= 0 ? Visibility.Visible : Visibility.Collapsed; ((TextBlock)badge.Child).Text = $"{i + 1}";
        }
        video.IsEnabled = poster.IsEnabled = chosen.Count >= 3 && making == null;
        if (folder != null) status.Text = $"{chosen.Count} of 12 chosen" + (chosen.Count < 3 ? "  ·  choose at least 3" : "");
    }
    void AutoPick()
    {
        chosen.Clear();
        var months = all.GroupBy(s => new DateTime(s.Taken.Year, s.Taken.Month, 1)).OrderByDescending(g => g.Key).Take(12).ToList();
        foreach (var g in months) chosen.Add(g.ElementAt(g.Count() / 2).Path);
        foreach (var s in all.Where((_, i) => i % Math.Max(1, all.Count / 12) == 0)) if (chosen.Count < 12 && !chosen.Contains(s.Path)) chosen.Add(s.Path);
        Marks();
    }

    static string Ffmpeg() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Select(d => Path.Combine(d, "ffmpeg.exe")).Append(Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe")).FirstOrDefault(File.Exists);

    async Task Make(bool wantVideo)
    {
        if (making != null) { making.Cancel(); return; }
        var ff = Ffmpeg();
        if (wantVideo && ff == null) { status.Text = "Making a video needs the free tool ffmpeg, which is not installed. The poster works without it."; return; }
        making = new CancellationTokenSource(); video.Content = "Stop"; poster.IsEnabled = false; bar.Value = 0; status.Text = "Preparing photos…";
        var list = chosen.Select(p => all.First(a => a.Path == p)).OrderBy(a => a.Taken).ToList();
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
                var rewind = new Rewind(chosenLook, w, h, year, headline, photos);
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
