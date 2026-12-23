// What the person on the laptop chose to send to the phone. The phone collects it while its app is open.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace QRDrop;

public class OutItem
{
    public long Id;
    public string Kind, Name, Text, FilePath;   // kind: file or text
    public long Size;
    public bool Delivered;
    public bool AutoClip;
    public bool NetOk;                           // the person agreed to send this one over the internet
    public string Target;                       // null = every phone; otherwise one phone's id
    public string Exclude;                      // sender phone id when forwarded phone->phone (prevents echo)
    public HashSet<string> DeliveredTo = new();  // phones that already took it
}

public class Outbox
{
    static readonly TimeSpan Keep = TimeSpan.FromHours(1);
    readonly object gate = new();
    readonly List<OutItem> items = new();
    long last;
    public int Version { get; private set; }
    /// Who new items are for: null = every connected phone, otherwise one phone's id (set by the "Send to" chooser).
    public volatile string Target;

    void Add(OutItem item)
    {
        lock (gate)
        {
            // ids are times, so they keep rising after a restart
            item.Id = last = Math.Max(last + 1, DateTime.UtcNow.Ticks);
            item.Target = Target;
            items.Add(item);
            Version++;
        }
    }

    public void AddText(string text)
    {
        if (!string.IsNullOrWhiteSpace(text) && text.Length <= 500_000) Add(new OutItem { Kind = "text", Text = text });
    }

    /// Auto-synced clipboard replaces any older unsent auto-clip item so the queue never piles up.
    public void AddAutoText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 500_000) return;
        lock (gate)
        {
            items.RemoveAll(i => i.AutoClip && !i.Delivered);
            var item = new OutItem { Kind = "text", Text = text, AutoClip = true };
            item.Id = last = Math.Max(last + 1, DateTime.UtcNow.Ticks);
            items.Add(item);
            Version++;
        }
    }

    public void AddFile(string path, string displayName = null)
    {
        var info = new FileInfo(path);
        if (info.Exists) Add(new OutItem { Kind = "file", Name = (displayName ?? info.Name).Replace('\\', '/'), FilePath = info.FullName, Size = info.Length });
    }

    public void AddTextFor(string text, string targetId, string excludeId)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 500_000) return;
        lock (gate)
        {
            var item = new OutItem { Kind = "text", Text = text, Target = targetId == "all" ? null : targetId, Exclude = excludeId };
            item.Id = last = Math.Max(last + 1, DateTime.UtcNow.Ticks);
            items.Add(item);
            Version++;
        }
    }

    public void AddFileFor(string path, string displayName, string targetId, string excludeId)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return;
        lock (gate)
        {
            var item = new OutItem { Kind = "file", Name = (displayName ?? info.Name).Replace('\\', '/'), FilePath = info.FullName, Size = info.Length, Target = targetId == "all" ? null : targetId, Exclude = excludeId };
            item.Id = last = Math.Max(last + 1, DateTime.UtcNow.Ticks);
            items.Add(item);
            Version++;
        }
    }

    public int AddFolder(string dirPath)
    {
        var dir = new DirectoryInfo(dirPath);
        if (!dir.Exists) return 0;
        var rootName = dir.Name;
        int count = 0;
        var stack = new Stack<DirectoryInfo>();
        stack.Push(dir);
        while (stack.Count > 0 && count < 2000)
        {
            var cur = stack.Pop();
            try
            {
                foreach (var sub in cur.EnumerateDirectories())
                    if ((sub.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push(sub);
                foreach (var file in cur.EnumerateFiles())
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var rel = Path.GetRelativePath(dir.FullName, file.FullName).Replace('\\', '/');
                    AddFile(file.FullName, $"{rootName}/{rel}");
                    count++;
                    if (count >= 2000) break;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return count;
    }

    List<OutItem> Live()
    {
        var oldest = DateTime.UtcNow.Ticks - Keep.Ticks;
        if (items.RemoveAll(i => i.Id < oldest) > 0) Version++;
        return items;
    }

    public List<OutItem> Snapshot() { lock (gate) return Live().AsEnumerable().Reverse().ToList(); }
    public List<OutItem> After(long id, string device = null) { lock (gate) return Live().Where(i => i.Id > id && (device == null || i.Exclude != device) && (i.Target == null || device == null || i.Target == device)).ToList(); }
    public OutItem File(long id, string device = null) { lock (gate) return Live().FirstOrDefault(i => i.Id == id && i.Kind == "file" && (device == null || i.Exclude != device) && (i.Target == null || device == null || i.Target == device)); }
    /// The person said yes to the internet for everything waiting right now.
    public void AllowNet() { lock (gate) { foreach (var i in Live()) i.NetOk = true; Version++; } }
    public void Delivered(OutItem item, string device = null) { lock (gate) { item.Delivered = true; if (device != null) item.DeliveredTo.Add(device); Version++; } }
    public void Remove(long id) { lock (gate) { items.RemoveAll(i => i.Id == id); Version++; } }
    public void Clear() { lock (gate) { items.Clear(); Version++; } }
}
