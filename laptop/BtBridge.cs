// Bluetooth as one more road for the phone: a serial (RFCOMM) service that carries the same encrypted conversation.
// The phone must be paired with this computer once in Windows Bluetooth settings. Encryption: the Bluetooth link itself
// (paired devices only) AND the TLS + pinned certificate + session rules of the normal connection on top.
#if WINDOWS
using System;
using System.IO;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;

namespace QRDrop;

public sealed class BtBridge : IDisposable
{
    public static readonly Guid Service = Guid.Parse("5e2b9a3c-7d41-4c58-9a0b-3f6d2e8c1a77");
    readonly Core core;
    RfcommServiceProvider provider;
    StreamSocketListener listener;
    public string State { get; private set; } = "off";
    public int Links;

    public BtBridge(Core core) { this.core = core; }

    public async Task StartAsync()
    {
        try
        {
            provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(Service));
            listener = new StreamSocketListener();
            listener.ConnectionReceived += (_, e) => OnLink(e.Socket);
            await listener.BindServiceNameAsync(provider.ServiceId.AsString(),
                SocketProtectionLevel.BluetoothEncryptionWithAuthentication);
            provider.StartAdvertising(listener, true);
            State = "ready";
            try { File.WriteAllText(Path.Combine(core.Data, "bluetooth.txt"), "ready"); } catch { }
        }
        catch (Exception e)
        {
            State = "unavailable: " + e.Message; // no Bluetooth adapter, or Bluetooth turned off
            try { File.WriteAllText(Path.Combine(core.Data, "bluetooth.txt"), State); } catch { }
        }
    }

    void OnLink(StreamSocket socket)
    {
        Task.Run(() =>
        {
            try
            {
                Links++;
                var pipe = new Duplex(socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite());
                core.ServeStream(pipe, new Closer(socket));
            }
            catch { }
            finally { Links--; }
        });
    }

    sealed class Closer : IDisposable
    {
        readonly StreamSocket s; public Closer(StreamSocket s) { this.s = s; }
        public void Dispose() { try { s.Dispose(); } catch { } }
    }

    sealed class Duplex : Stream
    {
        readonly Stream r, w;
        public Duplex(Stream r, Stream w) { this.r = r; this.w = w; }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] b, int o, int c) => r.Read(b, o, c);
        public override void Write(byte[] b, int o, int c) => w.Write(b, o, c);
        public override void Flush() => w.Flush();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        try { provider?.StopAdvertising(); } catch { }
        try { listener?.Dispose(); } catch { }
    }
}
#endif
