using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using TvPower.Core;

namespace TvPower.Cli
{
    static class Program
    {
        const string Usage = @"tvpower - power the TV over the Android TV remote protocol (paired once, TLS)

  tvpower monitors               the displays in the Windows layout and their tv_edid values
  tvpower status                 power state and the app in front
  tvpower on | off               press POWER, only if the TV is not already in that state
  tvpower off-pc                 switch off only while an HDMI input (pc_app) is in front
  tvpower key <name|number>      one key: POWER, HOME, BACK, TV_INPUT_HDMI_2, VOLUME_UP, 26, ...
  tvpower pair [--code-file F]   pair with the TV: type the code it shows (or write it into file F)

Settings: tvpower.conf beside the exe; host= and tv_edid= are required, pc_app=, client_name=, tv_mac= optional.
Exit codes: 0 done, 1 failed (worth retrying), 2 usage or tvpower.conf, 3 needs pairing.";

        static readonly Dictionary<string, int> Keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["POWER"] = 26, ["HOME"] = 3, ["BACK"] = 4, ["MENU"] = 82, ["SETTINGS"] = 176,
            ["DPAD_UP"] = 19, ["DPAD_DOWN"] = 20, ["DPAD_LEFT"] = 21, ["DPAD_RIGHT"] = 22, ["DPAD_CENTER"] = 23,
            ["VOLUME_UP"] = 24, ["VOLUME_DOWN"] = 25, ["VOLUME_MUTE"] = 164, ["TV_INPUT"] = 178,
            ["TV_INPUT_HDMI_1"] = 243, ["TV_INPUT_HDMI_2"] = 244, ["TV_INPUT_HDMI_3"] = 245, ["TV_INPUT_HDMI_4"] = 246,
        };

        static int Main(string[] args)
        {
            if (args.Length == 0) return Fail(Usage, 2);
            Console.OutputEncoding = System.Text.Encoding.UTF8;   // tvwatch reads these pipes as UTF-8
            try
            {
                string command = args[0].ToLowerInvariant();
                if (command == "monitors")
                    return args.Length == 1 ? ListMonitors() : Fail(Usage, 2);
                Config cfg = Config.Load();
                cfg.RequireHost();
                switch (command)
                {
                    case "status" when args.Length == 1:
                        using (var r = TvRemote.Connect(cfg, needApp: true))
                            Console.WriteLine($"is_on={r.IsOn} current_app={r.CurrentApp} device={r.Vendor} {r.Model} {r.Version}");
                        return 0;
                    case "on" when args.Length == 1:
                        Console.WriteLine(Power(cfg, true, false));
                        return 0;
                    case "off" when args.Length == 1:
                        Console.WriteLine(Power(cfg, false, false));
                        return 0;
                    case "off-pc" when args.Length == 1:
                        Console.WriteLine(Power(cfg, false, true));
                        return 0;
                    case "key" when args.Length == 2:
                        string name = args[1].StartsWith("KEYCODE_", StringComparison.OrdinalIgnoreCase) ? args[1].Substring(8) : args[1];
                        if (!Keys.TryGetValue(name, out int code) && !(int.TryParse(name, out code) && code > 0))
                            return Fail($"unknown key '{args[1]}': use one of {string.Join(", ", Keys.Keys)}, or an Android key code number", 2);
                        using (var r = TvRemote.Connect(cfg))
                        {
                            r.SendKey(code);
                            Thread.Sleep(1000);   // let the press reach the TV before the session closes
                        }
                        Console.WriteLine("sent " + args[1]);
                        return 0;
                    case "pair" when args.Length == 1:
                        Pairing.Run(cfg, () => { Console.Write("code shown on the TV: "); return Console.ReadLine(); }, Console.WriteLine);
                        return 0;
                    case "pair" when args.Length == 3 && args[1] == "--code-file":
                        Pairing.Run(cfg, () => WaitForCode(args[2]), Console.WriteLine);
                        return 0;
                    default:
                        return Fail(Usage, 2);
                }
            }
            catch (NeedPairingException e)
            {
                return Fail(e.Message, 3);
            }
            catch (ConfigException e)
            {
                return Fail(e.Message, 2);
            }
            catch (Exception e)
            {
                Exception root = e is AggregateException ? e.GetBaseException() : e;
                return Fail(root.Message, 1);
            }
        }

        /// <summary>
        /// POWER is the only power key this TV honours over the remote protocol (WAKEUP and SLEEP are ignored), and it
        /// toggles, so it is pressed only when the state differs.
        /// After hours in standby the TV drops off the network (deep standby): 'on' wakes it with Wake-on-LAN first
        /// (always sent; ignored in light standby), and 'off' treats a TV that does not answer as already off.
        /// </summary>
        static string Power(Config cfg, bool wantOn, bool onlyIfPc)
        {
            string woke = "";
            if (wantOn)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool sent = Wol.Send(cfg);
                if (!Wol.WaitForPort(cfg, TvRemote.Port, TimeSpan.FromSeconds(sent ? 20 : 5)))
                    throw new IOException(sent
                        ? "the TV did not answer within 20 s of Wake-on-LAN"
                        : "no answer from the TV, and no MAC is known for Wake-on-LAN: run 'tvpower status' once while the TV is on");
                if (sw.ElapsedMilliseconds > 1500) woke = $" (woke from deep standby in {sw.ElapsedMilliseconds / 1000.0:0.0} s)";
            }
            else if (!Wol.WaitForPort(cfg, TvRemote.Port, TimeSpan.FromSeconds(3)))
            {
                return "already off: deep standby, no answer on the network";
            }
            using (var r = TvRemote.Connect(cfg, needApp: onlyIfPc))
            {
                if (r.IsOn == wantOn) return "already " + (wantOn ? "on" : "off") + woke;
                string note = "";
                if (!wantOn && onlyIfPc)
                {
                    // Without the app in front it is unknown whether the PC is on screen: fail, so tvwatch retries.
                    if (r.CurrentApp.Length == 0) throw new IOException("the TV did not report the app in front");
                    // Remote Service 7.1 (seen 2026-12-14) reports itself instead of the app in front. The layout
                    // left the TV, so switch off rather than leave it on forever.
                    if (r.CurrentApp == TvRemote.RemoteServiceApp) note = " (app in front unknown: the TV reports only its remote service)";
                    else if (r.CurrentApp != cfg.PcApp) return $"left on: {r.CurrentApp} is in front";
                }
                r.SendKey(TvRemote.KeyPower);
                Thread.Sleep(1000);
                return "sent POWER to switch " + (wantOn ? "on" : "off") + woke + note;
            }
        }

        static int ListMonitors()
        {
            Config cfg;
            try
            {
                cfg = Config.Load();
            }
            catch (ConfigException e)
            {
                // This is the command that helps fix tvpower.conf, so a broken file must not stop it.
                Console.Error.WriteLine(e.Message);
                cfg = new Config();
            }
            var monitors = Displays.Active();
            if (monitors == null) return Fail("Windows did not report the display layout (it may be changing): try again", 1);
            Console.WriteLine("Displays in the active Windows layout (the TV must be in it):");
            foreach (Display m in monitors)
            {
                if (!m.Readable)
                {
                    Console.WriteLine("  (Windows could not identify this display)");
                    continue;
                }
                string mark = cfg.HasEdid && m.IsTv(cfg) ? "   <- tv_edid in tvpower.conf" : "";
                string name = m.Name.Length > 0 ? m.Name : "(no name)";
                Console.WriteLine($"  {name,-24} {m.Connection,-12} tv_edid={m.Manufacturer}/{m.Product}  ({m.Vendor}){mark}");
            }
            if (!cfg.HasEdid) Console.WriteLine("Copy the TV's tv_edid=... line into tvpower.conf.");
            return 0;
        }

        static string WaitForCode(string file)
        {
            Console.WriteLine($"waiting up to 3 minutes for the code in {file}");
            DateTime until = DateTime.UtcNow.AddMinutes(3);
            while (DateTime.UtcNow < until)
            {
                try
                {
                    // Wait for the whole code: the writer may still be writing, or hold the file open.
                    string code = File.Exists(file) ? File.ReadAllText(file).Trim() : "";
                    if (code.Length == 6)
                    {
                        File.Delete(file);
                        return code;
                    }
                }
                catch (IOException)
                {
                }
                Thread.Sleep(500);
            }
            throw new TimeoutException("no code in " + file + " within 3 minutes");
        }

        static int Fail(string message, int code)
        {
            Console.Error.WriteLine(message);
            return code;
        }
    }
}
