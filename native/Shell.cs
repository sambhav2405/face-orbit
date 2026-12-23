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
    Action<int> go;

    public Shell()
    {
        Title = "Face Orbit"; Width = 1360; Height = 860; WindowState = WindowState.Maximized; MinWidth = 1040; MinHeight = 660; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Ui.Res("Bg"); Foreground = Ui.Res("Ink"); FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"); UseLayoutRounding = true; AllowDrop = true;
        Icon = new BitmapImage(new Uri("pack://application:,,,/FaceOrbit.png"));
        SourceInitialized += (_, _) => { int on = 1; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref on, 4); };
        Library = new LibraryPage(this);

        var pages = new Func<UIElement>[] { () => Library, () => phone ??= new PhonePage(this), () => rewind ??= new RewindPage(this), () => drive ??= new DrivePage(this), () => groups ??= new GroupsPage(this), () => text ??= new TextPage(this) };
        var back = Ui.Button("←  Back", () => Go(0)); back.HorizontalAlignment = HorizontalAlignment.Left; back.Margin = new Thickness(20, 12, 0, 0);
        var frame = new DockPanel(); DockPanel.SetDock(back, Dock.Top); frame.Children.Add(back); frame.Children.Add(host);
        go = at =>
        {
            back.Visibility = at == 0 ? Visibility.Collapsed : Visibility.Visible;
            var page = pages[at](); host.Content = page; Ui.FadeIn(page);
        };
        Content = frame;
        KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Go(0); };
        Go(0);
        Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] f && Directory.Exists(f[0])) { Go(0); Library.Open(f[0]); } };
        ContentRendered += async (_, _) => await FromCommandLine();
    }

    public void Go(int page) => go(page);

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
        int probe = args.IndexOf("--phonetest");
        if (probe >= 0)
        {
            var tmp = Directory.CreateTempSubdirectory("fo-phone").FullName; var tally = new PhonePage.Tally(); var clock = System.Diagnostics.Stopwatch.StartNew(); var first = -1.0;
            string result;
            try
            {
                await Task.Run(() => PhonePage.Pull(0, true, null, null, tmp, tally, () => { if (first < 0 && tally.Copied > 0) first = clock.Elapsed.TotalSeconds; }, default, 40));
                result = $"found {tally.Found} copied {tally.Copied} failed {tally.Failed} folders {tally.Folders} first {first:0.0}s total {clock.Elapsed.TotalSeconds:0.0}s {tally.Error}";
            }
            catch (Exception e) { result = "error " + e.Message; }
            File.WriteAllText(args[probe + 1], result);
            Directory.Delete(tmp, true); Close(); return;
        }
        var folder = args.FirstOrDefault(Directory.Exists);
        if (folder != null) Library.Open(folder);
        if (folder != null && args.Contains("--sort")) await Library.SortAsync();
        int page = args.IndexOf("--page");
        if (page >= 0) Go(int.Parse(args[page + 1]));
        int test = args.IndexOf("--selftest");
        if (test >= 0) { await Library.SelfTest(args[test + 1]); Close(); return; }
        if (args.Contains("--open")) { await Task.Delay(500); Library.OpenFirst(); }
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
