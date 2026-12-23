// QRDrop-Setup.exe is the app itself: under any other name than QRDrop.exe it installs itself.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;

namespace QRDrop;

public static class Setup
{
    public static bool IsSetup =>
        !Packaged.Is &&
        !string.Equals(Path.GetFileName(Environment.ProcessPath), "QRDrop.exe", StringComparison.OrdinalIgnoreCase);

    // "--test <dir>" installs into <dir> and leaves the firewall, autostart and real shortcuts alone.
    public static void Install(string[] args)
    {
        bool test = args.Length == 2 && args[0] == "--test";
        var root = test ? Path.GetFullPath(args[1]) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "QRDrop");
        var exe = Path.Combine(root, "app", "QRDrop.exe");
        if (!test && MessageBox.Show($"Install QR Drop?\n\nFolder: {root}\nWindows will ask once for permission, so your phone can reach this laptop.",
                "QR Drop Setup", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(exe));
            foreach (var p in Process.GetProcessesByName("QRDrop")) // an older copy of this install
                if (string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(5000); }
            File.Copy(Environment.ProcessPath, exe, true);
            using (var apk = Assembly.GetExecutingAssembly().GetManifestResourceStream("QRDrop.apk"))
            using (var file = File.Create(Path.Combine(root, "QRDrop-phone.apk")))
                apk.CopyTo(file);

            var folders = test
                ? new[] { Path.Combine(root, "shortcuts") }
                : new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.Programs) };
            foreach (var folder in folders) Shortcut(folder, exe);
            if (!test) RegisterContextMenu(exe);

            bool allowed = test || AllowThroughFirewall(exe);
            Process.Start(new ProcessStartInfo(exe, test ? "--hidden --no-autostart" : "") { UseShellExecute = true });
            if (!test && !allowed)
                MessageBox.Show("Installed, but the firewall permission was not given, so the phone cannot connect yet.\nRun this setup again and press Yes.", "QR Drop Setup");
        }
        catch (Exception e)
        {
            if (test) { Console.Error.WriteLine(e); Environment.ExitCode = 1; }
            else MessageBox.Show("Setup failed: " + e.Message, "QR Drop Setup");
        }
    }

    static void Shortcut(string folder, string exe, string linkName = "QR Drop.lnk")
    {
        Directory.CreateDirectory(folder);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        var link = shell.CreateShortcut(Path.Combine(folder, linkName));
        link.TargetPath = exe;
        link.WorkingDirectory = Path.GetDirectoryName(exe);
        link.Description = "QR Drop (Ctrl+Alt+Q)";
        link.Save();
    }

    public static void RegisterContextMenu(string exe, bool enable = true)
    {
        if (Packaged.Is) return;
        try
        {
            var sendTo = Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
            var sendToLink = Path.Combine(sendTo, "QR Drop (Phone).lnk");
            if (enable)
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\*\shell\QRDropSend"))
                {
                    k.SetValue("", "Send to phone (QR Drop)");
                    k.SetValue("Icon", $"\"{exe}\",0");
                    k.SetValue("MultiSelectModel", "Player");
                    using var cmd = k.CreateSubKey("command");
                    cmd.SetValue("", $"\"{exe}\" --send \"%1\"");
                }
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\Directory\shell\QRDropSend"))
                {
                    k.SetValue("", "Send folder to phone (QR Drop)");
                    k.SetValue("Icon", $"\"{exe}\",0");
                    using var cmd = k.CreateSubKey("command");
                    cmd.SetValue("", $"\"{exe}\" --send \"%1\"");
                }
                Shortcut(sendTo, exe, "QR Drop (Phone).lnk");
            }
            else
            {
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\*\shell\QRDropSend", false);
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Directory\shell\QRDropSend", false);
                if (File.Exists(sendToLink)) File.Delete(sendToLink);
            }
        }
        catch { }
    }

    public static bool IsContextMenuEnabled()
    {
        if (Packaged.Is) return false;
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\*\shell\QRDropSend");
        return k != null;
    }

    static bool AllowThroughFirewall(string exe)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, "--firewall") { UseShellExecute = true, Verb = "runas" });
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; } // the person pressed No
    }

    /// Runs elevated. Only ever touches rules for this very exe.
    public static int Firewall()
    {
        if (Packaged.Is) return 0;
        var exe = Environment.ProcessPath;
        Netsh($"advfirewall firewall delete rule name=all program=\"{exe}\"");
        return Netsh($"advfirewall firewall add rule name=\"QR Drop\" dir=in action=allow program=\"{exe}\" protocol=TCP localport={Core.Port},{WebHost.WebPort} remoteip=localsubnet profile=any");
    }

    static int Netsh(string arguments)
    {
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), arguments) { CreateNoWindow = true, UseShellExecute = false });
        p.WaitForExit();
        return p.ExitCode;
    }
}
