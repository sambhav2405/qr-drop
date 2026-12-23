// Lightweight cross-platform HTTP Web portal & API on port 47822 (Windows, macOS, Linux, iPhone, Tablet browsers).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using QRCoder;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace QRDrop;

public sealed class WebHost : IDisposable
{
    public const int WebPort = 47822;
    readonly Core core;
    readonly RelayBridge relay;
    readonly Func<bool> getRelay;
    readonly Action<bool> setRelay;
    readonly string uploadStage;
    TcpListener listener;
    CancellationTokenSource cts;

    public event Action<Item> Arrived;
    public NetLink Net;
    public event Action<string> BrowserPaired;

    // ---- who may use this page --------------------------------------------------------------
    // This computer itself (127.0.0.1) always may. Other devices on the network may only if the owner
    // turned "Browser access" on AND the browser proved it knows the short code shown on this computer.
    readonly string lanFlag;
    public bool LanOpen { get; private set; }
    readonly ConcurrentDictionary<string, DateTime> browserKeys = new();
    string pairCode = ""; DateTime pairCodeUtc = DateTime.MinValue;
    int pairFails; DateTime lockUntilUtc = DateTime.MinValue;
    static readonly TimeSpan CodeLife = TimeSpan.FromMinutes(2), KeyLife = TimeSpan.FromHours(12);

    public string PairCode()
    {
        if (DateTime.UtcNow - pairCodeUtc > CodeLife || pairCode == "")
        {
            pairCode = RandomNumberGenerator.GetInt32(0, 1000000).ToString("D6");
            pairCodeUtc = DateTime.UtcNow;
        }
        return pairCode;
    }
    public string CertShort => core.Fingerprint[..16];
    public int CodeSecondsLeft() => Math.Max(0, (int)(CodeLife - (DateTime.UtcNow - pairCodeUtc)).TotalSeconds);

    public void SetLan(bool on)
    {
        if (on == LanOpen && listener != null) return;
        LanOpen = on;
        try { if (on) File.WriteAllText(lanFlag, "1"); else if (File.Exists(lanFlag)) File.Delete(lanFlag); } catch { }
        if (!on) browserKeys.Clear();
        Stop(); Start();
    }

    string PairQr()
    {
        if (!LanOpen) return "";
        using var code = new QRCodeGenerator().CreateQrCode(LocalLanUrl() + "#c=" + PairCode(), QRCodeGenerator.ECCLevel.M);
        return new SvgQRCode(code).GetGraphic(4, "#4A2A22", "#FFFFFF", drawQuietZones: true);
    }

    public void SignOutBrowsers() => browserKeys.Clear();
    public int BrowserCount => browserKeys.Count(k => DateTime.UtcNow - k.Value < KeyLife);

    static bool IsLoopback(TcpClient c) => c.Client.RemoteEndPoint is IPEndPoint ep && IPAddress.IsLoopback(ep.Address);

    bool KeyOk(Dictionary<string, string> head)
    {
        var key = head.GetValueOrDefault("x-drop-key");
        if (key == null && head.TryGetValue("cookie", out var ck))
            foreach (var p in ck.Split(';')) { var kv = p.Trim().Split('=', 2); if (kv.Length == 2 && kv[0] == "qdk") key = kv[1]; }
        return key != null && browserKeys.TryGetValue(key, out var t) && DateTime.UtcNow - t < KeyLife;
    }

    // blocks other web pages (and DNS-rebinding tricks) from talking to this server in the user's browser
    static bool HostLooksRight(Dictionary<string, string> head)
    {
        var host = (head.GetValueOrDefault("host") ?? "").Split(':')[0].Trim('[', ']');
        if (!(host == "localhost" || IPAddress.TryParse(host, out _))) return false;
        var origin = head.GetValueOrDefault("origin");
        return origin == null || origin.EndsWith("//" + head.GetValueOrDefault("host"), StringComparison.OrdinalIgnoreCase);
    }

    void HandlePair(Stream stream, Stream input, Dictionary<string, string> head)
    {
        if (DateTime.UtcNow < lockUntilUtc) { WriteJson(stream, 429, new { error = "wait", seconds = (int)(lockUntilUtc - DateTime.UtcNow).TotalSeconds + 1 }); return; }
        var given = Encoding.UTF8.GetString(ReadBody(input, head, 64)).Trim();
        var code = PairCode();
        bool ok = given.Length == 6 && CodeSecondsLeft() > 0 &&
                  CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(code));
        if (!ok)
        {
            if (++pairFails >= 5) { pairFails = 0; lockUntilUtc = DateTime.UtcNow.AddSeconds(60); pairCode = ""; }
            WriteJson(stream, 403, new { error = "wrong code" });
            return;
        }
        pairFails = 0; pairCode = ""; // one use only
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        browserKeys[key] = DateTime.UtcNow;
        foreach (var old in browserKeys.Where(k => DateTime.UtcNow - k.Value > KeyLife).Select(k => k.Key).ToList()) browserKeys.TryRemove(old, out _);
        BrowserPaired?.Invoke(head.GetValueOrDefault("user-agent") ?? "a browser");
        WriteReply(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":true}"),
            $"Set-Cookie: qdk={key}; Path=/; HttpOnly; Secure; SameSite=Strict; Max-Age={(int)KeyLife.TotalSeconds}\r\n");
    }

    public WebHost(Core core, RelayBridge relay, Func<bool> getRelay, Action<bool> setRelay)
    {
        this.core = core;
        this.relay = relay;
        this.getRelay = getRelay;
        this.setRelay = setRelay;
        lanFlag = Path.Combine(core.Data, "web-lan-on");
        LanOpen = File.Exists(lanFlag);
        uploadStage = Path.Combine(core.Data, "web-out");
        Directory.CreateDirectory(uploadStage);
    }

    public string LocalLanUrl()
    {
        var ip = Core.LocalIps().FirstOrDefault() ?? "127.0.0.1";
        return $"https://{ip}:{TlsPort}/";
    }

    public const int TlsPort = 47823;
    TcpListener tlsListener;

    // Port 47822 (plain) only ever answers this computer. Other devices use 47823, which is always encrypted (TLS, the same
    // certificate the apps already pin) and needs the pairing code.
    public void Start()
    {
        if (listener != null) return;
        cts = new CancellationTokenSource();
        listener = new TcpListener(IPAddress.Loopback, WebPort);
        listener.Start();
        Accept(listener, false, cts.Token);
        if (LanOpen)
        {
            tlsListener = new TcpListener(IPAddress.Any, TlsPort);
            tlsListener.Start();
            Accept(tlsListener, true, cts.Token);
        }
    }

    void Accept(TcpListener l, bool tls, CancellationToken token)
    {
        new Thread(() =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var client = l.AcceptTcpClient();
                    Task.Factory.StartNew(() => Serve(client, tls), TaskCreationOptions.LongRunning);
                }
                catch { if (token.IsCancellationRequested) break; }
            }
        }) { IsBackground = true }.Start();
    }

    static string ReadLine(Stream s)
    {
        var bytes = new List<byte>(128);
        int b;
        while ((b = s.ReadByte()) != '\n')
        {
            if (b < 0 || bytes.Count > 16384) throw new IOException("bad line");
            if (b != '\r') bytes.Add((byte)b);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    static void CopyExact(Stream from, Stream to, long count)
    {
        var buf = new byte[1 << 16];
        while (count > 0)
        {
            int n = from.Read(buf, 0, (int)Math.Min(count, buf.Length));
            if (n <= 0) throw new IOException("eof");
            to.Write(buf, 0, n);
            count -= n;
        }
    }

    static byte[] ReadBody(Stream input, Dictionary<string, string> head, long maxBytes)
    {
        if (!long.TryParse(head.GetValueOrDefault("content-length"), out var len) || len < 0 || len > maxBytes)
            throw new IOException("bad length");
        var ms = new MemoryStream((int)Math.Min(len, 1 << 20));
        CopyExact(input, ms, len);
        return ms.ToArray();
    }

    static void WriteReply(Stream s, int code, string contentType, byte[] body, string extraHeaders = "")
    {
        var hdr = $"HTTP/1.1 {code} OK\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\n{extraHeaders}Connection: close\r\n\r\n";
        var hBytes = Encoding.ASCII.GetBytes(hdr);
        s.Write(hBytes);
        s.Write(body);
        s.Flush();
    }

    static void WriteJson(Stream s, int code, object obj) =>
        WriteReply(s, code, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj)));

    void Serve(TcpClient client, bool tls)
    {
        try
        {
            using (client)
            {
                client.ReceiveTimeout = client.SendTimeout = 60000;
                Stream stream = client.GetStream();
                if (tls)
                {
                    var ssl = new System.Net.Security.SslStream(stream);
                    ssl.AuthenticateAsServer(core.Cert, false, false);
                    stream = ssl;
                }
                using var input = new BufferedStream(stream, 1 << 16);
                var reqLine = ReadLine(input).Split(' ');
                if (reqLine.Length < 2) return;
                var head = new Dictionary<string, string>();
                for (var line = ReadLine(input); line.Length > 0; line = ReadLine(input))
                {
                    int idx = line.IndexOf(':');
                    if (idx > 0) head[line[..idx].ToLowerInvariant()] = line[(idx + 1)..].Trim();
                    if (head.Count > 64) return;
                }

                var method = reqLine[0].ToUpperInvariant();
                var parts = reqLine[1].Split('?', 2);
                var path = parts[0];
                var query = (parts.Length > 1 ? parts[1] : "").Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                    .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1].Replace('+', ' ')));

                if (method == "OPTIONS") { WriteReply(stream, 204, "text/plain", Array.Empty<byte>()); return; }
                bool local = IsLoopback(client);
                if (!HostLooksRight(head)) { WriteJson(stream, 403, new { error = "bad host" }); return; }
                if (method == "POST" && path == "/api/pair" && !local) { HandlePair(stream, input, head); return; }
                if (method == "GET" && path == "/api/hello") { WriteJson(stream, 200, new { name = Environment.MachineName, local, paired = local || KeyOk(head) }); return; }
                if (path == "/p2p" || path.StartsWith("/api/p2p/")) { HandleEngine(stream, input, head, method, path, query, local); return; }
                if (!local && !(method == "GET" && (path == "/" || path == "/web")) && !KeyOk(head))
                { WriteJson(stream, 401, new { error = "pair first" }); return; }
                if (local && method == "GET" && path == "/api/code") { WriteJson(stream, 200, new { code = PairCode(), seconds = CodeSecondsLeft(), lan = LanOpen, browsers = BrowserCount, url = LocalLanUrl(), qrSvg = PairQr(), cert = core.Fingerprint[..16] }); return; }
                if (local && method == "POST" && path == "/api/lan") { SetLan(query.GetValueOrDefault("on") == "1"); WriteJson(stream, 200, new { lan = LanOpen }); return; }
                if (local && method == "POST" && path == "/api/signout") { SignOutBrowsers(); WriteJson(stream, 200, new { ok = true }); return; }
                if (method == "GET" && (path == "/" || path == "/web")) { WriteReply(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(HtmlPage())); return; }
                if (method == "GET" && path == "/api/info") { HandleInfo(stream); return; }
                if (method == "GET" && path == "/api/update") { HandleUpdate(stream, query.GetValueOrDefault("force") == "1"); return; }
                if (method == "GET" && path == "/api/file") { HandleDownloadReceived(stream, query.GetValueOrDefault("id")); return; }
                if (method == "GET" && path == "/api/out") { HandleDownloadOutbox(stream, query.GetValueOrDefault("id")); return; }

                if (method == "POST" && path == "/api/text")
                {
                    var text = Encoding.UTF8.GetString(ReadBody(input, head, 1 << 20));
                    if (string.IsNullOrWhiteSpace(text)) { WriteJson(stream, 400, new { error = "empty" }); return; }
                    bool link = Regex.IsMatch(text.Trim(), "^https?://\\S+$", RegexOptions.IgnoreCase);
                    var item = core.Ledger.Add(new Item { Kind = link ? "link" : "text", Text = link ? text.Trim() : text }, 0);
                    Arrived?.Invoke(item);
                    WriteJson(stream, 200, new { ok = true });
                    return;
                }

                if (method == "POST" && path == "/api/upload")
                {
                    if (!long.TryParse(head.GetValueOrDefault("content-length"), out var len) || len <= 0) { WriteJson(stream, 400, new { error = "length" }); return; }
                    var rawName = query.GetValueOrDefault("name") ?? "file";
                    var rel = Core.SafeRelParts(rawName, rawName);
                    var part = Path.Combine(core.Partial, "w-" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        using (var fs = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                            CopyExact(input, fs, len);
                        var item = core.CommitReceivedFile(part, rel, 0);
                        Arrived?.Invoke(item);
                        WriteJson(stream, 200, new { ok = true });
                    }
                    finally { if (File.Exists(part)) File.Delete(part); }
                    return;
                }

                if (method == "POST" && path == "/api/send-text")
                {
                    var text = Encoding.UTF8.GetString(ReadBody(input, head, 500_000));
                    if (string.IsNullOrWhiteSpace(text)) { WriteJson(stream, 400, new { error = "empty" }); return; }
                    core.Outbox.AddText(text);
                    if (getRelay()) _ = relay.SendTextAsync(text);
                    WriteJson(stream, 200, new { ok = true });
                    return;
                }

                if (method == "POST" && path == "/api/send-file")
                {
                    if (!long.TryParse(head.GetValueOrDefault("content-length"), out var len) || len <= 0) { WriteJson(stream, 400, new { error = "length" }); return; }
                    var rawName = Core.SafeName(query.GetValueOrDefault("name") ?? "file");
                    var staged = Path.Combine(uploadStage, $"{DateTime.UtcNow.Ticks}_{rawName}");
                    using (var fs = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                        CopyExact(input, fs, len);
                    core.Outbox.AddFile(staged, rawName);
                    if (getRelay() && len <= RelayBridge.MaxBytes) _ = relay.SendFileAsync(staged, rawName);
                    WriteJson(stream, 200, new { ok = true });
                    return;
                }

                if (!local && method == "POST" && (path == "/api/usb" || path == "/api/toggle-relay" || path == "/api/newqr" || path == "/api/forget"))
                { WriteJson(stream, 403, new { error = "only on the laptop" }); return; }
                if (method == "POST" && path == "/api/usb")
                {
                    bool ok = UsbBridge.RefreshAsync().GetAwaiter().GetResult();
                    WriteJson(stream, 200, new { usbConnected = ok });
                    return;
                }

                if (method == "POST" && path == "/api/toggle-relay")
                {
                    bool next = !getRelay();
                    setRelay(next);
                    WriteJson(stream, 200, new { relayOn = next });
                    return;
                }

                if (method == "POST" && path == "/api/newqr")
                {
                    core.Session.Reset();
                    core.RotateRelay();
                    core.Outbox.Clear();
                    HandleInfo(stream);
                    return;
                }

                if (method == "POST" && path == "/api/forget")
                {
                    core.Ledger.Forget(query.GetValueOrDefault("id") ?? "");
                    WriteJson(stream, 200, new { ok = true });
                    return;
                }

                WriteJson(stream, 404, new { error = "not found" });
            }
        }
        catch { }
    }

    // the internet link engine (NetLink): this computer only, and only with the key given to that engine
    void HandleEngine(Stream stream, Stream input, Dictionary<string, string> head, string method, string path, Dictionary<string, string> q, bool local)
    {
        if (!local || Net == null) { WriteJson(stream, 403, new { error = "local only" }); return; }
        if (method == "GET" && path == "/p2p") { WriteReply(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(NetLink.Page())); return; }
        if (head.GetValueOrDefault("x-engine") != Net.Key) { WriteJson(stream, 403, new { error = "bad key" }); return; }
        string Q(string k) => q.GetValueOrDefault(k, "");
        long.TryParse(Q("id"), out var id);
        switch (path["/api/p2p/".Length..])
        {
            case "config": WriteJson(stream, 200, new { fp = core.Fingerprint, relay = core.RelaySecret, role = "host", id = "laptop" }); return;
            case "outbox": WriteJson(stream, 200, Net.Outbox(Q("peer"))); return;
            case "read":
                var data = Net.Read(id, Q("off"), Q("len"));
                if (data == null) WriteJson(stream, 404, new { error = "gone" }); else WriteReply(stream, 200, "application/octet-stream", data);
                return;
            case "delivered": Net.Delivered(id, Q("peer")); break;
            case "recv-start":
                long.TryParse(Q("size"), out var size);
                var t = Net.Start(Q("kind"), Q("name"), size);
                if (t == null) WriteJson(stream, 400, new { error = "refused" }); else WriteReply(stream, 200, "text/plain", Encoding.ASCII.GetBytes(t));
                return;
            case "recv-chunk":
                if (!Net.Chunk(Q("t"), ReadBody(input, head, 2 << 20))) { WriteJson(stream, 400, new { error = "bad chunk" }); return; }
                break;
            case "recv-end": Net.End(Q("t"), Q("ok") == "1"); break;
            case "status":
                double.TryParse(Q("f"), System.Globalization.CultureInfo.InvariantCulture, out var f);
                Net.Report(Q("text"), f);
                break;
            default: WriteJson(stream, 404, new { error = "unknown" }); return;
        }
        WriteJson(stream, 200, new { ok = true });
    }

    void HandleInfo(Stream stream)
    {
        var qrUrl = core.QrText();
        using var code = new QRCodeGenerator().CreateQrCode(qrUrl, QRCodeGenerator.ECCLevel.M);
        var qrSvg = new SvgQRCode(code).GetGraphic(6, "#4A2A22", "#FFFFFF", drawQuietZones: true);
        var items = core.Ledger.Snapshot().Take(40).Select(i => new
        {
            id = i.Id, kind = i.Kind, name = i.Name, text = i.Text, size = i.Size,
            at = i.At.ToLocalTime().ToString("dd MMM, HH:mm"), state = i.State
        }).ToList();
        var outbox = core.Outbox.Snapshot().Take(20).Select(o => new
        {
            id = o.Id, kind = o.Kind, name = o.Name, text = o.Text, size = o.Size, delivered = o.Delivered
        }).ToList();
        WriteJson(stream, 200, new
        {
            name = Environment.MachineName,
            os = OperatingSystem.IsMacOS() ? "macOS" : (OperatingSystem.IsLinux() ? "Linux" : "Windows"),
            qrUrl,
            webUrl = core.WebShareUrl(),
            localUrl = LocalLanUrl(),
            qrSvg,
            usbConnected = UsbBridge.Connected,
            relayOn = getRelay(),
            phoneOnline = DateTime.UtcNow - core.PhoneSeen < TimeSpan.FromSeconds(10),
            receivedDir = core.Received,
            received = items,
            outbox
        });
    }

    DateTime lastUpdUtc = DateTime.MinValue;
    string cachedUpdJson;
    static readonly System.Net.Http.HttpClient updHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    void HandleUpdate(Stream stream, bool force)
    {
        if (Packaged.Is)
        {
            var v = typeof(WebHost).Assembly.GetName().Version ?? new Version(2, 0, 0);
            var mine = $"{v.Major}.{Math.Max(v.Minor, 0)}" + (v.Build > 0 ? $".{v.Build}" : "");
            WriteJson(stream, 200, new { hasUpdate = false, managedByStore = true, mine });
            return;
        }
        if (!force && cachedUpdJson != null && DateTime.UtcNow - lastUpdUtc < TimeSpan.FromMinutes(10))
        {
            WriteReply(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(cachedUpdJson));
            return;
        }
        try
        {
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "https://api.github.com/repos/sambhav2405/qr-drop/releases/latest");
            req.Headers.UserAgent.ParseAdd("app-updater");
            using var resp = updHttp.Send(req);
            if (!resp.IsSuccessStatusCode) { WriteJson(stream, 200, new { hasUpdate = false }); return; }
            using var doc = JsonDocument.Parse(resp.Content.ReadAsStream());
            var r = doc.RootElement;
            var latestStr = r.GetProperty("tag_name").GetString().TrimStart('v');
            var latest = Version.Parse(latestStr);
            var asmVer = typeof(WebHost).Assembly.GetName().Version ?? new Version(2, 0, 0);
            var mine = new Version(asmVer.Major, Math.Max(asmVer.Minor, 0), Math.Max(asmVer.Build, 0));
            var lat3 = new Version(latest.Major, Math.Max(latest.Minor, 0), Math.Max(latest.Build, 0));
            string assetName = OperatingSystem.IsMacOS()
                ? (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "QRDrop-macOS-arm64.tar.gz" : "QRDrop-macOS-x64.tar.gz")
                : (OperatingSystem.IsLinux() ? "QRDrop-Linux-x64.tar.gz" : "QRDrop-Setup.exe");
            string dlUrl = null;
            foreach (var f in r.GetProperty("assets").EnumerateArray())
                if (f.GetProperty("name").GetString() == assetName) dlUrl = f.GetProperty("browser_download_url").GetString();
            var notes = r.TryGetProperty("body", out var b) ? b.GetString() : "";
            cachedUpdJson = JsonSerializer.Serialize(new
            {
                hasUpdate = lat3 > mine && dlUrl != null,
                latest = $"{lat3.Major}.{lat3.Minor}" + (lat3.Build > 0 ? $".{lat3.Build}" : ""),
                mine = $"{mine.Major}.{mine.Minor}" + (mine.Build > 0 ? $".{mine.Build}" : ""),
                notes,
                url = dlUrl ?? "https://github.com/sambhav2405/qr-drop/releases/latest"
            });
            lastUpdUtc = DateTime.UtcNow;
            WriteReply(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(cachedUpdJson));
        }
        catch { WriteJson(stream, 200, new { hasUpdate = false }); }
    }

    void HandleDownloadReceived(Stream stream, string id)
    {
        var item = core.Ledger.Snapshot().FirstOrDefault(i => i.Id == id && i.Kind == "file");
        var path = item != null ? core.Ledger.PathOf(item) : null;
        if (path == null || !File.Exists(path)) { WriteJson(stream, 404, new { error = "missing" }); return; }
        var bytes = File.ReadAllBytes(path);
        var safeName = Core.SafeName(Path.GetFileName(path));
        WriteReply(stream, 200, "application/octet-stream", bytes, $"Content-Disposition: attachment; filename=\"{safeName}\"\r\n");
    }

    void HandleDownloadOutbox(Stream stream, string rawId)
    {
        if (!long.TryParse(rawId, out var id)) { WriteJson(stream, 404, new { error = "bad" }); return; }
        var item = core.Outbox.File(id);
        if (item == null || !File.Exists(item.FilePath)) { WriteJson(stream, 404, new { error = "missing" }); return; }
        var bytes = File.ReadAllBytes(item.FilePath);
        var safeName = Core.SafeName(item.Name);
        WriteReply(stream, 200, "application/octet-stream", bytes, $"Content-Disposition: attachment; filename=\"{safeName}\"\r\n");
        core.Outbox.Delivered(item);
    }

    void Stop()
    {
        cts?.Cancel();
        try { listener?.Stop(); } catch { }
        try { tlsListener?.Stop(); } catch { }
        listener = null; tlsListener = null;
    }

    public void Dispose()
    {
        Stop();
        cts?.Dispose();
    }

    static string HtmlPage() => @"<!doctype html>
<html lang=""en"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>QR Drop — Desktop &amp; Wi-Fi Portal</title>
<style>
:root{--back:#FFEEDE;--card:#FFF8F1;--ink:#4A2A22;--mute:#8A6A5E;--coral:#F2674A;--teal:#22B59A;--mint:#CDF3E9;--peach:#FFDACE;--sun:#FFE3A3}
*{box-sizing:border-box;margin:0;padding:0}
body{font:15px/1.5 ""Segoe UI"",system-ui,-apple-system,sans-serif;background:radial-gradient(850px 520px at 90% 0,#FFDACE,transparent 62%),var(--back);color:var(--ink);min-height:100vh;padding:18px}
.wrap{max-width:1080px;margin:0 auto;display:flex;flex-direction:column;gap:14px}
.top{background:var(--card);border-radius:22px;padding:14px 20px;box-shadow:0 8px 22px rgba(178,92,66,.14);display:flex;justify-content:space-between;align-items:center;gap:10px;flex-wrap:wrap}
.brand h1{font-size:22px;font-weight:900;color:var(--coral)}
.brand small{color:var(--mute);font-size:12px;font-weight:600}
.pill{border:0;border-radius:999px;padding:8px 14px;font:800 12.5px/1.1 inherit;cursor:pointer;display:inline-flex;align-items:center;gap:6px;text-decoration:none}
.pill.teal{background:var(--teal);color:#fff}.pill.coral{background:var(--coral);color:#fff}.pill.sun{background:var(--sun);color:var(--ink)}.pill.mint{background:var(--mint);color:#114E40}.pill.peach{background:var(--peach);color:var(--ink)}.pill.soft{background:var(--back);color:var(--ink)}
.grid{display:grid;grid-template-columns:360px 1fr;gap:16px;align-items:start}
@media(max-width:860px){.grid{grid-template-columns:1fr}}
.card{background:var(--card);border-radius:24px;padding:18px;box-shadow:0 10px 26px rgba(178,92,66,.15)}
.qr{background:#fff;border-radius:20px;padding:10px;display:grid;place-items:center;margin:10px auto;max-width:225px}
.qr svg{width:190px;height:190px;display:block}
.box{background:var(--back);border-radius:14px;padding:10px;margin-top:8px;display:flex;flex-direction:column;gap:6px}
.row{display:flex;gap:6px;flex-wrap:wrap;align-items:center}
.row input{flex:1;min-width:0;border:1px solid rgba(74,42,34,.14);border-radius:10px;padding:7px 9px;font:600 11.5px monospace;color:var(--ink);background:#fff}
textarea{width:100%;min-height:80px;border:1.5px solid rgba(74,42,34,.12);border-radius:16px;padding:10px;font:14px inherit;resize:vertical}
.dz{margin-top:10px;border:2px dashed rgba(34,181,154,.55);background:rgba(205,243,233,.32);border-radius:18px;padding:18px;text-align:center;cursor:pointer}
.dz.drag{background:rgba(205,243,233,.78);border-color:var(--teal)}
.feed{display:flex;flex-direction:column;gap:9px;margin-top:10px}
.item{background:var(--back);border-radius:16px;padding:11px 13px;display:flex;flex-direction:column;gap:6px}
.badge{padding:3px 9px;border-radius:999px;font-size:10px;font-weight:900;background:var(--sun);text-transform:uppercase}
.badge.file{background:var(--peach)}.badge.link{background:var(--mint)}
.toast{margin-top:8px;padding:8px 12px;border-radius:12px;background:var(--mint);color:#114E40;font-weight:700;font-size:12.5px;display:none}
.toast.show{display:block}
.upd-bg{position:fixed;inset:0;background:rgba(43,25,20,.45);backdrop-filter:blur(6px);display:none;place-items:center;padding:18px;z-index:99}
.upd-bg.open{display:grid}
.upd-card{background:var(--card);border-radius:26px;padding:22px;max-width:410px;width:100%;box-shadow:0 24px 60px rgba(0,0,0,.35);text-align:center;display:flex;flex-direction:column;gap:10px}
</style>
</head>
<body>
<div id=""pairBg"" class=""upd-bg"">
  <div class=""upd-card"">
    <div style=""font-size:34px"">🔐</div>
    <h2 style=""color:var(--coral);font-size:21px;font-weight:900"" id=""pairH"">Connect to this computer</h2>
    <p style=""font-size:13px;color:var(--mute)"" id=""pairP"">Type the 6-digit code shown on the computer (tray icon → Browser access).</p>
    <input id=""pairIn"" inputmode=""numeric"" maxlength=""6"" autocomplete=""one-time-code"" placeholder=""000000"" style=""text-align:center;font:900 28px monospace;letter-spacing:6px;border:2px solid var(--peach);border-radius:14px;padding:8px;width:100%"">
    <div id=""pairMsg"" class=""toast""></div>
    <button class=""pill coral"" id=""pairGo"" style=""justify-content:center;padding:12px"">Connect</button>
  </div>
</div>
<div class=""wrap"">
  <div class=""top"">
    <div class=""brand"">
      <h1>QR Drop</h1>
      <small id=""subInfo"">Loading host…</small>
    </div>
    <div class=""row"">
      <span id=""stateBadge"" class=""pill peach"">Offline</span>
      <button class=""pill mint"" id=""btnUsb"">🔌 Check USB</button>
      <button class=""pill sun"" id=""btnRelay"">☁ Relay</button>
      <button class=""pill soft"" id=""btnCheckUpd"">↻ Update</button>
    </div>
  </div>

  <div class=""grid"">
    <div class=""card"">
      <h2 style=""font-size:17px;font-weight:900"">Scan or Share Link</h2>
      <p style=""font-size:12px;color:var(--mute);margin-top:2px"">Scan via QR Drop app, Google Lens, or iPhone Camera.</p>
      <div id=""qr"" class=""qr""></div>
      <div class=""row"" style=""justify-content:center"">
        <button class=""pill peach"" id=""btnNewQr"">🔄 New code</button>
      </div>

      <div class=""box"">
        <b style=""font-size:11px;color:var(--mute)"">LONG WEB LINK (iPhone / Browser / Google Lens)</b>
        <div class=""row""><input id=""longUrl"" readonly><button class=""pill sun"" id=""cpLong"">Copy Link</button></div>
        <b style=""font-size:11px;color:var(--mute);margin-top:4px"">LOCAL WI-FI LINK (Big Files, No Internet)</b>
        <div class=""row""><input id=""localUrl"" readonly><button class=""pill teal"" id=""cpLocal"">Copy</button></div>
      </div>
      <div id=""toast"" class=""toast""></div>
      <div id=""lanBox"" class=""box"" style=""display:none"">
        <b style=""font-size:11px;color:var(--mute)"">OTHER DEVICES&#39; BROWSERS</b>
        <div id=""lanState"" style=""font-size:12.5px""></div>
        <div id=""lanCode"" style=""font:900 26px monospace;letter-spacing:5px;text-align:center""></div>
        <div id=""lanQr"" class=""qr"" style=""display:none""></div>
        <div id=""lanCert"" style=""font-size:11px;color:var(--mute);text-align:center""></div>
        <div class=""row""><button class=""pill sun"" id=""lanBtn""></button><button class=""pill peach"" id=""lanOut"">Sign out all</button></div>
      </div>
    </div>

    <div style=""display:flex;flex-direction:column;gap:14px"">
      <div class=""card"">
        <h2 style=""font-size:17px;font-weight:900;margin-bottom:8px"">Send to Phone / Browser</h2>
        <textarea id=""txt"" placeholder=""Paste text or link to send…""></textarea>
        <div class=""row"" style=""margin-top:8px"">
          <button class=""pill teal"" id=""btnSendTxt"">⬆ Send Text</button>
          <button class=""pill sun"" id=""btnPick"">📄 Choose Files</button>
          <input type=""file"" id=""fIn"" multiple hidden>
        </div>
        <div id=""dz"" class=""dz""><b>Drop files here</b><div style=""font-size:12px;color:var(--mute)"">Instant transfer to connected phones or browsers</div></div>
        <div id=""outboxFeed"" class=""feed""></div>
      </div>

      <div class=""card"">
        <div class=""row"" style=""justify-content:space-between"">
          <h2 style=""font-size:17px;font-weight:900"">Received</h2>
          <small id=""recDir"" style=""color:var(--mute);font-weight:600""></small>
        </div>
        <div id=""feed"" class=""feed""></div>
      </div>
    </div>
  </div>
</div>

<div id=""updModal"" class=""upd-bg"">
  <div class=""upd-card"">
    <div style=""font-size:34px"">✨</div>
    <h2 style=""color:var(--coral);font-size:21px;font-weight:900"">New QR Drop Update</h2>
    <div><span id=""updVer"" class=""pill mint"" style=""cursor:default""></span></div>
    <div id=""updNotes"" style=""background:var(--back);border-radius:14px;padding:10px 12px;font-size:12.5px;text-align:left;max-height:130px;overflow:auto;display:none""></div>
    <small style=""color:var(--mute)"">Your saved files &amp; pairings stay intact.</small>
    <div class=""row"" style=""justify-content:center;margin-top:4px"">
      <button class=""pill peach"" id=""btnUpdLater"">Later</button>
      <a class=""pill coral"" id=""btnUpdNow"" target=""_blank"">Update Now</a>
    </div>
  </div>
</div>

<script>
const $ = id => document.getElementById(id);
let lastQr = """";
function say(m){ const t=$(""toast""); t.textContent=m; t.classList.add(""show""); }
async function load(){
  try{
    const r = await fetch(""/api/info"");
    if (r.status === 401) { $(""pairBg"").classList.add(""open""); return; }
    $(""pairBg"").classList.remove(""open"");
    const d = await r.json();
    loadLan();
    $(""subInfo"").textContent = `${d.name} (${d.os}) • Port 47821 & LAN ${location.host}`;
    $(""stateBadge"").textContent = d.phoneOnline ? ""● Phone online"" : (d.usbConnected ? ""🔌 USB Ready"" : ""Ready"");
    $(""stateBadge"").className = ""pill "" + (d.phoneOnline ? ""mint"" : (d.usbConnected ? ""sun"" : ""peach""));
    $(""btnRelay"").textContent = d.relayOn ? ""☁ Relay: ON"" : ""☁ Relay: OFF"";
    $(""btnRelay"").className = ""pill "" + (d.relayOn ? ""teal"" : ""peach"");
    $(""recDir"").textContent = ""Saved to: "" + d.receivedDir;
    if (d.qrUrl !== lastQr) {
      lastQr = d.qrUrl;
      $(""qr"").innerHTML = d.qrSvg;
      $(""longUrl"").value = d.qrUrl;
      $(""localUrl"").value = d.localUrl;
    }
    const outEl = $(""outboxFeed"");
    outEl.innerHTML = d.outbox.map(o => `<div class=""item""><div class=""row"" style=""justify-content:space-between""><b>${(o.name||o.text||"""").slice(0,80).replace(/</g,""&lt;"")}</b><div class=""row""><span style=""font-size:11px;color:var(--mute)"">${o.delivered?""✔ sent"":""ready""}</span>${o.kind===""file""?`<a class=""pill teal"" href=""/api/out?id=${o.id}"">⬇ Save</a>`:""""}</div></div></div>`).join("""");
    const feed = $(""feed"");
    if (!d.received.length) { feed.innerHTML = `<div style=""text-align:center;padding:24px;color:var(--mute)"">Nothing yet. Scan QR or drop files from phone.</div>`; return; }
    feed.innerHTML = """";
    for (const it of d.received) {
      const box = document.createElement(""div""); box.className=""item"";
      const cls = it.kind===""file""?""file"":(it.kind===""link""?""link"":"""");
      box.innerHTML = `<div class=""row"" style=""justify-content:space-between""><div class=""row""><span class=""badge ${cls}"">${it.kind}</span><b></b></div><button class=""pill soft"" style=""padding:4px 9px"">✕</button></div><small style=""color:var(--mute)"">${it.at}${it.kind===""file""?` · ${(it.size/1024).toFixed(1)} KB`:""""}</small><div class=""row actions""></div>`;
      box.querySelector(""b"").textContent = it.kind===""file"" ? it.name : it.text;
      box.querySelector(""button"").onclick = async () => { await fetch(""/api/forget?id=""+encodeURIComponent(it.id),{method:""POST""}); load(); };
      const act = box.querySelector("".actions"");
      if (it.kind === ""file"") {
        const a = document.createElement(""a""); a.className=""pill teal""; a.href=`/api/file?id=${encodeURIComponent(it.id)}`; a.textContent=""⬇ Download""; act.appendChild(a);
      } else {
        if (it.kind === ""link"") { const a=document.createElement(""a""); a.className=""pill teal""; a.href=it.text; a.target=""_blank""; a.textContent=""Open""; act.appendChild(a); }
        const c = document.createElement(""button""); c.className=""pill peach""; c.textContent=""Copy""; c.onclick=async()=>{await navigator.clipboard.writeText(it.text); say(""✔ Copied"");}; act.appendChild(c);
      }
      feed.appendChild(box);
    }
  } catch {}
}
let isLocal=false;
async function loadLan(){
  try{
    const h=await(await fetch(""/api/hello"")).json(); isLocal=h.local;
    $(""lanBox"").style.display=isLocal?"""":""none"";
    for(const id of [""btnUsb"",""btnRelay"",""btnNewQr""]) $(id).style.display=isLocal?"""":""none"";
    if(!isLocal) return;
    const c=await(await fetch(""/api/code"")).json();
    $(""lanState"").textContent=c.lan?(""On. Open ""+c.url+"" on the other device"" + (c.browsers?(""  ·  ""+c.browsers+"" browser(s) paired""):"""")):""Off. Only this computer can open the page."";
    $(""lanCode"").textContent=c.lan?c.code:"""";
    $(""lanQr"").style.display=c.lan?"""":""none""; $(""lanQr"").innerHTML=c.qrSvg||"""";
    $(""lanCert"").textContent=c.lan?(""The browser will warn once about the certificate. It is correct if it starts with ""+c.cert):"""";
    $(""lanBtn"").textContent=c.lan?""Turn off"":""Allow other devices"";
    $(""lanBtn"").onclick=async()=>{await fetch(""/api/lan?on=""+(c.lan?0:1),{method:""POST""});loadLan()};
    $(""lanOut"").onclick=async()=>{await fetch(""/api/signout"",{method:""POST""});loadLan()};
  }catch{}
}
async function doPair(){
  const code=$(""pairIn"").value.trim(); const m=$(""pairMsg"");
  const r=await fetch(""/api/pair"",{method:""POST"",body:code});
  m.classList.add(""show"");
  if(r.ok){m.textContent=""✔ Connected"";$(""pairIn"").value="""";load();}
  else if(r.status===429){const j=await r.json();m.textContent=""Too many tries. Wait ""+j.seconds+"" s."";}
  else m.textContent=""Wrong or expired code. Look at the computer for the new code."";
}
$(""pairGo"").onclick=doPair;
{const m=location.hash.match(/c=(\d{6})/); if(m){$(""pairIn"").value=m[1]; history.replaceState(null,"""",location.pathname); setTimeout(doPair,300);}}
$(""pairIn"").onkeydown=e=>{if(e.key===""Enter"")doPair()};
$(""cpLong"").onclick=async()=>{await navigator.clipboard.writeText($(""longUrl"").value);say(""✔ Web link copied"")};
$(""cpLocal"").onclick=async()=>{await navigator.clipboard.writeText($(""localUrl"").value);say(""✔ Local Wi-Fi link copied"")};
$(""btnUsb"").onclick=async()=>{const r=await(await fetch(""/api/usb"",{method:""POST""})).json();say(r.usbConnected?""✔ USB tunnel ready"":""No USB Android phone found"");load()};
$(""btnRelay"").onclick=async()=>{await fetch(""/api/toggle-relay"",{method:""POST""});load()};
$(""btnNewQr"").onclick=async()=>{lastQr="""";await fetch(""/api/newqr"",{method:""POST""});load();say(""New QR ready"")};
$(""btnSendTxt"").onclick=async()=>{const t=$(""txt"").value.trim();if(!t)return;await fetch(""/api/send-text"",{method:""POST"",body:t});$(""txt"").value="""";say(""✔ Sent"");load()};
async function sendFiles(files){for(const f of files){say(""Uploading ""+f.name+""…"");await fetch(""/api/send-file?name=""+encodeURIComponent(f.name),{method:""POST"",body:f});}say(""✔ Queued & sent!"");load()}
$(""btnPick"").onclick=()=>$(""fIn"").click();
$(""fIn"").onchange=e=>{sendFiles(e.target.files);e.target.value=""""};
const dz=$(""dz"");dz.onclick=()=>$(""fIn"").click();
dz.ondragover=e=>{e.preventDefault();dz.classList.add(""drag"")};dz.ondragleave=()=>dz.classList.remove(""drag"");
dz.ondrop=e=>{e.preventDefault();dz.classList.remove(""drag"");sendFiles(e.dataTransfer.files)};
load(); setInterval(load, 2500);
async function checkHostUpdate(force=false){
  try{
    const r=await fetch(""/api/update""+(force?""?force=1"":"""")); const u=await r.json();
    if(!u.hasUpdate){ if(force) say(""✔ Running latest version""); return; }
    const snooze=localStorage.getItem(""qrdrop_upd_snooze"");
    const snoozeAt=+(localStorage.getItem(""qrdrop_upd_at"")||0);
    if(!force && snooze===u.latest && Date.now()-snoozeAt < 12*3600*1000) return;
    $(""updVer"").textContent=`v${u.latest}  •  Installed v${u.mine}`;
    if(u.notes){$(""updNotes"").style.display=""block"";$(""updNotes"").textContent=u.notes;} else $(""updNotes"").style.display=""none"";
    $(""btnUpdNow"").href=u.url;
    $(""btnUpdLater"").onclick=()=>{localStorage.setItem(""qrdrop_upd_snooze"",u.latest);localStorage.setItem(""qrdrop_upd_at"",Date.now());$(""updModal"").classList.remove(""open"");};
    $(""updModal"").classList.add(""open"");
  }catch{}
}
$(""btnCheckUpd"").onclick=()=>checkHostUpdate(true);
checkHostUpdate(false); setInterval(()=>checkHostUpdate(false), 15*60*1000);
</script>
</body>
</html>";
}
