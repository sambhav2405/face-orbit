using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace FaceOrbit;

/// <summary>Copy photos from a phone on a USB cable (File transfer mode, no debugging). Photos are only copied.</summary>
public sealed class PhonePage : ScrollViewer
{
    record Found(object Item, string Folder, string Name, long Size);
    readonly Shell shell;
    readonly Dispatcher phone;                     // Windows' shell objects must stay on one thread of their own
    readonly ComboBox device = new() { MinWidth = 260, Margin = new Thickness(0, 0, 8, 0) };
    readonly ComboBox period = Ui.Combo(0, "Any time", "Last 30 days", "This year", "Last year", "Choose dates");
    readonly DatePicker from = new() { Width = 130, Margin = new Thickness(0, 0, 6, 0), Visibility = Visibility.Collapsed }, to = new() { Width = 130, Visibility = Visibility.Collapsed };
    readonly TextBlock status = Ui.Text("Plug in your phone, unlock it and choose File transfer.", mute: true), dest = Ui.Text("", mute: true);
    readonly ProgressBar bar = new() { Height = 8, Maximum = 1, Background = Ui.Res("Line"), Foreground = Ui.Res("Amber"), BorderThickness = new Thickness(0), Margin = new Thickness(0, 14, 0, 10) };
    readonly Button find, copy, stop, sort;
    readonly List<(string Name, string Path)> devices = new();
    List<Found> found = new();
    string target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Phone photos");
    volatile bool cancel;
    bool busy, looking;

    public PhonePage(Shell owner)
    {
        shell = owner;
        var ready = new ManualResetEventSlim(); Dispatcher d = null;
        var t = new Thread(() => { d = Dispatcher.CurrentDispatcher; ready.Set(); Dispatcher.Run(); }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA); t.Start(); ready.Wait(); phone = d;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

        find = Ui.Button("Find photos", () => _ = Find(), true);
        copy = Ui.Button("Copy to laptop", () => _ = CopyAll(), true); copy.IsEnabled = false;
        stop = Ui.Button("Stop", () => cancel = true); stop.IsEnabled = false;
        sort = Ui.Button("Sort these photos", () => { shell.Go(0); shell.Library.Open(target); _ = shell.Library.SortAsync(); }); sort.IsEnabled = false;
        period.SelectionChanged += (_, _) => from.Visibility = to.Visibility = period.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;

        var page = new StackPanel { Margin = new Thickness(32, 26, 32, 26), MaxWidth = 980 };
        page.Children.Add(Ui.Text("Copy photos from your phone", 26, true));
        var lead = Ui.Text("No USB debugging. Nothing on the phone is changed or deleted.", mute: true); lead.Margin = new Thickness(0, 4, 0, 18); page.Children.Add(lead);

        var steps = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4, Margin = new Thickness(-6, 0, -6, 10) };
        string[] how = { "Plug in the USB cable", "Unlock the phone", "Tap the USB notice and choose File transfer", "Allow access if it asks" };
        for (int i = 0; i < 4; i++)
        {
            var card = Ui.Card(new StackPanel { Children = { new TextBlock { Text = $"{i + 1}", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = Ui.Res("Amber") }, Ui.Text(how[i], 13) } }, 16);
            card.Margin = new Thickness(6); card.MinHeight = 108; steps.Children.Add(card);
        }
        page.Children.Add(steps);

        var pick = new WrapPanel();
        foreach (FrameworkElement e in new FrameworkElement[] { device, Ui.Button("Refresh", () => _ = Refresh()), period, from, to }) { e.VerticalAlignment = VerticalAlignment.Center; pick.Children.Add(e); }
        var change = Ui.Button("Change folder", () => { var f = new OpenFolderDialog { Title = "Save the photos in" }; if (f.ShowDialog(shell) == true) { target = f.FolderName; dest.Text = target; } });
        dest.Text = target;
        var actions = Ui.Row(find, copy, stop, sort); actions.Margin = new Thickness(0, 18, 0, 0);
        var saveRow = Ui.Row(change, dest); saveRow.Margin = new Thickness(0, 12, 0, 0);
        page.Children.Add(Ui.Card(new StackPanel { Children = { pick, saveRow, actions, bar, status } }));
        Content = page;
        Loaded += (_, _) => _ = Refresh();
    }

    static dynamic NewShell() => Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));

    async Task Refresh()
    {
        if (busy || looking) return;
        looking = true;
        try
        {
            var list = await phone.InvokeAsync(() =>
            {
                var result = new List<(string, string)>();
                foreach (dynamic i in NewShell().NameSpace(17).Items())
                {
                    string path = i.Path;
                    if (!(bool)i.IsFileSystem && (path.Contains("usb#") || path.Contains(@"\\?\"))) result.Add(((string)i.Name, path));
                }
                return result;
            });
            devices.Clear(); devices.AddRange(list); device.Items.Clear();
            foreach (var d in devices) device.Items.Add(d.Name);
            if (devices.Count == 0) { device.Items.Add("No phone connected"); status.Text = "No phone found. Plug it in, unlock it and choose File transfer, then press Refresh."; }
            else status.Text = $"{devices[0].Name} is connected.";
            device.SelectedIndex = 0;
        }
        catch (Exception ex) { status.Text = "Could not look for a phone: " + ex.Message; }
        finally { looking = false; }
    }

    (DateTime?, DateTime?) Range()
    {
        var today = DateTime.Today;
        return period.SelectedIndex switch { 1 => (today.AddDays(-30), today), 2 => (new DateTime(today.Year, 1, 1), today), 3 => (new DateTime(today.Year - 1, 1, 1), new DateTime(today.Year - 1, 12, 31)), 4 => (from.SelectedDate, to.SelectedDate), _ => (null, null) };
    }

    static readonly string[] Types = { ".jpg", ".jpeg", ".png", ".webp", ".heic", ".jfif" };
    static readonly string[] Roots = { "DCIM", "Pictures", "Download", "WhatsApp", "Telegram", "Screenshots" };

    void Walk(dynamic folder, string rel, DateTime? a, DateTime? b, List<Found> into)
    {
        foreach (dynamic it in folder.Items())
        {
            if (cancel) return;
            string name = it.Name;
            if ((bool)it.IsFolder)
            {
                if (name.StartsWith(".")) continue;
                var where = Path.Combine(rel, name); int so = into.Count;
                Dispatcher.BeginInvoke(() => status.Text = $"Looking in {where}…  {so} photos so far");
                Walk(it.GetFolder, where, a, b, into); continue;
            }
            // many phones leave the ".jpg" out of the shown name; the file name property always has it
            if (Path.GetExtension(name).Length is 0 or > 5) { try { name = (it.ExtendedProperty("System.FileName") as string) ?? name; } catch { } }
            if (!Types.Contains(Path.GetExtension(name).ToLowerInvariant())) continue;
            if (a != null || b != null)
            {
                object taken = null;
                try { taken = it.ExtendedProperty("System.Photo.DateTaken"); } catch { }
                var day = taken is DateTime dt && dt.Year > 1990 ? dt.Date : ((DateTime)it.ModifyDate).Date;
                if ((a != null && day < a) || (b != null && day > b)) continue;
            }
            into.Add(new Found((object)it, rel, name, (long)it.Size));
            if (into.Count % 10 == 0) Dispatcher.BeginInvoke(() => status.Text = $"Looking… {into.Count} photos so far");
        }
    }

    async Task Find()
    {
        if (busy || devices.Count == 0 || device.SelectedIndex < 0) { status.Text = "Connect a phone first, then press Refresh."; return; }
        var path = devices[Math.Min(device.SelectedIndex, devices.Count - 1)].Path;
        var (a, b) = Range();
        Busy(true); status.Text = "Looking for photos on the phone. This can take a minute…";
        try
        {
            found = await phone.InvokeAsync(() =>
            {
                var list = new List<Found>();
                foreach (dynamic i in NewShell().NameSpace(17).Items())
                    if ((string)i.Path == path)
                        foreach (dynamic storage in i.GetFolder.Items())
                            if ((bool)storage.IsFolder)
                                foreach (dynamic f in storage.GetFolder.Items())
                                    if ((bool)f.IsFolder && Roots.Contains((string)f.Name)) Walk(f.GetFolder, (string)f.Name, a, b, list);
                return list;
            });
            status.Text = found.Count == 0 ? "No photos found for these dates." : $"{found.Count} photos found ({found.Sum(f => f.Size) / 1e6:0} MB). Press Copy to laptop.";
        }
        catch (Exception ex) { status.Text = "Could not read the phone: " + ex.Message; }
        Busy(false);
    }

    async Task CopyAll()
    {
        if (busy || found.Count == 0) return;
        Busy(true);
        var list = found; int copied = 0, skipped = 0, failed = 0;
        for (int n = 0; n < list.Count && !cancel; n++)
        {
            var f = list[n];
            var dir = Path.Combine(target, f.Folder); var file = Path.Combine(dir, f.Name);
            try
            {
                Directory.CreateDirectory(dir);
                if (File.Exists(file) && new FileInfo(file).Length == f.Size) skipped++;
                else
                {
                    await phone.InvokeAsync(() => { dynamic d = NewShell().NameSpace(dir); d.CopyHere((dynamic)f.Item, 0x414); });
                    var started = Stopwatch.StartNew();
                    while (!(File.Exists(file) && new FileInfo(file).Length >= f.Size) && started.Elapsed.TotalSeconds < 30 + f.Size / 250000.0 && !cancel) await Task.Delay(100);
                    if (File.Exists(file) && new FileInfo(file).Length >= f.Size) copied++; else failed++;
                }
            }
            catch { failed++; }
            bar.Value = (n + 1.0) / list.Count;
            status.Text = $"{n + 1} of {list.Count}  ·  {copied} copied, {skipped} already there" + (failed > 0 ? $", {failed} failed" : "");
        }
        status.Text = (cancel ? "Stopped. " : "Done. ") + status.Text;
        Busy(false);
        sort.IsEnabled = copied + skipped > 0;
    }

    void Busy(bool yes)
    {
        busy = yes; if (yes) cancel = false;
        find.IsEnabled = !yes; stop.IsEnabled = yes; copy.IsEnabled = !yes && found.Count > 0;
    }
}
