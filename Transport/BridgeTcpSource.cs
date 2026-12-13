using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using UnifiedPicoModule.Configuration;
using UnifiedPicoModule.Core;
using UnifiedPicoModule.Protocol;

namespace UnifiedPicoModule.Transport;

// Pure TCP client for PicoFacialBridge's loopback TCP mode (e.g. via adb forward).
// Framing: [uint16 LE payload length (1..4096)][raw BridgeSplit or control bytes].
// Contains no ADB or USB device logic.
public sealed class BridgeTcpSource : TrackingSourceBase, IBridgeTrackingSource
{
    public const int DefaultPort = 19030;
    public const int MaxFramePayload = 4096;
    private readonly string? configuredIP;
    private readonly InputProtocol? configuredProtocol;
    private readonly int targetPort, reconnectMs, controlTimeoutMs;
    private readonly bool eyeConfigured, faceConfigured;
    private readonly BridgeSplitDecoder split = new();
    private Socket? activeSocket;
    private IPEndPoint? targetEndpoint;
    private bool connected, connectionBroken;
    private double nextConnect, nextDiscoverRetry, lastActivity, lastData, lastMode;
    private int requestedMask;
    private string subscriptionId = "";
    private bool splitPeer, subscribed, renegotiating, awaitingDiscoveryReply;
    private ulong streamEpoch;
    private int effectiveMask;
    private double nextSubscription;

    public BridgeTcpSource(BridgeSettings settings, Action<string> log, bool eyeEnabled = true, bool faceEnabled = true,
        int? peerPort = null) : base(SourceKind.Bridge, log)
    {
        ArgumentNullException.ThrowIfNull(settings);
        configuredIP = settings.IP;
        configuredProtocol = settings.Protocol;
        targetPort = peerPort ?? settings.Port ?? DefaultPort;
        reconnectMs = Math.Clamp(settings.ReconnectMs, 100, 60000);
        controlTimeoutMs = Math.Clamp(settings.ControlTimeoutMs, 1000, 120000);
        eyeConfigured = eyeEnabled;
        faceConfigured = faceEnabled;
        requestedMask = (eyeEnabled ? 1 : 0) | (faceEnabled ? 2 : 0);
    }

    public void SetExternalMouthActive(bool active)
    {
        lock (Gate)
        {
            int desiredMask = (eyeConfigured ? 1 : 0) | (faceConfigured && !active ? 2 : 0);
            if (desiredMask == requestedMask) return;
            requestedMask = desiredMask;
            if (!connected || !splitPeer || activeSocket is null) return;
            double now = MonotonicClock.Now;
            subscriptionId = Guid.NewGuid().ToString("N")[..16];
            renegotiating = (subscribed || renegotiating) && (desiredMask & 1) != 0 && (Current.Eye is not null || Current.Face is not null);
            awaitingDiscoveryReply = true;
            subscribed = false; streamEpoch = 0; effectiveMask = 0;
            ClearCachedMouth($"Bridge face demand updated: requestedMask={requestedMask}");
            SendFrame(activeSocket, BridgeControl.Discover);
            nextSubscription = now + 1;
        }
    }

    protected override void CloseTransportSockets()
    {
        var socket = Interlocked.Exchange(ref activeSocket, null);
        if (socket is not null)
        {
            try { socket.Dispose(); } catch { }
        }
    }

    protected override void StopOwnedSession()
    {
        var socket = Volatile.Read(ref activeSocket);
        if (connected && socket is not null)
        {
            SendFrame(socket, BridgeControl.Stop);
            try { socket.Shutdown(SocketShutdown.Send); } catch { }
        }
        connected = false;
        ClearSubscription();
    }

    protected override void RunTransport(CancellationToken token)
    {
        IPAddress targetIP;
        lock (Gate)
        {
            if (Ending || token.IsCancellationRequested) return;
            if (configuredProtocol is not (null or InputProtocol.BridgeSplit))
                throw new ArgumentException("Bridge.Protocol must be BridgeSplit for TCP transport");
            if (targetPort is < 1 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(targetPort), $"Bridge TCP port must be 1–65535: {targetPort}");
            targetIP = string.IsNullOrWhiteSpace(configuredIP) ? IPAddress.Loopback : ParsePeer(configuredIP)!;
            targetEndpoint = new IPEndPoint(targetIP, targetPort);
            Log($"{Current.Source}: TCP transport targeting {targetEndpoint}");
        }

        var readBuffer = new byte[8192];
        var header = new byte[2];
        var frameBuffer = new byte[MaxFramePayload];
        int headerFilled = 0, expectedLength = 0, payloadFilled = 0;

        while (!token.IsCancellationRequested && !Ending)
        {
            var now = MonotonicClock.Now;
            lock (Gate)
            {
                if (Ending || token.IsCancellationRequested) break;
                Diagnostic(now);
            }

            var socket = Volatile.Read(ref activeSocket);
            if (!connected || socket is null)
            {
                if (now < nextConnect)
                {
                    int waitMs = Math.Clamp((int)Math.Ceiling((nextConnect - now) * 1000), 10, 100);
                    token.WaitHandle.WaitOne(waitMs);
                    continue;
                }
                headerFilled = expectedLength = payloadFilled = 0;
                nextConnect = now + reconnectMs / 1000d;
                if (!TryConnect(targetEndpoint!, token)) continue;
                socket = Volatile.Read(ref activeSocket);
                if (socket is null) continue;
                lock (Gate)
                {
                    if (Ending || token.IsCancellationRequested) break;
                    var connectedNow = MonotonicClock.Now;
                    connected = true;
                    connectionBroken = false;
                    ClearSubscription();
                    lastActivity = connectedNow;
                    lastData = lastMode = 0;
                    nextDiscoverRetry = connectedNow + 1;
                    Publish(Current with { State = ConnectionState.Searching,
                        Detail = $"Bridge TCP connected to {targetEndpoint}; awaiting PXR_MODE" });
                    if (!SendFrame(socket, BridgeControl.Discover))
                    {
                        HandleDisconnect(connectedNow, "Bridge TCP send failed during discovery");
                        continue;
                    }
                }
            }

            lock (Gate)
            {
                if (Ending || token.IsCancellationRequested) break;
                var tickNow = MonotonicClock.Now;
                if (connectionBroken)
                {
                    HandleDisconnect(tickNow, "Bridge TCP send failed; reconnecting");
                    continue;
                }
                if (TickConnected(socket, tickNow)) continue;
            }

            var readable = new List<Socket>(1) { socket };
            try { Socket.Select(readable, null, null, 100_000); }
            catch (ObjectDisposedException) { continue; }
            catch (SocketException ex)
            {
                lock (Gate)
                {
                    if (!Ending && !token.IsCancellationRequested)
                        HandleDisconnect(MonotonicClock.Now, $"Bridge TCP select error ({ex.SocketErrorCode}); reconnecting");
                }
                continue;
            }
            if (readable.Count == 0) continue;

            int framesProcessed = 0;
            while (!token.IsCancellationRequested && !Ending && framesProcessed < 64)
            {
                int received;
                try { received = socket.Receive(readBuffer, SocketFlags.None); }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException ex)
                {
                    lock (Gate)
                    {
                        if (!Ending && !token.IsCancellationRequested)
                            HandleDisconnect(MonotonicClock.Now, $"Bridge TCP error ({ex.SocketErrorCode}); reconnecting");
                    }
                    break;
                }

                if (received == 0)
                {
                    lock (Gate)
                    {
                        if (!Ending && !token.IsCancellationRequested)
                            HandleDisconnect(MonotonicClock.Now, $"Bridge TCP closed by {targetEndpoint}; reconnecting");
                    }
                    break;
                }

                double arrival = MonotonicClock.Now;
                int offset = 0;
                bool broken = false;
                while (offset < received && !token.IsCancellationRequested && !Ending)
                {
                    if (expectedLength == 0)
                    {
                        int need = 2 - headerFilled;
                        int take = Math.Min(need, received - offset);
                        Buffer.BlockCopy(readBuffer, offset, header, headerFilled, take);
                        headerFilled += take;
                        offset += take;
                        if (headerFilled < 2) break;
                        headerFilled = 0;
                        int length = BinaryPrimitives.ReadUInt16LittleEndian(header);
                        if (length is 0 or > MaxFramePayload)
                        {
                            lock (Gate)
                            {
                                if (!Ending && !token.IsCancellationRequested)
                                {
                                    Drop("frame-length", $"Invalid Bridge TCP frame length {length}; closing stream");
                                    HandleDisconnect(arrival, $"Invalid Bridge TCP frame length {length}; reconnecting");
                                }
                            }
                            broken = true;
                            break;
                        }
                        expectedLength = length;
                        payloadFilled = 0;
                    }
                    else
                    {
                        int need = expectedLength - payloadFilled;
                        int take = Math.Min(need, received - offset);
                        Buffer.BlockCopy(readBuffer, offset, frameBuffer, payloadFilled, take);
                        payloadFilled += take;
                        offset += take;
                        if (payloadFilled < expectedLength) break;
                        int frameLength = expectedLength;
                        expectedLength = 0;
                        payloadFilled = 0;
                        framesProcessed++;
                        lock (Gate)
                        {
                            if (Ending || token.IsCancellationRequested) { broken = true; break; }
                            ReceiveFrame(socket, frameBuffer.AsSpan(0, frameLength), arrival);
                            if (connectionBroken || !connected)
                            {
                                if (connected) HandleDisconnect(arrival, "Bridge TCP send failed; reconnecting");
                                broken = true;
                                break;
                            }
                        }
                    }
                }
                if (broken || !connected) break;
                if (socket.Available <= 0) break;
            }
        }
    }

    private bool TryConnect(IPEndPoint endpoint, CancellationToken token)
    {
        var candidate = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            candidate.NoDelay = true;
            candidate.ReceiveBufferSize = 64 * 1024;
            candidate.Blocking = false;
            lock (Gate)
            {
                if (Ending || token.IsCancellationRequested) { candidate.Dispose(); return false; }
                Volatile.Write(ref activeSocket, candidate);
            }
            bool immediate = false;
            try
            {
                candidate.Connect(endpoint);
                immediate = true;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.WouldBlock or SocketError.InProgress) { }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.IsConnected) { immediate = true; }

            if (!immediate)
            {
                double deadline = MonotonicClock.Now + Math.Max(reconnectMs, 3000) / 1000d;
                while (!token.IsCancellationRequested && !Ending)
                {
                    var writable = new List<Socket>(1) { candidate };
                    var errored = new List<Socket>(1) { candidate };
                    Socket.Select(null, writable, errored, 100_000);
                    if (writable.Count > 0 || errored.Count > 0)
                    {
                        int error = (int)candidate.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)!;
                        if (error == 0) { immediate = true; break; }
                        Warn("connect", $"Bridge TCP connect to {endpoint} failed: {(SocketError)error}");
                        break;
                    }
                    if (MonotonicClock.Now >= deadline)
                    {
                        Warn("connect", $"Bridge TCP connect to {endpoint} timed out");
                        break;
                    }
                }
            }
            if (immediate && !token.IsCancellationRequested && !Ending) return true;
        }
        catch (SocketException ex)
        {
            if (!Ending && !token.IsCancellationRequested)
                Warn("connect", $"Bridge TCP connect to {endpoint} failed: {ex.SocketErrorCode}");
        }
        catch (ObjectDisposedException) { }

        Interlocked.CompareExchange(ref activeSocket, null, candidate);
        try { candidate.Dispose(); } catch { }
        return false;
    }

    // Returns true if the connection was dropped and the loop should reconnect.
    private bool TickConnected(Socket socket, double now)
    {
        if ((now - lastActivity) * 1000 >= controlTimeoutMs)
        {
            HandleDisconnect(now, "Bridge TCP control/data timeout; reconnecting");
            return true;
        }
        if (!splitPeer)
        {
            if (now >= nextDiscoverRetry)
            {
                if (!SendFrame(socket, BridgeControl.Discover))
                {
                    HandleDisconnect(now, "Bridge TCP discovery write failed; reconnecting");
                    return true;
                }
                nextDiscoverRetry = now + 1;
            }
            return false;
        }
        if (!subscribed && now >= nextSubscription)
        {
            if (awaitingDiscoveryReply)
            {
                if (!SendFrame(socket, BridgeControl.Discover))
                {
                    HandleDisconnect(now, "Bridge TCP renegotiation write failed; reconnecting");
                    return true;
                }
                nextSubscription = now + 1;
            }
            else if (!SendSubscription(socket, now))
            {
                HandleDisconnect(now, "Bridge TCP subscription write failed; reconnecting");
                return true;
            }
        }
        var modeTimeout = Math.Min(20000, controlTimeoutMs);
        if (Current.Capabilities.ModeKnown && (now - lastMode) * 1000 >= modeTimeout)
            Reset(Current.Protocol, new(), Current.State, "Mode advertisement expired; capabilities downgraded", timeout: true);
        if ((lastData == 0 || now - lastData > 0.25) && Current.State != ConnectionState.MissingFrames)
            Publish(Current with { State = ConnectionState.MissingFrames,
                Detail = subscribed && effectiveMask == 0 ? "Peer alive; negotiated channels paused by local switches" :
                    "Peer alive; missing frames (pause and producer stall cannot be distinguished)" });
        return false;
    }

    private void ReceiveFrame(Socket socket, ReadOnlySpan<byte> bytes, double now)
    {
        if (BridgeControl.IsPing(bytes))
        {
            if (SendFrame(socket, BridgeControl.Polo))
            {
                lastActivity = now;
                Publish(Current with { LastControl = now });
            }
            return;
        }
        if (BridgeControl.IsModeLine(bytes))
        {
            if (!BridgeControl.TryParseMode(bytes, out var capabilities))
            {
                Drop("mode", "Malformed/unknown PXR_MODE version rejected; enhancement is not assumed");
                if (Current.Capabilities.ModeKnown)
                    Reset(Current.Protocol, new(), Current.State, "Unknown mode; capabilities downgraded");
                return;
            }
            if (capabilities != Current.Capabilities)
                Reset(Current.Protocol, capabilities, Current.State, "Bridge mode changed; cached E/F cleared");
            lastActivity = lastMode = now;
            Publish(Current with { LastControl = now });
            if (!splitPeer) Log($"Bridge: BridgeSplit TCP peer ({targetEndpoint}); requesting mask={requestedMask} (host ownership AND configuration)");
            splitPeer = true;
            awaitingDiscoveryReply = false;
            if (!subscribed || now >= nextSubscription) SendSubscription(socket, now);
            return;
        }
        if (BridgeControl.IsSubscriptionLine(bytes))
        {
            if (!splitPeer ||
                !BridgeControl.TryParseSubscription(bytes, out var id, out var mask, out var epoch) ||
                id != subscriptionId || (mask & ~requestedMask) != 0)
            {
                Drop("subscription", "Malformed, stale or unsolicited subscription acknowledgement rejected");
                return;
            }
            if (subscribed && epoch < streamEpoch)
            {
                Drop("subscription", "Regressing subscription epoch rejected");
                if (lastData == 0 || now - lastData > 1)
                    HandleDisconnect(now, "Epoch regressed without fresh data; reconnecting TCP session");
                return;
            }
            if (!subscribed || epoch != streamEpoch || mask != effectiveMask)
            {
                if (subscribed && epoch == streamEpoch) { Drop("subscription", "Channel mask changed without a new epoch"); return; }
                bool keepEyes = renegotiating && (mask & 1) != 0;
                renegotiating = false; awaitingDiscoveryReply = false;
                subscribed = true; streamEpoch = epoch; effectiveMask = mask;
                if (keepEyes)
                    ReacknowledgePreservingEyes(requestedMask, mask, epoch);
                else
                {
                    lastData = 0;
                    Reset(InputProtocol.BridgeSplit, Current.Capabilities, ConnectionState.MissingFrames,
                        $"Subscription acknowledged: requested={requestedMask} effective={mask} epoch={epoch:x16}; cached channels cleared");
                }
            }
            lastActivity = now; Publish(Current with { LastControl = now });
            return;
        }
        if (!split.TryDecode(bytes, now, out var packet))
        {
            Drop("format", "Unsupported Bridge TCP frame; exact MARCO\\0 or BridgeSplit packet required");
            return;
        }
        if (!subscribed || packet!.Epoch != streamEpoch || packet.ChannelMask != effectiveMask)
        {
            Drop("stream-epoch", "BridgeSplit packet does not match acknowledged epoch/channel mask; awaiting control acknowledgement");
            if (splitPeer && !awaitingDiscoveryReply && now >= nextSubscription) SendSubscription(socket, now);
            return;
        }
        if (Commit(packet)) lastActivity = lastData = now;
    }

    private void HandleDisconnect(double now, string reason)
    {
        bool hadSession = splitPeer || Current.Protocol is not null || Current.Capabilities.ModeKnown;
        connected = false;
        connectionBroken = false;
        ClearSubscription();
        lastData = lastMode = 0;
        CloseTransportSockets();
        nextConnect = Math.Max(nextConnect, now + reconnectMs / 1000d);
        if (hadSession)
        {
            Reset(null, new(), ConnectionState.Searching, reason, timeout: true);
            Publish(Current with { LastControl = 0 });
        }
        else
        {
            Warn("disconnect", reason);
            Publish(Current with { State = ConnectionState.Searching, LastControl = 0, Detail = reason });
        }
    }

    private void ClearSubscription()
    {
        subscriptionId = Guid.NewGuid().ToString("N")[..16];
        splitPeer = subscribed = renegotiating = awaitingDiscoveryReply = false;
        streamEpoch = 0; effectiveMask = 0; nextSubscription = 0;
    }

    private bool SendSubscription(Socket socket, double now)
    {
        nextSubscription = now + 1;
        return SendFrame(socket, BridgeControl.Subscribe(subscriptionId, requestedMask));
    }

    private bool SendFrame(Socket socket, ReadOnlySpan<byte> payload)
    {
        if (payload.Length is 0 or > MaxFramePayload) return false;
        byte[] frame = new byte[2 + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)payload.Length);
        payload.CopyTo(frame.AsSpan(2));
        int sent = 0;
        double deadline = MonotonicClock.Now + 0.5;
        while (sent < frame.Length)
        {
            try
            {
                int chunk = socket.Send(frame, sent, frame.Length - sent, SocketFlags.None);
                if (chunk <= 0) { connectionBroken = true; return false; }
                sent += chunk;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock)
            {
                if (Ending || MonotonicClock.Now >= deadline) { connectionBroken = true; return false; }
                try
                {
                    if (!socket.Poll(50_000, SelectMode.SelectWrite)) continue;
                }
                catch { connectionBroken = true; return false; }
            }
            catch (SocketException ex)
            {
                Warn("send", $"Bridge TCP send failed: {ex.SocketErrorCode}");
                connectionBroken = true;
                return false;
            }
            catch (ObjectDisposedException)
            {
                connectionBroken = true;
                return false;
            }
        }
        return true;
    }
}
