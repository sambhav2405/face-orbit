using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FaceOrbit;

/// <summary>Photos turning on a 3D globe inside an orbit ring. Drag to spin it, scroll to zoom.</summary>
public sealed class Orbit : FrameworkElement
{
    readonly List<BitmapSource> tiles = new();
    double spin, tilt = -0.28, speed = 0.18, zoom = 1;
    TimeSpan last;
    Point? drag;

    public Orbit()
    {
        ClipToBounds = true; Cursor = Cursors.Hand;
        Loaded += (_, _) => CompositionTarget.Rendering += Tick;
        Unloaded += (_, _) => CompositionTarget.Rendering -= Tick;
    }
    public void Clear() { tiles.Clear(); InvalidateVisual(); }
    public void Add(BitmapSource b) { if (b == null) return; tiles.Add(b); if (tiles.Count > 90) tiles.RemoveAt(0); }

    void Tick(object sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        double dt = Math.Min(0.05, (now - last).TotalSeconds); last = now;
        if (!IsVisible || dt <= 0) return;
        if (drag == null) spin += speed * dt;
        InvalidateVisual();
    }
    protected override void OnMouseDown(MouseButtonEventArgs e) { drag = e.GetPosition(this); CaptureMouse(); }
    protected override void OnMouseUp(MouseButtonEventArgs e) { drag = null; ReleaseMouseCapture(); }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (drag is not Point p) return;
        var q = e.GetPosition(this); spin += (q.X - p.X) / 220; tilt = Math.Clamp(tilt - (q.Y - p.Y) / 320, -1.1, 1.1); drag = q;
    }
    protected override void OnMouseWheel(MouseWheelEventArgs e) => zoom = Math.Clamp(zoom * (e.Delta > 0 ? 1.08 : 0.92), 0.6, 1.8);

    protected override void OnRender(DrawingContext d)
    {
        double w = ActualWidth, h = ActualHeight;
        d.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        var centre = new Point(w / 2, h / 2);
        var glow = new RadialGradientBrush(Color.FromArgb(46, 255, 160, 70), Color.FromArgb(0, 255, 160, 70));
        double R = Math.Min(w, h) * 0.36 * zoom;
        d.DrawEllipse(glow, null, centre, R * 1.7, R * 1.5);
        var ring = new Pen(new SolidColorBrush(Color.FromArgb(70, 255, 200, 140)), 1.6);
        d.PushTransform(new RotateTransform(-16, centre.X, centre.Y));
        d.DrawEllipse(null, ring, centre, R * 1.55, R * 0.42);
        d.Pop();
        int n = Math.Max(tiles.Count, 36);
        var points = new (double x, double y, double z, int i)[n];
        for (int i = 0; i < n; i++)
        {
            double y = 1 - 2 * (i + 0.5) / n, r = Math.Sqrt(1 - y * y), a = i * 2.399963 + spin;
            double x = Math.Cos(a) * r, z = Math.Sin(a) * r;
            points[i] = (x, y * Math.Cos(tilt) - z * Math.Sin(tilt), y * Math.Sin(tilt) + z * Math.Cos(tilt), i);
        }
        foreach (var p in points.OrderBy(p => p.z))
        {
            double depth = (p.z + 1) / 2, per = 0.66 + 0.5 * depth, size = R * 0.3 * per;
            var at = new Point(centre.X + p.x * R * 1.12 * (0.9 + 0.1 * per), centre.Y + p.y * R * 1.06);
            d.PushOpacity(0.18 + 0.82 * depth);
            int count = tiles.Count, slot = count == 0 ? -1 : p.i * count / n;     // photos spread evenly over the globe
            if (count > 0 && (p.i == 0 || (p.i - 1) * count / n != slot))
            {
                var rect = new Rect(at.X - size / 2, at.Y - size / 2, size, size);
                d.PushClip(new RectangleGeometry(rect, size * 0.22, size * 0.22));
                var img = tiles[slot];
                double s = Math.Max(size / img.PixelWidth, size / img.PixelHeight), iw = img.PixelWidth * s, ih = img.PixelHeight * s;
                d.DrawImage(img, new Rect(at.X - iw / 2, at.Y - ih / 2, iw, ih));
                d.Pop();
            }
            else d.DrawEllipse(new SolidColorBrush(p.i % 7 == 0 ? Color.FromRgb(255, 180, 84) : Color.FromRgb(150, 146, 170)), null, at, size * 0.09, size * 0.09);
            d.Pop();
        }
    }
}
