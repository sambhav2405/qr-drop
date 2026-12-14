// Connect to another laptop from its QR picture: decode QR, verify pinned TLS, send & receive both ways.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZXing;

namespace QRDrop;

public record PeerTarget(List<string> Hosts, int Port, string Token, string Fingerprint, string Name)
{
    static readonly Regex Private4 = new(
        @"^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|100\.(6[4-9]|[7-9]\d|1[01]\d|12[0-7])\.|127\.)[0-9.]+$",
        RegexOptions.Compiled);
    static readonly Regex Hex64 = new("^[0-9a-f]{64}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static PeerTarget Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            var u = new Uri(text.Trim());
            bool okScheme = string.Equals(u.Scheme, "qrdrop", StringComparison.OrdinalIgnoreCase)
                || string.Equals(u.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                || string.Equals(u.Scheme, "http", StringComparison.OrdinalIgnoreCase);
            if (!okScheme) return null;
            var rawParams = !string.IsNullOrEmpty(u.Fragment) ? u.Fragment.TrimStart('#') : u.Query.TrimStart('?');
            var query = rawParams.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
            var hosts = (query.GetValueOrDefault("h") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(h => h.Trim()).Where(h => Private4.IsMatch(h)).ToList();
            if (!int.TryParse(query.GetValueOrDefault("p"), out int port) || port < 1 || port > 65535) return null;
            var token = query.GetValueOrDefault("t") ?? "";
            var fp = (query.GetValueOrDefault("f") ?? "").ToLowerInvariant();
            if (hosts.Count == 0 || string.IsNullOrEmpty(token) || !Hex64.IsMatch(fp)) return null;
            var name = query.GetValueOrDefault("n");
            return new PeerTarget(hosts, port, token, fp, string.IsNullOrWhiteSpace(name) ? "Other laptop" : name);
        }
        catch { return null; }
    }
}

public static class QrDecoder
{
    public static string DecodeFile(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(Path.GetFullPath(path));
            bmp.EndInit();
            bmp.Freeze();
            return DecodeBitmap(bmp);
        }
        catch { return null; }
    }

    public static string DecodeBitmap(BitmapSource source)
    {
        if (source == null) return null;
        try
        {
            var img = source;
            double maxDim = Math.Max(img.PixelWidth, img.PixelHeight);
            if (maxDim > 1800)
            {
                double scale = 1800.0 / maxDim;
                img = new TransformedBitmap(img, new ScaleTransform(scale, scale));
            }
            var bgra = new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
            var pixels = new byte[stride * h];
            bgra.CopyPixels(pixels, stride, 0);
            var lum = new RGBLuminanceSource(pixels, w, h, RGBLuminanceSource.BitmapFormat.BGRA32);
            var reader = new BarcodeReaderGeneric
            {
                Options = new ZXing.Common.DecodingOptions
                {
                    PossibleFormats = new List<BarcodeFormat> { BarcodeFormat.QR_CODE },
                    TryHarder = true,
                    TryInverted = true
                }
            };
            return reader.Decode(lum)?.Text;
        }
        catch { return null; }
    }
}

public sealed class PeerClient : IDisposable
{
    public PeerTarget Target { get; }
    readonly Core core;
    readonly HttpClient http;
    readonly CancellationTokenSource cts = new();
    string host;
    long lastIn;

    public event Action<string> StatusChanged;
    public event Action<Item> Arrived;
    public event Action<string> Disconnected;

    public PeerClient(PeerTarget target, Core core)
    {
        Target = target;
        this.core = core;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert != null && Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()))
                        .Equals(target.Fingerprint, StringComparison.OrdinalIgnoreCase)
            }
        };
        http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.Add("X-Token", target.Token);
    }

    public async Task ConnectAsync()
    {
        Exception last = new IOException("No address answered");
        foreach (var h in Target.Hosts)
        {
            try
            {
                using var res = await http.GetAsync($"https://{h}:{Target.Port}/hello", cts.Token);
                if ((int)res.StatusCode == 401) throw new UnauthorizedAccessException("Code expired on the other laptop");
                res.EnsureSuccessStatusCode();
                host = h;
                StartPolling();
                return;
            }
            catch (UnauthorizedAccessException) { throw; }
            catch (Exception e) { last = e; }
        }
        throw last;
    }

    void StartPolling()
    {
        Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await CollectOnce();
                    await Task.Delay(1500, cts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch (UnauthorizedAccessException)
                {
                    Disconnected?.Invoke($"Code expired on {Target.Name}. Upload a new QR photo to reconnect.");
                    break;
                }
                catch
                {
                    await Task.Delay(3500, cts.Token);
                }
            }
        });
    }

    async Task CollectOnce()
    {
        using var res = await http.GetAsync($"https://{host}:{Target.Port}/inbox?after={lastIn}", cts.Token);
        if ((int)res.StatusCode == 401) throw new UnauthorizedAccessException();
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadAsStringAsync(cts.Token);
        using var doc = JsonDocument.Parse(body);
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            long id = el.GetProperty("id").GetInt64();
            var kind = el.GetProperty("kind").GetString();
            if (kind == "text")
            {
                var text = el.GetProperty("text").GetString() ?? "";
                bool isLink = Regex.IsMatch(text.Trim(), "^https?://\\S+$", RegexOptions.IgnoreCase);
                var item = core.Ledger.Add(new Item { Kind = isLink ? "link" : "text", Text = isLink ? text.Trim() : text }, 0);
                Arrived?.Invoke(item);
            }
            else if (kind == "file")
            {
                var name = el.GetProperty("name").GetString() ?? "file";
                long size = el.GetProperty("size").GetInt64();
                await DownloadFile(id, name, size);
            }
            lastIn = id;
        }
    }

    async Task DownloadFile(long id, string name, long size)
    {
        using var res = await http.GetAsync($"https://{host}:{Target.Port}/file?id={id}", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if ((int)res.StatusCode == 401) throw new UnauthorizedAccessException();
        if ((int)res.StatusCode == 404) return;
        res.EnsureSuccessStatusCode();
        var relParts = Core.SafeRelParts(name, name);
        var tempId = "peer-" + Guid.NewGuid().ToString("N");
        var part = Path.Combine(core.Partial, tempId);
        var prog = core.Active[tempId] = new Progress { Name = string.Join("/", relParts), Total = size };
        try
        {
            long done = 0;
            await using (var src = await res.Content.ReadAsStreamAsync(cts.Token))
            await using (var dst = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 17))
            {
                var buf = new byte[1 << 17];
                int n;
                while ((n = await src.ReadAsync(buf, cts.Token)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), cts.Token);
                    done += n;
                    prog.Done = done;
                }
            }
            if (size >= 0 && done != size) throw new IOException("cut");
            var item = core.CommitReceivedFile(part, relParts);
            Arrived?.Invoke(item);
        }
        finally
        {
            core.Active.TryRemove(tempId, out _);
            if (File.Exists(part)) File.Delete(part);
        }
    }

    public async Task SendTextAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || host == null) return;
        using var content = new StringContent(text, Encoding.UTF8, "text/plain");
        using var res = await http.PostAsync($"https://{host}:{Target.Port}/text", content, cts.Token);
        if ((int)res.StatusCode == 401) { Disconnected?.Invoke($"Code expired on {Target.Name}."); return; }
        res.EnsureSuccessStatusCode();
        StatusChanged?.Invoke($"✔ Sent text to {Target.Name}");
    }

    public async Task SendPathsAsync(string[] paths)
    {
        if (host == null || paths == null || paths.Length == 0) return;
        var items = new List<(string FullPath, string Name, string Rel)>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p))
            {
                if (Path.GetFullPath(p).TrimEnd('\\').Equals(Path.GetFullPath(core.Received).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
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
                        foreach (var f in cur.EnumerateFiles())
                        {
                            if ((f.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            var rel = $"{dir.Name}/{Path.GetRelativePath(dir.FullName, f.FullName).Replace('\\', '/')}";
                            items.Add((f.FullName, f.Name, rel));
                            if (items.Count >= 2000) break;
                        }
                    }
                    catch { }
                }
            }
            else if (File.Exists(p))
            {
                items.Add((p, Path.GetFileName(p), null));
            }
        }
        if (items.Count == 0) return;
        await SendItemsAsync(items);
    }

    public async Task SendItemsAsync(List<(string FullPath, string Name, string Rel)> items)
    {
        if (host == null || items == null || items.Count == 0) return;

        var batch = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        int sent = 0;
        foreach (var (full, name, rel) in items)
        {
            var tid = "up-" + Guid.NewGuid().ToString("N");
            var len = new FileInfo(full).Length;
            var prog = core.Active[tid] = new Progress { Name = "⬆ " + (rel ?? name), Total = len };
            try
            {
                var url = $"https://{host}:{Target.Port}/upload?name={Uri.EscapeDataString(name)}&loc={batch}" +
                          (rel != null ? $"&rel={Uri.EscapeDataString(rel)}" : "");
                using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var content = new StreamContent(new ProgressReadStream(fs, d => prog.Done = d), 1 << 16);
                content.Headers.ContentLength = len;
                using var res = await http.PostAsync(url, content, cts.Token);
                if ((int)res.StatusCode == 401)
                {
                    Disconnected?.Invoke($"Code expired on {Target.Name}.");
                    return;
                }
                res.EnsureSuccessStatusCode();
                sent++;
            }
            finally { core.Active.TryRemove(tid, out _); }
        }
        StatusChanged?.Invoke($"✔ Sent {sent} item(s) to {Target.Name}");
    }

    public void Dispose()
    {
        cts.Cancel();
        http.Dispose();
        cts.Dispose();
    }

    sealed class ProgressReadStream : Stream
    {
        readonly Stream inner;
        readonly Action<long> onRead;
        long total;
        public ProgressReadStream(Stream inner, Action<long> onRead) { this.inner = inner; this.onRead = onRead; }
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, count);
            if (n > 0) { total += n; onRead(total); }
            return n;
        }
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            int n = await inner.ReadAsync(buffer.AsMemory(offset, count), ct);
            if (n > 0) { total += n; onRead(total); }
            return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            int n = await inner.ReadAsync(buffer, ct);
            if (n > 0) { total += n; onRead(total); }
            return n;
        }
    }
}
