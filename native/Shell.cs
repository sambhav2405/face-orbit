using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FaceOrbit;

/// <summary>The window: a sidebar on the left, one page on the right.</summary>
public sealed class Shell : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);
    readonly ContentControl host = new() { Focusable = false };
    public readonly LibraryPage Library;
    PhonePage phone; RewindPage rewind; DrivePage drive; GroupsPage groups; TextPage text;
    readonly List<RadioButton> nav = new();

    public Shell()
    {
        Title = "Face Orbit"; Width = 1360; Height = 860; MinWidth = 1040; MinHeight = 660; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Ui.Res("Bg"); Foreground = Ui.Res("Ink"); FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"); UseLayoutRounding = true; AllowDrop = true;
        Icon = new BitmapImage(new Uri("pack://application:,,,/FaceOrbit.png"));
        SourceInitialized += (_, _) => { int on = 1; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref on, 4); };
        Library = new LibraryPage(this);

        var side = new StackPanel { Margin = new Thickness(14, 20, 14, 14) };
        side.Children.Add(Ui.Row(new Image { Source = Icon, Width = 36, Height = 36, Margin = new Thickness(6, 0, 10, 0) }, Ui.Text("Face Orbit", 19, true)));
        side.Children.Add(new Border { Height = 22 });
        void Item(string glyph, string label, Func<UIElement> page)
        {
            var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 16, Width = 28, VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            var r = new RadioButton { Style = Ui.Style_("Nav"), GroupName = "nav" };
            icon.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("Foreground") { Source = r });
            name.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("Foreground") { Source = r });
            r.Content = Ui.Row(icon, name);
            r.Checked += (_, _) => { var p = page(); host.Content = p; Ui.FadeIn(p); };
            nav.Add(r); side.Children.Add(r);
        }
        Item("\uE8B9", "Library", () => Library);
        Item("\uE8EA", "From phone", () => phone ??= new PhonePage(this));
        Item("\uE768", "Year rewind", () => rewind ??= new RewindPage(this));
        Item("\uE753", "Drive link", () => drive ??= new DrivePage(this));
        Item("\uE716", "Groups", () => groups ??= new GroupsPage(this));
        Item("\uE721", "Text search", () => text ??= new TextPage(this));

        var foot = Ui.Text("Everything is read on this laptop. Your photos are never changed.", 12, mute: true);
        foot.Margin = new Thickness(20, 0, 20, 20);
        var left = new DockPanel();
        DockPanel.SetDock(foot, Dock.Bottom); left.Children.Add(foot); left.Children.Add(side);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(232) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(new Border { Background = Ui.Res("Panel"), BorderBrush = Ui.Res("Line"), BorderThickness = new Thickness(0, 0, 1, 0), Child = left });
        Grid.SetColumn(host, 1); grid.Children.Add(host);
        Content = grid;
        nav[0].IsChecked = true;
        Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] f && Directory.Exists(f[0])) { Go(0); Library.Open(f[0]); } };
        ContentRendered += async (_, _) => await FromCommandLine();
    }

    public void Go(int page) => nav[page].IsChecked = true;

    /// <summary>A text box in the app's own style; `hint` is pre-filled and cleared on first click.</summary>
    public static TextBox Input(double width, string hint = "")
    {
        var t = new TextBox { Width = width, Text = hint, Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 8, 0), Background = Ui.Res("Card"), Foreground = Ui.Res("Ink"), CaretBrush = Ui.Res("Ink"), BorderThickness = new Thickness(0), FontSize = 13.5 };
        if (hint.Length > 0) t.GotFocus += (_, _) => { if (t.Text == hint) t.Text = ""; };
        return t;
    }

    // FaceOrbit.exe <folder> [--sort] [--page n] [--shot out.png]   (the last three are for testing)
    async Task FromCommandLine()
    {
        var args = Environment.GetCommandLineArgs().Skip(1).ToList();
        var folder = args.FirstOrDefault(Directory.Exists);
        if (folder != null) Library.Open(folder);
        if (folder != null && args.Contains("--sort")) await Library.SortAsync();
        int page = args.IndexOf("--page");
        if (page >= 0) Go(int.Parse(args[page + 1]));
        int test = args.IndexOf("--selftest");
        if (test >= 0) { await Library.SelfTest(args[test + 1]); Close(); return; }
        int at = args.IndexOf("--shot");
        if (at < 0) return;
        await Task.Delay(3500);
        var root = (FrameworkElement)Content;
        var area = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
        var v = new DrawingVisual();
        using (var d = v.RenderOpen()) { d.DrawRectangle(Background, null, area); d.DrawRectangle(new VisualBrush(root), null, area); }
        var bmp = new RenderTargetBitmap((int)area.Width, (int)area.Height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bmp));
        using (var s = File.Create(args[at + 1])) png.Save(s);
        Close();
    }
}
