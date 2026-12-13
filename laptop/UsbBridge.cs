// USB cable bridge via adb reverse: zero Wi-Fi/hotspot needed, zero background polling.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace QRDrop;

public static class UsbBridge
{
    public static bool Connected { get; private set; }
    static string adbPath;

    static string FindAdb()
    {
        if (adbPath != null) return adbPath;
        if (OperatingSystem.IsWindows())
        {
            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Android\Sdk\platform-tools\adb.exe"),
                Path.Combine(Environment.GetEnvironmentVariable("ANDROID_HOME") ?? "", @"platform-tools\adb.exe")
            };
            adbPath = candidates.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p)) ?? "adb.exe";
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var candidates = new[]
            {
                "/opt/homebrew/bin/adb",
                "/usr/local/bin/adb",
                "/usr/bin/adb",
                Path.Combine(home, "Library/Android/sdk/platform-tools/adb"),
                Path.Combine(home, "Android/Sdk/platform-tools/adb"),
                Path.Combine(Environment.GetEnvironmentVariable("ANDROID_HOME") ?? "", "platform-tools/adb")
            };
            adbPath = candidates.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p)) ?? "adb";
        }
        return adbPath;
    }

    static (int Code, string Output) RunAdb(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(FindAdb(), args)
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            });
            if (p == null) return (-1, "");
            var outStr = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3500);
            return (p.ExitCode, outStr);
        }
        catch { return (-1, ""); }
    }

    public static Task<bool> RefreshAsync() => Task.Run(() =>
    {
        var (code, output) = RunAdb("devices");
        if (code != 0) { Connected = false; return false; }
        bool hasDevice = output.Split('\n').Skip(1).Any(l => l.Trim().EndsWith("\tdevice") || l.Contains("\tdevice"));
        if (!hasDevice) { Connected = false; return false; }
        var (revCode, _) = RunAdb($"reverse tcp:{Core.Port} tcp:{Core.Port}");
        Connected = revCode == 0;
        return Connected;
    });
}
