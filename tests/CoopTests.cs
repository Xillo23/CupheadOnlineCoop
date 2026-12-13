using System;
using System.IO;
using System.Net;
using System.Threading;
using CupheadLanCoop;

// Desktop-CLR tests for the Unity-free parts of CupheadLanCoop (codec, edges, framing, delay).
static class CoopTests
{
    static int failures, checks;

    static void Check(bool ok, string what)
    {
        checks++;
        if (!ok) { failures++; Console.WriteLine("FAIL " + what); }
    }

    static int Main()
    {
        // Codec round trip.
        Pad p = Pad.Neutral(2);
        p.Pos = 0x8000000000000005UL; p.Neg = 2; p.Axes[0] = 127; p.Axes[1] = -127; p.Stage = 2; p.Flags = 1;
        int e, f;
        Pad q = PadCodec.Decode(PadCodec.Encode(7, 123456, p), out e, out f);
        Check(e == 7 && f == 123456 && q.Same(p), "round trip pad");
        Check(PadCodec.Encode(1, 2, Pad.Neutral(2)).Length < 40, "packet small");

        // Quantization is symmetric and bounded.
        Check(PadCodec.Quantize(1f) == 127 && PadCodec.Quantize(-1f) == -127 && PadCodec.Quantize(5f) == 127, "quantize clamp");
        Check(PadCodec.Quantize(float.NaN) == 0 && PadCodec.Quantize(0.001f) == 0, "quantize nan/deadzone");
        Check(Math.Abs(PadCodec.Dequantize(PadCodec.Quantize(0.5f)) - 0.5f) < 0.01f, "dequantize");

        // Edges (Rewired semantics).
        Pad prev = Pad.Neutral(0), cur = Pad.Neutral(0);
        cur.Pos = 1UL << 3;
        Check(PadCodec.Button(cur, prev, 3, 0) && PadCodec.Button(cur, prev, 3, 1) && !PadCodec.Button(cur, prev, 3, 2), "down edge");
        Check(!PadCodec.Button(cur, cur, 3, 1) && PadCodec.Button(cur, cur, 3, 0), "held no edge");
        Check(PadCodec.Button(prev, cur, 3, 2) && !PadCodec.Button(prev, cur, 3, 0), "up edge");
        cur.Neg = 1UL << 63;
        Check(PadCodec.Button(cur, prev, 63, 4) && !PadCodec.Button(cur, prev, 63, 1), "negative edge bit 63");
        Check(!PadCodec.Button(cur, prev, 64, 0) && !PadCodec.Button(cur, prev, -1, 0), "index bounds");
        Check(PadCodec.AnyDown(cur, prev) && !PadCodec.AnyDown(cur, cur) && PadCodec.AnyHeld(cur), "any");

        // Delay from RTT.
        Check(PadCodec.DelayFromRtt(1) == 3 && PadCodec.DelayFromRtt(0) == 2, "delay lan");
        Check(PadCodec.DelayFromRtt(40) == 4 && PadCodec.DelayFromRtt(1000) == 8 && PadCodec.DelayFromRtt(double.NaN) == 2, "delay radmin/clamp");
        Check(PadCodec.InitialDelay(0, 90) == 5 && PadCodec.InitialDelay(0, 150) == 7, "startup buffer uses measured round trip");
        Check(PadCodec.InitialDelay(0, -1) == 6 && PadCodec.InitialDelay(4, -1) == 4, "startup buffer fallback and manual override");
        double[] initialRtts = new double[] { 330, 94, 106 };
        Check(PadCodec.InitialDelay(0, PadCodec.MedianRtt(initialRtts, 3)) == 6, "startup median avoids a single delayed sample");
        Check(PadCodec.MedianRtt(new double[] { 110, 90, 0 }, 2) == 100, "startup deadline uses partial samples only");
        Check(PadCodec.DelayForNextScene(3, 150) == 7, "scene buffer grows when RTT increases");
        Check(PadCodec.DelayForNextScene(8, 20) == 7 && PadCodec.DelayForNextScene(3, 20) == 3, "scene buffer shrinks gradually");
        Check(PadCodec.DelayForNextScene(6, -1) == 6, "scene buffer keeps its value without a usable RTT");
        RecentRtt recentRtt = new RecentRtt();
        foreach (double rtt in new double[] { 105, 800, 95, 110, 100 }) recentRtt.Add(rtt);
        Check(recentRtt.Median() == 105 && PadCodec.DelayForNextScene(6, recentRtt.Median()) == 6,
            "scene median ignores a single RTT spike");
        foreach (double rtt in new double[] { 180, 190, 200 }) recentRtt.Add(rtt);
        Check(recentRtt.Median() == 180 && PadCodec.DelayForNextScene(6, recentRtt.Median()) == 8,
            "scene median evicts oldest samples and responds to sustained RTT increases");
        recentRtt.Clear();
        Check(recentRtt.Median() == -1, "cleared RTT window has no samples");
        recentRtt.Add(43);
        Check(recentRtt.Median() == 43, "cleared RTT window does not reuse an earlier connection's samples");

        // FNV is stable.
        Check(Fnv.Add(Fnv.Seed, "abc") == Fnv.Add(Fnv.Seed, "abc") && Fnv.Add(Fnv.Seed, "abc") != Fnv.Add(Fnv.Seed, "abd"), "fnv");

        // TCP framing over loopback: order, large payload, close detection.
        string error;
        NetHost host = NetHost.Listen(28199, out error);
        Check(host != null, "listen " + error);
        if (host != null)
        {
            NetLink client = NetLink.Connect("127.0.0.1", 28199, 3000, out error);
            Check(client != null, "connect " + error);
            NetLink server = null;
            for (int i = 0; i < 200 && server == null; i++) { server = host.TryAccept(); Thread.Sleep(5); }
            Check(server != null, "accept");
            if (client != null && server != null)
            {
                for (int i = 0; i < 1000; i++) client.Send(Msg.Input, PadCodec.Encode(1, i, p));
                byte[] big = new byte[100000];
                big[99999] = 42;
                client.Send(Msg.DataFix, big);
                int next = 0; bool bigOk = false;
                DateTime until = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < until && !bigOk)
                {
                    NetMessage m;
                    while (server.TryReceive(out m))
                    {
                        if (m.Type == Msg.Input) { PadCodec.Decode(m.Body, out e, out f); if (f == next) next++; }
                        else if (m.Type == Msg.DataFix) bigOk = m.Body.Length == 100000 && m.Body[99999] == 42;
                    }
                    Thread.Sleep(1);
                }
                Check(next == 1000, "ordered inputs " + next);
                Check(bigOk, "large frame");
                client.Close("test");
                until = DateTime.UtcNow.AddSeconds(3);
                NetMessage dummy;
                while (DateTime.UtcNow < until && server.Connected) { server.TryReceive(out dummy); Thread.Sleep(5); }
                Check(!server.Connected, "close detected");
            }

            NetLink sender = NetLink.Connect("127.0.0.1", 28199, 3000, out error);
            NetLink receiver = null;
            for (int i = 0; i < 200 && receiver == null; i++) { receiver = host.TryAccept(); Thread.Sleep(5); }
            Check(sender != null && receiver != null, "accept queue limit test");
            if (sender != null && receiver != null)
            {
                byte[] payload = new byte[12 * 1024 * 1024];
                for (int i = 0; i < 3; i++) sender.Send(Msg.DataFix, payload);
                DateTime until = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < until && (receiver.Connected || sender.Connected)) Thread.Sleep(5);
                Check(!receiver.Connected && receiver.CloseReason.EndsWith("queue") && receiver.Pending == 0, "queue limit releases queued messages");
                Check(!sender.Connected, "queue limit closes the TCP socket");
            }
            if (sender != null) sender.Close("test");
            if (receiver != null) receiver.Close("test");
            host.Stop();
        }

        // Addresses shown to the player.
        NetKind k;
        Check(NetAddresses.Classify("Intel Ethernet | Ethernet", new byte[] { 192, 168, 1, 20 }, true, out k) && k == NetKind.Lan, "lan");
        Check(NetAddresses.Classify("Famatech Radmin VPN Ethernet Adapter", new byte[] { 26, 1, 2, 3 }, false, out k) && k == NetKind.Radmin, "radmin");
        Check(NetAddresses.Classify("Tailscale Tunnel | Tailscale", new byte[] { 100, 101, 2, 3 }, false, out k) && k == NetKind.Tailscale, "tailscale");
        Check(NetAddresses.Classify("ZeroTier Virtual Port", new byte[] { 10, 147, 0, 5 }, false, out k) && k == NetKind.ZeroTier, "zerotier");
        Check(!NetAddresses.Classify("Hyper-V Virtual Ethernet Adapter | vEthernet (WSL)", new byte[] { 172, 20, 0, 1 }, false, out k), "hyper-v hidden");
        Check(!NetAddresses.Classify("VirtualBox Host-Only Ethernet Adapter", new byte[] { 192, 168, 56, 1 }, false, out k), "virtualbox hidden");
        Check(!NetAddresses.Classify("Intel Wi-Fi | Wi-Fi", new byte[] { 169, 254, 3, 4 }, false, out k), "link-local hidden");
        Check(!NetAddresses.Classify("Intel Wi-Fi | Wi-Fi", new byte[] { 8, 8, 8, 8 }, true, out k), "public nic not lan");
        System.Collections.Generic.List<NetAddress> picked = NetAddresses.Pick(new System.Collections.Generic.List<NetAddress>(new NetAddress[] {
            new NetAddress(NetKind.Radmin, IPAddress.Parse("26.1.2.3"), false), new NetAddress(NetKind.Lan, IPAddress.Parse("192.168.56.1"), false),
            new NetAddress(NetKind.Lan, IPAddress.Parse("192.168.1.20"), true) }));
        Check(picked.Count == 2 && picked[0].Address.ToString() == "192.168.1.20" && picked[1].Kind == NetKind.Radmin, "pick one per kind, gateway first");
        Check(NetAddresses.IsPublic("203.0.113.7") && !NetAddresses.IsPublic("100.70.1.1") && !NetAddresses.IsPublic("192.168.0.2") && !NetAddresses.IsPublic("") && !NetAddresses.IsPublic("0.0.0.0"), "public ip");

        // UPnP parsing.
        string desc = "<?xml version=\"1.0\"?><root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device><serviceList>" +
            "<service><serviceType>urn:schemas-upnp-org:service:Layer3Forwarding:1</serviceType><controlURL>/l3f</controlURL></service>" +
            "<service><serviceType>urn:schemas-upnp-org:service:WANPPPConnection:1</serviceType><controlURL>/ppp</controlURL></service>" +
            "<service><serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType><controlURL>ctl/IPConn</controlURL></service>" +
            "</serviceList></device></root>";
        var services = PortOpener.Services(desc, "http://192.168.1.1:5000/rootDesc.xml");
        Check(services.Count == 2 && services[0].Value == "http://192.168.1.1:5000/ctl/IPConn" && services[1].Value == "http://192.168.1.1:5000/ppp", "upnp services " + services.Count);
        Check(PortOpener.Header("HTTP/1.1 200 OK\r\nCache-Control: max-age=120\r\nLocation: http://192.168.1.1:1900/igd.xml\r\n\r\n", "LOCATION") == "http://192.168.1.1:1900/igd.xml", "ssdp location");
        string fault = "<s:Envelope><s:Body><s:Fault><detail><UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\"><errorCode>718</errorCode></UPnPError></detail></s:Fault></s:Body></s:Envelope>";
        Check(PortOpener.ErrorCode(fault, 500) == 718 && PortOpener.ErrorCode("", 404) == 404, "soap error code");
        Check(PortOpener.Tag("<u:GetExternalIPAddressResponse><NewExternalIPAddress>203.0.113.7</NewExternalIPAddress></u:GetExternalIPAddressResponse>", "NewExternalIPAddress") == "203.0.113.7", "external ip tag");
        int status;
        string chunked = PortOpener.ParseResponse(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n6\r\n world\r\n0\r\n\r\n"), out status);
        Check(status == 200 && chunked == "hello world", "http chunked");
        Check(PortOpener.ParseResponse(System.Text.Encoding.ASCII.GetBytes("HTTP/1.0 500 Internal Server Error\r\nContent-Length: 3\r\n\r\nabc"), out status) == "abc" && status == 500, "http plain");

        // Desync classification (reproduces real 2-PC logs: soft rng/sm vs hard hp/pos/scene/fx).
        bool fatalHp;
        string baseA = "f=1560 fx=1560 sc=scene_level_mouse rng=386b8384 p1=439f1556,c37f7899,hp3,sm41f9666c p2=4381aaa3,c3847f98,hp2,sm41fac000";
        string softRng = "f=1560 fx=1560 sc=scene_level_mouse rng=4134988f p1=439f1556,c37f7899,hp3,sm41f9666c p2=4381aaa3,c3847f98,hp2,sm41fac000";
        string softSm = "f=1560 fx=1560 sc=scene_level_mouse rng=386b8384 p1=439f1556,c37f7899,hp3,sm41cea012 p2=4381aaa3,c3847f98,hp2,sm41fac000";
        string hardHpAlive = "f=1560 fx=1560 sc=scene_level_mouse rng=386b8384 p1=439f1556,c37f7899,hp3,sm41f9666c p2=4381aaa3,c3847f98,hp1,sm41fac000";
        string hardHpFatal = "f=1560 fx=1560 sc=scene_level_mouse rng=386b8384 p1=439f1556,c37f7899,hp3,sm41f9666c p2=4381aaa3,c3847f98,hp0,sm41fac000";
        string hardPos = "f=1560 fx=1560 sc=scene_level_mouse rng=386b8384 p1=439f1556,c37f7899,hp3,sm41f9666c p2=44100000,c3847f98,hp2,sm41fac000";
        string hardScene = "f=1560 fx=1560 sc=scene_map_world_1 rng=386b8384 p1=439f1556,c37f7899,hp3,sm41f9666c p2=4381aaa3,c3847f98,hp2,sm41fac000";
        string hardFx = "f=1560 fx=1561 sc=scene_level_mouse rng=386b8384 p1=439f1556,c37f7899,hp3,sm41f9666c p2=4381aaa3,c3847f98,hp2,sm41fac000";
        Check(DesyncClassifier.Classify(baseA, baseA, out fatalHp) == DesyncKind.None && !fatalHp, "desync none");
        Check(DesyncClassifier.Classify(baseA, softRng, out fatalHp) == DesyncKind.Soft && !fatalHp, "desync soft rng");
        Check(DesyncClassifier.Classify(baseA, softSm, out fatalHp) == DesyncKind.Soft && !fatalHp, "desync soft sm");
        // 1-ULP float32 SuperMeter rounding (real 2-PC log: 0x4096cccd vs 0x4096cccc = 4.7125001 vs 4.7124996) needs no snapshot.
        string trainSmA = "f=360 fx=360 sc=scene_level_train rng=788818e6 p1=c40baaa9,c3578e68,hp3,sm40590000 p2=c3e10000,c37cff5c,hp3,sm4096cccd";
        string trainSmUlp = trainSmA.Replace("sm4096cccd", "sm4096cccc");
        string trainSmSpreadHit = trainSmA.Replace("sm4096cccd", "sm40995c29"); // +0.0775 (1 Spreadshot hit)
        string trainSmNan = trainSmA.Replace("sm4096cccd", "sm7fc00000");
        Check(DesyncClassifier.Classify(trainSmA, trainSmUlp, out fatalHp) == DesyncKind.None && !fatalHp, "super meter 1-ULP rounding needs no snapshot");
        Check(DesyncClassifier.Classify(trainSmA, trainSmSpreadHit, out fatalHp) == DesyncKind.Soft && !fatalHp, "super meter single Spreadshot hit is soft");
        Check(DesyncClassifier.Classify(trainSmA, trainSmNan, out fatalHp) == DesyncKind.Soft && !fatalHp, "super meter NaN is soft");
        string tutorial = "f=6960 fx=6960 sc=scene_level_tutorial rng=f99ae707 p1=430bfffd,c3897f9e,hp3,sm00000000 p2=c3405564,c3897f9e,hp3,sm00000000";
        string tutorialPeer = tutorial.Replace("430bfffd,c3897f9e", "430bfffd,c3897f9d");
        Check(DesyncClassifier.Classify(tutorial, tutorialPeer, out fatalHp) == DesyncKind.None && !fatalHp, "tutorial position rounding needs no snapshot");
        Check(DesyncClassifier.Classify(tutorial, tutorialPeer.Replace("rng=f99ae707", "rng=f99ae708"), out fatalHp) == DesyncKind.Soft, "rng mismatch still corrected with position rounding");
        string moved = "f=60 fx=60 sc=scene_level_tutorial rng=f99ae707 p1=00000000,00000000,hp3,sm00000000 p2=-";
        Check(DesyncClassifier.Classify(moved, moved.Replace("p1=00000000", "p1=3c23d70a"), out fatalHp) == DesyncKind.None && !fatalHp,
            "0.01 world units are rounding noise");
        Check(DesyncClassifier.Classify(moved, moved.Replace("p1=00000000", "p1=3f800000"), out fatalHp) == DesyncKind.Soft && !fatalHp,
            "one world unit of position drift is soft");
        Check(DesyncClassifier.Classify(moved, moved.Replace("p1=00000000", "p1=41c80000"), out fatalHp) == DesyncKind.Soft && !fatalHp,
            "25 world units of position drift are still soft");
        Check(DesyncClassifier.Classify(moved, moved.Replace("p1=00000000", "p1=41c80001"), out fatalHp) == DesyncKind.Hard && !fatalHp,
            "position drift above 25 world units is structural");
        Check(DesyncClassifier.Classify(baseA, hardHpAlive, out fatalHp) == DesyncKind.Hard && !fatalHp, "desync hard hp alive");
        Check(DesyncClassifier.Classify(baseA, hardHpFatal, out fatalHp) == DesyncKind.Hard && fatalHp, "desync hard hp fatal");
        Check(DesyncClassifier.Classify(baseA, hardPos, out fatalHp) == DesyncKind.Hard && !fatalHp, "desync hard pos");
        Check(DesyncClassifier.Classify(baseA, hardScene, out fatalHp) == DesyncKind.Hard, "desync hard scene");
        Check(DesyncClassifier.Classify(baseA, hardFx, out fatalHp) == DesyncKind.Hard, "desync hard fx");

        // HardDesyncTracker escalation: soft never triggers; fatal hp triggers on 2nd; other hard on 3rd; match resets.
        HardDesyncTracker tracker = new HardDesyncTracker();
        Check(!tracker.OnMismatch(DesyncKind.Soft, false) && !tracker.OnMismatch(DesyncKind.Soft, false), "tracker ignores soft");
        Check(!tracker.OnMismatch(DesyncKind.Hard, false) && !tracker.OnMismatch(DesyncKind.Hard, false) && tracker.OnMismatch(DesyncKind.Hard, false), "tracker 3 hard");
        tracker.OnMatch();
        Check(tracker.ConsecutiveHard == 0, "tracker reset on match");
        Check(!tracker.OnMismatch(DesyncKind.Hard, true) && tracker.OnMismatch(DesyncKind.Hard, true), "tracker 2 fatal hp");

        // Clipboard IP sanitize and primary host IP pick.
        Check(IpUtil.SanitizeIp("  203.0.113.7 \r\n", 21) == "203.0.113.7", "sanitize plain ip");
        Check(IpUtil.SanitizeIp("INTERNET: 203.0.113.7:28148 (PORT OPENED)", 21) == "203.0.113.7:28148", "sanitize labeled ip:port");
        Check(IpUtil.SanitizeIp("RADMIN 26.12.34.56", 21) == "26.12.34.56", "sanitize vpn label");
        Check(IpUtil.SanitizeIp("not an ip at all", 21) == "", "sanitize garbage");
        var sampleAddrs = new System.Collections.Generic.List<NetAddress>(new NetAddress[] {
            new NetAddress(NetKind.Lan, IPAddress.Parse("192.168.1.20"), true),
            new NetAddress(NetKind.Radmin, IPAddress.Parse("26.12.34.56"), false)
        });
        Check(IpUtil.PickCopyIp(PortState.Open, "203.0.113.7", 28147, 28147, sampleAddrs) == "203.0.113.7", "pick upnp public ip");
        Check(IpUtil.PickCopyIp(PortState.Open, "203.0.113.7", 28149, 28147, sampleAddrs) == "203.0.113.7:28149", "pick upnp alt port");
        Check(IpUtil.PickCopyIp(PortState.Failed, "", 0, 28147, sampleAddrs) == "26.12.34.56", "pick vpn over lan");
        var lanOnly = new System.Collections.Generic.List<NetAddress>(new NetAddress[] { new NetAddress(NetKind.Lan, IPAddress.Parse("192.168.1.20"), true) });
        Check(IpUtil.PickCopyIp(PortState.Failed, "", 0, 28147, lanOnly) == "192.168.1.20", "pick lan fallback");
        Check(Msg.Resync == 14 && Msg.Pending == 15, "new msg ids");

        // DetWaitClock: identical frame count regardless of process uptime, zero/NaN, and pauses (dt=0).
        float dt60 = 1f / 60f;
        DetWaitClock w0 = new DetWaitClock(0f);
        Check(!w0.Step(dt60), "detwait 0s finishes on first step");
        DetWaitClock wNan = new DetWaitClock(float.NaN);
        Check(!wNan.Step(dt60), "detwait nan finishes on first step");
        DetWaitClock wQuarterA = new DetWaitClock(0.25f), wQuarterB = new DetWaitClock(0.25f);
        int fA = 0, fB = 0;
        while (wQuarterA.Step(dt60) && fA < 100) fA++;
        // Paused frames (dt == 0) must not advance the clock.
        Check(wQuarterB.Step(0f) && wQuarterB.Step(0f), "detwait paused");
        while (wQuarterB.Step(dt60) && fB < 100) fB++;
        Check(fA == fB && (fA == 14 || fA == 15), "detwait 0.25s deterministic " + fA + " vs " + fB);
        DetWaitClock w1s = new DetWaitClock(1.0f);
        int f1 = 0;
        while (w1s.Step(dt60) && f1 < 200) f1++;
        Check(f1 >= 59 && f1 <= 60, "detwait 1s frame count " + f1);

        // DetAudioWait: fixed frame count from clip length, safe fallback on missing/NaN, independent coroutines, reset.
        Check(DetAudioWait.FramesForSeconds(0.5f) == 30 && DetAudioWait.FramesForSeconds(0f) == 60 && DetAudioWait.FramesForSeconds(float.NaN) == 60, "detaudio frames");
        DetAudioWait aw = new DetAudioWait();
        object coroA = new object(), coroB = new object();
        int awA = 0;
        while (aw.Step(coroA, 0.25f) && awA < 100) awA++;
        Check(awA == 15, "detaudio 0.25s = 15 frames");
        Check(aw.Step(coroB, 0.05f) && aw.Step(coroB, 0.05f) && aw.Step(coroB, 0.05f) && !aw.Step(coroB, 0.05f), "detaudio 0.05s = 3 frames");
        Check(!aw.Step(null, 1f), "detaudio null coroutine");
        Check(aw.Step(coroA, 0.1f), "detaudio restarts after completion");
        aw.Reset();
        int awAfterReset = 0;
        while (aw.Step(coroA, 0.1f) && awAfterReset < 100) awAfterReset++;
        Check(awAfterReset == 6, "detaudio reset clears partial countdown");

        Console.WriteLine((failures == 0 ? "PASS " : "FAIL ") + (checks - failures) + "/" + checks + " controlli coop");
        return failures == 0 ? 0 : 1;
    }
}
