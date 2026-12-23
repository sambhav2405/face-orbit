using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace FaceOrbit;

/// <summary>Cloud groups: log in, make a group, invite, approve people, upload and download.</summary>
public sealed class GroupsPage : ScrollViewer
{
    readonly Shell shell;
    readonly Cloud cloud = new();
    readonly StackPanel page = new() { Margin = new Thickness(32, 26, 32, 26), MaxWidth = 940, HorizontalAlignment = HorizontalAlignment.Left };
    readonly TextBlock status = Ui.Text("", mute: true);
    readonly ProgressBar bar = new() { Height = 6, Background = Ui.Res("Line"), Foreground = Ui.Res("Amber"), BorderThickness = new Thickness(0), Margin = new Thickness(0, 8, 0, 8), Visibility = Visibility.Collapsed };
    CancellationTokenSource work;

    public GroupsPage(Shell owner)
    {
        shell = owner; VerticalScrollBarVisibility = ScrollBarVisibility.Auto; Content = page;
        Loaded += async (_, _) => { if (work == null) await Do(async () => await cloud.Refresh()); };
    }

    async Task Do(Func<Task> action, bool redraw = true)
    {
        status.Text = "Please wait…";
        try { await action(); status.Text = ""; }
        catch (CloudError e) { status.Text = e.Message; }
        catch (Exception e) { status.Text = "Something went wrong: " + e.Message; }
        if (redraw) Draw();
    }

    void Head(string title, string lead)
    {
        page.Children.Clear();
        page.Children.Add(Ui.Text(title, 26, true));
        var l = Ui.Text(lead, mute: true); l.Margin = new Thickness(0, 4, 0, 16); page.Children.Add(l);
        page.Children.Add(bar); page.Children.Add(status);
    }

    void Draw()
    {
        if (cloud.User == null) { LoginView(); return; }
        Head("Groups", $"Share event photos privately. Logged in as {cloud.User}.");
        var name = Shell.Input(220, "Group name"); var me = Shell.Input(180, "Your name");
        var days = Ui.Combo(1, "7 days", "30 days", "90 days"); var approve = new CheckBox { Content = "I approve each new member", IsChecked = true, Foreground = Ui.Res("Ink"), Margin = new Thickness(0, 10, 0, 0) };
        var make = Ui.Row(name, me, days, Ui.Button("Create group", () => _ = Do(async () => await cloud.Create(name.Text == "Group name" ? "" : name.Text, me.Text == "Your name" ? "" : me.Text, new[] { 7, 30, 90 }[days.SelectedIndex], approve.IsChecked == true)), true));
        page.Children.Add(Ui.Card(new StackPanel { Children = { Ui.Text("New group", 15, true), new Border { Height = 10 }, make, approve } }));
        foreach (var g in cloud.Groups)
        {
            var group = g; bool admin = (bool)g["admin"];
            var row = new DockPanel { LastChildFill = false };
            var buttons = Ui.Row(Ui.Button("Open", () => _ = Open(group), true)); DockPanel.SetDock(buttons, Dock.Right); row.Children.Add(buttons);
            row.Children.Add(new StackPanel { Children = { Ui.Text((string)g["name"], 16, true), Ui.Text(admin ? "Admin" : "Member", 12, mute: true) } });
            page.Children.Add(Ui.Card(row, 16));
        }
        page.Children.Add(Ui.Row(Ui.Button("Refresh", () => _ = Do(async () => await cloud.Refresh())), Ui.Button("Log out", () => { cloud.Logout(); Draw(); })));
    }

    void LoginView()
    {
        Head("Groups", "Log in with the same user name and password as the phone app.");
        var user = Shell.Input(280, "");
        var pass = new PasswordBox { Width = 280, Padding = new Thickness(10, 9, 10, 9), Background = Ui.Res("Card"), Foreground = Ui.Res("Ink"), CaretBrush = Ui.Res("Ink"), BorderThickness = new Thickness(0) };
        user.Margin = new Thickness(0, 4, 0, 12); user.HorizontalAlignment = pass.HorizontalAlignment = HorizontalAlignment.Left; pass.Margin = new Thickness(0, 4, 0, 16);
        var buttons = Ui.Row(Ui.Button("Log in", () => _ = Do(async () => await cloud.Login(user.Text, pass.Password)), true), Ui.Button("Create a new account", () => _ = Do(async () => await cloud.Signup(user.Text, pass.Password))));
        page.Children.Add(Ui.Card(new StackPanel { Children = { Ui.Text("User name"), user, Ui.Text("Password"), pass, buttons, Ui.Text("No email or phone number is asked, so a forgotten password cannot be reset.", 12, mute: true) } }));
    }

    static BitmapImage Picture(byte[] data) { var i = new BitmapImage(); i.BeginInit(); i.StreamSource = new MemoryStream(data); i.CacheOption = BitmapCacheOption.OnLoad; i.EndInit(); i.Freeze(); return i; }

    async Task Open(JsonNode g)
    {
        JsonNode info = null; (string Link, byte[] Qr) invite = default;
        await Do(async () => { info = await cloud.Info(g); if ((string)info["me"]["status"] == "active") invite = await cloud.Invite(g); }, false);
        if (info == null) return;
        bool admin = (string)info["me"]["role"] == "admin"; var data = info["group"];
        Head((string)g["name"], $"{(admin ? "Admin" : "Member")}  ·  {(int?)data["photos"] ?? 0} photos  ·  {((long?)data["bytes"] ?? 0) / 1000000} MB");
        var back = Ui.Row(Ui.Button("← All groups", Draw)); back.Margin = new Thickness(0, 0, 0, 12); page.Children.Add(back);
        if (invite.Link != null)
        {
            var text = new StackPanel { Margin = new Thickness(18, 0, 0, 0), MaxWidth = 520, Children = { Ui.Text("Invite", 16, true), Ui.Text("Send it only to people you want in this group: it also unlocks the photos.", 12.5, mute: true), Ui.Row(Ui.Button("Copy invite link", () => { Clipboard.SetText(invite.Link); status.Text = "Invite copied"; }, true)) } };
            page.Children.Add(Ui.Card(Ui.Row(new Image { Source = Picture(invite.Qr), Width = 150, Height = 150 }, text)));
        }
        var actions = Ui.Row(
            Ui.Button("Upload photos or videos", () => { var f = new OpenFileDialog { Multiselect = true, Filter = "Photos and videos|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.mp4;*.mov;*.m4v;*.3gp;*.webm;*.mkv" }; if (f.ShowDialog(shell) == true) _ = Upload(g, f.FileNames.ToList()); }, true),
            Ui.Button("Upload chosen person's photos", () => { var list = shell.Library.ShownPaths(); if (list.Count == 0) status.Text = "Sort a folder in Library and choose a person first."; else _ = Upload(g, list); }),
            Ui.Button("Download all", () => { var f = new OpenFolderDialog { Title = "Save the group's photos in" }; if (f.ShowDialog(shell) == true) _ = Transfer(async (p, t) => { var (dest, message) = await cloud.Download(g, f.FolderName, p, t); Process.Start(new ProcessStartInfo(dest) { UseShellExecute = true }); return message; }); }),
            Ui.Button("Stop", () => work?.Cancel()));
        actions.Margin = new Thickness(0, 0, 0, 16); page.Children.Add(actions);
        if (!admin) return;
        var members = info["members"]?.AsArray() ?? new JsonArray();
        var list2 = new StackPanel();
        foreach (var m in members.Where(m => (string)m["role"] != "admin"))
        {
            var id = (string)m["id"]; bool waiting = (string)m["status"] == "pending";
            var row = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 6, 0, 6) };
            var left = Ui.Row(Ui.Text((string)m["name"] + (waiting ? "  ·  wants to join" : ""), 14, true));
            var right = Ui.Row(); DockPanel.SetDock(right, Dock.Right);
            if (waiting)
            {
                List<byte[]> crops = new();
                try { crops = Cloud.Selfie(g, (string)m["selfie"]); } catch { }
                foreach (var c in crops) left.Children.Add(new Ellipse { Width = 56, Height = 56, Fill = new ImageBrush(Picture(c)), Margin = new Thickness(10, 0, 0, 0) });
                var yes = Ui.Button("Approve", () => _ = Do(async () => await cloud.Approve(g, id, await Faces(crops)), false).ContinueWith(_ => Open(g), TaskScheduler.FromCurrentSynchronizationContext()), true);
                yes.IsEnabled = crops.Count > 0; right.Children.Add(yes);
            }
            else
            {
                var may = new CheckBox { Content = "May add photos", IsChecked = (bool?)m["canUpload"] == true, Foreground = Ui.Res("Ink"), Margin = new Thickness(0, 0, 12, 0) };
                may.Click += (_, _) => _ = Do(async () => await cloud.AllowUpload(g, id, may.IsChecked == true), false);
                right.Children.Add(may);
            }
            right.Children.Add(Ui.Button(waiting ? "Reject" : "Remove", () => { if (MessageBox.Show(shell, $"Remove {(string)m["name"]}?", "Face Orbit", MessageBoxButton.YesNo) == MessageBoxResult.Yes) _ = Do(async () => await cloud.Remove(g, id), false).ContinueWith(_ => Open(g), TaskScheduler.FromCurrentSynchronizationContext()); }));
            row.Children.Add(right); row.Children.Add(left); list2.Children.Add(row);
        }
        page.Children.Add(Ui.Card(new StackPanel { Children = { Ui.Text("Members", 16, true), list2.Children.Count == 0 ? Ui.Text("Nobody has joined yet. Share the invite.", mute: true) : list2 } }));
        var settings = new StackPanel { Children = { Ui.Text("Settings", 16, true) } };
        foreach (var (key, label) in new[] { ("shareAll", "Everyone sees all photos"), ("approval", "I approve each new member"), ("uploadByAll", "Members may add photos"), ("allowDownload", "Members may save photos"), ("closed", "Stop new people joining") })
        {
            var box = new CheckBox { Content = label, IsChecked = (bool?)data[key] == true, Foreground = Ui.Res("Ink"), Margin = new Thickness(0, 8, 0, 0) };
            box.Click += (_, _) => _ = Do(async () => await cloud.Setting(g, key, box.IsChecked == true), false);
            settings.Children.Add(box);
        }
        var last = Ui.Row(Ui.Button("New code (old invites stop)", () => _ = Do(async () => await cloud.NewCode(g), false).ContinueWith(_ => Open(g), TaskScheduler.FromCurrentSynchronizationContext())),
            Ui.Button("Delete group", () => { if (MessageBox.Show(shell, "Delete this group and all its photos for everyone?", "Face Orbit", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) _ = Do(async () => await cloud.Delete(g)); }));
        last.Margin = new Thickness(0, 14, 0, 0); settings.Children.Add(last);
        page.Children.Add(Ui.Card(settings));
    }

    async Task<List<float[]>> Faces(List<byte[]> crops)
    {
        var engine = await Task.Run(() => shell.Library.FastEngine());
        return await Task.Run(() =>
        {
            var views = new List<float[]>();
            foreach (var jpeg in crops.Take(3))
            {
                // room around the face: a face that fills the whole picture is easy to miss
                var src = Picture(jpeg); int w = src.PixelWidth * 2, h = src.PixelHeight * 2;
                var v = new DrawingVisual();
                using (var d = v.RenderOpen()) { d.DrawRectangle(Brushes.Gray, null, new Rect(0, 0, w, h)); d.DrawImage(src, new Rect(w / 4, h / 4, src.PixelWidth, src.PixelHeight)); }
                var wide = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32); wide.Render(v);
                var pic = Images.Pixels(wide);
                lock (engine) { var f = engine.Detect(pic).MaxBy(x => x.Width); if (f != null) { var e = engine.Embed(pic, f); if (views.Count == 0 || Vec.Dot(views[0], e) >= 0.30f) views.Add(e); } }
            }
            if (views.Count == 0) throw new CloudError("This selfie is not usable. Reject and ask them to join again.");
            return views;
        });
    }

    Task Upload(JsonNode g, List<string> paths) => Transfer(async (p, t) => { var engine = await Task.Run(() => shell.Library.FastEngine()); return await cloud.Upload(g, paths, engine, p, t); });

    async Task Transfer(Func<Action<string, int, int>, CancellationToken, Task<string>> run)
    {
        if (work != null) { status.Text = "Please wait for the current transfer to finish."; return; }
        work = new CancellationTokenSource(); bar.Visibility = Visibility.Visible; bar.Value = 0; status.Text = "Starting…";
        IProgress<(string, int, int)> p = new Progress<(string What, int Done, int Total)>(x => { bar.Maximum = Math.Max(1, x.Total); bar.Value = x.Done; status.Text = $"{x.What}  {x.Done} of {x.Total}"; });
        try { status.Text = await run((a, b, c) => p.Report((a, b, c)), work.Token); }
        catch (Exception e) { status.Text = e.Message; }
        work.Dispose(); work = null; bar.Visibility = Visibility.Collapsed;
    }
}
