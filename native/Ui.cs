using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace FaceOrbit;

public static class Ui
{
    public static Brush Res(string key) => (Brush)Application.Current.FindResource(key);
    public static Style Style_(string key) => (Style)Application.Current.FindResource(key);
    public static TextBlock Text(string text, double size = 13.5, bool bold = false, bool mute = false) =>
        new() { Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Foreground = Res(mute ? "Mute" : "Ink"), TextWrapping = TextWrapping.Wrap };
    public static Button Button(string text, Action click, bool primary = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0) };
        if (primary) b.Style = Style_("Primary");
        b.Click += (_, _) => click();
        return b;
    }
    public static StackPanel Row(params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var i in items) { if (i is FrameworkElement f) f.VerticalAlignment = VerticalAlignment.Center; p.Children.Add(i); }
        return p;
    }
    public static Border Card(UIElement child, double pad = 22) =>
        new() { Background = Res("Panel"), BorderBrush = Res("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(20), Padding = new Thickness(pad), Margin = new Thickness(0, 0, 0, 16), Child = child };
    public static ComboBox Combo(int selected, params string[] items)
    {
        var c = new ComboBox { MinWidth = 140, Margin = new Thickness(0, 0, 8, 0) };
        foreach (var i in items) c.Items.Add(i);
        c.SelectedIndex = selected;
        return c;
    }
    public static void FadeIn(UIElement e)
    {
        var move = new TranslateTransform(0, 14); e.RenderTransform = move;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
    }

    static readonly SemaphoreSlim decoding = new(4);
    /// <summary>Reads a picture off the screen thread; `face` (x1,y1,x2,y2 as fractions) crops a square around it.</summary>
    public static async Task<BitmapSource> Thumb(string path, int side, float[] face = null)
    {
        await decoding.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                BitmapSource s = Images.Load(path, face == null ? side : 1280);
                if (face == null) return s;
                double cx = (face[0] + face[2]) / 2 * s.PixelWidth, cy = (face[1] + face[3]) / 2 * s.PixelHeight;
                int size = Math.Max(1, (int)Math.Min(Math.Max((face[2] - face[0]) * s.PixelWidth, (face[3] - face[1]) * s.PixelHeight) * 1.6, Math.Min(s.PixelWidth, s.PixelHeight)));
                int x = (int)Math.Clamp(cx - size / 2.0, 0, s.PixelWidth - size), y = (int)Math.Clamp(cy - size / 2.0, 0, s.PixelHeight - size);
                var cut = new CroppedBitmap(s, new Int32Rect(x, y, size, size)); cut.Freeze();
                return (BitmapSource)cut;
            });
        }
        catch { return null; }
        finally { decoding.Release(); }
    }
}
