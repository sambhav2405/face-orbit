using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FaceOrbit;

/// <summary>Things made from chosen photos: best and similar, PDF album, reel, DP / Status / Post pictures.</summary>
public static class Features
{
    static byte[] Gray(string path, int w, int h)
    {
        var src = Images.Load(path, Math.Max(w, h) * 2);
        var scaled = new TransformedBitmap(src, new ScaleTransform((double)w / src.PixelWidth, (double)h / src.PixelHeight));
        var g = new FormatConvertedBitmap(scaled, PixelFormats.Gray8, null, 0);
        var px = new byte[g.PixelWidth * g.PixelHeight];
        g.CopyPixels(px, g.PixelWidth, 0);
        return px;
    }
    public static double Sharpness(string path)
    {
        try
        {
            var p = Gray(path, 256, 256); int w = 256, h = p.Length / 256; double sum = 0, sq = 0; int n = 0;
            for (int y = 1; y < h - 1; y++) for (int x = 1; x < w - 1; x++) { double v = 4 * p[y * w + x] - p[y * w + x - 1] - p[y * w + x + 1] - p[(y - 1) * w + x] - p[(y + 1) * w + x]; sum += v; sq += v * v; n++; }
            return sq / n - (sum / n) * (sum / n);
        }
        catch { return 0; }
    }
    public static ulong? Hash(string path)
    {
        try { var p = Gray(path, 9, 8); ulong h = 0; for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++) h = h << 1 | (p[y * 9 + x + 1] > p[y * 9 + x] ? 1UL : 0); return h; }
        catch { return null; }
    }
    /// <summary>Photos that look almost the same as another one (bursts, copies).</summary>
    public static List<Shot> Similar(List<Shot> shots)
    {
        var sorted = shots.OrderBy(s => s.Taken).ToList();
        var hashes = sorted.AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(s => Hash(s.Path)).ToList();
        var same = new HashSet<Shot>();
        for (int i = 0; i < sorted.Count; i++)
            for (int j = i + 1; j < Math.Min(i + 40, sorted.Count); j++)
                if (hashes[i] is ulong a && hashes[j] is ulong b && System.Numerics.BitOperations.PopCount(a ^ b) <= 8) { same.Add(sorted[i]); same.Add(sorted[j]); }
        return sorted.Where(same.Contains).ToList();
    }
    static double Score(Shot s) => Sharpness(s.Path) * (1 + 4 * s.Boxes.Select(b => (double)(b[2] - b[0])).DefaultIfEmpty(0).Max());
    public static List<Shot> Best(List<Shot> shots, int count = 20) => shots.AsParallel().WithDegreeOfParallelism(4).Select(s => (s, v: Score(s))).OrderByDescending(x => x.v).Take(count).Select(x => x.s).ToList();

    static BitmapSource Draw(int w, int h, Action<DrawingContext> draw)
    {
        var v = new DrawingVisual();
        using (var d = v.RenderOpen()) draw(d);
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v); bmp.Freeze();
        return bmp;
    }
    static byte[] Jpeg(BitmapSource b, int quality = 90)
    {
        var enc = new JpegBitmapEncoder { QualityLevel = quality };
        enc.Frames.Add(BitmapFrame.Create(b));
        using var m = new MemoryStream(); enc.Save(m); return m.ToArray();
    }
    static Rect Fit(BitmapSource i, Rect box, bool fill)
    {
        double sx = box.Width / i.PixelWidth, sy = box.Height / i.PixelHeight, s = fill ? Math.Max(sx, sy) : Math.Min(sx, sy);
        return new Rect(box.X + (box.Width - i.PixelWidth * s) / 2, box.Y + (box.Height - i.PixelHeight * s) / 2, i.PixelWidth * s, i.PixelHeight * s);
    }
    /// <summary>The whole photo on a soft, darkened copy of itself.</summary>
    static void Framed(DrawingContext d, BitmapSource img, int w, int h)
    {
        var all = new Rect(0, 0, w, h);
        var small = new TransformedBitmap(img, new ScaleTransform(36.0 / img.PixelWidth, 36.0 / img.PixelWidth));
        d.PushClip(new RectangleGeometry(all)); d.DrawImage(small, Fit(small, all, true)); d.Pop();
        d.DrawRectangle(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), null, all);
        d.DrawImage(img, Fit(img, all, false));
    }

    static void Text(DrawingContext d, string text, double size, Color colour, Point at, bool centre)
    {
        var f = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI, Nirmala UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), size, new SolidColorBrush(colour), 1);
        d.DrawText(f, centre ? new Point(at.X - f.Width / 2, at.Y - f.Height / 2) : at);
    }

    /// <summary>A4 pages, photos in time order, a new section after a gap of 90 minutes. Call on an STA thread.</summary>
    public static void Album(List<Shot> shots, string title, string dest, Action<int, int> progress)
    {
        var items = shots.OrderBy(s => s.Taken).ToList();
        const int W = 1240, H = 1754;
        var bg = new SolidColorBrush(Color.FromRgb(22, 22, 23));
        var pages = new List<byte[]>();
        var hero = Images.Load(items[items.Count / 2].Path, 1100);
        pages.Add(Jpeg(Draw(W, H, d => { d.DrawRectangle(bg, null, new Rect(0, 0, W, H)); d.DrawImage(hero, Fit(hero, new Rect(70, 220, 1100, 1100), false)); Text(d, title, 76, Color.FromRgb(243, 241, 238), new Point(W / 2, 1500), true); Text(d, $"{items.Count} photos", 36, Color.FromRgb(255, 180, 84), new Point(W / 2, 1600), true); })));
        var sections = new List<List<Shot>> { new() { items[0] } };
        foreach (var s in items.Skip(1)) { if ((s.Taken - sections[^1][^1].Taken).TotalSeconds >= 5400) sections.Add(new()); sections[^1].Add(s); }
        int done = 0;
        foreach (var section in sections)
            foreach (var chunk in section.Chunk(4))
            {
                var images = chunk.Select(s => Images.Load(s.Path, 1200)).ToList();
                pages.Add(Jpeg(Draw(W, H, d =>
                {
                    d.DrawRectangle(bg, null, new Rect(0, 0, W, H));
                    Text(d, section[0].Taken.ToString("dd MMMM yyyy, h:mm tt"), 34, Color.FromRgb(255, 226, 184), new Point(60, 60), false);
                    int cols = images.Count < 3 ? 1 : 2, rows = images.Count == 1 ? 1 : 2;
                    double cw = (W - 120 - (cols - 1) * 30) / cols, ch = (H - 220 - (rows - 1) * 30) / rows;
                    for (int k = 0; k < images.Count; k++) d.DrawImage(images[k], Fit(images[k], new Rect(60 + k % cols * (cw + 30), 140 + k / cols * (ch + 30), cw, ch), false));
                })));
                progress(done += chunk.Length, items.Count);
            }
        Pdf(dest, pages, W, H);
    }

    static void Pdf(string dest, List<byte[]> pages, int w, int h)
    {
        using var f = File.Create(dest);
        var offsets = new List<long>();
        void W(string s) { var b = Encoding.ASCII.GetBytes(s); f.Write(b, 0, b.Length); }
        void Begin() { offsets.Add(f.Position); W($"{offsets.Count} 0 obj\n"); }
        string pw = (w * 72 / 150.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), ph = (h * 72 / 150.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        W("%PDF-1.4\n");
        Begin(); W("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        Begin(); W($"<< /Type /Pages /Count {pages.Count} /Kids [{string.Join(" ", pages.Select((_, i) => $"{3 + i * 3} 0 R"))}] >>\nendobj\n");
        for (int i = 0; i < pages.Count; i++)
        {
            int page = 3 + i * 3, content = page + 1, image = page + 2;
            Begin(); W($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {pw} {ph}] /Resources << /XObject << /I {image} 0 R >> >> /Contents {content} 0 R >>\nendobj\n");
            var draw = $"q {pw} 0 0 {ph} 0 0 cm /I Do Q";
            Begin(); W($"<< /Length {draw.Length} >>\nstream\n{draw}\nendstream\nendobj\n");
            Begin(); W($"<< /Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {pages[i].Length} >>\nstream\n"); f.Write(pages[i], 0, pages[i].Length); W("\nendstream\nendobj\n");
        }
        long xref = f.Position;
        W($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) W($"{o:0000000000} 00000 n \n");
        W($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF");
    }

    public static string Ffmpeg() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(d => d.Length > 0).Select(d => Path.Combine(d, "ffmpeg.exe")).Prepend(Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe")).FirstOrDefault(File.Exists);

    /// <summary>Vertical 1080x1920 slideshow of up to 20 photos (add music inside Instagram). Call on an STA thread.</summary>
    public static void Reel(List<Shot> shots, string dest, Action<int, int> progress)
    {
        var ff = Ffmpeg() ?? throw new InvalidOperationException("Making a reel needs the free tool ffmpeg, which is not installed on this computer.");
        var list = shots.Take(20).ToList();
        var tmp = Directory.CreateTempSubdirectory("faceorbit-reel").FullName;
        try
        {
            const double each = 2.4, fade = 0.5;
            var start = new ProcessStartInfo(ff) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            void A(params string[] a) { foreach (var x in a) start.ArgumentList.Add(x); }
            A("-y", "-loglevel", "error");
            var graph = new List<string>();
            for (int i = 0; i < list.Count; i++)
            {
                var img = Images.Load(list[i].Path, 2200);
                var file = Path.Combine(tmp, $"{i}.jpg");
                File.WriteAllBytes(file, Jpeg(Draw(1080, 1920, d => Framed(d, img, 1080, 1920)), 94));
                A("-loop", "1", "-framerate", "30", "-t", "2.4", "-i", file);
                graph.Add($"[{i}:v]format=yuv420p,settb=AVTB[v{i}]");
                progress(i + 1, list.Count);
            }
            var prev = "v0";
            for (int i = 1; i < list.Count; i++)
            {
                graph.Add(FormattableString.Invariant($"[{prev}][v{i}]xfade=transition={(i % 2 == 1 ? "fade" : "slideleft")}:duration={fade}:offset={i * (each - fade):0.00}[x{i}]"));
                prev = $"x{i}";
            }
            graph.Add($"[{prev}]scale=out_color_matrix=bt709:out_range=tv,format=yuv420p[out]");
            A("-filter_complex", string.Join(";", graph), "-map", "[out]", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709");
            A(Video.Encoder(ff));
            A("-movflags", "+faststart", dest);
            using var run = Process.Start(start);
            var error = run.StandardError.ReadToEnd(); run.WaitForExit();
            if (run.ExitCode != 0) throw new IOException("Could not make the reel: " + error[^Math.Min(200, error.Length)..]);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    public enum Use { Dp, Status, Post }
    /// <summary>The best photos as ready pictures: a square face crop for DP, 9:16 for Status, 4:5 for a post. Faces are never cut off.</summary>
    public static int Pictures(List<Shot> shots, Use use, Person person, string dest, Action<int, int> progress)
    {
        var ranked = Best(shots.Where(s => s.Faces.Count > 0).ToList(), 10);
        Directory.CreateDirectory(dest);
        int made = 0;
        foreach (var s in ranked)
        {
            var img = Images.Load(s.Path, 2400);
            double iw = img.PixelWidth, ih = img.PixelHeight;
            var boxes = s.Boxes.Select(b => new Rect(new Point(b[0] * iw, b[1] * ih), new Point(b[2] * iw, b[3] * ih))).ToList();
            BitmapSource result;
            if (use == Use.Dp)
            {
                var mine = person == null ? -1 : Enumerable.Range(0, s.Faces.Count).OrderByDescending(i => Vec.Dot(person.Centre, s.Faces[i])).First();
                var face = mine >= 0 ? boxes[mine] : boxes.MaxBy(b => b.Width);
                double side = Math.Min(Math.Max(face.Width, face.Height) * 2.4, Math.Min(iw, ih));
                double x = Math.Clamp(face.X + face.Width / 2 - side / 2, 0, iw - side), y = Math.Clamp(face.Y + face.Height / 2 - side * 0.46, 0, ih - side);
                int o = (int)Math.Min(Math.Max(side, 640), 1080);
                result = Draw(o, o, d => d.DrawImage(img, new Rect(-x * o / side, -y * o / side, iw * o / side, ih * o / side)));
            }
            else
            {
                int ow = 1080, oh = use == Use.Status ? 1920 : 1350; double ratio = (double)ow / oh;
                var main = boxes.Where(b => b.Width >= 0.45 * boxes.Max(x => x.Width)).ToList();
                var all = main.Aggregate(Rect.Union);
                double cw = iw, ch = Math.Round(iw / ratio); if (ch > ih) { ch = ih; cw = Math.Min(iw, Math.Round(ih * ratio)); }
                double fw = main.Max(b => b.Width), nl = Math.Max(0, all.Left - fw * 0.25), nr = Math.Min(iw, all.Right + fw * 0.25), nt = Math.Max(0, all.Top - fw * 0.45), nb = Math.Min(ih, all.Bottom + fw * 0.35);
                if (nr - nl > cw || nb - nt > ch) result = Draw(ow, oh, d => Framed(d, img, ow, oh));       // someone would be cut: show all of it
                else
                {
                    double x = Math.Clamp(Math.Min(Math.Max((all.Left + all.Right) / 2 - cw / 2, nr - cw), nl), 0, iw - cw);
                    double y = Math.Clamp(Math.Min(Math.Max((all.Top + all.Bottom) / 2 - ch * 0.38, nb - ch), nt), 0, ih - ch);
                    result = Draw(ow, oh, d => d.DrawImage(img, new Rect(-x * ow / cw, -y * oh / ch, iw * ow / cw, ih * oh / ch)));
                }
            }
            File.WriteAllBytes(Path.Combine(dest, $"{++made:00}_{use.ToString().ToLowerInvariant()}.jpg"), Jpeg(result, 94));
            progress(made, ranked.Count);
        }
        return made;
    }

    /// <summary>Runs drawing work on its own STA thread.</summary>
    public static Task Sta(Action work)
    {
        var done = new TaskCompletionSource();
        var t = new Thread(() => { try { work(); done.SetResult(); } catch (Exception e) { done.SetException(e); } }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA); t.Start();
        return done.Task;
    }
}
