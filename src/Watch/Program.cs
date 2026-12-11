using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using TvPower.Core;

namespace TvPower.Watch
{
    /// <summary>
    /// Follows the Windows display layout and powers the TV with it, without touching the app that switches layouts.
    /// The TV joins the layout -> on; it leaves -> off, but only while an HDMI input is in front, so a TV someone is
    /// using for an app stays on. Only changes act: starting the watcher does nothing to the TV.
    ///
    /// No polling: a hidden top-level window waits for WM_DISPLAYCHANGE (message-only windows do not get that
    /// broadcast). After each one the layout is read a few times while it settles, and a change counts once two
    /// reads in a row agree. Between events the thread sits in GetMessage and uses no CPU.
    /// </summary>
    static class Program
    {
        const uint WM_DISPLAYCHANGE = 0x007E, WM_TIMER = 0x0113;
        const uint WM_SWITCH_FAILED = 0x8000 + 1;   // WM_APP + 1, posted by the switch thread; wParam = the state it failed to reach
        static readonly uint[] RecheckMs = { 700, 1500, 3000, 6000 };
        const int ConfirmReads = 2;
        const int ExtraTimerId = 100, MaxExtraReads = 3, ExtraReadMs = 1000;

        // Touched only on the window thread.
        static Config cfg;
        static IntPtr window;
        static bool state;
        static bool? pending;
        static int seen, extraReads;
        static readonly Stopwatch SinceChange = new Stopwatch();   // time since the last WM_DISPLAYCHANGE, for the log
        static readonly BlockingCollection<bool> Switches = new BlockingCollection<bool>();
        static readonly WndProc Proc = WindowProc;   // kept alive: Windows holds a pointer to it

        [STAThread]
        static int Main()
        {
            using (var mutex = new Mutex(true, @"Local\tvwatch", out bool first))
            {
                if (!first)
                {
                    Log.Write("another tvwatch is running; exiting");
                    return 0;
                }
                try
                {
                    cfg = Config.Load();
                    cfg.RequireEdid();
                }
                catch (Exception e)
                {
                    Log.Write(e is ConfigException ? e.Message : $"{Store.ConfFile}: {e.Message}");   // ConfigException already names the file
                    return 1;
                }
                bool? now;
                for (int tries = 1; (now = Displays.TvInLayout(cfg)) == null; tries++)
                {
                    if (tries == 20) Log.Write("Windows does not report the display layout yet; still waiting");
                    Thread.Sleep(1000);
                }
                state = now.Value;
                new Thread(SwitchLoop) { IsBackground = true, Name = "tv-switch" }.Start();

                IntPtr hinst = GetModuleHandleW(null);
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEXW)),
                    lpfnWndProc = Proc,
                    hInstance = hinst,
                    lpszClassName = "tvwatch",
                };
                if (RegisterClassExW(ref wc) == 0)
                {
                    Log.Write("RegisterClassEx failed: " + Marshal.GetLastWin32Error());
                    return 1;
                }
                window = CreateWindowExW(0, "tvwatch", "tvwatch", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hinst, IntPtr.Zero);
                if (window == IntPtr.Zero)
                {
                    Log.Write("CreateWindowEx failed: " + Marshal.GetLastWin32Error());
                    return 1;
                }
                Log.Write($"started (C#, event-driven); TV in layout: {state}");
                while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
                return 0;
            }
        }

        static IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            // An exception escaping a window procedure would end the process without a word in the log.
            try
            {
                if (msg == WM_DISPLAYCHANGE)
                {
                    long l = lParam.ToInt64();
                    Log.Write($"display change: {l & 0xFFFF}x{(l >> 16) & 0xFFFF}");
                    SinceChange.Restart();
                    pending = null;   // reads from an earlier change must not count toward this one
                    seen = 0;
                    extraReads = 0;
                    KillTimer(hwnd, (UIntPtr)ExtraTimerId);
                    for (int i = 0; i < RecheckMs.Length; i++)
                        SetTimer(hwnd, (UIntPtr)(uint)(i + 1), RecheckMs[i], IntPtr.Zero);   // re-arming an id restarts it
                    return IntPtr.Zero;
                }
                if (msg == WM_TIMER)
                {
                    ulong id = (ulong)wParam.ToInt64();
                    KillTimer(hwnd, (UIntPtr)id);
                    Check(hwnd, isLast: id == (ulong)RecheckMs.Length || id == ExtraTimerId);
                    return IntPtr.Zero;
                }
                if (msg == WM_SWITCH_FAILED)
                {
                    // The TV did not follow: go back to the state it is probably still in, so the next layout change
                    // is compared against reality. No automatic retry, so an unplugged TV does not loop forever.
                    bool wanted = wParam != IntPtr.Zero;
                    if (state == wanted) state = !wanted;
                    return IntPtr.Zero;
                }
            }
            catch (Exception e)
            {
                Log.Write($"error handling message 0x{msg:X}: {e.GetType().Name}: {e.Message}");
                return IntPtr.Zero;
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        static void Check(IntPtr hwnd, bool isLast)
        {
            bool? now = Displays.TvInLayout(cfg);
            if (now == null || now.Value == state)
            {
                pending = null;
                seen = 0;
                return;
            }
            seen = now == pending ? seen + 1 : 1;
            pending = now;
            if (seen < ConfirmReads)
            {
                // A change first seen on the last scheduled read would otherwise never be confirmed.
                if (isLast && extraReads < MaxExtraReads)
                {
                    extraReads++;
                    SetTimer(hwnd, (UIntPtr)ExtraTimerId, ExtraReadMs, IntPtr.Zero);
                }
                return;
            }
            state = now.Value;
            pending = null;
            seen = 0;
            // QueryDisplayConfig blocks while the driver is still switching, so this is also how long Windows took.
            Log.Write($"layout settled after {SinceChange.ElapsedMilliseconds} ms: switching the TV {(state ? "on" : "off")}");
            Switches.Add(state);
        }

        /// <summary>One switch at a time, in order, off the window thread.</summary>
        static void SwitchLoop()
        {
            foreach (bool on in Switches.GetConsumingEnumerable())
                if (!Switch(on))
                    PostMessageW(window, WM_SWITCH_FAILED, (IntPtr)(on ? 1 : 0), IntPtr.Zero);
        }

        /// <summary>Runs tvpower.exe, up to three times. True once the TV is in (or was left in) the wanted state.</summary>
        static bool Switch(bool on)
        {
            string verb = on ? "on" : "off-pc", what = on ? "joined" : "left";
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                var psi = new ProcessStartInfo(Store.PathOf("tvpower.exe"), verb)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,   // tvpower writes UTF-8 (Cyrillic app labels stay readable)
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = Store.Dir,
                };
                try
                {
                    using (var p = Process.Start(psi))
                    {
                        // Both pipes read asynchronously, so a hung tvpower.exe cannot block past the timeout.
                        var stdout = p.StandardOutput.ReadToEndAsync();
                        var stderr = p.StandardError.ReadToEndAsync();
                        if (!p.WaitForExit(60_000))   // 'on': up to 20 s Wake-on-LAN wait, then up to ~15 s connecting
                        {
                            try { p.Kill(); } catch (InvalidOperationException) { }   // exited meanwhile
                            Log.Write($"attempt {attempt}: tvpower {verb} timed out");
                        }
                        else if (p.ExitCode == 0)
                        {
                            Log.Write($"TV {what} layout: {Log.Clean(stdout.Result)}");
                            return true;
                        }
                        else
                        {
                            Log.Write($"attempt {attempt}: tvpower {verb} failed ({p.ExitCode}): {Log.Clean(stderr.Result)}");
                            // 3: the TV refused the pairing; 2: a bad command line. Neither gets better by retrying.
                            if (p.ExitCode == 3 || p.ExitCode == 2) break;
                        }
                    }
                }
                catch (Exception e)
                {
                    Log.Write($"attempt {attempt}: could not run tvpower.exe: {e.Message}");
                }
                if (attempt < 3) Thread.Sleep(3000);   // network hiccup, TV still starting up
            }
            Log.Write($"gave up switching the TV {(on ? "on" : "off")}");
            return false;
        }

        delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WNDCLASSEXW
        {
            public uint cbSize, style;
            public WndProc lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string lpszMenuName, lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam, lParam;
            public uint time;
            public int ptX, ptY;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y,
                                             int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll")]
        static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint filterMin, uint filterMax);

        [DllImport("user32.dll")]
        static extern bool TranslateMessage(ref MSG msg);

        [DllImport("user32.dll")]
        static extern IntPtr DispatchMessageW(ref MSG msg);

        [DllImport("user32.dll")]
        static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint elapseMs, IntPtr timerProc);

        [DllImport("user32.dll")]
        static extern bool KillTimer(IntPtr hwnd, UIntPtr id);

        [DllImport("user32.dll")]
        static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandleW(string moduleName);
    }
}
