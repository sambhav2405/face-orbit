using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MediaDevices;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace FaceOrbit;

/// <summary>Copy photos from a phone on a USB cable (File transfer mode, no debugging). Read through Windows' own
/// portable-device interface; each folder's photos are copied as soon as they are listed. Photos are only copied.</summary>
public sealed class PhonePage : ScrollViewer
{
    readonly Shell shell;
    readonly ComboBox device = new() { MinWidth = 260, Margin = new Thickness(0, 0, 8, 0) };
    readonly ComboBox period = Ui.Combo(0, "Any time", "Last 30 days", "This year", "Last year", "Choose dates");
    readonly ComboBox where = Ui.Combo(0, "Whole phone", "Camera photos only");
    readonly DatePicker from = new() { Width = 130, Margin = new Thickness(0, 0, 6, 0), Visibility = Visibility.Collapsed }, to = new() { Width = 130, Visibility = Visibility.Collapsed };
    readonly TextBlock status = Ui.Text("Plug in your phone, unlock it and choose File transfer.", mute: true), dest = Ui.Text("", mute: true);
    readonly ProgressBar bar = new() { Height = 8, Background = Ui.Res("Line"), Foreground = Ui.Res("Amber"), BorderThickness = new Thickness(0), Margin = new Thickness(0, 14, 0, 10) };
    readonly Button copy, stop, sort;
    string target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Phone photos");
    CancellationTokenSource work;

    public PhonePage(Shell owner)
    {
        shell = owner;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        copy = Ui.Button("Copy photos", () => _ = Copy(), true);
        stop = Ui.Button("Stop", () => work?.Cancel()); stop.IsEnabled = false;
        sort = Ui.Button("Sort these photos", () => { shell.Go(0); shell.Library.Open(target); _ = shell.Library.SortAsync(); });
        sort.IsEnabled = Directory.Exists(target);
        period.SelectionChanged += (_, _) => from.Visibility = to.Visibility = period.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
        where.MinWidth = 190;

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
        foreach (FrameworkElement e in new FrameworkElement[] { device, Ui.Button("Refresh", () => _ = Refresh()), where, period, from, to }) { e.VerticalAlignment = VerticalAlignment.Center; e.Margin = new Thickness(0, 0, 8, 6); pick.Children.Add(e); }
        var change = Ui.Button("Change folder", () => { var f = new OpenFolderDialog { Title = "Save the photos in" }; if (f.ShowDialog(shell) == true) { target = f.FolderName; dest.Text = target; sort.IsEnabled = true; } });
        dest.Text = target;
        var actions = Ui.Row(copy, stop, sort); actions.Margin = new Thickness(0, 18, 0, 0);
        var saveRow = Ui.Row(change, dest); saveRow.Margin = new Thickness(0, 12, 0, 0);
        page.Children.Add(Ui.Card(new StackPanel { Children = { pick, saveRow, actions, bar, status } }));
        Content = page;
        Loaded += (_, _) => { if (work == null) _ = Refresh(); };
    }

    public static List<string> Phones() => MediaDevice.GetDevices().Select(d => { using (d) { return string.IsNullOrEmpty(d.FriendlyName) ? d.Description : d.FriendlyName; } }).ToList();

    async Task Refresh()
    {
        try
        {
            var names = await Task.Run(Phones);
            device.Items.Clear();
            foreach (var n in names) device.Items.Add(n);
            if (names.Count == 0) { device.Items.Add("No phone connected"); status.Text = "No phone found. Plug it in, unlock it and choose File transfer, then press Refresh."; }
            else status.Text = $"{names[0]} is connected. Press Copy photos: they start arriving in a few seconds.";
            device.SelectedIndex = 0;
        }
        catch (Exception ex) { status.Text = "Could not look for a phone: " + ex.Message; }
    }

    (DateTime?, DateTime?) Range()
    {
        var today = DateTime.Today;
        return period.SelectedIndex switch { 1 => (today.AddDays(-30), today), 2 => (new DateTime(today.Year, 1, 1), today), 3 => (new DateTime(today.Year - 1, 1, 1), new DateTime(today.Year - 1, 12, 31)), 4 => (from.SelectedDate, to.SelectedDate), _ => (null, null) };
    }

    static readonly string[] Types = { ".jpg", ".jpeg", ".png", ".webp", ".heic", ".jfif" };
    public sealed class Tally { public int Folders, Found, Copied, Skipped, Failed; public string At = "", Error = ""; }

    /// <summary>Some phones send an empty date (year 1), which Windows cannot store.</summary>
    static DateTime? Taken(MediaFileInfo f)
    {
        foreach (var read in new Func<DateTime?>[] { () => f.DateAuthored, () => f.LastWriteTime, () => f.CreationTime })
            try { if (read() is { Year: > 1980 and < 2100 } d) return d; } catch { }
        return null;
    }

    /// <summary>Camera folder first, so the most wanted photos arrive first. Runs off the screen thread.</summary>
    public static void Pull(int phone, bool cameraOnly, DateTime? a, DateTime? b, string target, Tally t, Action changed, CancellationToken stop, int limit = int.MaxValue)
    {
        var all = MediaDevice.GetDevices().ToList();
        using var d = all[Math.Clamp(phone, 0, all.Count - 1)];
        d.Connect(MediaDeviceAccess.GenericRead, MediaDeviceShare.Default, false);
        try
        {
            var queue = new LinkedList<MediaDirectoryInfo>();
            foreach (var storage in d.GetRootDirectory().EnumerateDirectories())
                foreach (var top in storage.EnumerateDirectories())
                {
                    if (top.Name.Equals("DCIM", StringComparison.OrdinalIgnoreCase)) queue.AddFirst(top);
                    else if (!cameraOnly) queue.AddLast(top);
                }
            while (queue.Count > 0 && !stop.IsCancellationRequested && t.Found < limit)
            {
                var folder = queue.First.Value; queue.RemoveFirst();
                var relative = folder.FullName.Trim('\\');
                relative = relative.Contains('\\') ? relative[(relative.IndexOf('\\') + 1)..] : relative;     // without the storage's name
                t.At = relative; t.Folders++; changed();
                try
                {
                    foreach (var sub in folder.EnumerateDirectories())
                        // skipped: hidden folders and apps' private data (Android/media, where WhatsApp keeps photos, stays)
                        if (!sub.Name.StartsWith('.') && !(folder.Name.Equals("Android", StringComparison.OrdinalIgnoreCase) && sub.Name is "data" or "obb")) queue.AddFirst(sub);
                    foreach (var file in folder.EnumerateFiles())
                    {
                        if (stop.IsCancellationRequested || t.Found >= limit) break;
                        if (!Types.Contains(Path.GetExtension(file.Name).ToLowerInvariant())) continue;
                        if (a != null || b != null)
                        {
                            var day = Taken(file)?.Date;
                            if (day == null || (a != null && day < a) || (b != null && day > b)) continue;
                        }
                        t.Found++;
                        try
                        {
                            var dir = Path.Combine(target, relative); Directory.CreateDirectory(dir);
                            var to_ = Path.Combine(dir, string.Join("_", file.Name.Split(Path.GetInvalidFileNameChars())));
                            if (File.Exists(to_) && new FileInfo(to_).Length == (long)file.Length) t.Skipped++;
                            else
                            {
                                var part = to_ + ".part";
                                using (var output = File.Create(part)) d.DownloadFile(file.FullName, output);
                                File.Move(part, to_, true);
                                var when = Taken(file); if (when != null) File.SetLastWriteTime(to_, when.Value);
                                t.Copied++;
                            }
                        }
                        catch (Exception e) { t.Failed++; if (t.Error == "") t.Error = e.GetType().Name + ": " + e.Message.Replace(file.FullName, "<file>").Replace(file.Name, "<file>"); }
                        changed();
                    }
                }
                catch { /* a folder the phone will not open is skipped */ }
            }
        }
        finally { d.Disconnect(); }
    }

    async Task Copy()
    {
        if (work != null) return;
        if (device.Items.Count == 0 || (string)device.SelectedItem == "No phone connected") { status.Text = "Connect a phone first, then press Refresh."; return; }
        work = new CancellationTokenSource(); copy.IsEnabled = false; stop.IsEnabled = true; bar.IsIndeterminate = true;
        var (a, b) = Range(); var tally = new Tally(); var token = work.Token; var phone = device.SelectedIndex; var camera = where.SelectedIndex == 1; var into = target;
        var watch = Stopwatch.StartNew(); long drawn = 0;
        void Show_() => status.Text = $"{tally.Copied} copied" + (tally.Skipped > 0 ? $", {tally.Skipped} already there" : "") + (tally.Failed > 0 ? $", {tally.Failed} failed" : "")
            + $"  ·  {(tally.Copied / Math.Max(1.0, watch.Elapsed.TotalSeconds)):0.0} per second  ·  in {tally.At}";
        try
        {
            await Task.Run(() => Pull(phone, camera, a, b, into, tally, () => { if (watch.ElapsedMilliseconds - drawn > 200) { drawn = watch.ElapsedMilliseconds; Dispatcher.BeginInvoke(() => { Show_(); sort.IsEnabled = tally.Copied + tally.Skipped > 0; }); } }, token));
            Show_(); status.Text = (token.IsCancellationRequested ? "Stopped. " : "Done. ") + status.Text;
        }
        catch (Exception ex) { status.Text = "Could not read the phone: " + ex.Message + "  Unlock it, choose File transfer and try again."; }
        work.Dispose(); work = null; copy.IsEnabled = true; stop.IsEnabled = false; bar.IsIndeterminate = false; sort.IsEnabled = Directory.Exists(into);
    }
}
