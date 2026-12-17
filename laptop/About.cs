// One clean "About / Developer" window.
using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace QRDrop;

static class About
{
    public static void Show(Window owner)
    {
        var v = typeof(About).Assembly.GetName().Version;
        var ver = v == null ? "" : $"{v.Major}.{v.Minor}" + (v.Build > 0 ? $".{v.Build}" : "");
        var w = new Window
        {
            Title = "About QR Drop", Width = 380, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xEE, 0xDE)),
            Topmost = true
        };
        var ink = new SolidColorBrush(Color.FromRgb(0x4A, 0x2A, 0x22));
        var coral = new SolidColorBrush(Color.FromRgb(0xF2, 0x67, 0x4A));
        var p = new StackPanel { Margin = new Thickness(24) };
        p.Children.Add(new TextBlock { Text = "QR Drop", FontSize = 28, FontWeight = FontWeights.Black, Foreground = coral });
        p.Children.Add(new TextBlock { Text = "Version " + ver, Foreground = ink, Margin = new Thickness(0, 0, 0, 12) });
        p.Children.Add(new TextBlock { Text = "Made by Sambhav Jain", FontSize = 16, FontWeight = FontWeights.Bold, Foreground = ink });
        var mail = "jainsambhav877" + "@" + "gmail.com";
        p.Children.Add(Link(mail, "mailto:" + mail));
        p.Children.Add(Link("Apps: sambhav2405.github.io/apps", "https://sambhav2405.github.io/apps/"));
        p.Children.Add(Link("Source code on GitHub", "https://github.com/sambhav2405/qr-drop"));
        p.Children.Add(new TextBlock
        {
            Text = "Your files go straight between your own devices, encrypted. Built with .NET and QRCoder; ideas from LocalSend, KDE Connect and PairDrop.",
            TextWrapping = TextWrapping.Wrap, Foreground = ink, Margin = new Thickness(0, 12, 0, 12), FontSize = 12
        });
        var b = new Button { Content = "Check for update", Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Left };
        b.Click += (_, _) => Updater.Check(true);
        p.Children.Add(b);
        w.Content = p;
        w.Show();
    }

    static UIElement Link(string text, string url)
    {
        var h = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(text)) { NavigateUri = new Uri(url) };
        h.RequestNavigate += (_, e) => { try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { } };
        return new TextBlock(h) { Margin = new Thickness(0, 3, 0, 0) };
    }
}
