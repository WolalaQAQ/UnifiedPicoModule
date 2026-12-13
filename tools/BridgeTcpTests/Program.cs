using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using UnifiedPicoModule.Configuration;
using UnifiedPicoModule.Core;
using UnifiedPicoModule.Protocol;
using UnifiedPicoModule.Transport;

var results = new List<object>();
int failures = 0;

void Run(string name, Action test)
{
    try { test(); results.Add(new { name, status = "pass" }); Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { failures++; results.Add(new { name, status = "fail", error = ex.ToString() }); Console.WriteLine($"FAIL {name}: {ex}"); }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static bool WaitUntil(Func<bool> predicate, int timeoutMs = 4000)
{
    var deadline = Environment.TickCount64 + timeoutMs;
    while (Environment.TickCount64 < deadline)
    {
        if (predicate()) return true;
        Thread.Sleep(10);
    }
    return predicate();
}

static byte[] Frame(ReadOnlySpan<byte> payload)
{
    var buf = new byte[2 + payload.Length];
    BinaryPrimitives.WriteUInt16LittleEndian(buf, (ushort)payload.Length);
    payload.CopyTo(buf.AsSpan(2));
    return buf;
}

static byte[] ReadFrame(NetworkStream stream, int timeoutMs = 3000)
{
    stream.ReadTimeout = timeoutMs;
    var header = new byte[2];
    ReadExact(stream, header);
    int len = BinaryPrimitives.ReadUInt16LittleEndian(header);
    Check(len is >= 1 and <= BridgeTcpSource.MaxFramePayload, $"Unexpected outbound frame length: {len}");
    var payload = new byte[len];
    ReadExact(stream, payload);
    return payload;
}

static void ReadExact(NetworkStream stream, byte[] buffer)
{
    int offset = 0;
    while (offset < buffer.Length)
    {
        int n = stream.Read(buffer, offset, buffer.Length - offset);
        if (n <= 0) throw new EndOfStreamException("Peer closed TCP stream before completing frame");
        offset += n;
    }
}

static byte[] EyePacket(ulong epoch, ulong timestamp, int mask = 3, float leftPupilMm = 4.2f, float rightPupilMm = 4.4f)
{
    var bytes = new byte[83];
    bytes[0] = (byte)'E';
    bytes[1] = (byte)mask;
    bytes[2] = 0;
    BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(3), epoch);
    BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(11), timestamp);
    // Left / right / combined status: valid pupil (0x800) + openness (0x4) + combined gaze (0x2)
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(19), 0x904);
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(23), 0x904);
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(27), 0x2);
    // Combined gaze (0, 0, -1)
    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(55), 0f);
    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(59), 0f);
    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(63), -1f);
    // Openness
    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(67), 1f);
    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(71), 1f);
    // Wire pupil raw = mm * 10
    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(75), leftPupilMm * 10f);
    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(79), rightPupilMm * 10f);
    return bytes;
}

static byte[] XV2Packet(ulong epoch, long leftTs, long rightTs, long mouthTs, int mask = 3, uint updated = 7, float rightInner = 0.65f, float jawOpen = 0.42f, float eyeLookInL = 0.35f)
{
    int shapeCount = mask == 1 ? 19 : 52;
    int extension = 19 + shapeCount * 4;
    var bytes = new byte[extension + 36];
    bytes[0] = (byte)'X';
    bytes[1] = (byte)mask;
    bytes[2] = (byte)mask;
    BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(3), epoch);
    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(11), leftTs);
    if (mask == 1)
    {
        // Eye-only order: index 1 is EyeLookInL (shape 2)
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(19 + 1 * 4), eyeLookInL);
    }
    else
    {
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(19 + (int)PicoShape.EyeLookInL * 4), eyeLookInL);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(19 + (int)PicoShape.JawOpen * 4), jawOpen);
    }
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(extension), 2);
    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(extension + 4), rightInner);
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(extension + 8), 1);
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(extension + 12), 1);
    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(extension + 16), updated);
    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(extension + 20), mouthTs);
    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(extension + 28), rightTs);
    return bytes;
}

static (string Id, int Mask) ParseSubscribe(byte[] payload)
{
    var text = Encoding.ASCII.GetString(payload);
    Check(text.StartsWith("PXR_SUB id=", StringComparison.Ordinal) && text.Length == 34 && text.Substring(27, 6) == " mask=",
        $"Expected PXR_SUB, got: {text}");
    return (text.Substring(11, 16), text[33] - '0');
}

static byte[] SubAck(string id, int mask, ulong epoch) =>
    Encoding.ASCII.GetBytes($"PXR_SUB_ACK id={id} mask={mask} epoch={epoch:x16}");

byte[] enhancedMode = Encoding.ASCII.GetBytes("PXR_MODE mode=enhance rooted=1 enhance=1 gate=1 plugin=dual");

Run("config-validation-and-backward-compat", () =>
{
    var tmpDir = Path.Combine(Path.GetTempPath(), "upm-tcp-test-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(tmpDir);
    try
    {
        // Legacy v0.5.0 config omitting Transport and Port stays valid UDP default.
        var legacyPath = Path.Combine(tmpDir, "legacy.json");
        File.WriteAllText(legacyPath, """{"ConfigVersion":1,"Source":"Bridge","Bridge":{"IP":"192.168.1.50"}}""");
        var logs = new List<string>();
        var legacy = ConfigStore.ReadOnly(legacyPath, logs.Add);
        Check(legacy.Bridge.Transport == BridgeTransport.Udp && legacy.Bridge.Port is null && legacy.Bridge.IP == "192.168.1.50", "Legacy config defaults");
        Check(logs.All(l => l.StartsWith("启用 ", StringComparison.Ordinal)), "No warnings for legacy config: " + string.Join("; ", logs));

        // Minimal TCP config contract matching PicoFacialBridge#4 README.
        var tcpPath = Path.Combine(tmpDir, "tcp.json");
        File.WriteAllText(tcpPath, """{"ConfigVersion":1,"Source":"Bridge","Bridge":{"Transport":"Tcp"}}""");
        logs.Clear();
        var tcp = ConfigStore.ReadOnly(tcpPath, logs.Add);
        Check(tcp.Source == SourceSelection.Bridge && tcp.Bridge.Transport == BridgeTransport.Tcp && tcp.Bridge.IP is null && tcp.Bridge.Port is null,
            "Minimal TCP config");
        Check(logs.All(l => l.StartsWith("启用 ", StringComparison.Ordinal)), "No warnings for minimal TCP config: " + string.Join("; ", logs));

        // TCP rejects DaemonLegacy536 and invalid ports fall back to 19030.
        var badTcpPath = Path.Combine(tmpDir, "bad-tcp.json");
        File.WriteAllText(badTcpPath, """{"ConfigVersion":1,"Source":"Bridge","Bridge":{"Transport":"Tcp","Port":70000,"Protocol":"DaemonLegacy536"}}""");
        logs.Clear();
        var badTcp = ConfigStore.ReadOnly(badTcpPath, logs.Add);
        Check(badTcp.Bridge.Transport == BridgeTransport.Tcp && badTcp.Bridge.Port == 19030 && badTcp.Bridge.Protocol is null,
            "TCP port and legacy protocol fallback");
        Check(logs.Any(l => l.Contains("Bridge.Port", StringComparison.Ordinal)) && logs.Any(l => l.Contains("DaemonLegacy536", StringComparison.Ordinal)),
            "Diagnostics reported for invalid TCP settings");

        // Numeric enum rejected.
        var numPath = Path.Combine(tmpDir, "num.json");
        File.WriteAllText(numPath, """{"ConfigVersion":1,"Bridge":{"Transport":1}}""");
        logs.Clear();
        var num = ConfigStore.ReadOnly(numPath, logs.Add);
        Check(num.Bridge.Transport == BridgeTransport.Udp && logs.Any(l => l.Contains("Bridge.Transport", StringComparison.Ordinal)),
            "Numeric enum must be rejected");

        // SaveNew writes clean defaults with Transport=Udp and Port=null.
        var defaultsPath = Path.Combine(tmpDir, "defaults.json");
        ConfigStore.SaveNew(defaultsPath, new ModuleConfig());
        using var doc = JsonDocument.Parse(File.ReadAllText(defaultsPath));
        var bridge = doc.RootElement.GetProperty("Bridge");
        Check(bridge.GetProperty("Transport").GetString() == "Udp" && bridge.GetProperty("Port").ValueKind == JsonValueKind.Null,
            "Saved defaults expose Transport=Udp and Port=null");
    }
    finally { Directory.Delete(tmpDir, true); }
});

Run("tcp-handshake-fragmentation-coalescing-and-stop", () =>
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var settings = new BridgeSettings { Transport = BridgeTransport.Tcp, IP = "127.0.0.1", Port = port, ReconnectMs = 100 };
    var stopReceived = new ManualResetEventSlim(false);
    var cleanFin = new ManualResetEventSlim(false);
    Exception? serverError = null;

    var server = Task.Run(() =>
    {
        try
        {
            using var client = listener.AcceptTcpClient();
            client.NoDelay = true;
            using var stream = client.GetStream();
            Check(ReadFrame(stream).SequenceEqual(BridgeControl.Discover), "Initial DISCOVER_DAEMON");

            // Send PXR_MODE split 1 byte at a time to verify incremental header/body reassembly.
            var modeFrame = Frame(enhancedMode);
            for (int i = 0; i < modeFrame.Length; i++)
            {
                stream.Write(modeFrame, i, 1);
                stream.Flush();
            }

            var (id, mask) = ParseSubscribe(ReadFrame(stream));
            Check(mask == 3, $"Expected mask=3, got {mask}");

            // Coalesce ACK + Xv2 + Eye + MARCO\0 into a single TCP write.
            // Sending Xv2 before Eye enters grouped-clock mode once, then Eye populates real pupil.
            ulong epoch = 0x1122334455667788UL;
            using var batch = new MemoryStream();
            batch.Write(Frame(SubAck(id, 3, epoch)));
            batch.Write(Frame(XV2Packet(epoch, 100, 200, 300)));
            batch.Write(Frame(EyePacket(epoch, 1000)));
            batch.Write(Frame(BridgeControl.Ping));
            var coalesced = batch.ToArray();
            stream.Write(coalesced, 0, coalesced.Length);
            stream.Flush();

            Check(ReadFrame(stream).SequenceEqual(BridgeControl.Polo), "POLO reply to MARCO\\0");
            Check(ReadFrame(stream).SequenceEqual(BridgeControl.Stop), "STOP sent on Dispose");
            stopReceived.Set();

            // Verify graceful FIN follows STOP.
            stream.ReadTimeout = 1000;
            Check(stream.ReadByte() == -1, "Graceful EOF after STOP");
            cleanFin.Set();
        }
        catch (Exception ex) { serverError = ex; }
    });

    using (var source = new BridgeTcpSource(settings, _ => { }, eyeEnabled: true, faceEnabled: true))
    {
        source.Start(CancellationToken.None);
        Check(WaitUntil(() => source.Snapshot.State == ConnectionState.Connected &&
            source.Snapshot.Eye is not null && source.Snapshot.Mouth is not null), "TCP source connected with eye and mouth");
        var snap = source.Snapshot;
        Check(snap.Protocol == InputProtocol.BridgeSplit && snap.Capabilities.Enhanced && snap.Capabilities.IndependentPerEye,
            "Enhanced independent capability locked");
        Check(Math.Abs(snap.Eye!.Left.PupilMillimeters - 4.2f) < 0.01f && Math.Abs(snap.Eye.Right.PupilMillimeters - 4.4f) < 0.01f,
            "Real pupil decoded over TCP");
        Check(snap.GroupedExpressions && Math.Abs(snap.RightFace!.InnerBrow(false) - 0.65f) < 0.001f &&
            Math.Abs(snap.Mouth![PicoShape.JawOpen] - 0.42f) < 0.001f, "X v2 grouped channels decoded over TCP");
    }

    Check(server.Wait(3000), "Server task completed");
    if (serverError is not null) throw new InvalidOperationException("Server failed", serverError);
    Check(stopReceived.IsSet && cleanFin.IsSet, "Clean STOP + FIN observed on server");
});

Run("tcp-external-mouth-renegotiation-preserves-eyes", () =>
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var settings = new BridgeSettings { Transport = BridgeTransport.Tcp, Port = port, ReconnectMs = 100 };
    Exception? serverError = null;
    var eyeOnlyAcked = new ManualResetEventSlim(false);
    var bothRestored = new ManualResetEventSlim(false);

    var server = Task.Run(() =>
    {
        try
        {
            using var client = listener.AcceptTcpClient();
            client.NoDelay = true;
            using var stream = client.GetStream();

            Check(ReadFrame(stream).SequenceEqual(BridgeControl.Discover), "Initial discover");
            stream.Write(Frame(enhancedMode));
            var (id1, mask1) = ParseSubscribe(ReadFrame(stream));
            Check(mask1 == 3, "Initial mask=3");
            stream.Write(Frame(SubAck(id1, 3, 100)));
            stream.Write(Frame(XV2Packet(100, 100, 200, 300)));
            stream.Write(Frame(EyePacket(100, 1000)));

            // External mouth active -> renegotiate to mask=1
            Check(ReadFrame(stream).SequenceEqual(BridgeControl.Discover), "Renegotiate discover (mask=1)");
            stream.Write(Frame(enhancedMode));
            var (id2, mask2) = ParseSubscribe(ReadFrame(stream));
            Check(id2 != id1 && mask2 == 1, $"Expected fresh eye-only sub, got id={id2} mask={mask2}");
            stream.Write(Frame(SubAck(id2, 1, 200)));
            stream.Write(Frame(EyePacket(200, 2000, mask: 1)));
            eyeOnlyAcked.Set();

            // External mouth inactive -> renegotiate back to mask=3
            Check(ReadFrame(stream).SequenceEqual(BridgeControl.Discover), "Renegotiate discover (mask=3)");
            stream.Write(Frame(enhancedMode));
            var (id3, mask3) = ParseSubscribe(ReadFrame(stream));
            Check(id3 != id2 && mask3 == 3, $"Expected fresh full sub, got id={id3} mask={mask3}");
            stream.Write(Frame(SubAck(id3, 3, 300)));
            stream.Write(Frame(XV2Packet(300, 101, 201, 301, mask: 3, jawOpen: 0.77f)));
            bothRestored.Set();

            Check(ReadFrame(stream).SequenceEqual(BridgeControl.Stop), "Final STOP");
        }
        catch (Exception ex) { serverError = ex; }
    });

    using (var source = new BridgeTcpSource(settings, _ => { }, eyeEnabled: true, faceEnabled: true))
    {
        source.Start(CancellationToken.None);
        Check(WaitUntil(() => source.Snapshot.Eye is not null && source.Snapshot.Mouth is not null), "Initial eye+mouth active");
        source.SetExternalMouthActive(true);
        Check(eyeOnlyAcked.Wait(3000), "Eye-only renegotiation acknowledged");
        Check(WaitUntil(() => source.Snapshot.Eye is not null && source.Snapshot.Mouth is null && source.Snapshot.EyeSequence >= 2),
            "Eyes preserved while mouth cleared");
        source.SetExternalMouthActive(false);
        Check(bothRestored.Wait(3000), "Full renegotiation acknowledged");
        Check(WaitUntil(() => source.Snapshot.Mouth is not null && Math.Abs(source.Snapshot.Mouth[PicoShape.JawOpen] - 0.77f) < 0.001f),
            "Mouth restored cleanly");
    }

    Check(server.Wait(3000), "Renegotiation server completed");
    if (serverError is not null) throw new InvalidOperationException("Renegotiation server failed", serverError);
});

Run("tcp-immediate-eof-reconnect-and-recovery", () =>
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var settings = new BridgeSettings { Transport = BridgeTransport.Tcp, Port = port, ReconnectMs = 150 };
    int attempts = 0;
    long firstAcceptMs = 0, secondAcceptMs = 0;
    Exception? serverError = null;

    var server = Task.Run(() =>
    {
        try
        {
            // Simulate adb forward closing immediately twice before Bridge starts.
            for (int i = 0; i < 2; i++)
            {
                using var c = listener.AcceptTcpClient();
                long nowMs = Environment.TickCount64;
                if (i == 0) firstAcceptMs = nowMs; else secondAcceptMs = nowMs;
                Interlocked.Increment(ref attempts);
            }
            using var client = listener.AcceptTcpClient();
            Interlocked.Increment(ref attempts);
            client.NoDelay = true;
            using var stream = client.GetStream();
            Check(ReadFrame(stream).SequenceEqual(BridgeControl.Discover), "Discover after EOF retries");
            stream.Write(Frame(enhancedMode));
            var (id, mask) = ParseSubscribe(ReadFrame(stream));
            stream.Write(Frame(SubAck(id, mask, 500)));
            stream.Write(Frame(EyePacket(500, 5000)));
            Check(ReadFrame(stream).SequenceEqual(BridgeControl.Stop), "Final STOP");
        }
        catch (Exception ex) { serverError = ex; }
    });

    using (var source = new BridgeTcpSource(settings, _ => { }))
    {
        source.Start(CancellationToken.None);
        Check(WaitUntil(() => source.Snapshot.State == ConnectionState.Connected && source.Snapshot.Eye is not null),
            "Connected after immediate-EOF retries");
        Check(attempts == 3, $"Expected 3 connect attempts, got {attempts}");
        Check(secondAcceptMs - firstAcceptMs >= 80, $"Reconnect must pace on ReconnectMs, delta={secondAcceptMs - firstAcceptMs}ms");
    }

    Check(server.Wait(3000), "EOF server completed");
    if (serverError is not null) throw new InvalidOperationException("EOF server failed", serverError);
});

Run("tcp-invalid-frame-length-closes-and-recovers", () =>
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var settings = new BridgeSettings { Transport = BridgeTransport.Tcp, Port = port, ReconnectMs = 100 };
    Exception? serverError = null;

    var server = Task.Run(() =>
    {
        try
        {
            foreach (ushort badLen in new ushort[] { 0, 4097, 65535 })
            {
                using var bad = listener.AcceptTcpClient();
                using var s = bad.GetStream();
                Check(ReadFrame(s).SequenceEqual(BridgeControl.Discover), $"Discover before bad length {badLen}");
                var hdr = new byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(hdr, badLen);
                s.Write(hdr, 0, 2);
                s.Flush();
                s.ReadTimeout = 1500;
                int b;
                try { b = s.ReadByte(); } catch (IOException) { b = -1; }
                Check(b == -1, $"Client must close connection on invalid length {badLen}");
            }
            using var good = listener.AcceptTcpClient();
            using var gs = good.GetStream();
            Check(ReadFrame(gs).SequenceEqual(BridgeControl.Discover), "Discover after invalid-length recovery");
            gs.Write(Frame(enhancedMode));
            var (id, mask) = ParseSubscribe(ReadFrame(gs));
            gs.Write(Frame(SubAck(id, mask, 900)));
            gs.Write(Frame(EyePacket(900, 9000)));
            Check(ReadFrame(gs).SequenceEqual(BridgeControl.Stop), "Final STOP");
        }
        catch (Exception ex) { serverError = ex; }
    });

    using (var source = new BridgeTcpSource(settings, _ => { }))
    {
        source.Start(CancellationToken.None);
        Check(WaitUntil(() => source.Snapshot.State == ConnectionState.Connected && source.Snapshot.Eye is not null),
            "Recovered cleanly after invalid frame lengths");
        Check(source.Snapshot.DroppedPackets >= 3, $"Expected >=3 dropped invalid-length frames, got {source.Snapshot.DroppedPackets}");
    }

    Check(server.Wait(5000), "Invalid-length server completed");
    if (serverError is not null) throw new InvalidOperationException("Invalid-length server failed", serverError);
});

Run("tcp-server-drop-and-reconnect-resets-session", () =>
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var settings = new BridgeSettings { Transport = BridgeTransport.Tcp, Port = port, ReconnectMs = 100 };
    var firstReady = new ManualResetEventSlim(false);
    var allowDrop = new ManualResetEventSlim(false);
    Exception? serverError = null;
    string? id1 = null, id2 = null;

    var server = Task.Run(() =>
    {
        try
        {
            using (var c1 = listener.AcceptTcpClient())
            {
                using var s1 = c1.GetStream();
                Check(ReadFrame(s1).SequenceEqual(BridgeControl.Discover), "Session 1 discover");
                s1.Write(Frame(enhancedMode));
                (id1, var mask1) = ParseSubscribe(ReadFrame(s1));
                s1.Write(Frame(SubAck(id1, mask1, 1000)));
                s1.Write(Frame(EyePacket(1000, 10000)));
                firstReady.Set();
                Check(allowDrop.Wait(3000), "Proceed to abrupt drop");
            }
            using var c2 = listener.AcceptTcpClient();
            using var s2 = c2.GetStream();
            Check(ReadFrame(s2).SequenceEqual(BridgeControl.Discover), "Session 2 discover");
            s2.Write(Frame(enhancedMode));
            (id2, var mask2) = ParseSubscribe(ReadFrame(s2));
            Check(id2 != id1, "Reconnect must use a fresh subscription ID");
            s2.Write(Frame(SubAck(id2, mask2, 2000)));
            s2.Write(Frame(EyePacket(2000, 20000, leftPupilMm: 5.5f)));
            Check(ReadFrame(s2).SequenceEqual(BridgeControl.Stop), "Final STOP");
        }
        catch (Exception ex) { serverError = ex; }
    });

    using (var source = new BridgeTcpSource(settings, _ => { }))
    {
        source.Start(CancellationToken.None);
        Check(firstReady.Wait(3000) && WaitUntil(() => source.Snapshot.Eye is not null), "Session 1 live");
        long gen1 = source.Snapshot.Generation;
        allowDrop.Set();
        Check(WaitUntil(() => source.Snapshot.Generation > gen1 && source.Snapshot.Eye is not null &&
            Math.Abs(source.Snapshot.Eye.Left.PupilMillimeters - 5.5f) < 0.01f), "Session 2 reconnected with new pupil");
    }

    Check(server.Wait(3000), "Drop-recovery server completed");
    if (serverError is not null) throw new InvalidOperationException("Drop-recovery server failed", serverError);
});

Run("tcp-rejects-legacy-protocol-override", () =>
{
    var settings = new BridgeSettings { Transport = BridgeTransport.Tcp, Protocol = InputProtocol.DaemonLegacy536 };
    using var source = new BridgeTcpSource(settings, _ => { });
    source.Start(CancellationToken.None);
    Check(WaitUntil(() => source.Snapshot.State == ConnectionState.Faulted), "TCP source faults on DaemonLegacy536");
});

if (args.Length > 0)
    File.WriteAllText(args[0], JsonSerializer.Serialize(new { failures, results }, new JsonSerializerOptions { WriteIndented = true }));
return failures == 0 ? 0 : 1;
