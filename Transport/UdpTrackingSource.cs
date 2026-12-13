using System.Net;
using System.Net.Sockets;
using UnifiedPicoModule.Core;

namespace UnifiedPicoModule.Transport;

// UDP socket loop built on TrackingSourceBase for LAN Bridge and streaming sources.
public abstract class UdpTrackingSource(SourceKind source, Action<string> log) : TrackingSourceBase(source, log)
{
    private readonly List<Socket> sockets = [];
    private Socket[] activeSockets = [];

    protected abstract void OpenSockets();
    protected abstract void Tick(double now);
    protected abstract void Receive(Socket socket, IPEndPoint sender, ReadOnlySpan<byte> bytes, double now);

    protected Socket Bind(string address, int port)
    {
        ObjectDisposedException.ThrowIf(Ending, this);
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException($"ListenAddress must be an IPv4 literal: {address}");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.ReceiveBufferSize = 64 * 1024;
            socket.SendTimeout = 100;
            socket.Bind(new IPEndPoint(ip, port));
            socket.Blocking = false;
            sockets.Add(socket);
            Volatile.Write(ref activeSockets, sockets.ToArray());
            Log($"{Current.Source}: listening {address}:{port} (exclusive UDP)");
            return socket;
        }
        catch (Exception ex)
        {
            socket.Dispose();
            throw new InvalidOperationException($"Cannot bind UDP {address}:{port}: {ex.Message}", ex);
        }
    }

    protected bool Send(Socket socket, ReadOnlySpan<byte> bytes, IPEndPoint peer)
    {
        try { return socket.SendTo(bytes, SocketFlags.None, peer) == bytes.Length; }
        catch (SocketException ex) { Warn("send", $"UDP send to {peer} failed: {ex.SocketErrorCode}"); }
        catch (ObjectDisposedException) { }
        return false;
    }

    protected override void CloseTransportSockets()
    {
        foreach (var socket in Volatile.Read(ref activeSockets))
        {
            try { socket.Dispose(); } catch { }
        }
    }

    protected override void RunTransport(CancellationToken token)
    {
        lock (Gate)
        {
            if (Ending || token.IsCancellationRequested) return;
            OpenSockets();
        }
        var buffer = new byte[2048]; // Larger than every supported packet; truncated packets fail exact lengths.
        while (!token.IsCancellationRequested && !Ending)
        {
            lock (Gate)
            {
                if (Ending || token.IsCancellationRequested) break;
                var now = MonotonicClock.Now;
                Tick(now);
                Diagnostic(now);
            }
            var readable = new List<Socket>(sockets);
            Socket.Select(readable, null, null, 100_000); // Bounded cancellation/poll interval: 100ms.
            var remaining = 64; // Bounded bursts prevent a sender from starving cancellation/control.
            foreach (var socket in readable)
            {
                do
                {
                    if (token.IsCancellationRequested || Ending || remaining-- <= 0) break;
                    EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
                    int count;
                    try { count = socket.ReceiveFrom(buffer, SocketFlags.None, ref sender); }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock) { break; }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        // Windows can surface an earlier UDP send's ICMP error on ReceiveFrom.
                        // A missing peer is a reconnect event, not a fatal acquisition failure.
                        lock (Gate) { if (!Ending) Warn("icmp", "UDP ICMP reset; acquisition remains active"); }
                        break;
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
                    {
                        lock (Gate) { if (!Ending) Drop("oversize", "Oversized datagram rejected"); }
                        continue;
                    }
                    double arrival = MonotonicClock.Now; // After ReceiveFrom, before the publication lock/decoder.
                    lock (Gate)
                    {
                        if (Ending || token.IsCancellationRequested) break;
                        Receive(socket, (IPEndPoint)sender, buffer.AsSpan(0, count), arrival);
                    }
                } while (socket.Available > 0);
            }
        }
    }
}
