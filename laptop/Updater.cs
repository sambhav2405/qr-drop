// New versions come from the app's GitHub releases; the downloaded setup installs over this copy.
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace QRDrop;

public static class Updater
{
    const string Latest = "https://api.github.com/repos/sambhav2405/qr-drop/releases/latest";
    static bool busy;
    static DateTime lastCheckUtc = DateTime.MinValue;
    static Version snoozedVer;
    static DateTime snoozedAtUtc = DateTime.MinValue;

    public static Action<Version> OnUpdateFound;

    public static void Watch()
    {
        if (Packaged.Is) return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(20) };
        timer.Tick += (_, _) => Check(false);
        timer.Start();
        Check(false);
    }

    /// byHand: the person pressed the button, so say something even when there is nothing new.
    public static async void Check(bool byHand)
    {
        if (Packaged.Is)
        {
            if (byHand) MessageBox.Show("This copy comes from the Microsoft Store. The Store updates it for you.", "QR Drop");
            return;
        }
        if (busy) return;
        if (!byHand && DateTime.UtcNow - lastCheckUtc < TimeSpan.FromMinutes(10)) return;
        busy = true;
        try
        {
            var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("app-updater");
            using var release = JsonDocument.Parse(await http.GetStringAsync(Latest));
            lastCheckUtc = DateTime.UtcNow;
            var root = release.RootElement;
            var latest = Three(Version.Parse(root.GetProperty("tag_name").GetString().TrimStart('v')));
            var mine = Three(Assembly.GetExecutingAssembly().GetName().Version);
            string url = null;
            foreach (var file in root.GetProperty("assets").EnumerateArray())
                if (file.GetProperty("name").GetString() == "QRDrop-Setup.exe") url = file.GetProperty("browser_download_url").GetString();
            if (latest <= mine || url == null)
            {
                if (byHand) MessageBox.Show($"You already have the newest version ({mine.Major}.{mine.Minor}).", "QR Drop");
                return;
            }
            if (!byHand && snoozedVer == latest && DateTime.UtcNow - snoozedAtUtc < TimeSpan.FromHours(12)) return;
            OnUpdateFound?.Invoke(latest);
            var notes = root.TryGetProperty("body", out var body) ? body.GetString() : "";
            var dlg = new UpdateWindow(http, url, latest, mine, notes);
            if (dlg.ShowDialog() != true) { snoozedVer = latest; snoozedAtUtc = DateTime.UtcNow; }
        }
        catch (Exception)
        {
            if (byHand) MessageBox.Show("Could not check. Is the internet on?", "QR Drop");
        }
        finally { busy = false; }
    }

    static Version Three(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));
}

class UpdateWindow : Window
{
    static SolidColorBrush B(uint rgb) => new(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    readonly ProgressBar bar = new() { Height = 12, Maximum = 1, Margin = new Thickness(6, 10, 6, 0), Foreground = B(0x22B59A), Background = B(0xF3E3D6), BorderThickness = new Thickness(0), Visibility = Visibility.Collapsed };

    public UpdateWindow(HttpClient http, string url, Version latest, Version mine, string notes)
    {
        var ink = B(0x4A2A22);
        var mute = B(0x8A6A5E);
        Title = "QR Drop update";
        Width = 440; SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; Topmost = true; ShowInTaskbar = true;
        FontFamily = new FontFamily("Segoe UI");

        var panel = new StackPanel();
        panel.Children.Add(MainWindow.Text("✨", 40, ink, center: true));
        panel.Children.Add(MainWindow.Text("A new QR Drop is here", 23, B(0xF2674A), FontWeights.Black, center: true));
        panel.Children.Add(MainWindow.Text($"Version {latest.Major}.{latest.Minor}  (you have {mine.Major}.{mine.Minor})", 13, mute, center: true));
        if (!string.IsNullOrWhiteSpace(notes))
            panel.Children.Add(MainWindow.Raised(MainWindow.Text(notes.Length > 400 ? notes[..400] + "…" : notes, 13, ink), B(0xCDF3E9), 18, 14));
        var state = MainWindow.Text("Your files and connected phone stay as they are.", 12, mute, center: true);
        panel.Children.Add(state);
        panel.Children.Add(bar);

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) };
        Button now = null, later = null;
        now = MainWindow.Pill("Update now", B(0xF2674A), Brushes.White, async () =>
        {
            now.IsEnabled = later.IsEnabled = false;
            bar.Visibility = Visibility.Visible;
            try
            {
                var setup = Path.Combine(Path.GetTempPath(), "QRDrop-Setup.exe");
                using (var reply = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
                {
                    reply.EnsureSuccessStatusCode();
                    var total = reply.Content.Headers.ContentLength ?? 0;
                    await using var from = await reply.Content.ReadAsStreamAsync();
                    await using var to = File.Create(setup);
                    var buffer = new byte[1 << 16];
                    long done = 0;
                    int n;
                    while ((n = await from.ReadAsync(buffer)) > 0)
                    {
                        await to.WriteAsync(buffer.AsMemory(0, n));
                        done += n;
                        if (total > 0) { bar.Value = (double)done / total; state.Text = $"Downloading… {done * 100 / total}%"; }
                    }
                }
                Process.Start(new ProcessStartInfo(setup) { UseShellExecute = true });
                Close();
            }
            catch (Exception)
            {
                state.Text = "The download did not finish. Try again.";
                now.IsEnabled = later.IsEnabled = true;
            }
        });
        later = MainWindow.Pill("Later", B(0xFFDACE), ink, Close);
        now.FontSize = later.FontSize = 15;
        buttons.Children.Add(now);
        buttons.Children.Add(later);
        panel.Children.Add(buttons);

        var card = MainWindow.Raised(panel, B(0xFFF8F1), 30, 22);
        card.Margin = new Thickness(18);
        Content = card;
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }
}
