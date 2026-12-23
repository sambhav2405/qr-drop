// Window, tray, Ctrl+Alt+Q, clipboard sync, folder transfer, right-click Send to phone.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using QRCoder;
using Forms = System.Windows.Forms;

namespace QRDrop;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--firewall") { Environment.ExitCode = Setup.Firewall(); return; }
        if (Setup.IsSetup) { Setup.Install(args); return; }

        // Support native Windows Share sheet (MSIX ShareTarget)
        string[] sharedFiles = Array.Empty<string>();
        string sharedText = null;
        if (Packaged.Is)
        {
            try
            {
                var shared = Packaged.TryReadShareTargetAsync().GetAwaiter().GetResult();
                if (shared.HasValue)
                {
                    sharedFiles = shared.Value.Files ?? Array.Empty<string>();
                    sharedText = shared.Value.Text;
                }
            }
            catch { }
        }

        var sendPaths = args.Where(a => !a.StartsWith("--") && (File.Exists(a) || Directory.Exists(a)))
            .Concat(sharedFiles.Where(p => File.Exists(p) || Directory.Exists(p)))
            .ToArray();
        bool fromSendArg = args.Contains("--send") || sendPaths.Length > 0 || !string.IsNullOrEmpty(sharedText);

        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, "QRDrop-show");
        using var one = new Mutex(true, "QRDrop-one", out bool first);
        if (!first)
        {
            if (sendPaths.Length > 0) SendToPipe(sendPaths);
            else show.Set();
            return;
        }

        // the exe lives in <root>\app
        // (the Store package's own folder is read-only, so it keeps its data in the same Music\QRDrop folder as the normal install)
        var root = Packaged.Is
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "QRDrop")
            : Directory.GetParent(AppContext.BaseDirectory.TrimEnd('\\')).FullName;
        var core = new Core(root);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try { core.Start(); }
        catch (System.Net.Sockets.SocketException e) { MessageBox.Show("Port " + Core.Port + " is busy: " + e.Message, "QR Drop"); return; }
        var window = new MainWindow(core, !args.Contains("--no-autostart"));

        new Thread(() => { while (true) { show.WaitOne(); app.Dispatcher.BeginInvoke(window.ShowQr); } }) { IsBackground = true }.Start();
        new Thread(() => PipeServer(app, window)) { IsBackground = true }.Start();

        if (sendPaths.Length > 0) app.Dispatcher.BeginInvoke(() => window.EnqueuePaths(sendPaths));
        else if (!string.IsNullOrEmpty(sharedText)) app.Dispatcher.BeginInvoke(() => window.SendSharedText(sharedText));
        else if (!args.Contains("--hidden") && !fromSendArg) window.ShowQr();

        app.Startup += (_, _) => Updater.Watch();
        app.Run();
    }

    static void SendToPipe(string[] paths)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", "QRDrop-pipe", PipeDirection.Out);
            client.Connect(2000);
            using var writer = new StreamWriter(client, Encoding.UTF8);
            foreach (var p in paths) writer.WriteLine(p);
            writer.Flush();
        }
        catch { }
    }

    static void PipeServer(Application app, MainWindow window)
    {
        while (true)
        {
            try
            {
                using var server = new NamedPipeServerStream("QRDrop-pipe", PipeDirection.In, 4);
                server.WaitForConnection();
                using var reader = new StreamReader(server, Encoding.UTF8);
                var paths = new List<string>();
                string line;
                while ((line = reader.ReadLine()) != null)
                    if (File.Exists(line) || Directory.Exists(line)) paths.Add(line);
                if (paths.Count > 0) app.Dispatcher.BeginInvoke(() => window.EnqueuePaths(paths.ToArray()));
            }
            catch { Thread.Sleep(200); }
        }
    }
}

public class MainWindow : Window
{
    static SolidColorBrush B(uint rgb) => new(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    static Brush Back = B(0xFFEEDE), Card = B(0xFFF8F1), Ink = B(0x4A2A22), Mute = B(0x8A6A5E),
        Coral = B(0xF2674A), Teal = B(0x22B59A), Mint = B(0xCDF3E9), Peach = B(0xFFDACE), Sun = B(0xFFE3A3);
    static void ApplyTheme(bool dark)
    {
        if (dark)
        {
            Back = B(0x1E1614); Card = B(0x2B201D); Ink = B(0xF7EBE3); Mute = B(0xBFA397);
            Coral = B(0xF2674A); Teal = B(0x22B59A); Mint = B(0x1E3B35); Peach = B(0x442A24); Sun = B(0x4A3B1E);
        }
        else
        {
            Back = B(0xFFEEDE); Card = B(0xFFF8F1); Ink = B(0x4A2A22); Mute = B(0x8A6A5E);
            Coral = B(0xF2674A); Teal = B(0x22B59A); Mint = B(0xCDF3E9); Peach = B(0xFFDACE); Sun = B(0xFFE3A3);
        }
    }
    bool darkModeEnabled;
    string darkModePath;
    bool autoSortEnabled;
    string autoSortPath;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    readonly Core core;
    readonly Image qr = new() { Width = 228, Height = 228 };
    readonly TextBlock status, progress;
    readonly Border progressBar, outWrap;
    readonly StackPanel list = new();
    readonly StackPanel outList = new();
    TextBlock phoneState;
    Border phoneBadge;
    System.Windows.Controls.ComboBox sendTo;
    string phoneListKey = null;

    // keeps the "Send to" chooser in step with the phones that really answered in the last minute
    void RefreshPhoneList()
    {
        var live = core.Phones.Values.Where(p => DateTime.UtcNow - p.Seen < TimeSpan.FromMinutes(1)).OrderBy(p => p.Name).ToList();
        var key = string.Join("|", live.Select(p => p.Id + p.Name));
        if (key == phoneListKey) return;
        phoneListKey = key;
        var keep = core.Outbox.Target;
        sendTo.Items.Clear();
        sendTo.Items.Add(new ComboBoxItem { Content = live.Count > 1 ? $"Everyone ({live.Count})" : "Everyone", Tag = null });
        foreach (var p in live) sendTo.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Id });
        var sel = sendTo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == keep);
        sendTo.SelectedItem = sel ?? sendTo.Items[0];   // a phone that left goes back to Everyone
        sendTo.Visibility = live.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }
    int shownOut = -1;
    readonly List<(TextBlock, Item)> timers = new();
    readonly Forms.NotifyIcon tray;
    int shownVersion = -1;
    string qrData;
    string activeFilter = "all";
    string searchQuery = "";
    TextBox searchBox;
    readonly Dictionary<string, Button> filterBtns = new();
    Border publicWifiTip;
    bool wifiTipDismissed;
    DateTime lastWifiCheckUtc = DateTime.MinValue;
    string lastArrivedPath;
    readonly List<string> clipHistory = new();

    PeerClient peer;
    bool sendToPeer;
    Border peerBar;
    TextBlock peerLabel;
    Button peerTargetBtn;
    Button trustedBtn;
    int shownTrusted = -1;

    CheckBox relayCheck;
    Button relayQuickBtn;
    TextBlock longLinkText;
    StackPanel pairTab, settingsTab;
    Button pairTabBtn, settingsTabBtn;

    bool autoClipEnabled;
    readonly string autoClipPath;
    bool cloudRelayEnabled;
    readonly string cloudRelayPath;
    readonly RelayBridge relay;
    readonly NetLink net;
    readonly WebHost web;
    BtBridge bt;
    void BrowserAccess()
    {
        if (!web.LanOpen) web.SetLan(true);
        var r = MessageBox.Show($"Other devices on this Wi-Fi can open:\n{web.LocalLanUrl()}\n\nTheir pairing code (valid 2 minutes): {web.PairCode()}\n\nThe connection is encrypted. Your browser will warn once about the certificate: that is normal. Continue only if it starts with {web.CertShort}.\n\nPress No to turn browser access OFF.",
            "Browser access is ON", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (r == MessageBoxResult.No) web.SetLan(false);
    }

    readonly DispatcherTimer timer;
    int lastPhoneClipHash;
    int lastAutoSentHash;
    DateTime suppressClipUntil = DateTime.MinValue;

    public MainWindow(Core core, bool mayAutoStart)
    {
        this.core = core;
        darkModePath = Path.Combine(core.Data, "theme");
        darkModeEnabled = File.Exists(darkModePath) && File.ReadAllText(darkModePath).Trim().Equals("dark", StringComparison.OrdinalIgnoreCase);
        ApplyTheme(darkModeEnabled);
        autoSortPath = Path.Combine(core.Data, "auto-sort");
        autoSortEnabled = File.Exists(autoSortPath) && File.ReadAllText(autoSortPath).Trim() == "1";
        core.AutoSortReceived = autoSortEnabled;

        Title = "QR Drop";
        Width = 960; Height = 690; MinWidth = 860; MinHeight = 620;
        Background = Back;
        FontFamily = new FontFamily("Segoe UI");
        Foreground = Ink;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        RestoreWindowBounds();
        var iconUri = new Uri("pack://application:,,,/app.ico");
        Icon = BitmapFrame.Create(iconUri);

        autoClipPath = Path.Combine(core.Data, "auto-clip");
        autoClipEnabled = !File.Exists(autoClipPath) || File.ReadAllText(autoClipPath).Trim() != "0";
        cloudRelayPath = Path.Combine(core.Data, "cloud-relay");
        cloudRelayEnabled = !File.Exists(cloudRelayPath) || File.ReadAllText(cloudRelayPath).Trim() != "0";
        relay = new RelayBridge(core);
        relay.Arrived += item => Dispatcher.BeginInvoke(() => Arrived(item));
        relay.StatusChanged += msg => Dispatcher.BeginInvoke(() => SetStatus(msg));
        web = new WebHost(core, relay, () => cloudRelayEnabled, SetCloudRelay);
        net = new NetLink(core);
        web.Net = net;
        net.Arrived += item => Dispatcher.BeginInvoke(() => Arrived(item));
        net.Status += (msg, f) => Dispatcher.BeginInvoke(() => SetStatus(f >= 0 && f < 1 ? $"🌐 {msg} · {f * 100:0}%" : "🌐 " + msg));
        web.BrowserPaired += ua => Dispatcher.BeginInvoke(() => { try { tray.ShowBalloonTip(4000, "QR Drop", "A browser just connected with the code.", Forms.ToolTipIcon.Info); } catch { } });
        web.Arrived += item => Dispatcher.BeginInvoke(() => Arrived(item));
        try { web.Start(); } catch { }
        try { bt = new BtBridge(core); _ = bt.StartAsync(); } catch { }

        var grid = new Grid { Margin = new Thickness(16) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(345) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());

        // --- LEFT COLUMN: Separated into "Pair QR" & "Settings" tabs ---
        var leftShell = new DockPanel();

        var tabBarGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        tabBarGrid.ColumnDefinitions.Add(new ColumnDefinition());
        tabBarGrid.ColumnDefinitions.Add(new ColumnDefinition());
        pairTabBtn = Pill("▣  Pair QR", Teal, Brushes.White, () => SelectLeftTab(0));
        pairTabBtn.Margin = new Thickness(0, 0, 4, 0);
        settingsTabBtn = Pill("⚙  Settings", Brushes.Transparent, Ink, () => SelectLeftTab(1));
        settingsTabBtn.Margin = new Thickness(4, 0, 0, 0);
        Grid.SetColumn(settingsTabBtn, 1);
        tabBarGrid.Children.Add(pairTabBtn);
        tabBarGrid.Children.Add(settingsTabBtn);
        var tabBarWrap = new Border { Background = Back, CornerRadius = new CornerRadius(18), Padding = new Thickness(5), Child = tabBarGrid };
        DockPanel.SetDock(tabBarWrap, Dock.Top);
        leftShell.Children.Add(tabBarWrap);

        status = Text("Ready to scan", 12, Teal, FontWeights.SemiBold, center: true);
        var statusBar = new Border
        {
            Background = Back, CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 10, 0, 0), Child = status
        };
        DockPanel.SetDock(statusBar, Dock.Bottom);
        leftShell.Children.Add(statusBar);

        // Tab 0: Clean QR Pairing
        pairTab = new StackPanel();
        pairTab.Children.Add(Text("QR Drop", 26, Coral, FontWeights.Black, center: true));
        pairTab.Children.Add(Text("Scan with QR Drop on phone", 12, Mute, center: true));
        pairTab.Children.Add(new Border
        {
            Background = Brushes.White, CornerRadius = new CornerRadius(22), Padding = new Thickness(10),
            Margin = new Thickness(0, 10, 0, 10), HorizontalAlignment = HorizontalAlignment.Center, Child = qr
        });

        var qrActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 10) };
        qrActions.Children.Add(Pill("Copy QR", Teal, Brushes.White, () =>
        { if (qr.Source is BitmapSource picture && Copy(() => Clipboard.SetImage(picture))) SetStatus("✔ QR picture copied"); }));
        qrActions.Children.Add(Pill("Save QR", Sun, Ink, SaveQr));
        qrActions.Children.Add(Pill("New code", Peach, Ink, () =>
        {
            core.Session.Reset(); core.RotateRelay(); core.Outbox.Clear(); qrData = null; DrawQr(); SetStatus("New code ready");
        }));
        pairTab.Children.Add(qrActions);

        var modeBox = new StackPanel();
        modeBox.Children.Add(Text("TRANSFER MODE", 10, Mute, FontWeights.Black, center: true));
        var modeRow = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
        modeRow.Children.Add(Pill("🔌 USB Cable", Mint, Ink, CheckUsb));
        relayQuickBtn = Pill(cloudRelayEnabled ? "☁ Relay: ON" : "☁ Relay: OFF", cloudRelayEnabled ? Teal : Peach, cloudRelayEnabled ? Brushes.White : Ink, () => SetCloudRelay(!cloudRelayEnabled));
        modeRow.Children.Add(relayQuickBtn);
        modeBox.Children.Add(modeRow);
        pairTab.Children.Add(SoftSection(modeBox, Back, 16, 10));

        // Web Share Link Card (Long Web Link & Local Wi-Fi URL for iPhone / Browser / Google Lens)
        var webBox = new StackPanel();
        var webHead = new DockPanel();
        var openWebBtn = Pill("Open", Teal, Brushes.White, () => OpenLink(core.QrText()));
        openWebBtn.Padding = new Thickness(0);
        DockPanel.SetDock(openWebBtn, Dock.Right);
        webHead.Children.Add(openWebBtn);
        webHead.Children.Add(Text("🌐 WEB / iPHONE SHARE LINK", 10, Mute, FontWeights.Black));
        webBox.Children.Add(webHead);

        longLinkText = Text(core.QrText(), 11, Teal, FontWeights.SemiBold);
        longLinkText.TextWrapping = TextWrapping.NoWrap;
        longLinkText.TextTrimming = TextTrimming.CharacterEllipsis;
        longLinkText.Cursor = Cursors.Hand;
        longLinkText.ToolTip = "Click to open Web Share Link in browser";
        longLinkText.MouseLeftButtonUp += (_, _) => OpenLink(core.QrText());
        webBox.Children.Add(longLinkText);

        var linkBtnRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        linkBtnRow.Children.Add(Pill("Copy Link", Mint, Ink, () =>
        {
            if (Copy(() => Clipboard.SetDataObject(core.QrText(), true))) SetStatus("✔ Web share link copied");
        }));
        linkBtnRow.Children.Add(Pill("Wi-Fi Web", Peach, Ink, () =>
        {
            if (Copy(() => Clipboard.SetDataObject(web.LocalLanUrl(), true))) SetStatus($"✔ Copied {web.LocalLanUrl()}");
        }));
        webBox.Children.Add(linkBtnRow);
        pairTab.Children.Add(SoftSection(webBox, Back, 16, 10));

        var peerHint = Pill("💻 Link another laptop →", Card, Mute, () => SelectLeftTab(1));
        peerHint.HorizontalAlignment = HorizontalAlignment.Center;
        peerHint.Margin = new Thickness(0, 6, 0, 0);
        pairTab.Children.Add(peerHint);

        // Tab 1: Neatly separated Settings sections
        settingsTab = new StackPanel { Visibility = Visibility.Collapsed };

        var linkSec = new StackPanel();
        linkSec.Children.Add(Text("💻 Link another laptop", 14, Ink, FontWeights.Bold));
        linkSec.Children.Add(Text("Connect directly to another PC running QR Drop", 11, Mute));
        var linkBtns = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        linkBtns.Children.Add(Pill("From QR photo", Teal, Brushes.White, ConnectFromQrPhoto));
        linkBtns.Children.Add(Pill("Paste QR", Sun, Ink, ConnectFromClipboardQr));
        linkSec.Children.Add(linkBtns);
        settingsTab.Children.Add(SoftSection(linkSec, Mint, 16, 12));

        var trustSec = new StackPanel();
        trustSec.Children.Add(Text("🔐 Trusted phones", 14, Ink, FontWeights.Bold));
        var trustCheck = new CheckBox { Content = "Quick reconnect without QR", IsChecked = core.Trust.Enabled, Foreground = Ink, Margin = new Thickness(0, 6, 0, 6) };
        trustCheck.Click += (_, _) =>
        {
            core.Trust.SetEnabled(trustCheck.IsChecked == true);
            SetStatus(core.Trust.Enabled ? "✔ Quick reconnect enabled" : "Quick reconnect paused (QR required)");
        };
        trustSec.Children.Add(trustCheck);
        trustedBtn = Pill("Manage trusted (0)", Card, Ink, ShowTrustedDevices);
        trustedBtn.HorizontalAlignment = HorizontalAlignment.Left;
        trustSec.Children.Add(trustedBtn);
        UpdateTrustedCount();
        settingsTab.Children.Add(SoftSection(trustSec, Peach, 16, 12));

        var prefSec = new StackPanel();
        prefSec.Children.Add(Text("⚡ Transfer & Windows", 14, Ink, FontWeights.Bold));
        relayCheck = new CheckBox { Content = "Encrypted relay (diff Wi-Fi, ≤12 MB)", IsChecked = cloudRelayEnabled, Foreground = Ink, Margin = new Thickness(0, 6, 0, 4) };
        relayCheck.Click += (_, _) => SetCloudRelay(relayCheck.IsChecked == true);
        prefSec.Children.Add(relayCheck);

        var clipSync = new CheckBox { Content = "Auto-sync laptop clipboard", IsChecked = autoClipEnabled, Foreground = Ink, Margin = new Thickness(0, 2, 0, 4) };
        clipSync.Click += (_, _) => SetAutoClip(clipSync.IsChecked == true);
        prefSec.Children.Add(clipSync);

        var sortCheck = new CheckBox { Content = "Auto-sort files (Photos / Videos / Docs)", IsChecked = autoSortEnabled, Foreground = Ink, Margin = new Thickness(0, 2, 0, 4) };
        sortCheck.Click += (_, _) =>
        {
            autoSortEnabled = sortCheck.IsChecked == true;
            core.AutoSortReceived = autoSortEnabled;
            try { File.WriteAllText(autoSortPath, autoSortEnabled ? "1" : "0"); } catch { }
            SetStatus(autoSortEnabled ? "✔ Auto-sort enabled (Photos / Videos / Docs)" : "Auto-sort turned off");
        };
        prefSec.Children.Add(sortCheck);

        var darkCheck = new CheckBox { Content = "Warm Dark Mode (restart to apply)", IsChecked = darkModeEnabled, Foreground = Ink, Margin = new Thickness(0, 2, 0, 4) };
        darkCheck.Click += (_, _) =>
        {
            darkModeEnabled = darkCheck.IsChecked == true;
            try { File.WriteAllText(darkModePath, darkModeEnabled ? "dark" : "light"); } catch { }
            SetStatus("✔ Theme saved — quit & reopen QR Drop to apply everywhere");
        };
        prefSec.Children.Add(darkCheck);

        var ctxMenu = new CheckBox { Content = "Right-click “Send to phone”", Foreground = Ink, Margin = new Thickness(0, 2, 0, 4) };
        var ctxSetupFlag = Path.Combine(core.Data, "ctx-menu-done");
        if (mayAutoStart && !Packaged.Is && !File.Exists(ctxSetupFlag))
        {
            Setup.RegisterContextMenu(Environment.ProcessPath, true);
            File.WriteAllText(ctxSetupFlag, "");
        }
        ctxMenu.IsChecked = Setup.IsContextMenuEnabled();
        ctxMenu.Click += (_, _) => Setup.RegisterContextMenu(Environment.ProcessPath, ctxMenu.IsChecked == true);
        if (!Packaged.Is) prefSec.Children.Add(ctxMenu);   // Explorer menu entries are not possible from a Store package

        var auto = new CheckBox { Content = "Start with Windows", Foreground = Ink, Margin = new Thickness(0, 2, 0, 2) };
        if (Packaged.Is) _ = Packaged.StartupOnAsync().ContinueWith(t => Dispatcher.BeginInvoke(() => auto.IsChecked = t.Result));
        else using (var key = Registry.CurrentUser.OpenSubKey(RunKey)) auto.IsChecked = key?.GetValue("QRDrop") != null;
        var firstRun = Path.Combine(core.Data, "first-run-done");
        auto.Click += (_, _) => SetAutoStart(auto.IsChecked == true);
        if (mayAutoStart && !Packaged.Is && !File.Exists(firstRun)) { SetAutoStart(true); auto.IsChecked = true; File.WriteAllText(firstRun, ""); }
        prefSec.Children.Add(auto);
        settingsTab.Children.Add(SoftSection(prefSec, Back, 16, 12));
        hk = HotkeyModel.Load(core.Data);
        settingsTab.Children.Add(SoftSection(BuildShortcutSection(), Back, 16, 12));

        var footSec = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var version = typeof(MainWindow).Assembly.GetName().Version;
        var check = Pill($"Update (v{version.Major}.{version.Minor})", Sun, Ink, () => Updater.Check(true));
        DockPanel.SetDock(check, Dock.Right);
        footSec.Children.Add(check);
        shortcutLabel = Text("Shortcut", 11, Mute, FontWeights.SemiBold);
        footSec.Children.Add(shortcutLabel);
        settingsTab.Children.Add(footSec);

        var leftBody = new StackPanel();
        leftBody.Children.Add(pairTab);
        leftBody.Children.Add(settingsTab);
        leftShell.Children.Add(new ScrollViewer { Content = leftBody, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var leftCard = Raised(leftShell, Card, 26, 14);
        leftCard.Margin = new Thickness(0, 0, 14, 0);
        grid.Children.Add(leftCard);

        // --- RIGHT COLUMN: Send Card + Received Feed ---
        var right = new DockPanel();
        var send = new StackPanel();
        var sendHead = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        phoneState = Text("Offline", 11, Ink, FontWeights.Bold);
        phoneBadge = new Border
        {
            Background = Peach, CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 3, 10, 4),
            VerticalAlignment = VerticalAlignment.Center, Child = phoneState
        };
        DockPanel.SetDock(phoneBadge, Dock.Right);
        sendHead.Children.Add(phoneBadge);
        sendTo = new System.Windows.Controls.ComboBox { MinWidth = 120, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, ToolTip = "Who gets the next things you send" };
        sendTo.SelectionChanged += (_, _) => core.Outbox.Target = sendTo.SelectedItem is ComboBoxItem it && it.Tag is string id ? id : null;
        DockPanel.SetDock(sendTo, Dock.Right);
        sendHead.Children.Add(sendTo);
        sendHead.Children.Add(Text("Send to", 18, Ink, FontWeights.Black));
        send.Children.Add(sendHead);

        var sendRow = new WrapPanel();
        sendRow.Children.Add(Pill("📋 Send copied", Teal, Brushes.White, SendCopied));
        sendRow.Children.Add(Pill("📄 Files", Peach, Ink, () => ChooseFiles(false)));
        sendRow.Children.Add(Pill("📁 Folder", Sun, Ink, ChooseFolder));
        sendRow.Children.Add(Pill("✂ Snip", Peach, Ink, SnipAndSend));
        sendRow.Children.Add(Pill("🤖 Agent (<20 MB)", Coral, Brushes.White, () => ChooseFiles(true)));
        sendRow.Children.Add(Pill("🕘 History", Card, Ink, ShowClipboardHistory));
        send.Children.Add(sendRow);

        var peerPanel = new DockPanel();
        var peerDisc = Pill("Disconnect", Coral, Brushes.White, DisconnectPeer);
        DockPanel.SetDock(peerDisc, Dock.Right);
        peerTargetBtn = Pill("Sending to: Laptop", Card, Ink, () => { sendToPeer = !sendToPeer; RefreshPeerBar(); });
        DockPanel.SetDock(peerTargetBtn, Dock.Right);
        peerLabel = Text("", 12, Ink, FontWeights.Bold);
        peerPanel.Children.Add(peerDisc);
        peerPanel.Children.Add(peerTargetBtn);
        peerPanel.Children.Add(peerLabel);
        peerBar = new Border { Background = Mint, CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 6, 6, 6), Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed, Child = peerPanel };
        send.Children.Add(peerBar);

        send.Children.Add(Text(Packaged.Is
            ? "Drop files or folders anywhere here · or use Windows Share → QR Drop"
            : "Drop files or folders anywhere here · or right-click → Send to phone", 11, Mute));
        outWrap = new Border
        {
            Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed,
            Child = new ScrollViewer { Content = outList, MaxHeight = 100, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        send.Children.Add(outWrap);
        var sendCard = Raised(send, Card, 22, 14);
        DockPanel.SetDock(sendCard, Dock.Top);
        right.Children.Add(sendCard);
        AllowDrop = true;
        DragEnter += (_, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { sendCard.BorderBrush = Teal; sendCard.BorderThickness = new Thickness(2.5); } };
        DragLeave += (_, _) => { sendCard.BorderBrush = null; sendCard.BorderThickness = new Thickness(0); };
        Drop += (_, e) =>
        {
            sendCard.BorderBrush = null; sendCard.BorderThickness = new Thickness(0);
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
            EnqueuePaths(paths, showWindowIfOffline: false);
        };

        var head = new DockPanel { Margin = new Thickness(8, 8, 8, 4) };
        var open = Pill("📂 Open folder", Coral, Brushes.White, () => Process.Start("explorer.exe", $"\"{core.Received}\""));
        DockPanel.SetDock(open, Dock.Right);
        var clearOld = Pill("🧹 Clear old", Card, Mute, () =>
        {
            int n = core.Ledger.ClearOld();
            status.Text = n > 0 ? $"✔ Cleared {n} deleted/gone item(s)" : "No deleted/gone items to clear";
        });
        clearOld.Margin = new Thickness(0, 2, 6, 2);
        DockPanel.SetDock(clearOld, Dock.Right);
        head.Children.Add(open);
        head.Children.Add(clearOld);
        var photosBtn = Pill("📷 Photos", Mint, Ink, () =>
        {
            var pd = Path.Combine(core.Received, "Photos");
            Process.Start("explorer.exe", $"\"{(Directory.Exists(pd) ? pd : core.Received)}\"");
        });
        photosBtn.Margin = new Thickness(0, 2, 6, 2);
        DockPanel.SetDock(photosBtn, Dock.Right);
        head.Children.Add(photosBtn);
        head.Children.Add(Text("Received", 22, Ink, FontWeights.Black));
        DockPanel.SetDock(head, Dock.Top);
        right.Children.Add(head);

        // Search + Filter pills for Received feed (v3.1)
        var filterRow = new DockPanel { Margin = new Thickness(6, 0, 6, 4) };
        searchBox = new TextBox
        {
            Width = 175, FontSize = 12, Padding = new Thickness(10, 5, 10, 5),
            Background = Card, Foreground = Ink, BorderBrush = Peach, BorderThickness = new Thickness(1.2),
            VerticalAlignment = VerticalAlignment.Center, ToolTip = "Search received files, links or text"
        };
        searchBox.TextChanged += (_, _) => { searchQuery = searchBox.Text.Trim(); shownVersion = -1; DrawList(); };
        DockPanel.SetDock(searchBox, Dock.Right);
        filterRow.Children.Add(searchBox);
        var fp = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var (key, label) in new[] { ("all", "All"), ("file", "Files"), ("photo", "Photos"), ("link", "Links"), ("text", "Text") })
        {
            var k = key;
            var btn = Pill(label, key == "all" ? Teal : Card, key == "all" ? Brushes.White : Ink, () => SetFilter(k));
            btn.FontSize = 11;
            btn.Margin = new Thickness(0, 1, 5, 1);
            filterBtns[key] = btn;
            fp.Children.Add(btn);
        }
        filterRow.Children.Add(fp);
        DockPanel.SetDock(filterRow, Dock.Top);
        right.Children.Add(filterRow);

        var tipDock = new DockPanel();
        var tipClose = Pill("✕", Sun, Ink, () => { wifiTipDismissed = true; publicWifiTip.Visibility = Visibility.Collapsed; });
        tipClose.FontSize = 10; tipClose.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(tipClose, Dock.Right);
        tipDock.Children.Add(tipClose);
        tipDock.Children.Add(Text("Tip: Wi-Fi is set to Public — switch to Private for fastest direct transfers.", 11, Ink, FontWeights.SemiBold));
        publicWifiTip = new Border
        {
            Background = Sun, CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 5, 8, 5),
            Margin = new Thickness(6, 0, 6, 4), Visibility = Visibility.Collapsed, Child = tipDock
        };
        DockPanel.SetDock(publicWifiTip, Dock.Top);
        right.Children.Add(publicWifiTip);

        progress = Text("", 12, Coral, FontWeights.Bold);
        var cancelBtn = Pill("✕ Cancel", Coral, Brushes.White, () => { core.CancelAllTransfers(); status.Text = "Transfer cancelled"; });
        cancelBtn.FontSize = 11; cancelBtn.Margin = new Thickness(8, 0, 0, 0);
        var progDock = new DockPanel();
        DockPanel.SetDock(cancelBtn, Dock.Right);
        progDock.Children.Add(cancelBtn);
        progDock.Children.Add(progress);
        progressBar = new Border
        {
            Background = Sun, CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 6, 8, 6),
            Margin = new Thickness(6, 0, 6, 4), Visibility = Visibility.Collapsed, Child = progDock
        };
        DockPanel.SetDock(progressBar, Dock.Top);
        right.Children.Add(progressBar);
        right.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        Content = grid;

        tray = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(Application.GetResourceStream(iconUri).Stream),
            Text = "QR Drop (Ctrl+Alt+Q)", Visible = true, ContextMenuStrip = new Forms.ContextMenuStrip()
        };
        tray.ContextMenuStrip.Items.Add("Show QR", null, (_, _) => ShowQr());
        tray.ContextMenuStrip.Items.Add("Received folder", null, (_, _) => Process.Start("explorer.exe", $"\"{core.Received}\""));
        tray.ContextMenuStrip.Items.Add("Clipboard history", null, (_, _) => ShowClipboardHistory());
        tray.ContextMenuStrip.Items.Add("Open Web Portal", null, (_, _) => Process.Start(new ProcessStartInfo($"http://127.0.0.1:{WebHost.WebPort}/") { UseShellExecute = true }));
        tray.BalloonTipClicked += (_, _) =>
        {
            if (!string.IsNullOrEmpty(lastArrivedPath) && File.Exists(lastArrivedPath))
                try { Process.Start("explorer.exe", $"/select,\"{lastArrivedPath}\""); } catch { }
            else ShowQr();
        };
        tray.ContextMenuStrip.Items.Add("Browser access (other devices)…", null, (_, _) => BrowserAccess());
        tray.ContextMenuStrip.Items.Add("Bluetooth status", null, (_, _) => MessageBox.Show(bt == null ? "Bluetooth is not available on this computer." : (bt.State == "ready" ? "Bluetooth is ready. Pair your phone once in Windows Bluetooth settings, then the app can also use Bluetooth when there is no Wi-Fi." : "Bluetooth: " + bt.State), "QR Drop"));
        tray.ContextMenuStrip.Items.Add("About / Developer", null, (_, _) => About.Show(this));
        tray.ContextMenuStrip.Items.Add("Check for update", null, (_, _) => Updater.Check(true));
        tray.ContextMenuStrip.Items.Add("Quit", null, (_, _) => { tray.Visible = false; web.Dispose(); net.Dispose(); bt?.Dispose(); relay.Dispose(); Application.Current.Shutdown(); });
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowQr(); };

        Closing += (_, e) => { SaveWindowBounds(); e.Cancel = true; Hide(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { if (settingsTab.Visibility == Visibility.Visible) SelectLeftTab(0); else Hide(); } };
        IsVisibleChanged += (_, _) =>
        {
            if (timer != null) timer.Interval = IsVisible ? TimeSpan.FromMilliseconds(400) : TimeSpan.FromSeconds(5);
        };
        var handle = new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(handle).AddHook(Hook);
        AddClipboardFormatListener(handle);
        Closed += (_, _) => RemoveClipboardFormatListener(handle);
        hwnd = handle;
        hk = HotkeyModel.Load(core.Data);
        ApplyHotkeys();   // registers nothing until the person has seen the first-run window and chosen
        if (HotkeyModel.NeedsAsking(hk)) Dispatcher.BeginInvoke(new Action(() => { var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) }; t.Tick += (_, _) => { t.Stop(); ShortcutWelcome(); }; t.Start(); }));

        core.Arrived += item => Dispatcher.BeginInvoke(() => Arrived(item));
        core.Connected += () => Dispatcher.BeginInvoke(() => status.Text = "✔ Phone connected " + DateTime.Now.ToString("HH:mm"));
        core.Trust.Changed += () => Dispatcher.BeginInvoke(UpdateTrustedCount);
        core.ApprovePair = (id, name) => Dispatcher.Invoke(() =>
        {
            if (!IsVisible) ShowQr();
            Topmost = true; Topmost = false; Activate();
            return MessageBox.Show(this,
                $"Allow “{name}” to quickly reconnect on this Wi-Fi without scanning QR again?\n\nPress Yes only if this is your own device.",
                "QR Drop — Trust device", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        });
        Updater.OnUpdateFound = v => Dispatcher.BeginInvoke(() =>
            tray.ShowBalloonTip(4000, "QR Drop update available", $"Version {v.Major}.{v.Minor} is ready — open QR Drop to update", Forms.ToolTipIcon.Info));

        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) => Tick();
        timer.Start();
        relay.SetEnabled(cloudRelayEnabled, () => IsVisible);
        net.SetEnabled(cloudRelayEnabled);
        CheckUsbQuiet();
    }

    IntPtr hwnd;
    HotkeyFile hk;
    TextBlock shortcutLabel;
    readonly Dictionary<string, string> hotkeyProblem = new();

    // (Re)registers every shortcut the person switched on. Called at start and right after any change.
    void ApplyHotkeys()
    {
        hotkeyProblem.Clear();
        foreach (var d in HotkeyModel.All)
        {
            HotkeyWin.Unregister(hwnd, d);
            var st = hk.List[d.Id];
            if (hk.Decided && st.On && !HotkeyWin.Register(hwnd, d, st))
                hotkeyProblem[d.Id] = $"{HotkeyModel.Format(st.Mods, st.Vk)} is used by another app.";
        }
        var main = hk.List["show"];
        var label = hk.Decided && main.On ? HotkeyModel.Format(main.Mods, main.Vk) : null;
        if (shortcutLabel != null) shortcutLabel.Text = label != null ? "Shortcut: " + label.Replace("+", " + ") : "Shortcut: off";
        if (tray != null) tray.Text = label != null ? $"QR Drop ({label})" : "QR Drop";
        if (hotkeyProblem.Count > 0 && status != null) status.Text = string.Join(" ", hotkeyProblem.Values);
    }

    void SaveHotkeys() { HotkeyModel.Save(core.Data, hk); ApplyHotkeys(); }

    void ShortcutWelcome()
    {
        var w = new Window
        {
            Title = "QR Drop shortcuts", Width = 400, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Background = Back, Topmost = true
        };
        var p = new StackPanel { Margin = new Thickness(22) };
        p.Children.Add(Text("Keyboard shortcuts", 20, Ink, FontWeights.Black));
        p.Children.Add(Text("QR Drop can listen for these keys anywhere in Windows:", 12, Mute, FontWeights.SemiBold));
        foreach (var d in HotkeyModel.All)
        {
            var l = Text($"Press {HotkeyModel.Format(d.Mods, d.Vk)}: {d.Help}", 13, Ink, FontWeights.SemiBold);
            l.TextWrapping = TextWrapping.Wrap; l.Margin = new Thickness(0, 10, 0, 0);
            p.Children.Add(l);
        }
        var row = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) };
        void Decide(bool on)
        {
            foreach (var d in HotkeyModel.All) hk.List[d.Id].On = on;
            hk.Decided = true; hk.Seen = HotkeyModel.All.Count;
            SaveHotkeys(); w.Close();
            if (!on) { Show(); Activate(); SelectLeftTab(1); }
        }
        row.Children.Add(Pill("Keep", Teal, Brushes.White, () => Decide(true)));
        row.Children.Add(Pill("Customize", Sun, Ink, () => Decide(false)));
        p.Children.Add(row);
        p.Children.Add(Text("You can change this any time in Settings.", 11, Mute, FontWeights.Normal));
        w.Content = p;
        w.Closing += (_, _) => { if (!hk.Decided) { hk.Decided = true; hk.Seen = HotkeyModel.All.Count; foreach (var d in HotkeyModel.All) hk.List[d.Id].On = false; SaveHotkeys(); } };
        w.Show();
    }

    // Settings: one row per shortcut: switch, current keys, Change, Reset
    StackPanel BuildShortcutSection()
    {
        var sec = new StackPanel();
        sec.Children.Add(Text("Shortcuts", 14, Ink, FontWeights.Black));
        foreach (var d in HotkeyModel.All)
        {
            var cardRow = new StackPanel { Margin = new Thickness(0, 6, 0, 2) };
            var topLine = new DockPanel();
            var keys = Text("", 11, Mute, FontWeights.Bold);
            var on = new CheckBox { Content = d.Name, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center };
            void Show_() { var st = hk.List[d.Id]; on.IsChecked = st.On && hk.Decided; keys.Text = HotkeyModel.Format(st.Mods, st.Vk); }
            Show_();
            on.Click += (_, _) =>
            {
                var st = hk.List[d.Id];
                if (on.IsChecked == true)
                {
                    var why = HotkeyModel.Check(d.Id, st.Mods, st.Vk, hk);
                    if (why != null) { on.IsChecked = false; status.Text = why; return; }
                }
                st.On = on.IsChecked == true; hk.Decided = true; hk.Seen = HotkeyModel.All.Count; SaveHotkeys();
                if (st.On && hotkeyProblem.ContainsKey(d.Id)) { st.On = false; on.IsChecked = false; SaveHotkeys(); }
            };
            var change = Pill("Change", Peach, Ink, () =>
            {
                var picked = AskKeys(d.Name);
                if (picked == null) return;
                var (m, v) = picked.Value;
                var why = HotkeyModel.Check(d.Id, m, v, hk);
                if (why != null) { status.Text = why; return; }
                var st = hk.List[d.Id]; var (om, ov, oon) = (st.Mods, st.Vk, st.On);
                st.Mods = m; st.Vk = v; st.On = true; hk.Decided = true; hk.Seen = HotkeyModel.All.Count;
                SaveHotkeys();
                if (hotkeyProblem.ContainsKey(d.Id)) { st.Mods = om; st.Vk = ov; st.On = oon; SaveHotkeys(); status.Text = $"{HotkeyModel.Format(m, v)} is used by another app. Try another."; }
                Show_();
            });
            var reset = Pill("Reset", Sun, Ink, () =>
            {
                var st = hk.List[d.Id]; st.Mods = d.Mods; st.Vk = d.Vk; st.On = true; hk.Decided = true; hk.Seen = HotkeyModel.All.Count;
                SaveHotkeys(); Show_();
            });
            DockPanel.SetDock(keys, Dock.Right);
            keys.VerticalAlignment = VerticalAlignment.Center;
            keys.Margin = new Thickness(8, 0, 0, 0);
            topLine.Children.Add(keys);
            topLine.Children.Add(on);
            var btns = new WrapPanel { Margin = new Thickness(20, 3, 0, 0) };
            change.FontSize = 11; reset.FontSize = 11;
            btns.Children.Add(change);
            btns.Children.Add(reset);
            cardRow.Children.Add(topLine);
            cardRow.Children.Add(btns);
            sec.Children.Add(cardRow);
        }
        return sec;
    }

    // small window: press the new keys
    (uint, uint)? AskKeys(string what)
    {
        (uint, uint)? result = null;
        var w = new Window
        {
            Title = "New shortcut", Width = 340, Height = 150, ResizeMode = ResizeMode.NoResize, Owner = IsVisible ? this : null,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Background = Back, Topmost = true
        };
        var p = new StackPanel { Margin = new Thickness(18) };
        p.Children.Add(Text($"Press the keys for “{what}”", 14, Ink, FontWeights.Bold));
        var shown = Text("Waiting…  (Esc to cancel)", 13, Mute, FontWeights.SemiBold); shown.Margin = new Thickness(0, 10, 0, 0);
        p.Children.Add(shown);
        w.Content = p;
        w.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape) { w.Close(); return; }
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
            uint m = 0;
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) m |= HotkeyModel.Ctrl;
            if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) m |= HotkeyModel.Alt;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) m |= HotkeyModel.Shift;
            if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) m |= HotkeyModel.Win;
            result = (m, (uint)KeyInterop.VirtualKeyFromKey(key));
            w.Close();
        };
        w.ShowDialog();
        return result;
    }
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll", SetLastError = true)] static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    IntPtr Hook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == 0x0312)
        {
            int id = w.ToInt32();
            if (id == 1) ShowQr();
            else if (id == 2) SendCopied();
            else if (id == 3) SnipAndSend();
            handled = true;
        }
        else if (msg == 0x031D) OnClipboardChanged();
        else if (msg == 0x0219) CheckUsbQuiet();
        return IntPtr.Zero;
    }

    void SnipAndSend()
    {
        bool wasVis = IsVisible;
        if (wasVis) Hide();
        Thread.Sleep(160);
        try
        {
            var bounds = Forms.SystemInformation.VirtualScreen;
            using var screenBmp = new System.Drawing.Bitmap(bounds.Width, bounds.Height);
            using (var g = System.Drawing.Graphics.FromImage(screenBmp))
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);

            var overlay = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = new SolidColorBrush(Color.FromArgb(95, 20, 14, 12)),
                Topmost = true, ShowInTaskbar = false, Cursor = Cursors.Cross,
                Left = bounds.Left, Top = bounds.Top, Width = bounds.Width, Height = bounds.Height
            };
            var canvas = new Canvas();
            var rectShape = new System.Windows.Shapes.Rectangle
            {
                Stroke = Coral, StrokeThickness = 2.5, Fill = new SolidColorBrush(Color.FromArgb(40, 242, 103, 74)), Visibility = Visibility.Collapsed
            };
            var hint = new Border
            {
                Background = Card, CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 8, 16, 8),
                Child = Text("Drag to snip & send to phone · Esc to cancel", 14, Ink, FontWeights.Bold)
            };
            Canvas.SetLeft(hint, Math.Max(20, (bounds.Width - 340) / 2)); Canvas.SetTop(hint, 28);
            canvas.Children.Add(rectShape); canvas.Children.Add(hint);
            overlay.Content = canvas;

            Point start = default; bool dragging = false; Rect picked = Rect.Empty;
            overlay.KeyDown += (_, e) => { if (e.Key == Key.Escape) overlay.Close(); };
            overlay.MouseLeftButtonDown += (_, e) =>
            {
                start = e.GetPosition(canvas); dragging = true;
                Canvas.SetLeft(rectShape, start.X); Canvas.SetTop(rectShape, start.Y);
                rectShape.Width = rectShape.Height = 0; rectShape.Visibility = Visibility.Visible;
            };
            overlay.MouseMove += (_, e) =>
            {
                if (!dragging) return;
                var cur = e.GetPosition(canvas);
                double x = Math.Min(start.X, cur.X), y = Math.Min(start.Y, cur.Y);
                double w = Math.Abs(cur.X - start.X), h = Math.Abs(cur.Y - start.Y);
                Canvas.SetLeft(rectShape, x); Canvas.SetTop(rectShape, y);
                rectShape.Width = w; rectShape.Height = h;
            };
            overlay.MouseLeftButtonUp += (_, e) =>
            {
                if (!dragging) return;
                dragging = false;
                var cur = e.GetPosition(canvas);
                picked = new Rect(Math.Min(start.X, cur.X), Math.Min(start.Y, cur.Y), Math.Abs(cur.X - start.X), Math.Abs(cur.Y - start.Y));
                overlay.Close();
            };
            overlay.ShowDialog();

            if (picked.Width >= 12 && picked.Height >= 12)
            {
                var srcRect = new System.Drawing.Rectangle(
                    Math.Clamp((int)picked.X, 0, screenBmp.Width - 1),
                    Math.Clamp((int)picked.Y, 0, screenBmp.Height - 1),
                    Math.Clamp((int)picked.Width, 1, screenBmp.Width - (int)picked.X),
                    Math.Clamp((int)picked.Height, 1, screenBmp.Height - (int)picked.Y));
                var dir = Path.Combine(core.Data, "snips");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"snip_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                using var crop = screenBmp.Clone(srcRect, screenBmp.PixelFormat);
                crop.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                EnqueuePaths(new[] { path }, showWindowIfOffline: false);
                status.Text = "✔ Screenshot snipped & queued for phone";
            }
            else if (wasVis) Show();
        }
        catch (Exception ex)
        {
            if (wasVis) Show();
            status.Text = "Snip failed: " + ex.Message;
        }
    }

    public void SendSharedText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        RememberClip(text);
        lastAutoSentHash = text.GetHashCode();
        core.Outbox.AddText(text);
        status.Text = "✔ Shared text queued for phone";
        OfferInternet();
        tray.ShowBalloonTip(2500, "QR Drop", "Shared text queued for phone", Forms.ToolTipIcon.None);
    }

    void RememberClip(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        clipHistory.Remove(text);
        clipHistory.Insert(0, text);
        if (clipHistory.Count > 20) clipHistory.RemoveAt(clipHistory.Count - 1);
    }

    void ShowClipboardHistory()
    {
        var items = new List<string>(clipHistory);
        foreach (var it in core.Ledger.Snapshot().Where(i => i.Kind != "file" && !string.IsNullOrWhiteSpace(i.Text)))
            if (!items.Contains(it.Text) && items.Count < 20) items.Add(it.Text);

        var win = new Window
        {
            Title = "Clipboard history", Width = 470, Height = 440, Owner = IsVisible ? this : null,
            WindowStartupLocation = IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Background = Back, Foreground = Ink, FontFamily = FontFamily
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(Text("Clipboard history", 20, Coral, FontWeights.Black));
        panel.Children.Add(Text("Recent text & links — click Copy or Send to phone.", 12, Mute));
        var box = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        if (items.Count == 0)
            box.Children.Add(Raised(Text("No clipboard items yet.", 13, Mute, center: true), Card, 18, 24));
        foreach (var snippet in items)
        {
            var s = snippet;
            var cardBody = new StackPanel();
            var preview = Text(s.Replace('\r', ' ').Replace('\n', ' '), 12, Ink, FontWeights.SemiBold);
            preview.TextWrapping = TextWrapping.NoWrap; preview.TextTrimming = TextTrimming.CharacterEllipsis;
            cardBody.Children.Add(preview);
            var btns = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
            btns.Children.Add(Pill("Copy", Peach, Ink, () => { Copy(() => Clipboard.SetDataObject(s, true)); status.Text = "✔ Copied from history"; }));
            btns.Children.Add(Pill("Send to phone", Teal, Brushes.White, () => { SendSharedText(s); win.Close(); }));
            cardBody.Children.Add(btns);
            box.Children.Add(Raised(cardBody, Card, 16, 10));
        }
        panel.Children.Add(new ScrollViewer { Content = box, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        win.Content = panel;
        win.Show();
    }

    void SetFilter(string filter)
    {
        activeFilter = filter;
        foreach (var (k, b) in filterBtns)
        {
            bool act = k == filter;
            b.Background = act ? Teal : Card;
            b.Foreground = act ? Brushes.White : Ink;
        }
        shownVersion = -1;
        DrawList();
    }

    static bool IsImageFile(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp";
    }

    void OnClipboardChanged()
    {
        if (!autoClipEnabled || DateTime.UtcNow < suppressClipUntil) return;
        if (core.PhoneSeen == default || DateTime.UtcNow - core.PhoneSeen > TimeSpan.FromMinutes(30)) return;
        try
        {
            if (Clipboard.ContainsFileDropList() || !Clipboard.ContainsText()) return;
            var text = Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(text) || text.Length > 500_000) return;
            var hash = text.GetHashCode();
            if (hash == lastPhoneClipHash || hash == lastAutoSentHash) return;
            lastAutoSentHash = hash;
            core.Outbox.AddAutoText(text);
            status.Text = "📋 Clipboard synced to phone";
        }
        catch (COMException) { }
    }

    void ChooseFiles(bool agentMode)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = agentMode ? "Choose photos, videos or files (< 20 MB for Agent)" : "Choose files to send" };
        if (dialog.ShowDialog(this) != true) return;
        EnqueuePaths(dialog.FileNames, showWindowIfOffline: false, forceAgent: agentMode);
    }

    public void EnqueuePaths(string[] paths, bool showWindowIfOffline = true, bool forceAgent = false)
    {
        var valid = new List<string>();
        bool hasDir = false;
        int looseFiles = 0;
        var receivedDir = Path.GetFullPath(core.Received).TrimEnd('\\');
        foreach (var p in paths ?? Array.Empty<string>())
        {
            if (Directory.Exists(p))
            {
                if (Path.GetFullPath(p).TrimEnd('\\').Equals(receivedDir, StringComparison.OrdinalIgnoreCase)) continue;
                valid.Add(p);
                hasDir = true;
            }
            else if (File.Exists(p))
            {
                if (Path.GetDirectoryName(p)?.Equals(core.Received, StringComparison.OrdinalIgnoreCase) == true) continue;
                valid.Add(p);
                looseFiles++;
            }
        }
        if (valid.Count == 0) return;

        string folderName = null;
        bool forAgent = forceAgent;
        if (!hasDir && looseFiles >= 2)
        {
            var choice = AskBatchOptions(looseFiles, forceAgent);
            if (choice.Cancelled) return;
            folderName = choice.AsFolder ? choice.FolderName : null;
            forAgent = choice.ForAgent;
        }

        if (forAgent)
        {
            _ = PrepareAndEnqueueAgentAsync(valid.ToArray(), folderName, showWindowIfOffline);
            return;
        }

        var items = ExpandItems(valid, folderName);
        if (items.Count == 0)
        {
            if (hasDir) status.Text = "That folder is empty";
            return;
        }
        DeliverItems(items, hasDir ? 1 : 0, showWindowIfOffline);
    }

    (bool Cancelled, bool AsFolder, string FolderName, bool ForAgent) AskBatchOptions(int count, bool defaultAgent)
    {
        bool asFolder = false;
        bool cancelled = true;
        var win = new Window
        {
            Title = "Send multiple items", Width = 430, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            Owner = IsVisible ? this : null, WindowStartupLocation = IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Background = Back, Foreground = Ink, FontFamily = FontFamily
        };
        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(Text($"Send {count} items", 19, Coral, FontWeights.Black));
        root.Children.Add(Text("Save them together inside one folder, or send normally.", 12, Mute));
        root.Children.Add(Text("Folder name (when saved as folder)", 12, Ink, FontWeights.Bold));
        var box = new TextBox
        {
            Text = $"Photos {DateTime.Now:dd-MMM}", FontSize = 14, Padding = new Thickness(10, 7, 10, 7),
            Background = Card, Foreground = Ink, BorderBrush = Peach, BorderThickness = new Thickness(1.5),
            Margin = new Thickness(0, 4, 0, 10)
        };
        root.Children.Add(box);
        var agentCheck = new CheckBox
        {
            Content = "🤖 Share for Agent (auto-compress under 20 MB)", IsChecked = defaultAgent,
            Foreground = Ink, FontWeight = FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(0, 2, 0, 14)
        };
        root.Children.Add(agentCheck);
        var btns = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        btns.Children.Add(Pill("Cancel", Peach, Ink, () => win.Close()));
        btns.Children.Add(Pill("📄 Send Normally", Sun, Ink, () => { cancelled = false; asFolder = false; win.Close(); }));
        btns.Children.Add(Pill("📁 Save as Folder", Teal, Brushes.White, () => { cancelled = false; asFolder = true; win.Close(); }));
        root.Children.Add(btns);
        win.Content = root;
        win.ShowDialog();
        return (cancelled, asFolder, MediaCompress.SanitizeFolderName(box.Text), agentCheck.IsChecked == true);
    }

    async System.Threading.Tasks.Task PrepareAndEnqueueAgentAsync(string[] paths, string folderName, bool showWindowIfOffline)
    {
        bool online = DateTime.UtcNow - core.PhoneSeen < TimeSpan.FromSeconds(15);
        bool toPeer = peer != null && sendToPeer;
        long maxBytes = (toPeer || online || !cloudRelayEnabled) ? MediaCompress.AgentMaxBytes : 11_000_000L;
        SetStatus("🤖 Compressing for Agent (< 20 MB)…");
        try
        {
            var items = await MediaCompress.PrepareForAgentAsync(paths, core.Data, maxBytes, folderName,
                msg => Dispatcher.BeginInvoke(() => SetStatus(msg)));
            if (items.Count == 0) { SetStatus("Nothing compressible found"); return; }
            DeliverItems(items, 0, showWindowIfOffline, agentPrepared: true);
        }
        catch (Exception e)
        {
            SetStatus("Agent compress failed: " + e.Message);
        }
    }

    List<(string FullPath, string Name, string Rel)> ExpandItems(IEnumerable<string> paths, string folderName)
    {
        var items = new List<(string FullPath, string Name, string Rel)>();
        var folderPrefix = string.IsNullOrWhiteSpace(folderName) ? null : MediaCompress.SanitizeFolderName(folderName);
        foreach (var p in paths)
        {
            if (Directory.Exists(p))
            {
                var dir = new DirectoryInfo(p);
                var stack = new Stack<DirectoryInfo>();
                stack.Push(dir);
                while (stack.Count > 0 && items.Count < 2000)
                {
                    var cur = stack.Pop();
                    try
                    {
                        foreach (var sub in cur.EnumerateDirectories())
                            if ((sub.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push(sub);
                        foreach (var file in cur.EnumerateFiles())
                        {
                            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            var rel = $"{dir.Name}/{Path.GetRelativePath(dir.FullName, file.FullName).Replace('\\', '/')}";
                            items.Add((file.FullName, file.Name, rel));
                            if (items.Count >= 2000) break;
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            else if (File.Exists(p))
            {
                var name = Path.GetFileName(p);
                var rel = folderPrefix != null ? $"{folderPrefix}/{name}" : null;
                items.Add((p, name, rel));
            }
        }
        return items;
    }

    void DeliverItems(List<(string FullPath, string Name, string Rel)> items, int folders, bool showWindowIfOffline, bool agentPrepared = false)
    {
        if (peer != null && sendToPeer)
        {
            _ = SendToPeerItems(items);
            return;
        }
        foreach (var it in items) core.Outbox.AddFile(it.FullPath, it.Rel ?? it.Name);
        bool online = DateTime.UtcNow - core.PhoneSeen < TimeSpan.FromSeconds(15);
        var prefix = agentPrepared ? "🤖 Agent ready · " : "";
        var msg = folders > 0 ? $"{prefix}Queued {items.Count} files from {folders} folder(s)" : $"{prefix}Queued {items.Count} file(s)";
        status.Text = online ? $"✔ {msg} → sending" : $"✔ {msg} — open QR Drop on phone";
        tray.ShowBalloonTip(2500, "QR Drop", status.Text, Forms.ToolTipIcon.None);
        if (!online) OfferInternet();
        if (showWindowIfOffline && !online && !cloudRelayEnabled) ShowQr();
    }

    async void CheckUsb()
    {
        bool ok = await UsbBridge.RefreshAsync();
        qrData = null;
        DrawQr();
        status.Text = ok ? "✔ USB cable connected (127.0.0.1 tunnel ready)" : "No USB Android phone with USB debugging found";
    }

    async void CheckUsbQuiet()
    {
        bool was = UsbBridge.Connected;
        bool now = await UsbBridge.RefreshAsync();
        if (was != now && IsVisible) { qrData = null; DrawQr(); }
    }

    bool askingNet, netAlways, noDirect;
    /// The phone is not on this network, cable or Bluetooth: say so and send over the internet only after OK.
    void OfferInternet()
    {
        if (!cloudRelayEnabled || askingNet || !net.Available) return;
        if (DateTime.UtcNow - core.PhoneSeen < TimeSpan.FromSeconds(15)) return;
        if (netAlways) { SendOverInternet(); return; }
        askingNet = true;
        var w = new Window { Title = "QR Drop", Width = 400, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true, Background = Card };
        var box = new StackPanel { Margin = new Thickness(22) };
        box.Children.Add(new TextBlock { Text = "🌐 Send over the internet?", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = Ink });
        box.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Ink, Margin = new Thickness(0, 10, 0, 16),
            Text = "Your phone is not connected by the same Wi-Fi or hotspot, a cable or Bluetooth. QR Drop can send this over the internet instead, encrypted, straight to the phone.\n\nThis uses internet speed and data on both devices. Keep QR Drop running on the phone." });
        var always = new CheckBox { Content = "Don't ask again in this session", Foreground = Ink, Margin = new Thickness(0, 0, 0, 14) };
        box.Children.Add(always);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(Pill("Not now", Peach, Ink, () => w.Close()));
        row.Children.Add(Pill("OK, send", Teal, Brushes.White, () => { netAlways = always.IsChecked == true; SendOverInternet(); w.Close(); }));
        box.Children.Add(row);
        w.Content = box;
        w.Closed += (_, _) => askingNet = false;
        w.Show();
    }

    void SendOverInternet()
    {
        core.Outbox.AllowNet();
        SetStatus("🌐 Sending over the internet…");
        RelayIfNoDirectLink();
    }

    /// Some mobile networks never allow a direct link: after a while, small items go through the encrypted relay.
    async void RelayIfNoDirectLink()
    {
        var chosen = core.Outbox.Snapshot().Where(i => i.NetOk && i.DeliveredTo.Count == 0).ToList();
        await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(noDirect ? 3 : 10));
        int big = 0;
        foreach (var it in chosen)
        {
            if (it.DeliveredTo.Count > 0) continue;
            bool sent = it.Kind == "text" ? await relay.SendTextAsync(it.Text) : await relay.SendFileAsync(it.FilePath, it.Name);
            noDirect = true;
            if (sent) core.Outbox.Delivered(it, "relay"); else big++;
        }
        if (big > 0) SetStatus($"Phone's network blocks a direct link: {big} item(s) over 12 MB need the same Wi-Fi or a cable");
    }

    void ChooseFolder()
    {
        using var dialog = new Forms.FolderBrowserDialog { Description = "Choose a folder to send", UseDescriptionForTitle = true };
        if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
        EnqueuePaths(new[] { dialog.SelectedPath }, showWindowIfOffline: false);
    }

    static void SetAutoStart(bool on)
    {
        if (Packaged.Is) { _ = Packaged.SetStartupAsync(on); return; }
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue("QRDrop", $"\"{Environment.ProcessPath}\" --hidden");
        else key.DeleteValue("QRDrop", false);
    }

    public void ShowQr()
    {
        timer.Interval = TimeSpan.FromMilliseconds(400);
        CheckUsbQuiet();
        qrData = null;
        DrawQr();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Topmost = true; Topmost = false;
        Activate();
        SetForegroundWindow(new WindowInteropHelper(this).Handle);
        Updater.Check(false);
    }

    void DrawQr()
    {
        var data = core.QrText();
        if (data.Contains("h=&")) status.Text = "Connect to Wi-Fi or a hotspot first";
        if (data == qrData) return;
        qrData = data;
        using var code = new QRCodeGenerator().CreateQrCode(data, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(code).GetGraphic(8, new byte[] { 0x4A, 0x2A, 0x22 }, new byte[] { 255, 255, 255 });
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        qr.Source = image;
        if (longLinkText != null) longLinkText.Text = data;
    }

    void SaveQr()
    {
        if (qr.Source is not BitmapSource picture) return;
        var dialog = new SaveFileDialog { FileName = "QR Drop code.png", Filter = "PNG picture|*.png" };
        if (dialog.ShowDialog(this) != true) return;
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(picture));
        try { using var file = File.Create(dialog.FileName); png.Save(file); status.Text = "✔ QR picture saved"; }
        catch (IOException) { status.Text = "Could not save there"; }
    }

    void SendCopied()
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var list = Clipboard.GetFileDropList().Cast<string>().ToArray();
                EnqueuePaths(list, showWindowIfOffline: false);
            }
            else if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (text == lastSentClipText && DateTime.UtcNow - lastSentClipAt < TimeSpan.FromMilliseconds(1200)) return;
                lastSentClipText = text; lastSentClipAt = DateTime.UtcNow;
                RememberClip(text);
                if (peer != null && sendToPeer) { _ = SendToPeerText(text); return; }
                lastAutoSentHash = text.GetHashCode();
                core.Outbox.AddText(text);
                OfferInternet();
                bool isLink = text.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.Trim().StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                SetStatus(isLink ? "✔ Link sent to phone" : "✔ Copied text sent to phone");
            }
            else status.Text = "Nothing copied on this laptop";
        }
        catch (COMException) { status.Text = "Clipboard is busy. Try again"; }
    }

    async void ConnectFromQrPhoto()
    {
        var dialog = new OpenFileDialog { Title = "Select a QR Drop image", Filter = "Pictures|*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.gif" };
        if (dialog.ShowDialog(this) != true) return;
        var decoded = QrDecoder.DecodeFile(dialog.FileName);
        await ConnectPeerFromQr(decoded);
    }

    async void ConnectFromClipboardQr()
    {
        try
        {
            if (Clipboard.ContainsImage())
            {
                var img = Clipboard.GetImage();
                await ConnectPeerFromQr(QrDecoder.DecodeBitmap(img));
                return;
            }
            if (Clipboard.ContainsFileDropList())
            {
                var file = Clipboard.GetFileDropList().Cast<string>().FirstOrDefault();
                if (file != null) { await ConnectPeerFromQr(QrDecoder.DecodeFile(file)); return; }
            }
            if (Clipboard.ContainsText())
            {
                var t = Clipboard.GetText();
                if (PeerTarget.Parse(t) != null) { await ConnectPeerFromQr(t); return; }
            }
            status.Text = "Copy a QR picture first, then click Paste QR image";
        }
        catch { status.Text = "Could not read QR from clipboard"; }
    }

    async System.Threading.Tasks.Task ConnectPeerFromQr(string rawQr)
    {
        var target = PeerTarget.Parse(rawQr);
        if (target == null) { status.Text = "No QR Drop code found in that image"; return; }
        if (MessageBox.Show(this,
                $"Connect to laptop “{target.Name}”?\n{string.Join(", ", target.Hosts)}\n\nSay Yes only if you got this QR from your own laptop.",
                "QR Drop — Connect to laptop", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        DisconnectPeer();
        status.Text = $"Connecting to {target.Name}…";
        var client = new PeerClient(target, core);
        client.StatusChanged += msg => Dispatcher.BeginInvoke(() => status.Text = msg);
        client.Arrived += item => Dispatcher.BeginInvoke(() => Arrived(item));
        client.Disconnected += msg => Dispatcher.BeginInvoke(() => { DisconnectPeer(); status.Text = msg; });
        try
        {
            await client.ConnectAsync();
            peer = client;
            sendToPeer = true;
            RefreshPeerBar();
            status.Text = $"✔ Connected to {target.Name}";
        }
        catch (Exception e)
        {
            client.Dispose();
            status.Text = $"Could not reach {target.Name}: {e.Message}";
        }
    }

    void DisconnectPeer()
    {
        peer?.Dispose();
        peer = null;
        sendToPeer = false;
        RefreshPeerBar();
    }

    void RefreshPeerBar()
    {
        if (peer == null) { peerBar.Visibility = Visibility.Collapsed; return; }
        peerBar.Visibility = Visibility.Visible;
        peerLabel.Text = $"💻 Peer: {peer.Target.Name}";
        peerTargetBtn.Content = sendToPeer ? $"Sending to: {peer.Target.Name}" : "Sending to: Phone";
    }

    async System.Threading.Tasks.Task SendToPeerText(string text)
    {
        var p = peer;
        if (p == null) return;
        try { await p.SendTextAsync(text); }
        catch (Exception e) { status.Text = "Send failed: " + e.Message; }
    }

    async System.Threading.Tasks.Task SendToPeerPaths(string[] paths)
    {
        var p = peer;
        if (p == null) return;
        try { await p.SendPathsAsync(paths); }
        catch (Exception e) { status.Text = "Send failed: " + e.Message; }
    }

    async System.Threading.Tasks.Task SendToPeerItems(List<(string FullPath, string Name, string Rel)> items)
    {
        var p = peer;
        if (p == null) return;
        try { await p.SendItemsAsync(items); }
        catch (Exception e) { status.Text = "Send failed: " + e.Message; }
    }

    string windowBoundsPath => Path.Combine(core.Data, "window.json");
    void RestoreWindowBounds()
    {
        try
        {
            if (!File.Exists(windowBoundsPath)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(windowBoundsPath));
            var r = doc.RootElement;
            double w = r.GetProperty("w").GetDouble(), h = r.GetProperty("h").GetDouble();
            double x = r.GetProperty("x").GetDouble(), y = r.GetProperty("y").GetDouble();
            var vs = Forms.SystemInformation.VirtualScreen;
            if (w >= 860 && w <= vs.Width + 40) Width = w;
            if (h >= 620 && h <= vs.Height + 40) Height = h;
            if (x >= vs.Left - 40 && x + 200 <= vs.Right && y >= vs.Top - 20 && y + 120 <= vs.Bottom)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = x; Top = y;
            }
        }
        catch { }
    }
    void SaveWindowBounds()
    {
        try
        {
            if (WindowState != WindowState.Normal) return;
            File.WriteAllText(windowBoundsPath, System.Text.Json.JsonSerializer.Serialize(new { x = Left, y = Top, w = Width, h = Height }));
        }
        catch { }
    }
    DateTime statusSetAt = DateTime.MinValue;
    string lastSentClipText = "";
    DateTime lastSentClipAt = DateTime.MinValue;

    void SetStatus(string msg) { status.Text = msg; statusSetAt = DateTime.UtcNow; }

    void SelectLeftTab(int idx)
    {
        bool isPair = idx == 0;
        pairTab.Visibility = isPair ? Visibility.Visible : Visibility.Collapsed;
        settingsTab.Visibility = isPair ? Visibility.Collapsed : Visibility.Visible;
        StyleTab(pairTabBtn, isPair);
        StyleTab(settingsTabBtn, !isPair);
    }

    static void StyleTab(Button btn, bool active)
    {
        btn.Background = active ? Teal : Brushes.Transparent;
        btn.Foreground = active ? Brushes.White : Ink;
    }

    void SetCloudRelay(bool on)
    {
        cloudRelayEnabled = on;
        try { File.WriteAllText(cloudRelayPath, on ? "1" : "0"); } catch { }
        if (relayCheck != null) relayCheck.IsChecked = on;
        if (relayQuickBtn != null)
        {
            relayQuickBtn.Content = on ? "☁ Relay: ON" : "☁ Relay: OFF";
            relayQuickBtn.Background = on ? Teal : Peach;
            relayQuickBtn.Foreground = on ? Brushes.White : Ink;
        }
        relay.SetEnabled(on, () => IsVisible);
        net.SetEnabled(on);
        SetStatus(on ? "✔ Encrypted relay on (AES-256-GCM)" : "Cloud relay off");
    }

    void SetAutoClip(bool on)
    {
        autoClipEnabled = on;
        try { File.WriteAllText(autoClipPath, on ? "1" : "0"); } catch { }
        SetStatus(on ? "✔ Auto clipboard sync on" : "Auto clipboard sync off");
    }

    static Border SoftSection(UIElement child, Brush bg, double radius, double pad) => new()
    {
        Background = bg, CornerRadius = new CornerRadius(radius), Padding = new Thickness(pad),
        Margin = new Thickness(0, 4, 0, 6), Child = child
    };

    void UpdateTrustedCount()
    {
        var n = core.Trust.Snapshot().Count;
        if (n == shownTrusted) return;
        shownTrusted = n;
        trustedBtn.Content = $"Manage trusted ({n})";
    }

    void ShowTrustedDevices()
    {
        var win = new Window
        {
            Title = "Trusted devices", Width = 440, Height = 380, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Back, Foreground = Ink, FontFamily = FontFamily
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(Text("Trusted devices", 20, Coral, FontWeights.Black));
        panel.Children.Add(Text("Devices here can quick-reconnect on the same Wi-Fi via HMAC challenge.", 12, Mute));
        var listPanel = new StackPanel();
        void Fill()
        {
            listPanel.Children.Clear();
            var devs = core.Trust.Snapshot();
            if (devs.Count == 0) listPanel.Children.Add(Raised(Text("No trusted phones yet.\nConnect via QR and press “Trust this laptop” on the phone.", 13, Mute, center: true), Card, 18, 16));
            foreach (var d in devs)
            {
                var row = new DockPanel();
                var revoke = Pill("Revoke", Peach, Ink, () => { core.Trust.Revoke(d.Id); Fill(); });
                DockPanel.SetDock(revoke, Dock.Right);
                row.Children.Add(revoke);
                var info = new StackPanel();
                info.Children.Add(Text(d.Name, 14, Ink, FontWeights.Bold));
                info.Children.Add(Text($"Last seen: {d.LastSeenUtc.ToLocalTime():dd MMM, HH:mm}", 11, Mute));
                row.Children.Add(info);
                listPanel.Children.Add(Raised(row, Card, 16, 12));
            }
        }
        Fill();
        panel.Children.Add(new ScrollViewer { Content = listPanel, MaxHeight = 250, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        win.Content = panel;
        win.ShowDialog();
    }

    void DrawOut()
    {
        shownOut = core.Outbox.Version;
        outList.Children.Clear();
        var items = core.Outbox.Snapshot().Take(20).ToList();
        outWrap.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in items)
        {
            var row = new DockPanel();
            var remove = Pill("✕", Card, Mute, () => core.Outbox.Remove(item.Id));
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var state = Text(item.Delivered ? "✔ sent  " : "waiting  ", 12, item.Delivered ? Teal : Coral, FontWeights.Bold);
            DockPanel.SetDock(state, Dock.Right);
            row.Children.Add(state);
            var label = Text(item.Name ?? item.Text.Replace('\n', ' ').Replace('\r', ' '), 13, Ink);
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Children.Add(label);
            outList.Children.Add(row);
        }
    }

    void Arrived(Item item)
    {
        lastArrivedPath = null;
        if (item.Kind != "file")
        {
            RememberClip(item.Text);
            lastPhoneClipHash = item.Text.GetHashCode();
            suppressClipUntil = DateTime.UtcNow.AddMilliseconds(1000);
            status.Text = Copy(() => Clipboard.SetDataObject(item.Text, true))
                ? (item.Kind == "link" ? "✔ Link copied. Press Ctrl+V" : "✔ Text copied. Press Ctrl+V")
                : "Could not copy. Use the Copy button below";
        }
        else
        {
            lastArrivedPath = core.Ledger.PathOf(item);
            if (item.Location != null)
            {
                lastPhoneClipHash = item.Location.GetHashCode();
                suppressClipUntil = DateTime.UtcNow.AddMilliseconds(1000);
                status.Text = Copy(() => Clipboard.SetDataObject(item.Location, true)) ? "✔ File location copied. Press Ctrl+V" : "✔ File received";
            }
            else status.Text = "✔ File received";
        }
        tray.ShowBalloonTip(3500, "QR Drop", item.Kind == "file" ? item.Name + (item.Location != null ? " received (click to open folder)" : " received (click to open folder)") : "Copied from phone. Press Ctrl+V", Forms.ToolTipIcon.None);
    }

    static bool Copy(Action set)
    {
        for (int i = 0; i < 6; i++)
        {
            try { set(); return true; }
            catch (COMException) { Thread.Sleep(80); } // another program holds the clipboard
        }
        return false;
    }

    void Tick()
    {
        if (!IsVisible) return;
        var activeText = string.Join("\n", core.Active.Values.Select(p =>
        {
            var arrow = p.Name.StartsWith("⬆") ? "" : "⬇ ";
            var elapsed = Math.Max(0.25, (DateTime.UtcNow - p.StartedAt).TotalSeconds);
            var speed = p.Done / elapsed;
            var eta = (p.Total > p.Done && speed > 1024) ? $" · ~{Remaining(TimeSpan.FromSeconds((p.Total - p.Done) / speed))} left" : "";
            var spdTxt = speed > 1024 ? $" · {Size(speed)}/s" : "";
            return $"{arrow}{(p.Name.Length > 40 ? p.Name[..40] + "…" : p.Name)}   {Size(p.Done)}" + (p.Total > 0 ? " / " + Size(p.Total) : "") + spdTxt + eta;
        }));
        progress.Text = activeText;
        progressBar.Visibility = string.IsNullOrEmpty(activeText) ? Visibility.Collapsed : Visibility.Visible;

        RefreshPhoneList();
        bool phoneOnline = DateTime.UtcNow - core.PhoneSeen < TimeSpan.FromSeconds(20);
        if (phoneOnline)
        {
            var r = (DateTime.UtcNow - core.LastRouteAt < TimeSpan.FromSeconds(30) && !string.IsNullOrEmpty(core.LastRoute))
                ? core.LastRoute : "Online";
            phoneState.Text = "● " + r;
            phoneBadge.Background = Mint;
        }
        else if (UsbBridge.Connected) { phoneState.Text = "🔌 USB ready"; phoneBadge.Background = Sun; }
        else if (cloudRelayEnabled) { phoneState.Text = "☁ Relay ready"; phoneBadge.Background = Sun; }
        else { phoneState.Text = "Offline"; phoneBadge.Background = Peach; }

        if (!wifiTipDismissed && publicWifiTip != null && DateTime.UtcNow - lastWifiCheckUtc > TimeSpan.FromSeconds(25))
        {
            lastWifiCheckUtc = DateTime.UtcNow;
            publicWifiTip.Visibility = Core.IsPublicNetwork() ? Visibility.Visible : Visibility.Collapsed;
        }
        if (statusSetAt != DateTime.MinValue && DateTime.UtcNow - statusSetAt > TimeSpan.FromSeconds(6) && status.Text.StartsWith("✔"))
        {
            statusSetAt = DateTime.MinValue;
            status.Text = phoneOnline ? "Ready · Connected" : "Ready to scan";
        }

        core.Outbox.Snapshot(); // drops old entries
        if (shownOut != core.Outbox.Version) DrawOut();
        if (shownVersion != core.Ledger.Version) DrawList();
        foreach (var (block, item) in timers) block.Text = Detail(item);
    }

    static string Size(double n)
    {
        foreach (var unit in new[] { "B", "KB", "MB" }) { if (n < 1024) return $"{n:0} {unit}"; n /= 1024; }
        return $"{n:0.0} GB";
    }

    static string Remaining(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalDays >= 1) return $"{t.Days}d {t.Hours}h";
        if (t.TotalHours >= 1) return $"{t.Hours}h {t.Minutes}m";
        return $"{t.Minutes}:{t.Seconds:00}";
    }

    static string Detail(Item item)
    {
        var s = item.At.ToLocalTime().ToString("dd MMM, HH:mm");
        if (item.Kind == "file") s += "  ·  " + Size(item.Size);
        return s + item.State switch
        {
            "deleted" => "  ·  timer ended: deleted",
            "gone" => "  ·  not found in folder",
            "kept" => "  ·  file was changed, so not deleted",
            _ => item.Expires == null ? "" : $"  ·  ⏳ deletes in {Remaining(item.Expires.Value - DateTime.UtcNow)}"
        };
    }

    void DrawList()
    {
        shownVersion = core.Ledger.Version;
        list.Children.Clear();
        timers.Clear();
        var items = core.Ledger.Snapshot().Where(it =>
        {
            bool kindOk = activeFilter switch
            {
                "photo" => it.Kind == "file" && IsImageFile(it.Name),
                "file" => it.Kind == "file" && !IsImageFile(it.Name),
                "link" => it.Kind == "link",
                "text" => it.Kind == "text",
                _ => true
            };
            if (!kindOk) return false;
            if (string.IsNullOrEmpty(searchQuery)) return true;
            var hay = (it.Name ?? "") + " " + (it.Text ?? "");
            return hay.Contains(searchQuery, StringComparison.OrdinalIgnoreCase);
        }).Take(60).ToList();
        if (items.Count == 0)
            list.Children.Add(Raised(Text(string.IsNullOrEmpty(searchQuery) && activeFilter == "all"
                ? "Nothing yet.\nScan from your phone and send."
                : "No matching items.", 15, Mute, center: true), Card, 26, 40));
        foreach (var item in items)
        {
            var body = new StackPanel();
            var title = item.Name ?? item.Text.Replace('\n', ' ').Replace('\r', ' ');
            bool isPhoto = item.Kind == "file" && IsImageFile(item.Name);
            var (badge, tint) = item.Kind switch { "link" => ("LINK", Mint), "text" => ("TEXT", Sun), _ => isPhoto ? ("PHOTO", Sun) : ("FILE", Peach) };
            var top = new DockPanel();
            var del = Pill("✕", Back, Mute, () => core.Ledger.Forget(item.Id));
            del.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(del, Dock.Right);
            top.Children.Add(del);
            var chip = new Border { Background = tint, CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, Child = Text(badge, 10, Ink, FontWeights.Black) };
            top.Children.Add(chip);
            var name = Text(title.Length > 200 ? title[..200] : title, 14, Ink, FontWeights.Bold);
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            top.Children.Add(name);
            body.Children.Add(top);
            var detail = Text(Detail(item), 12, Mute);
            body.Children.Add(detail);
            bool ticking = item.Expires != null && item.State == "ok";
            if (ticking) timers.Add((detail, item));

            var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            var path = item.Kind == "file" ? core.Ledger.PathOf(item) : null;
            if (item.Kind == "link") row.Children.Add(Pill("Open", Teal, Brushes.White, () => OpenLink(item.Text)));
            if (item.Kind != "file") row.Children.Add(Pill("Copy", Peach, Ink, () => Copy(() => Clipboard.SetDataObject(item.Text, true))));
            else if (item.State is "ok" or "kept" && File.Exists(path))
            {
                // selects the file in Explorer; never opens it
                row.Children.Add(Pill("Folder", Teal, Brushes.White, () => Process.Start("explorer.exe", $"/select,\"{path}\"")));
                row.Children.Add(Pill("Copy file", Peach, Ink, () => Copy(() => Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { path }))));
            }
            if (ticking) row.Children.Add(Pill("Keep file", Sun, Ink, () => core.Ledger.CancelTimer(item.Id)));
            if (row.Children.Count > 0) body.Children.Add(row);

            UIElement cardContent = body;
            if (isPhoto && item.State is "ok" or "kept" && File.Exists(path))
            {
                try
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.DecodePixelWidth = 128;
                    bi.UriSource = new Uri(path);
                    bi.EndInit();
                    bi.Freeze();
                    var wrap = new DockPanel();
                    var thumb = new Border
                    {
                        Width = 60, Height = 60, CornerRadius = new CornerRadius(12),
                        Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center,
                        Background = new ImageBrush(bi) { Stretch = Stretch.UniformToFill }
                    };
                    DockPanel.SetDock(thumb, Dock.Left);
                    wrap.Children.Add(thumb);
                    wrap.Children.Add(body);
                    cardContent = wrap;
                }
                catch { }
            }

            var card = Raised(cardContent, Card, 22, 14);
            if (item.Kind == "file" && File.Exists(path)) // drag the card into any folder or app
                card.MouseMove += (_, e) =>
                {
                    if (e.LeftButton == MouseButtonState.Pressed && File.Exists(path))
                        DragDrop.DoDragDrop(card, new DataObject(DataFormats.FileDrop, new[] { path }), DragDropEffects.Copy);
                };
            list.Children.Add(card);
        }
    }

    static void OpenLink(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https"))
            Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
    }

    internal static TextBlock Text(string text, double size, Brush color, FontWeight? weight = null, bool center = false) => new()
    {
        Text = text, FontSize = size, Foreground = color, FontWeight = weight ?? FontWeights.Normal,
        TextWrapping = TextWrapping.Wrap, TextAlignment = center ? TextAlignment.Center : TextAlignment.Left, Margin = new Thickness(0, 2, 0, 2)
    };

    // The puffy clay card used in the other apps.
    internal static Border Raised(UIElement child, Brush color, double radius, double padding) => new()
    {
        Background = color, CornerRadius = new CornerRadius(radius), Padding = new Thickness(padding), Margin = new Thickness(6), Child = child,
        Effect = new DropShadowEffect { Color = Color.FromRgb(0xB2, 0x5C, 0x42), Opacity = 0.22, BlurRadius = 16, ShadowDepth = 4, Direction = 270 }
    };

    internal static Button Pill(string text, Brush back, Brush ink, Action click)
    {
        var border = new FrameworkElementFactory(typeof(Border), "b");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(15));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new Thickness(14, 6, 14, 7));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        border.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(OpacityProperty, 0.82, "b"));
        template.Triggers.Add(hover);
        var button = new Button { Content = text, Background = back, Foreground = ink, Template = template, FontWeight = FontWeights.Bold, FontSize = 12, Margin = new Thickness(0, 2, 8, 2), Cursor = Cursors.Hand };
        button.Click += (_, _) => click();
        return button;
    }
}
