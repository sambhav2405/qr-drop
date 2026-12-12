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
}

public class Outbox
{
    static readonly TimeSpan Keep = TimeSpan.FromHours(1);
    readonly object gate = new();
    readonly List<OutItem> items = new();
    long last;
    public int Version { get; private set; }

    void Add(OutItem item)
    {
        lock (gate)
        {
            // ids are times, so they keep rising after a restart
            item.Id = last = Math.Max(last + 1, DateTime.UtcNow.Ticks);
            items.Add(item);
            Version++;
        }
    }

    public void AddText(string text)
    {
        if (!string.IsNullOrWhiteSpace(text) && text.Length <= 500_000) Add(new OutItem { Kind = "text", Text = text });
    }

    public void AddFile(string path)
    {
        var info = new FileInfo(path);
        if (info.Exists) Add(new OutItem { Kind = "file", Name = info.Name, FilePath = info.FullName, Size = info.Length });
    }

    List<OutItem> Live()
    {
        var oldest = DateTime.UtcNow.Ticks - Keep.Ticks;
        if (items.RemoveAll(i => i.Id < oldest) > 0) Version++;
        return items;
    }

    public List<OutItem> Snapshot() { lock (gate) return Live().AsEnumerable().Reverse().ToList(); }
    public List<OutItem> After(long id) { lock (gate) return Live().Where(i => i.Id > id).ToList(); }
    public OutItem File(long id) { lock (gate) return Live().FirstOrDefault(i => i.Id == id && i.Kind == "file"); }
    public void Delivered(OutItem item) { lock (gate) { item.Delivered = true; Version++; } }
    public void Remove(long id) { lock (gate) { items.RemoveAll(i => i.Id == id); Version++; } }
    public void Clear() { lock (gate) { items.Clear(); Version++; } }
}
