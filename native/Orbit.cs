using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FaceOrbit;

/// <summary>The earlier app's screen: photos turning on a globe; while sorting, each photo comes forward, is scanned
/// and arcs down into its person's deck.</summary>
public sealed class Orbit : FrameworkElement
{
    sealed class Node { public string Path; public double X, Y, Z; public bool Gone; public double Born; }
    sealed class Flight { public BitmapSource Image; public string Path; public Point From; public double FromSize; public Person[] To; public int Faces; public double Start, Duration; }
    readonly List<Node> nodes = new();
    readonly List<Flight> air = new();
    readonly Queue<(Shot Shot, Person[] To)> queue = new();
    readonly Dictionary<string, BitmapSource> images = new();
    double rotY, rotX = -0.28, velocity = 0.0025, zoom = 1, zoomTo = 1, boost = 1, clock, lastLaunch;
    TimeSpan last;
    Point? drag;
    public bool Busy;
    public double Bottom = 140;                          // room left for the decks
    public Func<Person, Point?> Target = _ => null;      // where a person's deck is, in this element's coordinates
    public Action<Person> Landed = _ => { };

    public Orbit()
    {
        ClipToBounds = true; Cursor = Cursors.Hand;
        Loaded += (_, _) => CompositionTarget.Rendering += Tick;
        Unloaded += (_, _) => CompositionTarget.Rendering -= Tick;
    }

    public void Load(IReadOnlyList<string> paths)
    {
        nodes.Clear(); air.Clear(); queue.Clear(); images.Clear();
        int n = paths.Count, m = Math.Min(n, 240);
        for (int k = 0; k < m; k++)
        {
            double y = 1 - (k + 0.5) * 2 / m, r = Math.Sqrt(1 - y * y), a = k * 2.399963;
            nodes.Add(new Node { Path = paths[(int)((long)k * n / m)], X = Math.Cos(a) * r, Y = y, Z = Math.Sin(a) * r, Born = clock + k * 0.004 });
        }
        _ = LoadThumbs(nodes.Select(x => x.Path).ToList());
    }
    async Task LoadThumbs(List<string> paths)
    {
        foreach (var part in paths.Chunk(6))
        {
            var done = await Task.WhenAll(part.Select(async p => (p, await Ui.Thumb(p, 200))));
            foreach (var (p, img) in done) if (img != null) images[p] = img;
        }
    }
    public void Fly(Shot shot, Person[] to) { queue.Enqueue((shot, to)); while (queue.Count > 120) queue.Dequeue(); }
    public bool Flying => queue.Count > 0 || air.Count > 0;

    (Point At, double Z, double Scale, double R) Project(double px, double py, double pz)
    {
        double w = ActualWidth, h = ActualHeight;
        double cy = Math.Cos(rotY), sy = Math.Sin(rotY), cx = Math.Cos(rotX), sx = Math.Sin(rotX);
        double x = px * cy + pz * sy, z1 = -px * sy + pz * cy, y = py * cx - z1 * sx, z = py * sx + z1 * cx;
        double R = Math.Max(60, Math.Min(w * 0.34, (h - Bottom - 30) * 0.46)) * zoom, per = 2.8 / (2.8 - z);
        return (new Point(w / 2 + x * R * per, (h - Bottom) / 2 + 8 + y * R * per), z, per, R);
    }

    void Tick(object sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        double frames = Math.Min(3, (now - last).TotalSeconds * 60);
        if (!IsVisible || frames <= 0) { last = now; return; }
        clock += (now - last).TotalSeconds; last = now; if (clock > 1e7) clock = 0;
        boost += ((Busy ? 2.4 : 1) - boost) * Math.Min(1, 0.04 * frames);
        zoom += (zoomTo - zoom) * Math.Min(1, 0.18 * frames);
        if (drag == null) { rotY += velocity * boost * frames; velocity += (0.0022 - velocity) * Math.Min(1, 0.025 * frames); }
        int most = queue.Count > 40 ? 18 : 7; double gap = queue.Count > 40 ? 0.04 : 0.13;
        if (queue.Count > 0 && air.Count < most && clock - lastLaunch >= gap) Launch();
        if (!Busy && queue.Count == 0 && air.Count == 0) foreach (var n in nodes.Where(n => n.Gone)) { n.Gone = false; n.Born = clock + Random.Shared.NextDouble() * 0.6; }
        InvalidateVisual();
    }

    void Launch()
    {
        var (shot, to) = queue.Dequeue(); lastLaunch = clock;
        var node = nodes.FirstOrDefault(n => !n.Gone && n.Path == shot.Path);
        Point from; double size;
        if (node != null) { node.Gone = true; var p = Project(node.X, node.Y, node.Z); from = p.At; size = 50 * p.Scale; }
        else { var a = Random.Shared.NextDouble() * 7; var p = Project(Math.Cos(a) * 0.7, Random.Shared.NextDouble() - 0.5, 0.7); from = p.At; size = 50; }
        var f = new Flight { Path = shot.Path, From = from, FromSize = size, To = to, Faces = shot.Faces?.Count ?? 0, Start = clock, Duration = queue.Count > 40 ? 0.8 : 1.5 };
        images.TryGetValue(shot.Path, out f.Image);
        air.Add(f);
        if (f.Image == null) _ = Ui.Thumb(shot.Path, 300).ContinueWith(t => { if (t.Result != null) f.Image = images[f.Path] = t.Result; }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    protected override void OnMouseDown(MouseButtonEventArgs e) { drag = e.GetPosition(this); CaptureMouse(); }
    protected override void OnMouseUp(MouseButtonEventArgs e) { drag = null; ReleaseMouseCapture(); }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (drag is not Point p) return;
        var q = e.GetPosition(this); double dx = q.X - p.X;
        rotY += dx * 0.006; rotX = Math.Clamp(rotX - (q.Y - p.Y) * 0.004, -1.2, 1.2); velocity = Math.Clamp(dx * 0.001, -0.03, 0.03); drag = q;
    }
    protected override void OnMouseWheel(MouseWheelEventArgs e) => zoomTo = Math.Clamp(zoomTo * (e.Delta > 0 ? 1.12 : 0.89), 0.55, 1.9);

    static readonly Pen Edge = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)), 1.2));
    static readonly Brush Blank = Frozen(new SolidColorBrush(Color.FromRgb(46, 45, 44)));
    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    void Card(DrawingContext d, BitmapSource img, Point at, double size, double opacity, Pen ring = null)
    {
        var rect = new Rect(at.X - size / 2, at.Y - size / 2, size, size); double r = size * 0.16;
        d.PushOpacity(Math.Clamp(opacity, 0, 1));
        if (img == null) d.DrawRoundedRectangle(Blank, Edge, rect, r, r);
        else
        {
            var brush = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
            d.DrawRoundedRectangle(brush, ring ?? Edge, rect, r, r);
        }
        d.Pop();
    }

    static double InOut(double t) => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    protected override void OnRender(DrawingContext d)
    {
        double w = ActualWidth, h = ActualHeight;
        d.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        if (nodes.Count == 0) return;
        double baseSize = Math.Clamp(Project(0, 0, 0).R * 2.7 / Math.Sqrt(nodes.Count + 8), 26, 84);
        foreach (var (n, p) in nodes.Select(n => (n, Project(n.X, n.Y, n.Z))).OrderBy(x => x.Item2.Z))
        {
            double appear = Math.Clamp((clock - n.Born) / 0.5, 0, 1);
            if (appear <= 0) continue;
            images.TryGetValue(n.Path, out var img);
            Card(d, img, p.At, baseSize * p.Scale * 0.82 * (0.6 + 0.4 * appear), (0.22 + 0.78 * (p.Z + 1) / 2) * (n.Gone ? 0.12 : 1) * appear);
        }
        var centre = new Point(w / 2, (h - Bottom) / 2 + 8);
        double big = Math.Min(190, h * 0.3);
        var ion = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(255, 226, 184)), 2.5));
        var amber = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(255, 180, 84)), 2.5));
        foreach (var f in air.ToList())
        {
            double k = Math.Min(1, (clock - f.Start) / f.Duration);
            var deck = f.To.Select(p => Target(p)).FirstOrDefault(p => p != null) ?? new Point(w / 2, h - 40);
            Point at; double size; var ring = ion;
            if (k < 0.42)
            {
                double e = InOut(k / 0.42);
                at = new Point(f.From.X + (centre.X - f.From.X) * e, f.From.Y + (centre.Y - f.From.Y) * e);
                size = f.FromSize + (big - f.FromSize) * e;
            }
            else
            {
                double e = InOut((k - 0.42) / 0.58), u = 1 - e, mx = (centre.X + deck.X) / 2, my = Math.Min(centre.Y, deck.Y) - 60;
                at = new Point(u * u * centre.X + 2 * u * e * mx + e * e * deck.X, u * u * centre.Y + 2 * u * e * my + e * e * deck.Y);
                size = big + (70 - big) * e; ring = f.Faces > 0 ? amber : Edge;
            }
            Card(d, f.Image, at, size, k > 0.93 ? (1 - k) / 0.07 : 1, ring);
            if (k < 0.42 && air.Count < 4)
            {
                double y = at.Y - size / 2 + (clock * 330 % size);
                d.DrawLine(Frozen(new Pen(new SolidColorBrush(Color.FromArgb(230, 255, 226, 184)), 2)), new Point(at.X - size / 2 + 4, y), new Point(at.X + size / 2 - 4, y));
            }
            if (k >= 1) { air.Remove(f); foreach (var p in f.To) Landed(p); }
        }
    }
}
