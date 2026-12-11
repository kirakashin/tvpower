using System;
using System.IO;
using System.Linq;
using System.Text;

namespace TvPower.Core
{
    /// <summary>Everything lives beside the exes: settings, the pairing key, pinned TV certificates, the log.</summary>
    public static class Store
    {
        public static readonly string Dir = AppDomain.CurrentDomain.BaseDirectory;
        public static string PathOf(string name) => Path.Combine(Dir, name);

        public const string ClientPfx = "client.pfx";
        public const string ConfFile = "tvpower.conf";
    }

    /// <summary>A problem in tvpower.conf: retrying does not help, the file has to be fixed.</summary>
    public sealed class ConfigException : Exception
    {
        public ConfigException(string message) : base($"{Store.ConfFile}: {message}") { }
    }

    /// <summary>
    /// tvpower.conf beside the exes: key=value lines; # starts a comment, on its own line or after a value.
    /// host= and tv_edid= have no default (they are this TV's address and this TV's monitor identity); the rest do.
    /// </summary>
    public sealed class Config
    {
        public string Host = "";
        public ushort EdidManufacturer, EdidProduct;   // as Windows reports them; 'tvpower monitors' lists them
        public string PcApp = "com.mediatek.wwtv.tvcenter";   // HDMI inputs show in the Live TV app (MediaTek TVs)
        public string ClientName = "tvpower";
        public string Mac = "";   // for Wake-on-LAN; empty: learned automatically into tv-mac.txt

        public bool HasEdid => EdidManufacturer != 0 || EdidProduct != 0;

        public void RequireHost()
        {
            if (Host.Length == 0) throw new ConfigException("host= is not set: write the TV's IP address there");
        }

        public void RequireEdid()
        {
            if (!HasEdid) throw new ConfigException("tv_edid= is not set: 'tvpower monitors' shows the value for the TV");
        }

        public static Config Load()
        {
            var c = new Config();
            string path = Store.PathOf(Store.ConfFile);
            if (!File.Exists(path)) return c;
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                int hash = raw.IndexOf('#');   // no value here ever contains '#'
                string line = (hash >= 0 ? raw.Substring(0, hash) : raw).Trim();
                if (line.Length == 0) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) throw new ConfigException($"expected key=value, got '{line}'");
                string key = line.Substring(0, eq).Trim().ToLowerInvariant(), value = line.Substring(eq + 1).Trim();
                switch (key)
                {
                    case "host": c.Host = value; break;
                    case "tv_edid":
                        string[] parts = value.Split('/');
                        if (parts.Length != 2 || !ushort.TryParse(parts[0].Trim(), out c.EdidManufacturer)
                                              || !ushort.TryParse(parts[1].Trim(), out c.EdidProduct))
                            throw new ConfigException("tv_edid is manufacturer/product as 'tvpower monitors' shows it, e.g. 17698/48");
                        break;
                    case "pc_app": c.PcApp = value; break;
                    case "client_name":
                        // It becomes the certificate's CN and DNS name: keep to characters that need no escaping there.
                        if (value.Length == 0 || value.Length > 63 || !value.All(ch => ch < 128 && (char.IsLetterOrDigit(ch) || ch == '-')))
                            throw new ConfigException("client_name is 1-63 Latin letters, digits and '-'");
                        c.ClientName = value;
                        break;
                    case "tv_mac":
                        if (value.Count(Uri.IsHexDigit) != 12 || value.Any(ch => !Uri.IsHexDigit(ch) && ch != ':' && ch != '-'))
                            throw new ConfigException("tv_mac is 6 hex bytes, e.g. aa:bb:cc:dd:ee:ff");
                        c.Mac = value;
                        break;
                    default: throw new ConfigException($"unknown key '{key}'");
                }
            }
            return c;
        }
    }

    /// <summary>A small size-capped log: at 200 KB the file moves to .1 (replacing the older one).</summary>
    public static class Log
    {
        const long MaxBytes = 200_000;
        static readonly object Gate = new object();
        public static string File = Store.PathOf("tvwatch.log");

        /// <summary>Text from tvpower (and so from the TV) on one line: control characters become spaces, at most 300 chars.</summary>
        public static string Clean(string s)
        {
            var sb = new StringBuilder(Math.Min(s.Length, 300));
            foreach (char ch in s.Trim())
            {
                if (sb.Length == 300) return sb.Append('…').ToString();
                sb.Append(char.IsControl(ch) ? ' ' : ch);
            }
            return sb.ToString();
        }

        public static void Write(string message)
        {
            lock (Gate)
            {
                try
                {
                    var info = new FileInfo(File);
                    if (info.Exists && info.Length > MaxBytes)
                    {
                        string old = File + ".1";
                        if (System.IO.File.Exists(old)) System.IO.File.Delete(old);
                        System.IO.File.Move(File, old);
                    }
                    System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}", Encoding.UTF8);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // A log that cannot be written must not stop the watcher.
                }
            }
        }
    }
}
