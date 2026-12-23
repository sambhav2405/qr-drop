// Internet transfer for the laptop: a hidden Edge window runs the shared link engine (p2p.html, WebRTC).
// The engine talks to this app only over 127.0.0.1 with a key made fresh on every start.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace QRDrop;

public sealed class NetLink : IDisposable
{
    public readonly string Key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    readonly Core core;
    Process edge;
    public event Action<Item> Arrived;
    public event Action<string, double> Status;

    class Incoming { public string Kind, Name, Part; public long Size; public FileStream File; }
    readonly ConcurrentDictionary<string, Incoming> incoming = new();

    public NetLink(Core core) { this.core = core; }

    public static string Page()
    {
        using var s = typeof(NetLink).Assembly.GetManifestResourceStream("p2p.html");
        return new StreamReader(s, Encoding.UTF8).ReadToEnd();
    }

    static string EdgePath() => new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
        .Select(f => Path.Combine(Environment.GetFolderPath(f), "Microsoft", "Edge", "Application", "msedge.exe"))
        .FirstOrDefault(File.Exists);

    public bool Available => EdgePath() != null;

    public void SetEnabled(bool on)
    {
        if (!on) { Stop(); return; }
        if (edge is { HasExited: false }) return;
        var exe = EdgePath();
        if (exe == null) return;
        var profile = Path.Combine(core.Data, "link-engine");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "--headless=new", "--user-data-dir=" + profile, "--no-first-run", "--disable-extensions",
                 "--disable-background-timer-throttling", "--disable-renderer-backgrounding",
                 $"http://127.0.0.1:{WebHost.WebPort}/p2p#k={Key}" })
            psi.ArgumentList.Add(a);
        try { edge = Process.Start(psi); Tie(edge); } catch { edge = null; }
    }

    // Windows ends the hidden Edge (and all its helpers) together with this app, however the app ends
    [StructLayout(LayoutKind.Sequential)] struct Basic { public long A, B; public uint Flags; public UIntPtr C, D; public uint E; public UIntPtr F; public uint G, H; }
    [StructLayout(LayoutKind.Sequential)] struct Extended { public Basic Basic; public long I1, I2, I3, I4, I5, I6; public UIntPtr P1, P2, P3, P4; }
    [DllImport("kernel32.dll")] static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int type, ref Extended info, int length);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    IntPtr job;
    void Tie(Process p)
    {
        if (job == IntPtr.Zero)
        {
            job = CreateJobObject(IntPtr.Zero, null);
            var info = new Extended { Basic = new Basic { Flags = 0x2000 /* kill on close */ } };
            SetInformationJobObject(job, 9, ref info, Marshal.SizeOf<Extended>());
        }
        AssignProcessToJobObject(job, p.Handle);
    }

    void Stop()
    {
        try { if (edge is { HasExited: false }) edge.Kill(true); } catch { }
        edge = null;
    }

    public void Report(string text, double fraction) => Status?.Invoke(text, fraction);

    public IEnumerable<object> Outbox(string peer) => core.Outbox.After(0, peer)
        .Where(i => i.NetOk && !i.DeliveredTo.Contains(peer))
        .Select(i => new { id = i.Id.ToString(), kind = i.Kind, name = i.Name ?? "", text = i.Text, size = i.Size }).ToList();

    public byte[] Read(long id, string offset, string length)
    {
        var item = core.Outbox.Snapshot().FirstOrDefault(i => i.Id == id && i.Kind == "file" && i.NetOk);
        if (item == null || !long.TryParse(offset, out var off) || !int.TryParse(length, out var len) || off < 0 || len <= 0 || len > 1 << 20) return null;
        using var f = File.OpenRead(item.FilePath);
        f.Position = off;
        var buf = new byte[len];
        int got = f.ReadAtLeast(buf, len, false);
        if (got < len) Array.Resize(ref buf, got);
        return buf;
    }

    public void Delivered(long id, string peer)
    {
        var item = core.Outbox.Snapshot().FirstOrDefault(i => i.Id == id);
        if (item != null) core.Outbox.Delivered(item, peer);
    }

    public string Start(string kind, string name, long size)
    {
        if (size < 0 || (kind == "text" && size > 1 << 20) || incoming.Count > 16) return null;
        var t = Guid.NewGuid().ToString("N");
        var part = Path.Combine(core.Partial, "net-" + t);
        incoming[t] = new Incoming { Kind = kind, Name = name, Size = size, Part = part, File = File.Create(part) };
        return t;
    }

    public bool Chunk(string t, byte[] data)
    {
        if (!incoming.TryGetValue(t, out var f) || f.File.Length + data.Length > f.Size) return false;
        f.File.Write(data);
        return true;
    }

    public void End(string t, bool ok)
    {
        if (!incoming.TryRemove(t, out var f)) return;
        bool whole = ok && f.File.Length == f.Size;
        f.File.Dispose();
        if (!whole) { File.Delete(f.Part); return; }
        if (f.Kind == "text")
        {
            var text = File.ReadAllText(f.Part, Encoding.UTF8);
            File.Delete(f.Part);
            if (string.IsNullOrWhiteSpace(text)) return;
            bool link = System.Text.RegularExpressions.Regex.IsMatch(text.Trim(), "^https?://\\S+$");
            Arrived?.Invoke(core.Ledger.Add(new Item { Kind = link ? "link" : "text", Text = link ? text.Trim() : text }, 0));
        }
        else Arrived?.Invoke(core.CommitReceivedFile(f.Part, Core.SafeRelParts(f.Name, f.Name), 0));
    }

    public void Dispose() => Stop();
}
