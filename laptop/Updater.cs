// New versions come from the app's GitHub releases; the downloaded setup installs over this copy.
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace QRDrop;

public static class Updater
{
    const string Latest = "https://api.github.com/repos/sambhav2405/qr-drop/releases/latest";

    public static void Watch()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromHours(12) };
        timer.Tick += (_, _) => Check();
        timer.Start();
        Check();
    }

    static async void Check()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("app-updater");
            using var release = JsonDocument.Parse(await http.GetStringAsync(Latest));
            var latest = Three(Version.Parse(release.RootElement.GetProperty("tag_name").GetString().TrimStart('v')));
            var mine = Three(Assembly.GetExecutingAssembly().GetName().Version);
            if (latest <= mine) return;
            string url = null;
            foreach (var file in release.RootElement.GetProperty("assets").EnumerateArray())
                if (file.GetProperty("name").GetString() == "QRDrop-Setup.exe") url = file.GetProperty("browser_download_url").GetString();
            if (url == null) return;
            if (MessageBox.Show($"QR Drop {latest} is ready (you have {mine}).\nDownload and install it now?", "QR Drop update",
                    MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            var setup = Path.Combine(Path.GetTempPath(), "QRDrop-Setup.exe");
            await File.WriteAllBytesAsync(setup, await http.GetByteArrayAsync(url));
            Process.Start(new ProcessStartInfo(setup) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // offline or GitHub busy: the next check will try again
        }
    }

    static Version Three(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));
}
