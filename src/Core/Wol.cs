using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace TvPower.Core
{
    /// <summary>
    /// Wake-on-LAN for a TV in deep standby. After some hours asleep the Haier powers its system down and only the
    /// Wi-Fi chip stays up: it answers ARP but not TCP, so the remote protocol cannot reach it until a magic packet
    /// wakes it back to networked standby (screen still off; POWER then switches it on). In light standby the packet
    /// is ignored, so 'on' simply always sends one. The MAC is learned from the ARP table on each successful
    /// connection and kept in tv-mac.txt (Android uses a stable per-network random MAC, so it can be the only record).
    /// </summary>
    public static class Wol
    {
        static string MacFile => Store.PathOf("tv-mac.txt");

        public static byte[] KnownMac(Config cfg)
        {
            string text = cfg.Mac;
            if (string.IsNullOrEmpty(text) && File.Exists(MacFile)) text = File.ReadAllText(MacFile).Trim();
            return ParseMac(text);
        }

        /// <summary>Sends the magic packet to the TV's address and the broadcast addresses. False if no MAC is known.</summary>
        public static bool Send(Config cfg)
        {
            byte[] mac = KnownMac(cfg);
            if (mac == null) return false;
            byte[] packet = Enumerable.Repeat((byte)0xFF, 6).Concat(Enumerable.Repeat(mac, 16).SelectMany(m => m)).ToArray();
            using (var udp = new UdpClient { EnableBroadcast = true })
            {
                IPAddress ip = Resolve(cfg.Host);
                var targets = new System.Collections.Generic.List<IPAddress> { IPAddress.Broadcast };
                if (ip != null)
                {
                    targets.Add(ip);
                    byte[] b = ip.GetAddressBytes();
                    targets.Add(new IPAddress(new byte[] { b[0], b[1], b[2], 255 }));   // the /24 broadcast of a home LAN
                }
                foreach (IPAddress target in targets)
                    foreach (int port in new[] { 9, 7 })
                        try { udp.Send(packet, packet.Length, new IPEndPoint(target, port)); }
                        catch (SocketException) { }   // one unreachable target does not stop the others
            }
            return true;
        }

        /// <summary>Waits until the TV accepts TCP on the remote port. False when the deadline passes.</summary>
        public static bool WaitForPort(Config cfg, int port, TimeSpan within)
        {
            DateTime until = DateTime.UtcNow + within;
            while (DateTime.UtcNow < until)
            {
                using (var tcp = new TcpClient())
                {
                    try
                    {
                        var connect = tcp.ConnectAsync(cfg.Host, port);
                        if (connect.Wait(1000) && tcp.Connected) return true;
                    }
                    catch (AggregateException)
                    {
                        Thread.Sleep(500);   // refused or unreachable: the TV is still waking
                    }
                }
            }
            return false;
        }

        /// <summary>Records the TV's MAC from the ARP table, after a connection proved the TV is at cfg.Host.</summary>
        public static void Remember(Config cfg)
        {
            try
            {
                IPAddress ip = Resolve(cfg.Host);
                if (ip == null) return;
                var mac = new byte[6];
                uint len = 6;
                if (SendARP(BitConverter.ToUInt32(ip.GetAddressBytes(), 0), 0, mac, ref len) != 0 || len != 6) return;
                string text = string.Join(":", mac.Select(x => x.ToString("x2")));
                if (File.Exists(MacFile) && File.ReadAllText(MacFile).Trim() == text) return;
                File.WriteAllText(MacFile, text + Environment.NewLine);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is SocketException)
            {
                // Without a record 'on' cannot wake a deeply sleeping TV, but everything else still works.
            }
        }

        static IPAddress Resolve(string host)
        {
            if (IPAddress.TryParse(host, out IPAddress ip)) return ip;
            try
            {
                return Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            }
            catch (SocketException)
            {
                return null;
            }
        }

        static byte[] ParseMac(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string hex = new string(text.Where(Uri.IsHexDigit).ToArray());
            if (hex.Length != 12) return null;
            return Enumerable.Range(0, 6).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
        }

        [DllImport("iphlpapi.dll")]
        static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint macAddrLen);
    }
}
