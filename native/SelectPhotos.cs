using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace FaceOrbit;

/// <summary>Every photo of the chosen person, month or year: click any number, then save copies, make a ZIP or copy them for WhatsApp.</summary>
static class SelectPhotos
{
    public static void Show(Window owner, string title, List<(string Path, DateTime Taken)> photos)
    {
        var picked = new HashSet<string>();
        var boxes = new Dictionary<string, Border>();
        var count = Ui.Text("", mute: true);
        var w = new Window { Title = title, Owner = owner, Width = 1020, Height = 720, Background = Ui.Res("Panel"), WindowStartupLocation = WindowStartupLocation.CenterOwner };
        void Mark()
        {
            foreach (var (path, box) in boxes) { bool on = picked.Contains(path); box.BorderBrush = on ? Ui.Res("Amber") : Brushes.Transparent; box.Child.Visibility = on ? Visibility.Visible : Visibility.Collapsed; }
            count.Text = $"{picked.Count} of {photos.Count} selected";
        }
        List<string> Chosen() => photos.Where(p => picked.Contains(p.Path)).Select(p => p.Path).ToList();
        bool Nothing() { if (picked.Count > 0) return false; count.Text = "Click the photos you want first."; return true; }
        string name = string.Join("_", title.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.');

        FrameworkElement Row((string Path, DateTime Taken)[] shots)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var s in shots)
            {
                var tick = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = Ui.Res("Amber"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8), Visibility = Visibility.Collapsed, Child = new TextBlock { Text = "✓", Foreground = Brushes.Black, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
                var box = new Border { Width = 156, Height = 156, Margin = new Thickness(4), CornerRadius = new CornerRadius(12), Background = Ui.Res("Card"), BorderThickness = new Thickness(3), Cursor = Cursors.Hand, Child = tick, ToolTip = s.Taken.ToString("d MMM yyyy") };
                box.MouseLeftButtonUp += (_, _) => { if (!picked.Remove(s.Path)) picked.Add(s.Path); Mark(); };
                boxes[s.Path] = box; row.Children.Add(box);
            }
            bool loaded = false;
            row.Loaded += async (_, _) =>
            {
                if (loaded) return;
                loaded = true;
                for (int i = 0; i < shots.Length; i++) { var img = await Ui.Thumb(shots[i].Path, 320); if (img != null) ((Border)row.Children[i]).Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill }; }
            };
            return row;
        }
        var list = new ListBox { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(16, 0, 8, 0), ItemsSource = photos.Chunk(5).Select(Row).ToList() };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled); VirtualizingPanel.SetScrollUnit(list, ScrollUnit.Pixel);
        var plain = new Style(typeof(ListBoxItem));
        plain.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(ListBoxItem)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) }));
        plain.Setters.Add(new Setter(UIElement.FocusableProperty, false));
        list.ItemContainerStyle = plain;

        async Task Do(string doing, Func<string> work)
        {
            count.Text = doing;
            try { count.Text = await Task.Run(work); } catch (Exception ex) { count.Text = "Could not do it: " + ex.Message; }
        }
        var save = Ui.Button("Save to a folder", () =>
        {
            if (Nothing()) return;
            var d = new OpenFolderDialog { Title = "Save the selected photos in" };
            if (d.ShowDialog(w) != true) return;
            var target = Path.Combine(d.FolderName, name); var files = Chosen();
            _ = Do("Saving…", () => { LibraryPage.Copy(files.Select(p => new Shot { Path = p }), target); Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); return $"{files.Count} photos saved"; });
        }, true);
        var zip = Ui.Button("ZIP", () =>
        {
            if (Nothing()) return;
            var d = new SaveFileDialog { Filter = "ZIP file|*.zip", FileName = name + ".zip" };
            if (d.ShowDialog(w) != true) return;
            var files = Chosen(); var path = d.FileName;
            _ = Do("Making the ZIP…", () =>
            {
                if (File.Exists(path)) File.Delete(path);
                using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in files)
                {
                    var entry = Path.GetFileName(f);
                    for (int i = 2; !used.Add(entry); i++) entry = $"{Path.GetFileNameWithoutExtension(f)} ({i}){Path.GetExtension(f)}";
                    archive.CreateEntryFromFile(f, entry, CompressionLevel.NoCompression);
                }
                return $"ZIP saved with {files.Count} photos";
            });
        });
        var copy = Ui.Button("Copy for WhatsApp", () =>
        {
            if (Nothing()) return;
            var files = new System.Collections.Specialized.StringCollection();
            foreach (var p in Chosen().Take(30)) files.Add(p);
            Clipboard.SetFileDropList(files);
            count.Text = $"{files.Count} photos copied. Open a chat in WhatsApp and press Ctrl+V." + (picked.Count > 30 ? " (first 30)" : "");
        });
        var all = Ui.Button("Select all / none", () => { if (picked.Count == photos.Count) picked.Clear(); else foreach (var p in photos) picked.Add(p.Path); Mark(); });

        var head = new StackPanel { Margin = new Thickness(20, 16, 20, 8), Children = { Ui.Text(title, 22, true), count } };
        var foot = Ui.Row(all, copy, zip, save); foot.Margin = new Thickness(20, 10, 12, 16); foot.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = new DockPanel();
        DockPanel.SetDock(head, Dock.Top); panel.Children.Add(head);
        DockPanel.SetDock(foot, Dock.Bottom); panel.Children.Add(foot);
        panel.Children.Add(list);
        w.Content = panel; Mark(); w.Show();
    }
}
