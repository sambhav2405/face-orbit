using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FaceOrbit;

public sealed record Look(string Name, string Note, Color Top, Color Bottom, Color Ink, Color Frame, string Font, double Seconds);

/// <summary>Draws the year rewind: a poster, and a video (title, slow zoom on each photo with its month, the poster).</summary>
public sealed class Rewind
{
    static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    public static readonly Look[] Looks =
    {
        new("Wrapped", "Loud colour, big words, quick cuts", C("#FF5C93"), C("#FFD60A"), C("#141414"), C("#141414"), "Impact", 1.3),
        new("Film", "Warm cinema look, slow zoom", C("#2A1D12"), C("#0C0907"), C("#FFF1DC"), C("#66FFF1DC"), "Georgia", 2.4),
        new("Scrapbook", "Paper board, printed photos", C("#F1E6CC"), C("#E2D1AC"), C("#3C2F28"), C("#FCFAF5"), "Segoe Print", 2.0),
        new("Neon night", "Dark with glowing edges", C("#0A0A22"), C("#1D0B33"), C("#EFFAFF"), C("#00FFDC"), "Segoe UI Black", 1.5),
        new("Clean", "Bright and airy", C("#FFFFFF"), C("#F1EEE8"), C("#23232A"), C("#FFFFFF"), "Segoe UI Light", 1.9),
    };

    readonly Look look; readonly int w, h, year; readonly string words;
    readonly List<(BitmapSource Image, DateTime Taken)> photos;
    public Rewind(Look look, int w, int h, int year, string words, List<(BitmapSource, DateTime)> photos) { this.look = look; this.w = w; this.h = h; this.year = year; this.words = words; this.photos = photos; }

    static double Ease(double p) { p = Math.Clamp(p, 0, 1); return p * p * (3 - 2 * p); }
    void Write(DrawingContext d, string text, double size, double y, double opacity = 1)
    {
        var f = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily(look.Font), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), size, new SolidColorBrush(look.Ink), 1);
        if (f.Width > w * 0.92) f.SetFontSize(size * w * 0.92 / f.Width);
        d.PushOpacity(opacity); d.DrawText(f, new Point((w - f.Width) / 2, y - f.Height / 2)); d.Pop();
    }
    void Back(DrawingContext d) => d.DrawRectangle(new LinearGradientBrush(look.Top, look.Bottom, 90), null, new Rect(0, 0, w, h));

    void Photo(DrawingContext d, BitmapSource img, Rect box, double zoom, double pan, double opacity)
    {
        double k = w / 1080.0, radius = look.Name == "Scrapbook" ? 4 * k : 34 * k;
        d.PushOpacity(opacity);
        if (look.Name == "Scrapbook") { var paper = box; paper.Inflate(22 * k, 22 * k); paper.Height += 40 * k; d.DrawRectangle(new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)), null, Rect.Offset(paper, 8 * k, 12 * k)); d.DrawRectangle(new SolidColorBrush(look.Frame), null, paper); }
        else d.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(70, 0, 0, 0)), null, Rect.Offset(box, 0, 14 * k), radius, radius);
        d.PushClip(new RectangleGeometry(box, radius, radius));
        double s = Math.Max(box.Width / img.PixelWidth, box.Height / img.PixelHeight) * zoom, iw = img.PixelWidth * s, ih = img.PixelHeight * s;
        d.DrawImage(img, new Rect(box.X - (iw - box.Width) * (0.5 + pan), box.Y - (ih - box.Height) * 0.3, iw, ih));
        d.Pop();
        if (look.Name != "Scrapbook")
        {
            if (look.Name == "Neon night") d.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(70, 0, 255, 220)), 26 * k), box, radius, radius);
            d.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(look.Frame), (look.Name == "Film" ? 3 : 10) * k), box, radius, radius);
        }
        d.Pop();
    }

    void DrawPoster(DrawingContext d, double opacity = 1)
    {
        double k = w / 1080.0, top = h * 0.2;
        d.PushOpacity(opacity);
        Back(d);
        Write(d, $"{year}", 250 * k, top * 0.45);
        Write(d, words, 78 * k, top * 0.82);
        var list = photos.Take(12).ToList();
        int cols = list.Count <= 4 ? 2 : 3, rows = (list.Count + cols - 1) / cols;
        double gap = 30 * k, cw = (w - gap * (cols + 1)) / cols, ch = Math.Min(cw * 1.3, (h - top - gap * (rows + 1)) / rows);
        double y0 = top + (h - top - rows * ch - (rows - 1) * gap) / 2;
        for (int i = 0; i < list.Count; i++) Photo(d, list[i].Image, new Rect(gap + i % cols * (cw + gap), y0 + i / cols * (ch + gap), cw, ch), 1, 0, 1);
        d.Pop();
    }

    BitmapSource Render(Action<DrawingContext> draw)
    {
        var v = new DrawingVisual();
        using (var d = v.RenderOpen()) draw(d);
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v); bmp.Freeze();
        return bmp;
    }

    public void SavePoster(string path)
    {
        var jpg = new JpegBitmapEncoder { QualityLevel = 94 };
        jpg.Frames.Add(BitmapFrame.Create(Render(d => DrawPoster(d))));
        using var s = File.Create(path); jpg.Save(s);
    }

    public void SaveVideo(string ffmpeg, string path, string music, Action<double> progress, CancellationToken stop)
    {
        const int fps = 30; double intro = 2.4, per = look.Seconds, outro = 3, fade = 0.35;
        int total = (int)((intro + per * photos.Count + outro) * fps);
        var start = new ProcessStartInfo(ffmpeg) { RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-y", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{w}x{h}", "-r", $"{fps}", "-i", "-" }) start.ArgumentList.Add(a);
        if (music != null) foreach (var a in new[] { "-i", music, "-shortest", "-c:a", "aac", "-b:a", "192k" }) start.ArgumentList.Add(a);
        foreach (var a in new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "21", "-pix_fmt", "yuv420p", "-movflags", "+faststart", path }) start.ArgumentList.Add(a);
        using var run = Process.Start(start);
        var pixels = new byte[w * h * 4];
        double k = w / 1080.0;
        var box = new Rect(w * 0.06, h * 0.11, w * 0.88, h * 0.69);
        for (int n = 0; n < total; n++)
        {
            if (stop.IsCancellationRequested) { run.Kill(); return; }
            double t = n / (double)fps;
            var frame = Render(d =>
            {
                Back(d);
                if (t < intro) { double p = Ease(t / 0.8); Write(d, $"{year}", 340 * k, h * 0.43 + (1 - p) * 90 * k, p); Write(d, words, 100 * k, h * 0.57 + (1 - p) * 90 * k, p); }
                else if (t < intro + per * photos.Count)
                {
                    double u = t - intro; int i = Math.Min((int)(u / per), photos.Count - 1); double p = u / per - i, dir = i % 2 == 0 ? 0.12 : -0.12;
                    if (i > 0 && p * per < fade) Photo(d, photos[i - 1].Image, box, 1.14, -dir, 1);
                    Photo(d, photos[i].Image, box, 1.02 + 0.12 * p, dir * (p - 0.5), i == 0 ? 1 : Math.Min(1, p * per / fade));
                    double a = Ease(p * 4);
                    Write(d, photos[i].Taken.ToString("MMMM", CultureInfo.InvariantCulture).ToUpperInvariant(), 118 * k, h * 0.885 + (1 - a) * 40 * k, a);
                    Write(d, photos[i].Taken.ToString("d MMM yyyy", CultureInfo.InvariantCulture), 44 * k, h * 0.945, a * 0.8);
                }
                else DrawPoster(d, Ease((t - intro - per * photos.Count) / 0.6));
            });
            frame.CopyPixels(pixels, w * 4, 0);
            run.StandardInput.BaseStream.Write(pixels, 0, pixels.Length);
            if (n % 15 == 0) progress(n / (double)total);
        }
        run.StandardInput.Close(); run.WaitForExit();
        if (run.ExitCode != 0) throw new IOException("ffmpeg could not make the video");
        progress(1);
    }
}
