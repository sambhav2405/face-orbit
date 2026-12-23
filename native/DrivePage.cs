using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace FaceOrbit;

/// <summary>Paste a Drive link, choose people, save only their photos.</summary>
public sealed class DrivePage : DockPanel
{
    readonly Shell shell;
    readonly DriveFinder finder = new();
    readonly TextBox link = Shell.Input(560);
    readonly TextBlock status = Ui.Text("The folder must be shared as \"Anyone with the link\". Use it only for photos you are allowed to see.", mute: true), chosenText = Ui.Text("", 13, true);
    readonly ProgressBar bar = new() { Height = 4, Background = Ui.Res("Line"), Foreground = Ui.Res("Amber"), BorderThickness = new Thickness(0), Margin = new Thickness(0, 10, 0, 6) };
    readonly WrapPanel faces = new();
    readonly ComboBox mode = Ui.Combo(0, "Photos with any of them", "All of them together", "Only that person alone"), arrange = Ui.Combo(0, "One folder", "Keep Drive folders", "Folders by date", "Folders by place");
    readonly Button find, save, stop;
    readonly List<DrivePerson> chosen = new();
    CancellationTokenSource work;

    public DrivePage(Shell owner)
    {
        shell = owner;
        find = Ui.Button("Find people", () => _ = Find(), true);
        stop = Ui.Button("Stop", () => work?.Cancel()); stop.IsEnabled = false;
        save = Ui.Button("Save photos", () => _ = Save(), true); save.IsEnabled = false;
        mode.SelectionChanged += (_, _) => Count();
        var head = new StackPanel { Margin = new Thickness(32, 26, 32, 0) };
        head.Children.Add(Ui.Text("Google Drive folder", 26, true));
        var row = Ui.Row(link, find, stop); row.Margin = new Thickness(0, 14, 0, 0); head.Children.Add(row);
        head.Children.Add(bar); head.Children.Add(status);
        SetDock(head, Dock.Top); Children.Add(head);
        var foot = Ui.Row(mode, arrange, save, chosenText); foot.Margin = new Thickness(32, 10, 32, 20);
        SetDock(foot, Dock.Bottom); Children.Add(foot);
        Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = faces, Margin = new Thickness(26, 14, 14, 0) });
    }

    Action<string, int, int> Report()
    {
        IProgress<(string, int, int)> p = new Progress<(string What, int Done, int Total)>(x => { status.Text = x.Total > 0 ? $"{x.What}  {x.Done} of {x.Total}" : $"{x.What}  {x.Done} photos"; bar.Maximum = Math.Max(1, x.Total); bar.Value = x.Total > 0 ? x.Done : 0; });
        return (a, b, c) => p.Report((a, b, c));
    }
    void Busy(bool yes) { find.IsEnabled = !yes; stop.IsEnabled = yes; save.IsEnabled = !yes && chosen.Count > 0; }

    async Task Find()
    {
        if (work != null) return;
        work = new CancellationTokenSource(); chosen.Clear(); faces.Children.Clear(); Busy(true); Count();
        var text = link.Text; var report = Report(); var token = work.Token;
        try
        {
            var engine = await Task.Run(() => shell.Library.Engine());
            await finder.Scan(text, engine, Library.DataDir, report, token);
            status.Text = $"{finder.People.Count} people found in {finder.Files.Count} photos. Click the faces you want." + (finder.Failed > 0 ? $"  ({finder.Failed} could not be read)" : "");
        }
        catch (OperationCanceledException) { status.Text = $"Stopped. {finder.People.Count} people so far."; }
        catch (Exception ex) { status.Text = ex.Message; }
        Show_(); work.Dispose(); work = null; Busy(false);
    }

    void Show_()
    {
        faces.Children.Clear();
        foreach (var p in finder.People)
        {
            var img = new BitmapImage(); img.BeginInit(); img.StreamSource = new MemoryStream(p.Crop); img.CacheOption = BitmapCacheOption.OnLoad; img.EndInit(); img.Freeze();
            var face = new Ellipse { Width = 96, Height = 96, StrokeThickness = 4, Stroke = Brushes.Transparent, Fill = new ImageBrush(img) };
            var count = Ui.Text($"{p.Photos.Count} photos", 11.5, mute: true); count.HorizontalAlignment = HorizontalAlignment.Center;
            var card = new StackPanel { Width = 116, Margin = new Thickness(6), Cursor = Cursors.Hand, Background = Brushes.Transparent, Children = { face, count } };
            card.MouseLeftButtonUp += (_, _) => { if (!chosen.Remove(p)) chosen.Add(p); face.Stroke = chosen.Contains(p) ? Ui.Res("Amber") : Brushes.Transparent; Count(); save.IsEnabled = chosen.Count > 0; };
            faces.Children.Add(card);
        }
    }
    string Mode => mode.SelectedIndex == 1 ? "together" : mode.SelectedIndex == 2 ? "alone" : "any";
    void Count() => chosenText.Text = chosen.Count == 0 ? "" : $"{finder.Select(chosen, Mode).Count} photos";

    async Task Save()
    {
        var items = finder.Select(chosen, Mode);
        if (items.Count == 0 || work != null) { status.Text = "No photos match this choice."; return; }
        var dialog = new OpenFolderDialog { Title = "Save the photos in" };
        if (dialog.ShowDialog(shell) != true) return;
        work = new CancellationTokenSource(); Busy(true);
        var how = new[] { "one", "folder", "date", "place" }[arrange.SelectedIndex]; var report = Report(); var token = work.Token;
        try
        {
            var (root, saved, lost) = await finder.Download(items, how, dialog.FolderName, report, token);
            status.Text = $"{saved} photos saved in {root}" + (lost > 0 ? $", {lost} failed" : "");
            Process.Start(new ProcessStartInfo(root) { UseShellExecute = true });
        }
        catch (OperationCanceledException) { status.Text = "Stopped."; }
        catch (Exception ex) { status.Text = ex.Message; }
        work.Dispose(); work = null; Busy(false);
    }
}
