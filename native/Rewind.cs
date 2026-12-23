using System.Collections.Concurrent;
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

    /// <summary>A photo with what is needed to frame it: where the faces are, and a soft copy for behind it.</summary>
    sealed record Shot_(BitmapSource Image, DateTime Taken, Rect? Faces, BitmapSource Soft);

    readonly Look look; readonly int w, h; readonly string year, words;
    readonly List<Shot_> photos;
    /// <summary>`faces`, when given, holds each photo's face boxes as fractions of its width and height.</summary>
    public Rewind(Look look, int w, int h, int year, string words, List<(BitmapSource Image, DateTime Taken)> photos, List<List<Rect>> faces = null)
    {
        this.look = look; this.w = w; this.h = h; this.words = words;
        int first = photos.Count > 0 ? photos.Min(p => p.Taken.Year) : year;
        this.year = first < year ? $"{first}–{year % 100:00}" : $"{year}";           // never label last year's photos as this year's
        this.photos = photos.Select((p, i) => new Shot_(Ready(p.Image), p.Taken, Around(faces?[i]), Ready(Soften(p.Image)))).ToList();
    }

    /// <summary>One box around the faces that matter (small faces far behind do not count), with room for hair and chin.</summary>
    static Rect? Around(List<Rect> faces)
    {
        if (faces == null || faces.Count == 0) return null;
        double big = faces.Max(f => f.Width);
        var all = faces.Where(f => f.Width >= 0.45 * big).Aggregate(Rect.Union);
        all.Inflate(big * 0.2, all.Height * 0.12);
        all.Intersect(new Rect(0, 0, 1, 1));
        return all;
    }

    /// <summary>Decodes, turns and converts a picture once; otherwise that work is repeated for every frame.</summary>
    static BitmapSource Ready(BitmapSource img)
    {
        var ready = new WriteableBitmap(new FormatConvertedBitmap(img, PixelFormats.Pbgra32, null, 0));
        ready.Freeze();
        return ready;
    }

    static BitmapSource Soften(BitmapSource img)
    {
        double s = 24.0 / Math.Max(img.PixelWidth, img.PixelHeight);
        var tiny = new TransformedBitmap(img, new ScaleTransform(s, s));
        int sw = Math.Max(1, tiny.PixelWidth * 10), sh = Math.Max(1, tiny.PixelHeight * 10);
        var v = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(v, BitmapScalingMode.HighQuality);
        using (var d = v.RenderOpen()) { d.DrawImage(tiny, new Rect(0, 0, sw, sh)); d.DrawRectangle(new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)), null, new Rect(0, 0, sw, sh)); }
        var bmp = new RenderTargetBitmap(sw, sh, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v); bmp.Freeze();
        return bmp;
    }

    static double Ease(double p) { p = Math.Clamp(p, 0, 1); return p * p * (3 - 2 * p); }
    void Write(DrawingContext d, string text, double size, double y, double opacity = 1)
    {
        var f = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily(look.Font), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), size, new SolidColorBrush(look.Ink) { Opacity = opacity }, 1);
        if (f.Width > w * 0.92) f.SetFontSize(size * w * 0.92 / f.Width);
        d.DrawText(f, new Point((w - f.Width) / 2, y - f.Height / 2));
    }
    void Back(DrawingContext d) => d.DrawRectangle(new LinearGradientBrush(look.Top, look.Bottom, 90), null, new Rect(0, 0, w, h));

    static SolidColorBrush Fade(Color c, double opacity) => new(c) { Opacity = opacity };

    /// <summary>Paints the part of a picture that falls inside `box`. A filled shape is far quicker than clipping.</summary>
    static void Fill(DrawingContext d, BitmapSource img, Rect box, Rect place, double radius, double opacity) =>
        d.DrawRoundedRectangle(new ImageBrush(img) { ViewportUnits = BrushMappingMode.Absolute, Viewport = place, Opacity = opacity }, null, box, radius, radius);

    void Photo(DrawingContext d, Shot_ shot, Rect box, double zoom, double pan, double opacity)
    {
        double k = w / 1080.0, radius = look.Name == "Scrapbook" ? 4 * k : 34 * k;
        if (look.Name == "Scrapbook") { var paper = box; paper.Inflate(22 * k, 22 * k); paper.Height += 40 * k; d.DrawRectangle(Fade(Color.FromArgb(60, 0, 0, 0), opacity), null, Rect.Offset(paper, 8 * k, 12 * k)); d.DrawRectangle(Fade(look.Frame, opacity), null, paper); }
        else d.DrawRoundedRectangle(Fade(Color.FromArgb(70, 0, 0, 0), opacity), null, Rect.Offset(box, 0, 14 * k), radius, radius);

        var img = shot.Image;
        double cover = Math.Max(box.Width / img.PixelWidth, box.Height / img.PixelHeight), contain = Math.Min(box.Width / img.PixelWidth, box.Height / img.PixelHeight);
        double cw = img.PixelWidth * cover, ch = img.PixelHeight * cover;
        // show the whole photo when filling the frame would cut a face, or would cut away much of a photo without faces
        bool whole = shot.Faces is Rect f ? f.Width * cw > box.Width || f.Height * ch > box.Height : contain / cover < 0.68;
        if (whole)
        {
            var soft = shot.Soft;
            double bs = Math.Max(box.Width / soft.PixelWidth, box.Height / soft.PixelHeight);
            Fill(d, soft, box, new Rect(box.X + (box.Width - soft.PixelWidth * bs) / 2, box.Y + (box.Height - soft.PixelHeight * bs) / 2, soft.PixelWidth * bs, soft.PixelHeight * bs), radius, opacity);
            double s = contain * (1 + (zoom - 1) * 0.35), iw = img.PixelWidth * s, ih = img.PixelHeight * s;
            var place = new Rect(box.X + (box.Width - iw) / 2, box.Y + (box.Height - ih) / 2, iw, ih);
            var seen = Rect.Intersect(place, box);
            Fill(d, img, seen, place, seen == box ? radius : 0, opacity);
        }
        else
        {
            double s = cover * zoom, iw = img.PixelWidth * s, ih = img.PixelHeight * s, x, y;
            if (shot.Faces is Rect face)
            {
                // the faces stay in the middle, a little above centre, and are never pushed out by the slow movement
                double left = face.Left * iw, right = face.Right * iw, top = face.Top * ih, bottom = face.Bottom * ih;
                x = (left + right) / 2 - box.Width * (0.5 + pan * 0.3); y = (top + bottom) / 2 - box.Height * 0.4;
                x = Math.Clamp(x, Math.Min(right - box.Width, left), Math.Max(right - box.Width, left));
                y = Math.Clamp(y, Math.Min(bottom - box.Height, top), Math.Max(bottom - box.Height, top));
                x = Math.Clamp(x, 0, Math.Max(0, iw - box.Width)); y = Math.Clamp(y, 0, Math.Max(0, ih - box.Height));
            }
            else { x = (iw - box.Width) * (0.5 + pan); y = (ih - box.Height) * 0.3; }
            Fill(d, img, box, new Rect(box.X - x, box.Y - y, iw, ih), radius, opacity);
        }
        if (look.Name != "Scrapbook")
        {
            if (look.Name == "Neon night") d.DrawRoundedRectangle(null, new Pen(Fade(Color.FromArgb(70, 0, 255, 220), opacity), 26 * k), box, radius, radius);
            d.DrawRoundedRectangle(null, new Pen(Fade(look.Frame, opacity), (look.Name == "Film" ? 3 : 10) * k), box, radius, radius);
        }
    }

    void DrawPoster(DrawingContext d, double opacity = 1)
    {
        double k = w / 1080.0, top = h * 0.2;
        d.PushOpacity(opacity);
        Back(d);
        Write(d, year, 250 * k, top * 0.45);
        Write(d, words, 78 * k, top * 0.82);
        var list = photos.Take(12).ToList();
        int cols = list.Count <= 4 ? 2 : 3, rows = (list.Count + cols - 1) / cols;
        double gap = 30 * k, cw = (w - gap * (cols + 1)) / cols, ch = Math.Min(cw * 1.3, (h - top - gap * (rows + 1)) / rows);
        double y0 = top + (h - top - rows * ch - (rows - 1) * gap) / 2;
        for (int i = 0; i < list.Count; i++) Photo(d, list[i], new Rect(gap + i % cols * (cw + gap), y0 + i / cols * (ch + gap), cw, ch), 1, 0, 1);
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

    const int Fps = 30;
    const double Intro = 2.4, Outro = 3, Cross = 0.35;

    void DrawFrame(DrawingContext d, double t)
    {
        double k = w / 1080.0, per = look.Seconds;
        var box = new Rect(w * 0.06, h * 0.11, w * 0.88, h * 0.69);
        Back(d);
        if (t < Intro) { double p = Ease(t / 0.8); Write(d, year, 340 * k, h * 0.43 + (1 - p) * 90 * k, p); Write(d, words, 100 * k, h * 0.57 + (1 - p) * 90 * k, p); }
        else if (t < Intro + per * photos.Count)
        {
            double u = t - Intro; int i = Math.Min((int)(u / per), photos.Count - 1); double p = u / per - i, dir = i % 2 == 0 ? 0.12 : -0.12;
            // the photo leaving stays exactly where its own movement ended, so there is no jump
            if (i > 0 && p * per < Cross) Photo(d, photos[i - 1], box, 1.14, -dir * 0.5, 1);
            Photo(d, photos[i], box, 1.02 + 0.12 * p, dir * (p - 0.5), i == 0 ? 1 : Math.Min(1, p * per / Cross));
            double a = Ease(p * 4);
            Write(d, photos[i].Taken.ToString("MMMM", CultureInfo.InvariantCulture).ToUpperInvariant(), 118 * k, h * 0.885 + (1 - a) * 40 * k, a);
            Write(d, photos[i].Taken.ToString("d MMM yyyy", CultureInfo.InvariantCulture), 44 * k, h * 0.945, a * 0.8);
        }
        else DrawPoster(d, Ease((t - Intro - per * photos.Count) / 0.6));
    }

    /// <summary>The pictures to draw, each with how many frames it stays: the still parts are drawn only once.</summary>
    List<(double At, int Times)> Plan()
    {
        double per = look.Seconds, end = Intro + per * photos.Count;
        int total = (int)((end + Outro) * Fps);
        var plan = new List<(double, int)>();
        for (int n = 0; n < total; n++)
        {
            double t = n / (double)Fps;
            bool still = (t < Intro && t - 1.0 / Fps >= 0.8) || (t >= end && t - 1.0 / Fps >= end + 0.6);
            if (still && plan.Count > 0) plan[^1] = (plan[^1].Item1, plan[^1].Item2 + 1); else plan.Add((t, 1));
        }
        return plan;
    }

    public void SaveVideo(string ffmpeg, string path, string music, Action<double> progress, CancellationToken stop)
    {
        var plan = Plan();
        int total = plan.Sum(p => p.Times);
        double length = total / (double)Fps;
        var start = new ProcessStartInfo(ffmpeg) { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        void A(params string[] a) { foreach (var x in a) start.ArgumentList.Add(x); }
        A("-y", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{w}x{h}", "-r", $"{Fps}", "-i", "-");
        // a short song is repeated until the video ends, then faded out; it never cuts the video short
        if (music != null) A("-stream_loop", "-1", "-i", music, "-map", "0:v", "-map", "1:a", "-af", FormattableString.Invariant($"afade=t=out:st={length - 2:0.00}:d=2"), "-c:a", "aac", "-b:a", "192k", "-t", FormattableString.Invariant($"{length:0.000}"));
        // say which colour standard is used, so phones show the same colours as the photos
        A("-vf", "scale=out_color_matrix=bt709:out_range=tv,format=yuv420p", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709");
        A(Video.Encoder(ffmpeg));
        A("-movflags", "+faststart", path);

        // several threads draw at once, each every n-th picture; they are handed to ffmpeg in order
        int workers = Math.Clamp(Environment.ProcessorCount - 2, 1, w * h > 4_000_000 ? 4 : 6);
        var ready = Enumerable.Range(0, workers).Select(_ => new BlockingCollection<byte[]>(2)).ToArray();
        var spare = new ConcurrentBag<byte[]>();
        using var halt = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Exception broke = null;
        var threads = Enumerable.Range(0, workers).Select(first => new Thread(() =>
        {
            try
            {
                var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                for (int i = first; i < plan.Count; i += workers)
                {
                    halt.Token.ThrowIfCancellationRequested();
                    var v = new DrawingVisual();
                    using (var d = v.RenderOpen()) DrawFrame(d, plan[i].At);
                    bmp.Clear(); bmp.Render(v);
                    if (!spare.TryTake(out var pixels)) pixels = new byte[w * h * 4];
                    bmp.CopyPixels(pixels, w * 4, 0);
                    ready[first].Add(pixels, halt.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { broke = e; halt.Cancel(); }
        }) { IsBackground = true }).ToList();

        using var run = Process.Start(start);
        var error = run.StandardError.ReadToEndAsync();
        bool finished = false;
        try
        {
            foreach (var t in threads) { t.SetApartmentState(ApartmentState.STA); t.Start(); }
            int written = 0, shown = 0;
            for (int i = 0; i < plan.Count; i++)
            {
                var pixels = ready[i % workers].Take(halt.Token);
                for (int r = 0; r < plan[i].Times; r++) run.StandardInput.BaseStream.Write(pixels, 0, pixels.Length);
                spare.Add(pixels);
                written += plan[i].Times;
                if (written - shown >= 15) { shown = written; progress(written / (double)total); }
            }
            run.StandardInput.Close(); run.WaitForExit();
            if (run.ExitCode != 0) throw new IOException("ffmpeg could not make the video: " + Tail(error.Result));
            finished = true;
            progress(1);
        }
        catch (OperationCanceledException) { if (broke != null) throw new IOException("Could not draw the video: " + broke.Message, broke); }
        catch (IOException) when (run.WaitForExit(3000)) { throw new IOException("ffmpeg could not make the video: " + Tail(error.Result)); }
        finally
        {
            halt.Cancel();
            foreach (var t in threads.Where(t => t.IsAlive)) t.Join();
            if (!finished)
            {
                try { run.Kill(); run.WaitForExit(); } catch (InvalidOperationException) { }
                try { File.Delete(path); } catch (IOException) { }                 // no half-made video is left behind
            }
        }
    }

    static string Tail(string s) => s.Trim()[^Math.Min(300, s.Trim().Length)..];
}
