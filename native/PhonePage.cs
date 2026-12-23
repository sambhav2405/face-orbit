using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace FaceOrbit;

/// <summary>Copy photos from a phone on a USB cable (File transfer mode, no debugging). Read through Windows' own
/// portable-device interface (see Wpd); photos are copied as soon as they are listed. Photos are only copied.</summary>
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

    public static List<string> Phones() => Wpd.Devices().Select(d => d.Name).ToList();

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
    public sealed class Tally
    {
        public int Folders, Found, Copied, Skipped, Failed, Here, HereDone;      // Here: things in the folder being read
        public long Bytes;
        public string At = "", Error = "";
    }

    /// <summary>Camera folder first, so the most wanted photos arrive first; newest first inside a folder. Each batch of
    /// names is copied as soon as the phone has described it. Runs off the screen thread.</summary>
    public static void Pull(int phone, bool cameraOnly, DateTime? a, DateTime? b, string target, Tally t, Action changed, CancellationToken stop, int limit = int.MaxValue)
    {
        var all = Wpd.Devices();
        if (all.Count == 0) throw new IOException("No phone found.");
        using var d = new Wpd(all[Math.Clamp(phone, 0, all.Count - 1)].Id);
        var queue = new LinkedList<(string Id, string Name, string Path)>();
        foreach (var storage in d.Describe(d.ChildIds(Wpd.Root, stop), stop).Where(i => i.Folder))
            foreach (var top in d.Describe(d.ChildIds(storage.Id, stop), stop).Where(i => i.Folder && !i.Name.StartsWith('.')))
            {
                if (top.Name.Equals("DCIM", StringComparison.OrdinalIgnoreCase)) queue.AddFirst((top.Id, top.Name, Safe(top.Name)));
                else if (!cameraOnly) queue.AddLast((top.Id, top.Name, Safe(top.Name)));
            }
        if (queue.Count == 0 && !stop.IsCancellationRequested) throw new IOException("The phone shows no folders.");
        int failedInARow = 0;
        while (queue.Count > 0 && !stop.IsCancellationRequested && t.Found < limit)
        {
            var folder = queue.First.Value; queue.RemoveFirst();
            t.At = folder.Path; t.Folders++; t.Here = t.HereDone = 0; changed();
            var subs = new List<(string Id, string Name, string Path)>();
            try
            {
                var ids = d.ChildIds(folder.Id, stop);
                ids.Reverse();
                t.Here = ids.Count; changed();
                foreach (var item in d.Describe(ids, stop))
                {
                    if (stop.IsCancellationRequested || t.Found >= limit) break;
                    t.HereDone++;
                    if (item.Folder)
                    {
                        // skipped: hidden folders and apps' private data (Android/media, where WhatsApp keeps photos, stays)
                        if (!item.Name.StartsWith('.') && !(folder.Name.Equals("Android", StringComparison.OrdinalIgnoreCase) && item.Name is "data" or "obb"))
                            subs.Add((item.Id, item.Name, Path.Combine(folder.Path, Safe(item.Name))));
                        continue;
                    }
                    if (!Types.Contains(Path.GetExtension(item.Name).ToLowerInvariant())) continue;
                    if (a != null || b != null)
                    {
                        var day = item.Taken?.Date;
                        if (day == null || (a != null && day < a) || (b != null && day > b)) continue;
                    }
                    t.Found++;
                    var part = "";
                    try
                    {
                        var dir = Path.Combine(target, folder.Path); Directory.CreateDirectory(dir);
                        var to_ = Path.Combine(dir, Safe(item.Name));
                        if (File.Exists(to_) && new FileInfo(to_).Length == item.Size) t.Skipped++;
                        else
                        {
                            part = to_ + ".part";
                            using (var output = File.Create(part)) d.Download(item.Id, output, n => { t.Bytes += n; changed(); }, stop);
                            if (item.Size > 0 && new FileInfo(part).Length != item.Size) throw new IOException("The photo arrived incomplete.");
                            File.Move(part, to_, true);
                            if (item.Taken != null) File.SetLastWriteTime(to_, item.Taken.Value);
                            t.Copied++;
                        }
                        failedInARow = 0;
                    }
                    catch (Exception e)
                    {
                        try { if (part != "") File.Delete(part); } catch (IOException) { }
                        if (e is OperationCanceledException) { t.Found--; break; }
                        t.Failed++; failedInARow++;
                        if (t.Error == "") t.Error = e.GetType().Name + ": " + e.Message.Replace(item.Name, "<file>");
                        if (failedInARow >= 15) throw new IOException("The phone stopped answering.", e);
                    }
                    changed();
                }
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // a folder the phone will not open is skipped, unless the phone itself is gone
                if (Wpd.Devices().Count == 0) throw new IOException("The phone was disconnected.");
            }
            // sub-folders next, "Camera" before the others
            foreach (var sub in subs.OrderBy(x => x.Name.Equals("Camera", StringComparison.OrdinalIgnoreCase) ? 0 : 1).Reverse()) queue.AddFirst(sub);
        }
    }

    static string Safe(string name)
    {
        var safe = string.Join("_", name.Split(Path.GetInvalidFileNameChars()));
        return safe is "" or "." or ".." ? "_" : safe;
    }

    async Task Copy()
    {
        if (work != null) return;
        if (device.Items.Count == 0 || (string)device.SelectedItem == "No phone connected") { status.Text = "Connect a phone first, then press Refresh."; return; }
        work = new CancellationTokenSource(); copy.IsEnabled = false; stop.IsEnabled = true; bar.IsIndeterminate = true;
        var (a, b) = Range(); var tally = new Tally(); var token = work.Token; var phone = device.SelectedIndex; var camera = where.SelectedIndex == 1; var into = target;
        var watch = Stopwatch.StartNew(); long drawn = 0;
        void Show_()
        {
            var text = $"{tally.Copied} copied" + (tally.Skipped > 0 ? $"  ·  {tally.Skipped} already there" : "") + (tally.Failed > 0 ? $"  ·  {tally.Failed} failed" : "")
                + $"  ·  {tally.Found} photos found so far  ·  {tally.Bytes / 1e6 / Math.Max(1.0, watch.Elapsed.TotalSeconds):0.0} MB per second";
            if (tally.At != "") text += $"\n{tally.At}" + (tally.Here > 0 ? $": {tally.HereDone} of {tally.Here} items" : ": reading the list…");
            status.Text = text;
            bar.IsIndeterminate = tally.Here == 0;
            bar.Maximum = Math.Max(1, tally.Here); bar.Value = tally.HereDone;
        }
        try
        {
            status.Text = "Reading the phone…";
            await Task.Run(() => Pull(phone, camera, a, b, into, tally, () => { if (watch.ElapsedMilliseconds - drawn > 250) { drawn = watch.ElapsedMilliseconds; Dispatcher.BeginInvoke(() => { if (work == null) return; Show_(); sort.IsEnabled = tally.Copied + tally.Skipped > 0; }); } }, token));
            status.Text = (token.IsCancellationRequested ? "Stopped. " : "Done. ") + $"{tally.Copied} copied, {tally.Skipped} already there, {tally.Failed} failed, in {watch.Elapsed:h\\:mm\\:ss}.";
        }
        catch (Exception ex) { status.Text = $"{tally.Copied} copied. Could not go on reading the phone: {ex.Message}  Unlock it, choose File transfer and press Copy photos again: copied photos are not copied twice."; }
        if (!token.IsCancellationRequested) bar.Value = bar.Maximum;
        work.Dispose(); work = null; copy.IsEnabled = true; stop.IsEnabled = false; bar.IsIndeterminate = false; sort.IsEnabled = Directory.Exists(into);
    }
}
