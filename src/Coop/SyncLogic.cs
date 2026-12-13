using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace CupheadLanCoop
{
    public enum DesyncKind { None, Soft, Hard }

    // Pure, Unity-free classification of DesyncCheck detail lines and clipboard/IP helpers.
    // Detail format: "f=1560 fx=1560 sc=scene_level_mouse rng=386b8384 p1=439f1556,c37f7899,hp3,sm41f9666c p2=..."
    public static class DesyncClassifier
    {
        // The same position or SuperMeter can differ by a few float32 ULPs across runs/collision orders.
        // The smallest weapon hit in Cuphead adds 0.0775 SuperMeter (Spreadshot), far above 0.001f.
        const float PositionRoundingToleranceSq = 0.01f * 0.01f;
        const float HardPositionThresholdSq = 25f * 25f;
        const float SuperMeterRoundingTolerance = 0.001f;

        sealed class PlayerSnap
        {
            public bool Present, HasSm;
            public float X, Y, Sm;
            public int Hp = -1;
        }

        sealed class Snap
        {
            public string Fx = "", Scene = "", Rng = "";
            public PlayerSnap P1 = new PlayerSnap(), P2 = new PlayerSnap();
        }

        public static DesyncKind Classify(string localDetail, string remoteDetail, out bool fatalHpMismatch)
        {
            fatalHpMismatch = false;
            if (localDetail == remoteDetail) return DesyncKind.None;
            if (string.IsNullOrEmpty(localDetail) || string.IsNullOrEmpty(remoteDetail)) return DesyncKind.Hard;
            Snap a = Parse(localDetail), b = Parse(remoteDetail);
            if (a.Scene != b.Scene || a.Fx != b.Fx) return DesyncKind.Hard;
            bool p1Fatal, p2Fatal;
            DesyncKind p1 = ComparePlayer(a.P1, b.P1, out p1Fatal);
            DesyncKind p2 = ComparePlayer(a.P2, b.P2, out p2Fatal);
            fatalHpMismatch = p1Fatal || p2Fatal;
            if (p1 == DesyncKind.Hard || p2 == DesyncKind.Hard) return DesyncKind.Hard;
            if (p1 == DesyncKind.Soft || p2 == DesyncKind.Soft || a.Rng != b.Rng) return DesyncKind.Soft;
            return DesyncKind.None;
        }

        static DesyncKind ComparePlayer(PlayerSnap a, PlayerSnap b, out bool fatalHp)
        {
            fatalHp = false;
            if (a.Present != b.Present) { fatalHp = true; return DesyncKind.Hard; }
            if (!a.Present) return DesyncKind.None;
            if (a.Hp != b.Hp)
            {
                if ((a.Hp == 0 && b.Hp > 0) || (b.Hp == 0 && a.Hp > 0)) fatalHp = true;
                return DesyncKind.Hard;
            }
            float dx = a.X - b.X, dy = a.Y - b.Y;
            float distanceSq = dx * dx + dy * dy;
            if (float.IsNaN(distanceSq) || distanceSq > HardPositionThresholdSq) return DesyncKind.Hard;
            bool smMismatch = a.HasSm != b.HasSm || (a.HasSm && (float.IsNaN(a.Sm) || float.IsNaN(b.Sm) || Math.Abs(a.Sm - b.Sm) > SuperMeterRoundingTolerance));
            return distanceSq > PositionRoundingToleranceSq || smMismatch ? DesyncKind.Soft : DesyncKind.None;
        }

        static Snap Parse(string detail)
        {
            Snap s = new Snap();
            foreach (string tok in detail.Split(' '))
            {
                if (tok.StartsWith("fx=")) s.Fx = tok.Substring(3);
                else if (tok.StartsWith("sc=")) s.Scene = tok.Substring(3);
                else if (tok.StartsWith("rng=")) s.Rng = tok.Substring(4);
                else if (tok.StartsWith("p1=")) s.P1 = ParsePlayer(tok.Substring(3));
                else if (tok.StartsWith("p2=")) s.P2 = ParsePlayer(tok.Substring(3));
            }
            return s;
        }

        static PlayerSnap ParsePlayer(string value)
        {
            PlayerSnap p = new PlayerSnap();
            if (value == "-" || value.Length == 0) return p;
            string[] parts = value.Split(',');
            if (parts.Length < 2) return p;
            p.Present = true;
            p.X = HexToFloat(parts[0]);
            p.Y = HexToFloat(parts[1]);
            for (int i = 2; i < parts.Length; i++)
            {
                if (parts[i].StartsWith("hp")) int.TryParse(parts[i].Substring(2), out p.Hp);
                else if (parts[i].StartsWith("sm")) { p.HasSm = true; p.Sm = HexToFloat(parts[i].Substring(2)); }
            }
            return p;
        }

        static float HexToFloat(string hex)
        {
            try { return BitConverter.ToSingle(BitConverter.GetBytes(Convert.ToInt32(hex, 16)), 0); }
            catch { return float.NaN; }
        }
    }

    // Decides when a sustained hard desync should trigger an automatic scene resync instead of
    // letting the two PCs drift into separate worlds and eventually hit the 8-second barrier deadlock.
    public sealed class HardDesyncTracker
    {
        public int ConsecutiveHard { get; private set; }

        public void Reset() { ConsecutiveHard = 0; }

        public void OnMatch() { ConsecutiveHard = 0; }

        public bool OnMismatch(DesyncKind kind, bool fatalHpMismatch)
        {
            if (kind != DesyncKind.Hard) { ConsecutiveHard = 0; return false; }
            ConsecutiveHard++;
            return ConsecutiveHard >= 3 || (fatalHpMismatch && ConsecutiveHard >= 2);
        }
    }

    // Deterministic replacement for Unity WaitForSeconds: accumulates frame delta from 0 instead of
    // comparing against absolute Time.time (whose float32 ULP drift shifts WaitForSeconds by +/-1 frame
    // between PCs started at different times).
    public sealed class DetWaitClock
    {
        readonly float duration;
        float elapsed;

        public DetWaitClock(float seconds)
        {
            duration = float.IsNaN(seconds) ? 0f : seconds;
        }

        public bool Step(float dt)
        {
            if (dt > 0f) elapsed += dt;
            return elapsed < duration;
        }
    }

    // Deterministic frame countdown replacement for gameplay AudioManager.CheckIfPlaying loops
    // (such as Dr. Kahl's Robot magnetArmsIntro_cr), avoiding audio-hardware DSP timing drift between PCs.
    public sealed class DetAudioWait
    {
        const float FallbackSeconds = 1f;
        readonly Dictionary<object, int> remaining = new Dictionary<object, int>();

        public static int FramesForSeconds(float seconds)
        {
            if (float.IsNaN(seconds) || float.IsInfinity(seconds) || seconds <= 0f) seconds = FallbackSeconds;
            int frames = (int)Math.Round(seconds * 60.0);
            return frames < 1 ? 1 : frames;
        }

        public bool Step(object coroutine, float clipSeconds)
        {
            if (coroutine == null) return false;
            int left;
            if (!remaining.TryGetValue(coroutine, out left))
                left = FramesForSeconds(clipSeconds);
            if (left <= 0)
            {
                remaining.Remove(coroutine);
                return false;
            }
            remaining[coroutine] = left - 1;
            return true;
        }

        public void Reset() { remaining.Clear(); }
    }

    public static class IpUtil
    {
        const string Allowed = "0123456789.:";
        static readonly Regex Ipv4Pattern = new Regex(@"\b(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?::[0-9]{1,5})?\b");

        // Extracts a clean IPv4 (optional :port) from arbitrary clipboard text.
        public static string SanitizeIp(string raw, int maxLen)
        {
            if (string.IsNullOrEmpty(raw) || maxLen <= 0) return "";
            string trimmed = raw.Trim();
            if (trimmed.Length == 0) return "";
            Match m = Ipv4Pattern.Match(trimmed);
            if (m.Success)
            {
                string hit = m.Value;
                return hit.Length <= maxLen ? hit : hit.Substring(0, maxLen);
            }
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < trimmed.Length && sb.Length < maxLen; i++)
            {
                char c = trimmed[i];
                if (Allowed.IndexOf(c) >= 0) sb.Append(c);
            }
            return sb.ToString();
        }

        // Picks the best address to copy to clipboard for the host:
        // 1) public UPnP address if open, 2) VPN address (Radmin/Tailscale/ZeroTier/Hamachi), 3) LAN address.
        public static string PickCopyIp(PortState upnpState, string publicIp, int publicPort, int defaultPort, List<NetAddress> addrs)
        {
            if (upnpState == PortState.Open && !string.IsNullOrEmpty(publicIp))
            {
                string ip = publicIp.Trim();
                if (ip.Length > 0) return publicPort > 0 && publicPort != defaultPort ? ip + ":" + publicPort : ip;
            }
            if (addrs != null)
            {
                foreach (NetAddress a in addrs)
                    if (a != null && a.Address != null && a.Kind != NetKind.Lan) return a.Address.ToString();
                foreach (NetAddress a in addrs)
                    if (a != null && a.Address != null) return a.Address.ToString();
            }
            return "";
        }
    }
}
