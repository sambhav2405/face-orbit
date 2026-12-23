using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Media.Ocr;

namespace FaceOrbit;

/// <summary>Find screenshots and papers by the words written in them (read by Windows itself, on this laptop).</summary>
public sealed class TextPage : DockPanel
{
    readonly Shell shell;
    readonly TextBox query = Shell.Input(420, "");
    readonly TextBlock status = Ui.Text("Choose your screenshots or documents folder. Nothing is uploaded.", mute: true);
    readonly WrapPanel tiles = new();
    readonly List<(string Path, string Text)> read = new();
    CancellationTokenSource work;

    public TextPage(Shell owner)
    {
        shell = owner;
        var head = new StackPanel { Margin = new Thickness(32, 26, 32, 10) };
        head.Children.Add(Ui.Text("Search words inside pictures", 26, true));
        var row = Ui.Row(Ui.Button("Choose folder", () => _ = Read(), true), Ui.Button("Stop", () => work?.Cancel()), query); row.Margin = new Thickness(0, 14, 0, 10);
        head.Children.Add(row);
        var hindi = OcrEngine.IsLanguageSupported(new Windows.Globalization.Language("hi"));
        head.Children.Add(status);
        if (!hindi) head.Children.Add(Ui.Text("To read Hindi too, add the Hindi language pack in Windows Settings > Time & language.", 12, mute: true));
        query.TextChanged += (_, _) => Search();
        SetDock(head, Dock.Top); Children.Add(head);
        Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = tiles, Margin = new Thickness(28, 0, 14, 10) });
    }

    async Task Read()
    {
        var dialog = new OpenFolderDialog { Title = "Folder with screenshots or papers" };
        if (work != null || dialog.ShowDialog(shell) != true) return;
        work = new CancellationTokenSource(); read.Clear(); tiles.Children.Clear();
        var token = work.Token;
        try
        {
            var engines = new List<OcrEngine> { OcrEngine.TryCreateFromUserProfileLanguages() };
            foreach (var tag in new[] { "hi", "en-US" }) { var l = new Windows.Globalization.Language(tag); if (OcrEngine.IsLanguageSupported(l)) engines.Add(OcrEngine.TryCreateFromLanguage(l)); }
            engines = engines.Where(e => e != null).DistinctBy(e => e.RecognizerLanguage.LanguageTag).ToList();
            if (engines.Count == 0) throw new InvalidOperationException("Windows has no text reader installed (add a language pack).");
            var library = new Library(); await Task.Run(() => library.Open(dialog.FolderName));
            int n = 0;
            foreach (var s in library.Shots)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var bytes = await Task.Run(() =>
                    {
                        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(Images.Load(s.Path, 2000)));
                        using var m = new MemoryStream(); enc.Save(m); return m.ToArray();
                    });
                    using var stream = new MemoryStream(bytes).AsRandomAccessStream();
                    var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
                    using var picture = await decoder.GetSoftwareBitmapAsync();
                    var words = "";
                    foreach (var e in engines) words += " " + (await e.RecognizeAsync(picture)).Text;
                    if (words.Trim().Length > 0) read.Add((s.Path, words));
                }
                catch (Exception e) when (e is not OperationCanceledException) { }
                if (++n % 5 == 0 || n == library.Shots.Count) { status.Text = $"Reading {n} of {library.Shots.Count} (you can already search)"; Search(); }
            }
            status.Text = $"{read.Count} of {n} pictures have words in them. Type a word above.";
        }
        catch (OperationCanceledException) { status.Text = $"Stopped. {read.Count} pictures read."; }
        catch (Exception e) { status.Text = e.Message; }
        work.Dispose(); work = null; Search();
    }

    // people spell Indian document names many ways; any spelling finds all of them
    static readonly string[][] Same = { new[] { "aadhaar", "aadhar", "adhar", "adhaar", "आधार" }, new[] { "receipt", "रसीद", "raseed" }, new[] { "marksheet", "mark sheet", "marks sheet", "अंकतालिका" }, new[] { "pan", "permanent account number" } };
    static bool Matches(string text, string search)
    {
        var words = search.ToLowerInvariant().Normalize().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 1 && words.Any(w => Same.Any(g => g.Contains(w)))) words.RemoveAll(w => w is "card" or "कार्ड");
        text = " " + text.ToLowerInvariant().Normalize() + " ";
        return words.Count > 0 && words.All(w => (Same.FirstOrDefault(g => g.Contains(w)) ?? new[] { w }).Any(f => text.Contains(f == "pan" ? " pan " : f)));
    }

    void Search()
    {
        tiles.Children.Clear();
        var q = query.Text.Trim();
        if (q.Length == 0) return;
        foreach (var (path, _) in read.Where(r => Matches(r.Text, q)).Take(200))
        {
            var box = new Border { Width = 170, Height = 220, Margin = new Thickness(5), CornerRadius = new CornerRadius(12), Background = Ui.Res("Card"), Cursor = System.Windows.Input.Cursors.Hand, ToolTip = Path.GetFileName(path) + "\nClick to open, right-click to show in folder" };
            box.MouseLeftButtonUp += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            box.MouseRightButtonUp += (_, _) => System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
            tiles.Children.Add(box);
            _ = Fill(box, path);
        }
    }
    static async Task Fill(Border box, string path) { var img = await Ui.Thumb(path, 400); if (img != null) box.Background = new ImageBrush(img) { Stretch = Stretch.Uniform }; }
}

/// <summary>Take a selfie (or choose a photo of a face) to find that person.</summary>
public static class Selfie
{
    public static async Task<string> Ask(Window owner)
    {
        var w = new Window { Title = "Find me", Width = 420, SizeToContent = SizeToContent.Height, Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Ui.Res("Panel"), Foreground = Ui.Res("Ink"), ResizeMode = ResizeMode.NoResize };
        string result = null;
        var note = Ui.Text("Look at the camera. The picture is used once and not kept.", mute: true);
        var camera = Ui.Button("Take selfie", () => { }, true);
        camera.Click += async (_, _) =>
        {
            camera.IsEnabled = false;
            try
            {
                using var capture = new MediaCapture();
                await capture.InitializeAsync(new MediaCaptureInitializationSettings { StreamingCaptureMode = StreamingCaptureMode.Video });
                for (int i = 3; i > 0; i--) { note.Text = $"Smile… {i}"; await Task.Delay(800); }
                var file = Path.Combine(Path.GetTempPath(), "faceorbit-selfie.jpg");
                using (var memory = new Windows.Storage.Streams.InMemoryRandomAccessStream())
                {
                    await capture.CapturePhotoToStreamAsync(ImageEncodingProperties.CreateJpeg(), memory);
                    memory.Seek(0);
                    using var output = File.Create(file);
                    await memory.AsStreamForRead().CopyToAsync(output);
                }
                result = file; w.Close();
            }
            catch (Exception e) { note.Text = "The camera could not be used: " + e.Message; camera.IsEnabled = true; }
        };
        var pick = Ui.Button("Choose a photo", () => { var f = new OpenFileDialog { Filter = "Photos|*.jpg;*.jpeg;*.png;*.bmp;*.webp" }; if (f.ShowDialog(w) == true) { result = f.FileName; w.Close(); } });
        var row = Ui.Row(camera, pick); row.Margin = new Thickness(0, 16, 0, 0);
        w.Content = new StackPanel { Margin = new Thickness(24), Children = { Ui.Text("Find me", 22, true), note, row } };
        w.ShowDialog();
        await Task.CompletedTask;
        return result;
    }
}
