// End-to-end encrypted (AES-256-GCM) relay for transfers across different Wi-Fi networks / 5G.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace QRDrop;

public sealed class RelayBridge : IDisposable
{
    public const long MaxBytes = 12L * 1024 * 1024;
    const string BaseUrl = "https://ntfy.sh";
    readonly Core core;
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(45) };
    readonly HashSet<string> seen = new();
    string lastId = "all";
    CancellationTokenSource cts;
    bool enabled;

    public event Action<Item> Arrived;
    public event Action<string> StatusChanged;

    public RelayBridge(Core core) { this.core = core; }

    public void SetEnabled(bool on, Func<bool> isWindowVisible)
    {
        if (enabled == on) return;
        enabled = on;
        cts?.Cancel();
        cts?.Dispose();
        cts = null;
        if (!on) return;

        cts = new CancellationTokenSource();
        var token = cts.Token;
        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try { await ListenAsync(token); }
                catch (OperationCanceledException) { break; }
                catch { }
                int waitMs = 5000; // the open connection ended: open it again
                try { await Task.Delay(waitMs, token); }
                catch (OperationCanceledException) { break; }
            }
        });
    }

    static (string Up, string Down, byte[] Key) Derive(string fp, string secret)
    {
        var up = "qd1_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"up|{fp}|{secret}"))).ToLowerInvariant()[..32];
        var down = "qd1_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"down|{fp}|{secret}"))).ToLowerInvariant()[..32];
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"key|{fp}|{secret}"));
        return (up, down, key);
    }

    public static byte[] EncryptFrame(byte[] key, string kind, string name, byte[] payload, long ttl = 0)
    {
        var meta = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { kind, name = name ?? "", ttl, id = Guid.NewGuid().ToString("N") }));
        var plain = new byte[4 + meta.Length + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(plain.AsSpan(0, 4), meta.Length);
        Buffer.BlockCopy(meta, 0, plain, 4, meta.Length);
        Buffer.BlockCopy(payload, 0, plain, 4 + meta.Length, payload.Length);

        var iv = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(iv, plain, cipher, tag);

        var outBuf = new byte[1 + 12 + cipher.Length + 16];
        outBuf[0] = 1;
        Buffer.BlockCopy(iv, 0, outBuf, 1, 12);
        Buffer.BlockCopy(cipher, 0, outBuf, 13, cipher.Length);
        Buffer.BlockCopy(tag, 0, outBuf, 13 + cipher.Length, 16);
        return outBuf;
    }

    public static (string Kind, string Name, long Ttl, string MsgId, byte[] Payload)? DecryptFrame(byte[] key, byte[] frame)
    {
        if (frame == null || frame.Length < 1 + 12 + 16 + 4 || frame[0] != 1) return null;
        var iv = frame.AsSpan(1, 12);
        int cipherLen = frame.Length - 1 - 12 - 16;
        var cipher = frame.AsSpan(13, cipherLen);
        var tag = frame.AsSpan(13 + cipherLen, 16);
        var plain = new byte[cipherLen];
        using var gcm = new AesGcm(key, 16);
        try { gcm.Decrypt(iv, cipher, tag, plain); }
        catch (CryptographicException) { return null; }

        if (plain.Length < 4) return null;
        int metaLen = BinaryPrimitives.ReadInt32BigEndian(plain.AsSpan(0, 4));
        if (metaLen <= 0 || 4 + metaLen > plain.Length) return null;
        using var doc = JsonDocument.Parse(plain.AsMemory(4, metaLen));
        var r = doc.RootElement;
        var kind = r.TryGetProperty("kind", out var k) ? k.GetString() : "file";
        var name = r.TryGetProperty("name", out var n) ? n.GetString() : "file";
        var ttl = r.TryGetProperty("ttl", out var tt) ? tt.GetInt64() : 0L;
        var id = r.TryGetProperty("id", out var ii) ? ii.GetString() : "";
        var payload = plain.AsSpan(4 + metaLen).ToArray();
        return (kind, name, ttl, id, payload);
    }

    async Task ListenAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(core.Fingerprint) || string.IsNullOrEmpty(core.RelaySecret)) return;
        var (up, _, key) = Derive(core.Fingerprint, core.RelaySecret);
        var url = $"{BaseUrl}/{up}/json?since={Uri.EscapeDataString(lastId)}";
        using var open = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var res = await open.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode) return;
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(ct));
        while (!ct.IsCancellationRequested)
        {
            // the server says "keepalive" about every 45 s; silence for much longer means the connection is dead
            var line = await reader.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(100), ct);
            if (line == null) return;
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (!string.IsNullOrEmpty(id)) lastId = id;
            if (!root.TryGetProperty("event", out var ev) || ev.GetString() != "message") continue;
            if (!root.TryGetProperty("attachment", out var att) || !att.TryGetProperty("url", out var attUrl)) continue;
            var msgUrl = attUrl.GetString();
            if (string.IsNullOrEmpty(msgUrl) || !msgUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
            var blob = await http.GetByteArrayAsync(msgUrl, ct);
            var decoded = DecryptFrame(key, blob);
            if (decoded == null) continue;
            var (kind, name, ttl, msgId, payload) = decoded.Value;
            if (!string.IsNullOrEmpty(msgId) && !seen.Add(msgId)) continue;
            if (seen.Count > 500) seen.Clear();

            if (kind == "text")
            {
                var text = Encoding.UTF8.GetString(payload);
                if (string.IsNullOrWhiteSpace(text)) continue;
                bool link = System.Text.RegularExpressions.Regex.IsMatch(text.Trim(), "^https?://\\S+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var item = core.Ledger.Add(new Item { Kind = link ? "link" : "text", Text = link ? text.Trim() : text }, ttl);
                Arrived?.Invoke(item);
            }
            else
            {
                var relParts = Core.SafeRelParts(name, name);
                var part = Path.Combine(core.Partial, "relay-" + Guid.NewGuid().ToString("N"));
                await File.WriteAllBytesAsync(part, payload, ct);
                var item = core.CommitReceivedFile(part, relParts, ttl);
                Arrived?.Invoke(item);
            }
        }
    }

    public async Task<bool> SendTextAsync(string text)
    {
        if (!enabled || string.IsNullOrWhiteSpace(text) || string.IsNullOrEmpty(core.Fingerprint) || string.IsNullOrEmpty(core.RelaySecret)) return false;
        var payload = Encoding.UTF8.GetBytes(text);
        if (payload.Length > MaxBytes) return false;
        var (_, down, key) = Derive(core.Fingerprint, core.RelaySecret);
        var frame = EncryptFrame(key, "text", "", payload, 0);
        using var content = new ByteArrayContent(frame);
        using var res = await http.PutAsync($"{BaseUrl}/{down}?filename=d.bin", content);
        if (res.IsSuccessStatusCode) StatusChanged?.Invoke("✔ Sent via encrypted cloud relay");
        return res.IsSuccessStatusCode;
    }

    public async Task<bool> SendFileAsync(string path, string displayName = null)
    {
        if (!enabled || !File.Exists(path) || string.IsNullOrEmpty(core.Fingerprint) || string.IsNullOrEmpty(core.RelaySecret)) return false;
        var info = new FileInfo(path);
        if (info.Length > MaxBytes) { StatusChanged?.Invoke($"File > 12 MB requires same Wi-Fi or USB cable"); return false; }
        var (_, down, key) = Derive(core.Fingerprint, core.RelaySecret);
        var payload = await File.ReadAllBytesAsync(path);
        var frame = EncryptFrame(key, "file", displayName ?? info.Name, payload, 0);
        using var content = new ByteArrayContent(frame);
        using var res = await http.PutAsync($"{BaseUrl}/{down}?filename=d.bin", content);
        if (res.IsSuccessStatusCode) StatusChanged?.Invoke($"✔ {info.Name} sent via encrypted relay");
        return res.IsSuccessStatusCode;
    }

    public void Dispose()
    {
        cts?.Cancel();
        cts?.Dispose();
        http.Dispose();
    }
}
