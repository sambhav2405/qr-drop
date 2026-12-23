// The same app can be installed from the Microsoft Store (an MSIX package) or with QRDrop-Setup.exe.
// Inside the Store package Windows itself updates the app, starts it with Windows and keeps the install folder read-only,
// so those few things are done differently. Everything else (pairing, sending, Bluetooth, the web page) is identical.
#if WINDOWS
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Windows.ApplicationModel;

namespace QRDrop;

public static class Packaged
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetCurrentPackageFullName(ref int length, StringBuilder name);

    /// True when running from the Store package (no package identity = 15700).
    public static readonly bool Is = Detect();

    static bool Detect()
    {
        try { int len = 0; return GetCurrentPackageFullName(ref len, null) != 15700; }
        catch { return false; }
    }

    public const string StartupId = "QRDropStartup";

    public static async Task<bool> StartupOnAsync()
    {
        try { var t = await StartupTask.GetAsync(StartupId); return t.State == StartupTaskState.Enabled; }
        catch { return false; }
    }

    public static async Task SetStartupAsync(bool on)
    {
        try
        {
            var t = await StartupTask.GetAsync(StartupId);
            if (on) await t.RequestEnableAsync(); else t.Disable();
        }
        catch { }
    }

    /// Reads files or text when the user shares something to QR Drop via the Windows Share sheet.
    public static async Task<(string[] Files, string Text)?> TryReadShareTargetAsync()
    {
        if (!Is) return null;
        try
        {
            var args = AppInstance.GetActivatedEventArgs();
            if (args is not Windows.ApplicationModel.Activation.ShareTargetActivatedEventArgs shareArgs) return null;
            var op = shareArgs.ShareOperation;
            op.ReportStarted();
            string text = null;
            var files = new System.Collections.Generic.List<string>();
            if (op.Data.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                var items = await op.Data.GetStorageItemsAsync();
                foreach (var it in items)
                    if (!string.IsNullOrEmpty(it.Path)) files.Add(it.Path);
            }
            if (files.Count == 0 && op.Data.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.WebLink))
            {
                var uri = await op.Data.GetWebLinkAsync();
                if (uri != null) text = uri.AbsoluteUri;
            }
            if (files.Count == 0 && string.IsNullOrEmpty(text) && op.Data.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
            {
                text = await op.Data.GetTextAsync();
            }
            op.ReportCompleted();
            return (files.ToArray(), text);
        }
        catch { return null; }
    }
}
#endif
