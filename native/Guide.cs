using System.Windows;
using System.Windows.Controls;

namespace FaceOrbit;

/// <summary>How to use everything, in short steps.</summary>
static class Guide
{
    static readonly (string Title, string[] Steps)[] Parts =
    {
        ("Sort your photos", new[] { "Choose folder, pick the folder with your photos, then Sort photos.", "Click a person to see their photos. Type a name at the top and press Enter.", "Your original photos are never changed." }),
        ("Get photos from the phone", new[] { "Connect the phone with a USB cable and unlock it.", "On the phone's USB notification choose File transfer. USB debugging is not needed.", "Here: Phone, choose the time period, Copy photos, then Sort these photos." }),
        ("Make a group and invite", new[] { "Groups, write a group name and your name, Create group.", "Open it and Upload photos or videos.", "Show the QR code to the phone, or Copy invite link. Send it only to your people." }),
        ("Join from the phone", new[] { "Phone app: Groups, Join with invite, Scan QR code.", "Write your name, Join group, take a selfie if asked.", "If approval is on: open the group here again and click Approve.", "Groups work over the internet: same Wi-Fi, another Wi-Fi or mobile data." }),
        ("A group made on the phone", new[] { "On the phone: open the group, three dots, Use on another phone or laptop.", "Here: Groups, paste the admin link, Add group.", "Never give the admin link to anyone else. It controls the group." }),
        ("Wi-Fi share", new[] { "For guests nearby: Wi-Fi share on the first page, then they scan the QR.", "Both must be on the same Wi-Fi. If Windows asks, allow Face Orbit on private networks." }),
        ("Year rewind", new[] { "Year rewind, then Choose folder, or pick a person from the list (sort a folder first).", "Auto pick, or click up to 12 photos. Then Make poster or Make video.", "Select, share or save: pick any number of photos to save, ZIP or copy for WhatsApp." }),
    };

    public static void Show(Window owner)
    {
        var page = new StackPanel { Margin = new Thickness(28, 22, 28, 22) };
        page.Children.Add(Ui.Text("Setup guide", 24, true));
        foreach (var (title, steps) in Parts)
        {
            var inside = new StackPanel { Children = { Ui.Text(title, 15, true) } };
            for (int i = 0; i < steps.Length; i++) { var line = Ui.Text($"{i + 1}.  {steps[i]}", 13.5); line.TextWrapping = TextWrapping.Wrap; line.Margin = new Thickness(0, 6, 0, 0); inside.Children.Add(line); }
            page.Children.Add(Ui.Card(inside, 16));
        }
        new Window { Title = "Setup guide", Owner = owner, Width = 720, Height = 720, Background = Ui.Res("Panel"), WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = page } }.Show();
    }
}
