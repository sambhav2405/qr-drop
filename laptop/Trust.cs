// Trusted devices for safe quick reconnect: Windows DPAPI storage + single-use HMAC challenge.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QRDrop;

public class TrustedEntry
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string KeyProtected { get; set; } // DPAPI CurrentUser encrypted 32-byte pairing key
    public DateTime AddedUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
}

public class TrustedData
{
    public bool Enabled { get; set; } = true;
    public List<TrustedEntry> Devices { get; set; } = new();
}

public class TrustStore
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("QRDrop.TrustedDevice.v1");
    readonly string path;
    readonly object gate = new();
    TrustedData data = new();
    readonly Dictionary<string, (string DeviceId, DateTime ExpiresUtc)> challenges = new();
    readonly Dictionary<string, (int Failures, DateTime WindowStart)> rateLimits = new();

    public event Action Changed;

    public TrustStore(string dataDir)
    {
        path = Path.Combine(dataDir, "trusted.json");
        if (!File.Exists(path)) return;
        try { data = JsonSerializer.Deserialize<TrustedData>(File.ReadAllText(path)) ?? new(); }
        catch (JsonException) { File.Copy(path, path + ".bad", true); }
    }

    public bool Enabled { get { lock (gate) return data.Enabled; } }

    public void SetEnabled(bool on)
    {
        lock (gate)
        {
            data.Enabled = on;
            if (!on) challenges.Clear();
            Save();
        }
        Changed?.Invoke();
    }

    public List<TrustedEntry> Snapshot()
    {
        lock (gate) return data.Devices.Select(d => new TrustedEntry
        {
            Id = d.Id, Name = d.Name, AddedUtc = d.AddedUtc, LastSeenUtc = d.LastSeenUtc
        }).OrderByDescending(d => d.LastSeenUtc).ToList();
    }

    public bool Has(string id)
    {
        lock (gate) return data.Enabled && !string.IsNullOrEmpty(id) && data.Devices.Any(d => d.Id == id);
    }

    public void AddOrUpdate(string id, string name, byte[] rawKey)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length < 8 || id.Length > 64 || rawKey == null || rawKey.Length != 32)
            throw new ArgumentException("invalid pair credentials");
        var cleanName = string.IsNullOrWhiteSpace(name) ? "Phone" : name.Trim();
        if (cleanName.Length > 60) cleanName = cleanName[..60];
        var protectedKey = Convert.ToBase64String(ProtectedData.Protect(rawKey, Entropy, DataProtectionScope.CurrentUser));
        var now = DateTime.UtcNow;
        lock (gate)
        {
            data.Devices.RemoveAll(d => d.Id == id);
            data.Devices.Add(new TrustedEntry
            {
                Id = id, Name = cleanName, KeyProtected = protectedKey, AddedUtc = now, LastSeenUtc = now
            });
            Save();
        }
        Changed?.Invoke();
    }

    public void Revoke(string id)
    {
        lock (gate)
        {
            if (data.Devices.RemoveAll(d => d.Id == id) > 0) Save();
            foreach (var k in challenges.Where(c => c.Value.DeviceId == id).Select(c => c.Key).ToList())
                challenges.Remove(k);
        }
        Changed?.Invoke();
    }

    public string IssueChallenge(string id)
    {
        var now = DateTime.UtcNow;
        lock (gate)
        {
            if (!data.Enabled || string.IsNullOrWhiteSpace(id)) return null;
            if (!data.Devices.Any(d => d.Id == id)) return null;
            if (IsRateLimited(id, now)) return null;
            foreach (var expired in challenges.Where(c => c.Value.ExpiresUtc < now).Select(c => c.Key).ToList())
                challenges.Remove(expired);
            if (challenges.Count >= 24)
            {
                var oldest = challenges.OrderBy(c => c.Value.ExpiresUtc).First().Key;
                challenges.Remove(oldest);
            }
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            challenges[nonce] = (id, now.AddSeconds(30));
            return nonce;
        }
    }

    public TrustedEntry VerifyAndConsume(string id, string nonce, string sigHex, string fingerprint)
    {
        var now = DateTime.UtcNow;
        lock (gate)
        {
            if (!data.Enabled || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(nonce) || string.IsNullOrWhiteSpace(sigHex))
                return null;
            if (IsRateLimited(id, now)) return null;
            if (!challenges.Remove(nonce, out var entry) || entry.DeviceId != id || entry.ExpiresUtc < now)
            {
                RecordFailure(id, now);
                return null;
            }
            var device = data.Devices.FirstOrDefault(d => d.Id == id);
            if (device == null) return null;
            byte[] keyBytes;
            try { keyBytes = ProtectedData.Unprotect(Convert.FromBase64String(device.KeyProtected), Entropy, DataProtectionScope.CurrentUser); }
            catch (CryptographicException) { return null; }

            byte[] given;
            try { given = Convert.FromHexString(sigHex.Trim()); }
            catch (FormatException) { RecordFailure(id, now); return null; }

            var payload = Encoding.UTF8.GetBytes($"{nonce}|{id}|{fingerprint}");
            var expected = HMACSHA256.HashData(keyBytes, payload);
            bool ok = given.Length == expected.Length && CryptographicOperations.FixedTimeEquals(expected, given);
            if (!ok)
            {
                RecordFailure(id, now);
                return null;
            }
            rateLimits.Remove(id);
            device.LastSeenUtc = now;
            Save();
            return device;
        }
    }

    bool IsRateLimited(string id, DateTime now)
    {
        if (!rateLimits.TryGetValue(id, out var rl)) return false;
        if (now - rl.WindowStart > TimeSpan.FromMinutes(1)) { rateLimits.Remove(id); return false; }
        return rl.Failures >= 5;
    }

    void RecordFailure(string id, DateTime now)
    {
        if (!rateLimits.TryGetValue(id, out var rl) || now - rl.WindowStart > TimeSpan.FromMinutes(1))
            rateLimits[id] = (1, now);
        else
            rateLimits[id] = (rl.Failures + 1, rl.WindowStart);
    }

    void Save()
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(data));
        File.Move(path + ".tmp", path, true);
    }
}
