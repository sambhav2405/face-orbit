using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FaceOrbit;

/// <summary>Plain BGRA picture.</summary>
public sealed record Picture(int W, int H, byte[] Px);
public sealed class Face { public float X1, Y1, X2, Y2, Score; public float[] Kps = new float[10]; public float[] Emb; public float Width => X2 - X1; }

public static class Images
{
    /// <summary>Reads a photo, turned the right way up, at most `side` pixels on its long edge. Safe off the UI thread.</summary>
    public static BitmapSource Load(string path, int side)
    {
        using var s = File.OpenRead(path);
        var frame = BitmapDecoder.Create(s, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        int w = frame.PixelWidth, h = frame.PixelHeight;
        int orientation = 1;
        try { if (frame.Metadata is BitmapMetadata m && m.GetQuery("System.Photo.Orientation") is ushort o) orientation = o; } catch { }
        s.Position = 0;
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (Math.Max(w, h) > side) { if (w >= h) img.DecodePixelWidth = side; else img.DecodePixelHeight = side; }
        img.StreamSource = s;
        img.EndInit();
        BitmapSource result = img;
        double angle = orientation switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 };
        if (angle != 0) result = new TransformedBitmap(img, new RotateTransform(angle));
        result.Freeze();
        return result;
    }

    public static Picture Pixels(BitmapSource src)
    {
        var b = src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        var px = new byte[b.PixelWidth * b.PixelHeight * 4];
        b.CopyPixels(px, b.PixelWidth * 4, 0);
        return new Picture(b.PixelWidth, b.PixelHeight, px);
    }
}

/// <summary>SCRFD det_500m (finds faces and five points) and ArcFace MobileFaceNet (512 numbers per face).</summary>
public sealed class FaceEngine : IDisposable
{
    readonly InferenceSession det, rec;
    public FaceEngine(string folder, string recFile = null)
    {
        var o = new Microsoft.ML.OnnxRuntime.SessionOptions { IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6), LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
#if STORE
        det = new InferenceSession(Path.Combine(folder, "yunet.onnx"), o);
        rec = new InferenceSession(Path.Combine(folder, "sface.onnx"), o);
#else
        det = new InferenceSession(Path.Combine(folder, "det_500m.onnx"), o);
        rec = new InferenceSession(recFile ?? Path.Combine(folder, "w600k_mbf.onnx"), o);
#endif
    }

    static float Ch(Picture p, int x, int y, int c) => p.Px[(y * p.W + x) * 4 + 2 - c];      // c: 0=R 1=G 2=B

    public List<Face> Detect(Picture img)
    {
#if STORE
        return DetectYuNet(img);
#endif
        const int size = 640;
        float ratio = (float)img.H / img.W;
        int nh = ratio > 1 ? size : (int)(size * ratio), nw = ratio > 1 ? (int)(size / ratio) : size;
        nh = Math.Max(1, nh); nw = Math.Max(1, nw);
        float scale = (float)nh / img.H, sx = (float)img.W / nw, sy = (float)img.H / nh;
        var t = new DenseTensor<float>(new[] { 1, 3, size, size });
        var blob = t.Buffer.Span;
        blob.Fill(-127.5f / 128f);
        for (int y = 0; y < nh; y++)
        {
            float fy = (y + .5f) * sy - .5f;
            int y0 = Math.Clamp((int)fy, 0, img.H - 1), y1 = Math.Min(y0 + 1, img.H - 1);
            float wy = Math.Clamp(fy - y0, 0f, 1f);
            for (int x = 0; x < nw; x++)
            {
                float fx = (x + .5f) * sx - .5f;
                int x0 = Math.Clamp((int)fx, 0, img.W - 1), x1 = Math.Min(x0 + 1, img.W - 1);
                float wx = Math.Clamp(fx - x0, 0f, 1f);
                for (int c = 0; c < 3; c++)
                {
                    float v = (Ch(img, x0, y0, c) * (1 - wx) + Ch(img, x1, y0, c) * wx) * (1 - wy) + (Ch(img, x0, y1, c) * (1 - wx) + Ch(img, x1, y1, c) * wx) * wy;
                    blob[c * size * size + y * size + x] = (v - 127.5f) / 128f;
                }
            }
        }
        using var run = det.Run(new[] { NamedOnnxValue.CreateFromTensor(det.InputMetadata.Keys.First(), t) });
        var outs = run.Select(r => r.AsEnumerable<float>().ToArray()).ToArray();
        var found = new List<Face>();
        int[] strides = { 8, 16, 32 };
        for (int idx = 0; idx < 3; idx++)
        {
            int stride = strides[idx], g = size / stride;
            float[] scores = outs[idx], box = outs[idx + 3], kps = outs[idx + 6];
            for (int row = 0; row < g; row++) for (int col = 0; col < g; col++) for (int a = 0; a < 2; a++)
            {
                int i = (row * g + col) * 2 + a;
                if (scores[i] < 0.5f) continue;
                float cx = col * stride, cy = row * stride;
                var f = new Face { X1 = (cx - box[i * 4] * stride) / scale, Y1 = (cy - box[i * 4 + 1] * stride) / scale, X2 = (cx + box[i * 4 + 2] * stride) / scale, Y2 = (cy + box[i * 4 + 3] * stride) / scale, Score = scores[i] };
                for (int p = 0; p < 5; p++) { f.Kps[p * 2] = (cx + kps[i * 10 + p * 2] * stride) / scale; f.Kps[p * 2 + 1] = (cy + kps[i * 10 + p * 2 + 1] * stride) / scale; }
                found.Add(f);
            }
        }
        var keep = new List<Face>();
        foreach (var f in found.OrderByDescending(f => f.Score))
        {
            bool ok = keep.All(k =>
            {
                float w = Math.Max(0, Math.Min(f.X2, k.X2) - Math.Max(f.X1, k.X1) + 1), h = Math.Max(0, Math.Min(f.Y2, k.Y2) - Math.Max(f.Y1, k.Y1) + 1), inter = w * h;
                float union = (f.X2 - f.X1 + 1) * (f.Y2 - f.Y1 + 1) + (k.X2 - k.X1 + 1) * (k.Y2 - k.Y1 + 1) - inter;
                return inter / union <= 0.4f;
            });
            if (ok) keep.Add(f);
        }
        return keep;
    }

    /// <summary>YuNet: 640x640, B,G,R order, values 0..255, picture in the top-left corner.</summary>
    List<Face> DetectYuNet(Picture img)
    {
        const int size = 640;
        float scale = Math.Min((float)size / img.W, (float)size / img.H);
        int nw = Math.Max(1, (int)(img.W * scale)), nh = Math.Max(1, (int)(img.H * scale));
        float sx = (float)img.W / nw, sy = (float)img.H / nh;
        var t = new DenseTensor<float>(new[] { 1, 3, size, size });
        var blob = t.Buffer.Span;
        for (int y = 0; y < nh; y++)
        {
            float fy = (y + .5f) * sy - .5f; int y0 = Math.Clamp((int)fy, 0, img.H - 1), y1 = Math.Min(y0 + 1, img.H - 1); float wy = Math.Clamp(fy - y0, 0f, 1f);
            for (int x = 0; x < nw; x++)
            {
                float fx = (x + .5f) * sx - .5f; int x0 = Math.Clamp((int)fx, 0, img.W - 1), x1 = Math.Min(x0 + 1, img.W - 1); float wx = Math.Clamp(fx - x0, 0f, 1f);
                for (int c = 0; c < 3; c++)
                    blob[(2 - c) * size * size + y * size + x] = (Ch(img, x0, y0, c) * (1 - wx) + Ch(img, x1, y0, c) * wx) * (1 - wy) + (Ch(img, x0, y1, c) * (1 - wx) + Ch(img, x1, y1, c) * wx) * wy;
            }
        }
        using var run = det.Run(new[] { NamedOnnxValue.CreateFromTensor(det.InputMetadata.Keys.First(), t) });
        var outs = run.ToDictionary(r => r.Name, r => r.AsEnumerable<float>().ToArray());
        var found = new List<Face>();
        foreach (var stride in new[] { 8, 16, 32 })
        {
            float[] cls = outs[$"cls_{stride}"], obj = outs[$"obj_{stride}"], box = outs[$"bbox_{stride}"], kps = outs[$"kps_{stride}"];
            int g = size / stride;
            for (int row = 0; row < g; row++) for (int col = 0; col < g; col++)
            {
                int i = row * g + col;
                float score = MathF.Sqrt(Math.Clamp(cls[i], 0f, 1f) * Math.Clamp(obj[i], 0f, 1f));
                if (score < 0.8f) continue;
                float cx = (col + box[i * 4]) * stride, cy = (row + box[i * 4 + 1]) * stride, w = MathF.Exp(box[i * 4 + 2]) * stride, h = MathF.Exp(box[i * 4 + 3]) * stride;
                var f = new Face { X1 = (cx - w / 2) / scale, Y1 = (cy - h / 2) / scale, X2 = (cx + w / 2) / scale, Y2 = (cy + h / 2) / scale, Score = score };
                for (int p = 0; p < 5; p++) { f.Kps[p * 2] = (kps[i * 10 + p * 2] + col) * stride / scale; f.Kps[p * 2 + 1] = (kps[i * 10 + p * 2 + 1] + row) * stride / scale; }
                found.Add(f);
            }
        }
        return Unique(found);
    }

    static List<Face> Unique(List<Face> found)
    {
        var keep = new List<Face>();
        foreach (var f in found.OrderByDescending(f => f.Score))
            if (keep.All(k =>
            {
                float w = Math.Max(0, Math.Min(f.X2, k.X2) - Math.Max(f.X1, k.X1) + 1), h = Math.Max(0, Math.Min(f.Y2, k.Y2) - Math.Max(f.Y1, k.Y1) + 1), inter = w * h;
                return inter / ((f.X2 - f.X1 + 1) * (f.Y2 - f.Y1 + 1) + (k.X2 - k.X1 + 1) * (k.Y2 - k.Y1 + 1) - inter) <= 0.4f;
            })) keep.Add(f);
        return keep;
    }

    static readonly float[] Template = { 38.2946f, 51.6963f, 73.5318f, 51.5014f, 56.0252f, 71.7366f, 41.5493f, 92.3655f, 70.7299f, 92.2041f };

    public float[] Embed(Picture img, Face face)
    {
        double mx = 0, my = 0, dx = 0, dy = 0, sa = 0, sb = 0, sn = 0;
        for (int i = 0; i < 5; i++) { mx += face.Kps[i * 2] / 5; my += face.Kps[i * 2 + 1] / 5; dx += Template[i * 2] / 5; dy += Template[i * 2 + 1] / 5; }
        for (int i = 0; i < 5; i++)
        {
            double ax = face.Kps[i * 2] - mx, ay = face.Kps[i * 2 + 1] - my, bx = Template[i * 2] - dx, by = Template[i * 2 + 1] - dy;
            sa += ax * bx + ay * by; sb += ax * by - ay * bx; sn += ax * ax + ay * ay;
        }
        double a = sa / sn, b = sb / sn, tx = dx - (a * mx - b * my), ty = dy - (b * mx + a * my), d = a * a + b * b, ia = a / d, ib = -b / d;
        var t = new DenseTensor<float>(new[] { 1, 3, 112, 112 });
        var blob = t.Buffer.Span;
        float At(int x, int y, int c) => x < 0 || y < 0 || x >= img.W || y >= img.H ? 0f : Ch(img, x, y, c);
        for (int v = 0; v < 112; v++) for (int u = 0; u < 112; u++)
        {
            double px = u - tx, py = v - ty;
            float x = (float)(ia * px - ib * py), y = (float)(ib * px + ia * py);
            int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
            float wx = x - x0, wy = y - y0;
            for (int c = 0; c < 3; c++)
            {
                float s = (At(x0, y0, c) * (1 - wx) + At(x0 + 1, y0, c) * wx) * (1 - wy) + (At(x0, y0 + 1, c) * (1 - wx) + At(x0 + 1, y0 + 1, c) * wx) * wy;
#if STORE
                blob[c * 112 * 112 + v * 112 + u] = s;                      // SFace takes 0..255
#else
                blob[c * 112 * 112 + v * 112 + u] = (s - 127.5f) / 127.5f;
#endif
            }
        }
        using var run = rec.Run(new[] { NamedOnnxValue.CreateFromTensor(rec.InputMetadata.Keys.First(), t) });
        var numbers = run.First().AsEnumerable<float>().ToArray();
        if (numbers.Length < 512) Array.Resize(ref numbers, 512);     // SFace gives 128; zeros keep likeness unchanged
        return Vec.Normal(numbers);
    }

    public void Dispose() { det.Dispose(); rec.Dispose(); }
}

public static class Vec
{
    public static float[] Normal(float[] v) { double s = 0; foreach (var x in v) s += x * x; var n = (float)Math.Max(Math.Sqrt(s), 1e-9); return v.Select(x => x / n).ToArray(); }
    public static float Dot(float[] a, float[] b)
    {
        float s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
#if STORE
        return (s - 0.1874f) / 0.7647f;        // SFace likeness on the scale the app's limits were set for (LFW)
#else
        return s;
#endif
    }
}
