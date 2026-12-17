// Server, session and the ledger of received things. No UI here.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace QRDrop;

public class Item
{
    public string Id { get; set; }
    public string Kind { get; set; }      // file, text, link
    public string Name { get; set; }
    public string Text { get; set; }
    public long Size { get; set; }
    public ulong FileId { get; set; }
    public long Written { get; set; }     // LastWriteTimeUtc ticks
    public DateTime At { get; set; }
    public DateTime? Expires { get; set; }
    public string State { get; set; } = "ok"; // ok, deleted, gone, kept
    [System.Text.Json.Serialization.JsonIgnore]
    public string Location { get; set; }  // text to put on the clipboard when the file arrives
}

/// Everything received. A file is deleted only if this ledger recorded it and it is unchanged.
public class Ledger
{
    readonly string path, received;
    readonly object gate = new();
    List<Item> items = new();
    public int Version { get; private set; }

    public Ledger(string dataDir, string receivedDir)
    {
        path = Path.Combine(dataDir, "ledger.json");
        received = receivedDir;
        if (!File.Exists(path)) return;
        try { items = JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(path)) ?? new(); }
        catch (JsonException) { File.Copy(path, path + ".bad", true); } // forgotten files are never deleted
    }

    public List<Item> Snapshot() { lock (gate) return items.AsEnumerable().Reverse().ToList(); }

    void Save()
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(items));
        File.Move(path + ".tmp", path, true);
        Version++;
    }

    public Item Add(Item item, long ttlSeconds)
    {
        lock (gate)
        {
            item.Id = Guid.NewGuid().ToString("N");
            item.At = DateTime.UtcNow;
            item.Expires = ttlSeconds > 0 ? item.At.AddSeconds(ttlSeconds) : null;
            items.Add(item);
            Save();
            return item;
        }
    }

    public Item AddFile(string file, long ttlSeconds, string displayName = null)
    {
        var info = new FileInfo(file);
        var name = string.IsNullOrEmpty(displayName) ? info.Name : displayName.Replace('\\', '/');
        return Add(new Item { Kind = "file", Name = name, Size = info.Length, Written = info.LastWriteTimeUtc.Ticks, FileId = FileIdOf(file) }, ttlSeconds);
    }

    public string PathOf(Item item)
    {
        var name = item.Name;
        if (string.IsNullOrEmpty(name)) return null;
        var segs = name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length == 0 || segs.Any(s => s is "." or ".." || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return null;
        return Path.Combine(new[] { received }.Concat(segs).ToArray());
    }

    // Returns the new state, or null to try again later.
    string Expire(Item item)
    {
        var file = PathOf(item);
        if (file == null) return "kept";
        var info = new FileInfo(file);
        if (!info.Exists) return "gone";
        try
        {
            bool same = (info.Attributes & FileAttributes.ReparsePoint) == 0 && info.Length == item.Size
                && info.LastWriteTimeUtc.Ticks == item.Written && FileIdOf(file) == item.FileId;
            if (!same) return "kept"; // edited or replaced by the user: never delete
            File.Delete(file);
            return "deleted";
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public void Sweep()
    {
        lock (gate)
        {
            if (!items.Any(i => i.State == "ok" && i.Expires != null)) return;
            bool changed = false;
            foreach (var item in items.ToList())
            {
                if (item.State != "ok" || item.Expires == null || item.Expires > DateTime.UtcNow) continue;
                if (item.Kind != "file") { items.Remove(item); changed = true; continue; }
                var state = Expire(item);
                if (state != null) { item.State = state; changed = true; }
            }
            if (changed) Save();
        }
    }

    public void Forget(string id) { lock (gate) { items.RemoveAll(i => i.Id == id); Save(); } }

    public void CancelTimer(string id)
    {
        lock (gate) { foreach (var i in items.Where(i => i.Id == id)) i.Expires = null; Save(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileInfoNative
    {
        public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle h, out FileInfoNative info);

    static ulong FileIdOf(string file)
    {
#if WINDOWS
        using var h = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandle(h, out var i) ? ((ulong)i.IndexHigh << 32) | i.IndexLow : 0;
#else
        return 0;
#endif
    }
}

public class Session
{
    static readonly TimeSpan Idle = TimeSpan.FromMinutes(30);
    readonly object gate = new();
    string token;
    DateTime used;

    public string Get()
    {
        lock (gate)
        {
            if (token == null || DateTime.UtcNow - used > Idle)
                token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_');
            used = DateTime.UtcNow;
            return token;
        }
    }

    public bool Check(string given)
    {
        lock (gate)
        {
            if (token == null || given == null || DateTime.UtcNow - used > Idle) return false;
            bool ok = CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(given));
            if (ok) used = DateTime.UtcNow;
            return ok;
        }
    }

    public void Touch() { lock (gate) used = DateTime.UtcNow; }
    public void Reset() { lock (gate) token = null; }
}

public class Progress { public string Name; public long Done, Total; }

public class Core
{
    public const int Port = 47821;
    public readonly string Root, Received, Data, Partial;
    public readonly Ledger Ledger;
    public readonly Session Session = new();
    public readonly Outbox Outbox = new();
    public readonly TrustStore Trust;
    public Func<string, string, bool> ApprovePair;
    public class PhoneInfo { public string Id, Name; public DateTime Seen; }
    /// Every phone that has asked for its things lately (by its own id), so the laptop can show a device list and send to one.
    public readonly ConcurrentDictionary<string, PhoneInfo> Phones = new();
    void Touch(Dictionary<string, string> q)
    {
        var d = q.GetValueOrDefault("d");
        if (string.IsNullOrEmpty(d) || d.Length > 64) return;
        var n = q.GetValueOrDefault("dn") ?? "Phone";
        Phones.AddOrUpdate(d, _ => new PhoneInfo { Id = d, Name = n.Length > 40 ? n[..40] : n, Seen = DateTime.UtcNow },
            (_, p) => { p.Seen = DateTime.UtcNow; return p; });
    }
    public DateTime PhoneSeen;   // last time a phone asked for its things
    public readonly ConcurrentDictionary<string, Progress> Active = new();
    public event Action<Item> Arrived;
    public event Action Connected;
    X509Certificate2 cert;
    string fingerprint;
    public string Fingerprint => fingerprint;
    public X509Certificate2 Cert => cert;
    public string RelaySecret { get; private set; }
    readonly object nameGate = new();
    string batch;
    readonly List<string> batchPaths = new();
    readonly Dictionary<string, string> batchFolders = new();
    Timer sweeper;

    public Core(string root)
    {
        Root = root;
        Received = Path.Combine(root, "Received");
        Data = Path.Combine(root, "data");
        Partial = Path.Combine(Data, "partial");
        foreach (var d in new[] { Received, Data, Partial }) Directory.CreateDirectory(d);
        foreach (var old in Directory.GetFiles(Partial)) File.Delete(old); // our own half uploads
        Ledger = new Ledger(Data, Received);
        Trust = new TrustStore(Data);
    }

    public void Start()
    {
        cert = LoadCert();
        fingerprint = Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();
        LoadRelaySecret();
        var listener = new TcpListener(IPAddress.Any, Port);
        listener.Start();
        new Thread(() =>
        {
            while (true)
            {
                var client = listener.AcceptTcpClient();
                Task.Factory.StartNew(() => Serve(client), TaskCreationOptions.LongRunning);
            }
        }) { IsBackground = true }.Start();
        sweeper = new Timer(_ => { try { Ledger.Sweep(); } catch (IOException) { } }, null, 30000, 30000);
    }

    void LoadRelaySecret()
    {
        var file = Path.Combine(Data, "relay.dat");
        if (File.Exists(file))
        {
            try
            {
#if WINDOWS
                var raw = ProtectedData.Unprotect(File.ReadAllBytes(file), Encoding.UTF8.GetBytes("QRDrop.Relay.v1"), DataProtectionScope.CurrentUser);
#else
                var raw = File.ReadAllBytes(file);
#endif
                if (raw.Length >= 16)
                {
                    RelaySecret = Convert.ToBase64String(raw).Replace('+', '-').Replace('/', '_').TrimEnd('=');
                    return;
                }
            }
            catch { }
        }
        RotateRelay();
    }

    public void RotateRelay()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        RelaySecret = Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        try
        {
            var file = Path.Combine(Data, "relay.dat");
#if WINDOWS
            var prot = ProtectedData.Protect(bytes, Encoding.UTF8.GetBytes("QRDrop.Relay.v1"), DataProtectionScope.CurrentUser);
            File.WriteAllBytes(file, prot);
#else
            File.WriteAllBytes(file, bytes);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
#endif
        }
        catch { }
    }

    X509Certificate2 LoadCert()
    {
        var file = Path.Combine(Data, "cert.pfx");
        if (!File.Exists(file))
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=QR Drop", key, HashAlgorithmName.SHA256);
            using var made = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(10));
            File.WriteAllBytes(file, made.Export(X509ContentType.Pfx));
        }
        return new X509Certificate2(File.ReadAllBytes(file), (string)null, X509KeyStorageFlags.UserKeySet);
    }

    public static List<string> LocalIps() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."))
            .Select(a => a.ToString()).Distinct().ToList();

    public const string WebBase = "https://sambhav2405.github.io/qr-drop/";

    public string QrText()
    {
        var ips = LocalIps();
        if (UsbBridge.Connected && !ips.Contains("127.0.0.1")) ips.Add("127.0.0.1");
        return $"{WebBase}#h={string.Join(",", ips)}&p={Port}&t={Session.Get()}&f={fingerprint}&r={RelaySecret}&n={Uri.EscapeDataString(Environment.MachineName)}";
    }

    public string WebShareUrl() =>
        $"{WebBase}#f={fingerprint}&r={RelaySecret}&n={Uri.EscapeDataString(Environment.MachineName)}";

    public static List<string> SafeRelParts(string rel, string fallbackName)
    {
        var raw = string.IsNullOrWhiteSpace(rel) ? Array.Empty<string>() : rel.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var parts = raw.Where(p => p is not "." and not "..").Take(12).Select(SafeName).ToList();
        if (parts.Count == 0) parts.Add(SafeName(fallbackName));
        return parts;
    }

    public static string SafeName(string name)
    {
        name = (name ?? "").Replace('\\', '/').Split('/').Last();
        name = Regex.Replace(name, "[<>:\"|?*\\x00-\\x1f\\x7f\\u200e\\u200f\\u202a-\\u202e\\u2066-\\u2069]", "_");
        name = name.Trim().TrimEnd('.', ' ').TrimStart('.');
        if (name.Length == 0) name = "file";
        var ext = Path.GetExtension(name);
        if (ext.Length > 20) ext = ext[..20];
        var stem = Path.GetFileNameWithoutExtension(name);
        if (Regex.IsMatch(stem.Split('.')[0].Trim(), "^(CON|PRN|AUX|NUL|COM\\d|LPT\\d)$", RegexOptions.IgnoreCase)) stem = "_" + stem;
        if (stem.Length > 150 - ext.Length) stem = stem[..(150 - ext.Length)];
        return stem + ext;
    }

    // ---------- HTTP over TLS ----------

    static string ReadLine(Stream s)
    {
        var bytes = new List<byte>(128);
        int b;
        while ((b = s.ReadByte()) != '\n')
        {
            if (b < 0 || bytes.Count > 8192) throw new IOException("bad line");
            if (b != '\r') bytes.Add((byte)b);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    static void CopyExact(Stream from, Stream to, long count, byte[] buffer, Action<int> step)
    {
        while (count > 0)
        {
            int n = from.Read(buffer, 0, (int)Math.Min(count, buffer.Length));
            if (n <= 0) throw new IOException("cut");
            to.Write(buffer, 0, n);
            count -= n;
            step(n);
        }
    }

    // Body with Content-Length or chunked. A cut connection always throws.
    static void CopyBody(Stream s, Dictionary<string, string> head, Stream to, Action<int> step)
    {
        var buffer = new byte[1 << 17];
        if (head.GetValueOrDefault("transfer-encoding")?.ToLowerInvariant() == "chunked")
        {
            while (true)
            {
                long size = Convert.ToInt64(ReadLine(s).Split(';')[0].Trim(), 16);
                if (size < 0) throw new IOException("bad chunk");
                if (size == 0) { while (ReadLine(s).Length > 0) { } return; }
                CopyExact(s, to, size, buffer, step);
                ReadLine(s);
            }
        }
        if (!long.TryParse(head.GetValueOrDefault("content-length"), out var length) || length < 0) throw new IOException("no length");
        CopyExact(s, to, length, buffer, step);
    }

    static void Reply(Stream s, int code, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} X\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        s.Write(head);
        s.Write(body);
        s.Flush();
    }

    void Serve(TcpClient client)
    {
        client.ReceiveTimeout = client.SendTimeout = 60000;
        ServeStream(client.GetStream(), client);
    }

    /// One conversation with a phone over any byte pipe (a TCP socket, or a Bluetooth link): TLS with our certificate on top.
    public void ServeStream(Stream raw, IDisposable owner)
    {
        try
        {
            using (owner)
            {
                using var tls = new SslStream(raw);
                tls.AuthenticateAsServer(cert, false, false);
                using var input = new BufferedStream(tls, 1 << 16);
                var request = ReadLine(input).Split(' ');
                var head = new Dictionary<string, string>();
                for (var line = ReadLine(input); line.Length > 0; line = ReadLine(input))
                {
                    int i = line.IndexOf(':');
                    if (i > 0) head[line[..i].ToLowerInvariant()] = line[(i + 1)..].Trim();
                    if (head.Count > 60) return;
                }
                if (request.Length < 2) return;
                var parts = request[1].Split('?', 2);
                if (request[0] == "POST" && parts[0] == "/challenge") { Challenge(input, tls, head); return; }
                if (request[0] == "POST" && parts[0] == "/reconnect") { Reconnect(input, tls, head); return; }

                if (!Session.Check(head.GetValueOrDefault("x-token"))) { Reply(tls, 401, "{\"error\":\"session\"}"); return; }

                var query = (parts.Length > 1 ? parts[1] : "").Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                    .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1].Replace('+', ' ')));
                long.TryParse(query.GetValueOrDefault("ttl"), out var ttl);
                ttl = Math.Clamp(ttl, 0, 366L * 24 * 3600);

                Touch(query);
                if (request[0] == "GET" && parts[0] == "/inbox") Inbox(tls, query.GetValueOrDefault("after"), query.GetValueOrDefault("d"));
                else if (request[0] == "GET" && parts[0] == "/file") SendFile(tls, query.GetValueOrDefault("id"), query.GetValueOrDefault("d"));
                else if (request[0] == "GET" && parts[0] == "/hello") { PhoneSeen = DateTime.UtcNow; Connected?.Invoke(); Reply(tls, 200, "{\"ok\":true}"); }
                else if (request[0] == "POST" && parts[0] == "/pair") Pair(input, tls, head);
                else if (request[0] == "POST" && parts[0] == "/text") Text(input, tls, head, ttl);
                else if (request[0] == "POST" && parts[0] == "/upload") Upload(input, tls, head, query.GetValueOrDefault("name"), query.GetValueOrDefault("rel"), ttl, query.GetValueOrDefault("loc"));
                else Reply(tls, 404, "{\"error\":\"path\"}");
            }
        }
        catch (Exception e) when (e is IOException or SocketException or System.Security.Authentication.AuthenticationException
            or FormatException or OverflowException or UnauthorizedAccessException) { }
    }

    void Inbox(Stream output, string after, string device)
    {
        long.TryParse(after, out var id);
        PhoneSeen = DateTime.UtcNow;
        var waiting = Outbox.After(id, string.IsNullOrEmpty(device) ? null : device);
        Reply(output, 200, JsonSerializer.Serialize(waiting.Select(i => new { id = i.Id, kind = i.Kind, name = i.Name, size = i.Size, text = i.Text })));
        foreach (var item in waiting.Where(i => i.Kind == "text" && (!i.Delivered || (device != null && !i.DeliveredTo.Contains(device))))) Outbox.Delivered(item, string.IsNullOrEmpty(device) ? null : device);
    }

    // Only files the person picked on this laptop can be asked for, by number; the phone never names a path.
    void SendFile(Stream output, string rawId, string device)
    {
        long.TryParse(rawId, out var id);
        var item = Outbox.File(id, string.IsNullOrEmpty(device) ? null : device);
        if (item == null || !File.Exists(item.FilePath)) { Reply(output, 404, "{\"error\":\"gone\"}"); return; }
        using var file = new FileStream(item.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = file.Length;
        output.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 200 X\r\nContent-Type: application/octet-stream\r\nContent-Length: {length}\r\nConnection: close\r\n\r\n"));
        CopyExact(file, output, length, new byte[1 << 17], _ => { Session.Touch(); PhoneSeen = DateTime.UtcNow; });
        output.Flush();
        Outbox.Delivered(item, string.IsNullOrEmpty(device) ? null : device);
    }

    static JsonDocument ReadJson(Stream input, Dictionary<string, string> head, int maxBytes = 8192)
    {
        var body = new MemoryStream();
        CopyBody(input, head, body, _ => { if (body.Length > maxBytes) throw new IOException("body too big"); });
        return JsonDocument.Parse(body.ToArray());
    }

    static string JsonStr(JsonElement root, string prop) =>
        root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : "";

    void Pair(Stream input, Stream output, Dictionary<string, string> head)
    {
        try
        {
            using var doc = ReadJson(input, head);
            var id = JsonStr(doc.RootElement, "id");
            var name = JsonStr(doc.RootElement, "name");
            var keyB64 = JsonStr(doc.RootElement, "key").Replace('-', '+').Replace('_', '/');
            while (keyB64.Length % 4 != 0) keyB64 += '=';
            var rawKey = Convert.FromBase64String(keyB64);
            if (id.Length < 8 || id.Length > 64 || rawKey.Length != 32) { Reply(output, 400, "{\"error\":\"bad pair\"}"); return; }
            if (ApprovePair != null && !ApprovePair(id, name)) { Reply(output, 403, "{\"error\":\"declined\"}"); return; }
            Trust.AddOrUpdate(id, name, rawKey);
            Reply(output, 200, "{\"ok\":true}");
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException)
        {
            Reply(output, 400, "{\"error\":\"bad pair\"}");
        }
    }

    void Challenge(Stream input, Stream output, Dictionary<string, string> head)
    {
        try
        {
            using var doc = ReadJson(input, head);
            var id = JsonStr(doc.RootElement, "id");
            var nonce = Trust.IssueChallenge(id);
            if (nonce == null) { Reply(output, 403, "{\"error\":\"untrusted\"}"); return; }
            Reply(output, 200, JsonSerializer.Serialize(new { nonce }));
        }
        catch (JsonException) { Reply(output, 400, "{\"error\":\"bad\"}"); }
    }

    void Reconnect(Stream input, Stream output, Dictionary<string, string> head)
    {
        try
        {
            using var doc = ReadJson(input, head);
            var id = JsonStr(doc.RootElement, "id");
            var nonce = JsonStr(doc.RootElement, "nonce");
            var sig = JsonStr(doc.RootElement, "sig");
            var dev = Trust.VerifyAndConsume(id, nonce, sig, fingerprint);
            if (dev == null) { Reply(output, 403, "{\"error\":\"untrusted\"}"); return; }
            var token = Session.Get();
            PhoneSeen = DateTime.UtcNow;
            Connected?.Invoke();
            var ips = LocalIps();
            if (UsbBridge.Connected && !ips.Contains("127.0.0.1")) ips.Add("127.0.0.1");
            Reply(output, 200, JsonSerializer.Serialize(new { token, name = Environment.MachineName, hosts = ips, port = Port, relay = RelaySecret }));
        }
        catch (JsonException) { Reply(output, 400, "{\"error\":\"bad\"}"); }
    }

    void Text(Stream input, Stream output, Dictionary<string, string> head, long ttl)
    {
        var body = new MemoryStream();
        CopyBody(input, head, body, _ => { if (body.Length > 1 << 20) throw new IOException("text too big"); });
        var text = Encoding.UTF8.GetString(body.ToArray());
        if (string.IsNullOrWhiteSpace(text)) { Reply(output, 400, "{\"error\":\"empty\"}"); return; }
        bool link = Regex.IsMatch(text.Trim(), "^https?://\\S+$", RegexOptions.IgnoreCase);
        var item = Ledger.Add(new Item { Kind = link ? "link" : "text", Text = link ? text.Trim() : text }, ttl);
        Arrived?.Invoke(item);
        Reply(output, 200, "{\"ok\":true}");
    }

    void Upload(Stream input, Stream output, Dictionary<string, string> head, string rawName, string rawRel, long ttl, string locationBatch)
    {
        var relParts = SafeRelParts(rawRel, rawName);
        var name = relParts[^1];
        long total = long.TryParse(head.GetValueOrDefault("content-length"), out var t) ? t : -1;
        if (total > new DriveInfo(Path.GetPathRoot(Received)).AvailableFreeSpace - (200L << 20)) { Reply(output, 507, "{\"error\":\"disk full\"}"); return; }
        var id = Guid.NewGuid().ToString("N");
        var part = Path.Combine(Partial, id);
        var progress = Active[id] = new Progress { Name = string.Join("/", relParts), Total = total };
        try
        {
            using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 17))
                CopyBody(input, head, file, n => { progress.Done += n; Session.Touch(); });
            var item = CommitReceivedFile(part, relParts, ttl, locationBatch);
            Arrived?.Invoke(item);
            Reply(output, 200, "{\"ok\":true}");
        }
        finally
        {
            Active.TryRemove(id, out _);
            if (File.Exists(part)) File.Delete(part);
        }
    }

    public Item CommitReceivedFile(string partFile, List<string> relParts, long ttl = 0, string locationBatch = null)
    {
        var name = relParts[^1];
        string final;
        string displayRel;
        lock (nameGate)
        {
            if (relParts.Count > 1)
            {
                var bKey = $"{locationBatch ?? ""}:{relParts[0]}";
                if (!batchFolders.TryGetValue(bKey, out var rootFolder))
                {
                    rootFolder = relParts[0];
                    for (int n = 1; Directory.Exists(Path.Combine(Received, rootFolder)) || File.Exists(Path.Combine(Received, rootFolder)); n++)
                        rootFolder = $"{relParts[0]} ({n})";
                    if (batchFolders.Count > 200) batchFolders.Clear();
                    batchFolders[bKey] = rootFolder;
                }
                relParts[0] = rootFolder;
                var dir = Path.Combine(new[] { Received }.Concat(relParts.Take(relParts.Count - 1)).ToArray());
                Directory.CreateDirectory(dir);
                final = Path.Combine(dir, name);
                for (int n = 1; File.Exists(final) || Directory.Exists(final); n++)
                    final = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
                displayRel = Path.GetRelativePath(Received, final).Replace('\\', '/');
            }
            else
            {
                final = Path.Combine(Received, name);
                for (int n = 1; File.Exists(final) || Directory.Exists(final); n++)
                    final = Path.Combine(Received, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
                displayRel = Path.GetFileName(final);
            }
            File.Move(partFile, final);
        }
        // mark as downloaded, so Windows warns before running it
        if (OperatingSystem.IsWindows())
            try { File.WriteAllText(final + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); } catch (IOException) { }
        var item = Ledger.AddFile(final, ttl, displayRel);
        if (!string.IsNullOrEmpty(locationBatch))
            lock (nameGate) // several files sent together: copy all their locations
            {
                if (batch != locationBatch) { batch = locationBatch; batchPaths.Clear(); }
                batchPaths.Add(final);
                item.Location = string.Join("\r\n", batchPaths);
            }
        return item;
    }
}
