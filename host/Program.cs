// Cross-platform QR Drop host for macOS (Apple Silicon & Intel) and Linux.
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace QRDrop;

public static class Program
{
    public static void Main(string[] args)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "QRDrop");
        Directory.CreateDirectory(root);
        var core = new Core(root);
        try { core.Start(); }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Could not start on port {Core.Port}: {e.Message}");
            Environment.Exit(1);
        }

        // Auto-trust inside active QR session so headless Mac/Linux hosts accept scanned phones smoothly
        core.ApprovePair = (_, _) => true;

        var relayPath = Path.Combine(core.Data, "cloud-relay");
        bool relayOn = !File.Exists(relayPath) || File.ReadAllText(relayPath).Trim() != "0";
        using var relay = new RelayBridge(core);
        relay.SetEnabled(relayOn, () => true);

        using var web = new WebHost(
            core,
            relay,
            () => relayOn,
            on =>
            {
                relayOn = on;
                try { File.WriteAllText(relayPath, on ? "1" : "0"); } catch { }
                relay.SetEnabled(on, () => true);
            });
        web.Start();

        UsbBridge.RefreshAsync().GetAwaiter().GetResult();
        var localUi = $"http://127.0.0.1:{WebHost.WebPort}/";
        var lanUi = web.LocalLanUrl();
        var longWeb = core.QrText();
        var shortWeb = Core.ShortenUrlAsync(longWeb).GetAwaiter().GetResult();

        Console.WriteLine("=========================================");
        Console.WriteLine("  QR Drop is running!");
        Console.WriteLine($"  Local UI  : {localUi}");
        Console.WriteLine($"  Wi-Fi Web : {lanUi}");
        Console.WriteLine($"  Short Link: {shortWeb}");
        Console.WriteLine($"  Long Link : {longWeb}");
        Console.WriteLine($"  Received  : {core.Received}");
        Console.WriteLine("  Press Ctrl+C to quit.");
        Console.WriteLine("=========================================");

        if (!Array.Exists(args, a => a == "--headless")) OpenBrowser(localUi);

        using var quit = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };
        quit.Wait();
    }

    static void OpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsMacOS()) Process.Start("open", url);
            else if (OperatingSystem.IsLinux()) Process.Start("xdg-open", url);
            else if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }
}
