using System;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace TvPower.Core
{
    /// <summary>
    /// One session of the Android TV Remote protocol v2 (port 6466): RemoteMessage protobufs, length-prefixed, over TLS
    /// with the paired client certificate. The TV opens with remote_configure and remote_set_active, which are
    /// answered, reports power in remote_start and the app in front in remote_ime_key_inject, and pings every few
    /// seconds. Reference: androidtvremote2 (remote.py) and its remotemessage.proto.
    /// </summary>
    public sealed class TvRemote : IDisposable
    {
        public const int Port = 6466;
        public const int KeyPower = 26;
        /// <summary>What newer Remote Service versions report as the app in front, whatever is really on screen.</summary>
        public const string RemoteServiceApp = "com.google.android.tv.remote.service";

        // PING | KEY | IME | POWER | VOLUME | APP_LINK; IME is what makes the TV report the app in front.
        const int WantedFeatures = 1 | 2 | 4 | 32 | 64 | 512;
        const int DirectionShort = 3;

        readonly TcpClient tcp;
        readonly SslStream ssl;
        readonly X509Certificate2 client;
        readonly object sendGate = new object();
        // Never disposed: the reader thread may still Set them after Dispose gave up waiting for it.
        readonly ManualResetEventSlim startedOrLost = new ManualResetEventSlim();
        readonly ManualResetEventSlim appReported = new ManualResetEventSlim();
        readonly Thread reader;
        int activeFeatures = WantedFeatures;
        volatile bool started, closed;
        volatile string error;
        volatile Exception readFailure;
        long configuredAtMs = -1;           // clock time our remote_configure answer went out; -1 until then
        const int RemoteReadyMs = 300;      // ~7x the measured time the TV needs to create its virtual remote

        public bool IsOn { get; private set; }
        public string CurrentApp { get; private set; } = "";
        public string Vendor { get; private set; } = "";
        public string Model { get; private set; } = "";
        public string Version { get; private set; } = "";

        TvRemote(Config cfg, int timeoutMs)
        {
            client = Tls.LoadClient();
            try
            {
                ssl = Tls.Open(cfg, Port, client, pin: true, timeoutMs, out tcp, out _);
            }
            catch
            {
                client.Dispose();
                throw;
            }
            tcp.ReceiveTimeout = 0;   // the reader blocks between the TV's pings; Dispose ends it
            reader = new Thread(ReadLoop) { IsBackground = true, Name = "tv-remote-reader" };
            reader.Start();
        }

        /// <summary>
        /// Connects and waits until the TV has started the remote session and its virtual remote exists. Each wait is
        /// bounded (connect, TLS and session start 5 s each), so a call ends within about 20 s even with a stalled TV;
        /// with 'on''s Wake-on-LAN wait before it that is still inside tvwatch's 60 s limit.
        /// </summary>
        /// <param name="needApp">Also wait (up to 2 s) until the TV reports the app in front; CurrentApp stays "" if it never does.</param>
        public static TvRemote Connect(Config cfg, bool needApp = false)
        {
            var r = new TvRemote(cfg, 5000);
            try
            {
                if (!r.startedOrLost.Wait(5000))
                    throw new TimeoutException("the TV did not start the remote session in time");
                if (!r.started)
                {
                    if (Tls.IsTlsRefusal(r.readFailure))
                        throw new NeedPairingException("the TV ended the session at the TLS level: it does not know this client " +
                                                       "certificate; pair again ('tvpower pair')", r.readFailure);
                    throw new IOException("the TV closed the remote session: " + (r.error ?? "no reason given"));
                }
                // The TV creates its virtual-remote input device only once it has our answer to remote_configure;
                // keys sent before that are dropped. Measured on the Haier: 35-46 ms after that answer (TV log,
                // "InputReader: Device added ... virtual-remote"), so wait RemoteReadyMs from the answer. Without a
                // configure (never seen) fall back to the old fixed second.
                long answered = Interlocked.Read(ref r.configuredAtMs);
                int wait = answered < 0 ? 1000 : (int)Math.Max(0, answered + RemoteReadyMs - r.clock.ElapsedMilliseconds);
                if (wait > 0) Thread.Sleep(wait);
                if (needApp) r.appReported.Wait(2000);
                Wol.Remember(cfg);   // the TV answered at cfg.Host, so the ARP table now holds its MAC
                return r;
            }
            catch
            {
                r.Dispose();
                throw;
            }
        }

        public void SendKey(int keyCode)
        {
            Send(new ProtoWriter().Message(10, new ProtoWriter().Varint(1, (ulong)keyCode).Varint(2, DirectionShort)));
        }

        void Send(ProtoWriter msg)
        {
            lock (sendGate) Framing.Write(ssl, msg.ToArray());
        }

        void ReadLoop()
        {
            try
            {
                while (!closed) Handle(Proto.Read(Framing.Read(ssl)));
            }
            catch (Exception e)
            {
                if (!closed)
                {
                    readFailure = e;
                    error = e.Message;
                }
            }
            finally
            {
                startedOrLost.Set();
                appReported.Set();
            }
        }

        // TVPOWER_TRACE=1: each message from the TV with a timestamp; =2: also its fields.
        static readonly string TraceLevel = Environment.GetEnvironmentVariable("TVPOWER_TRACE") ?? "";
        static readonly bool Trace = TraceLevel == "1" || TraceLevel == "2";
        static readonly bool TraceFields = TraceLevel == "2";

        static void DumpFields(System.Collections.Generic.List<ProtoField> fields, string indent)
        {
            foreach (var g in fields)
            {
                if (g.Data == null)
                {
                    Console.Error.WriteLine($"{indent}{g.Number}: {g.Value}");
                    continue;
                }
                string text = g.Text;
                bool printable = text.Length > 0 && text.All(ch => !char.IsControl(ch) && ch != '�');
                System.Collections.Generic.List<ProtoField> inner = null;
                try { inner = Proto.Read(g.Data); } catch (Exception) { }
                if (printable || inner == null || inner.Count == 0)
                    Console.Error.WriteLine($"{indent}{g.Number}: \"{text}\"");
                else
                {
                    Console.Error.WriteLine($"{indent}{g.Number}: {{");
                    DumpFields(inner, indent + "  ");
                    Console.Error.WriteLine($"{indent}}}");
                }
            }
        }
        readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

        void Handle(System.Collections.Generic.List<ProtoField> msg)
        {
            foreach (var f in msg)
            {
                if (Trace) Console.Error.WriteLine($"[{clock.ElapsedMilliseconds,5} ms] {DateTime.Now:HH:mm:ss.fff} message {f.Number}");
                if (TraceFields && f.Data != null) DumpFields(f.Fields, "    ");
                switch (f.Number)
                {
                    case 1: // remote_configure: the TV's features and identity; answer with ours
                        int supported = 0;
                        foreach (var g in f.Fields)
                        {
                            if (g.Number == 1) supported = (int)g.Value;
                            else if (g.Number == 2)
                                foreach (var h in g.Fields)
                                {
                                    if (h.Number == 1) Model = h.Text;
                                    else if (h.Number == 2) Vendor = h.Text;
                                    else if (h.Number == 6) Version = h.Text;
                                }
                        }
                        activeFeatures = WantedFeatures & supported;
                        Send(new ProtoWriter().Message(1, new ProtoWriter()
                            .Varint(1, (ulong)activeFeatures)
                            .Message(2, new ProtoWriter().Varint(3, 1).String(4, "1").String(5, "atvremote").String(6, "1.0.0"))));
                        Interlocked.CompareExchange(ref configuredAtMs, clock.ElapsedMilliseconds, -1);
                        break;
                    case 2: // remote_set_active
                        Send(new ProtoWriter().Message(2, new ProtoWriter().Varint(1, (ulong)activeFeatures)));
                        break;
                    case 3: // remote_error
                        error = "the TV reported an error";
                        break;
                    case 8: // remote_ping_request -> remote_ping_response with the same val1
                        ulong val1 = Proto.TryGet(f.Fields, 1, out var v) ? v.Value : 0;
                        Send(new ProtoWriter().Message(9, new ProtoWriter().Varint(1, val1)));
                        break;
                    case 20: // remote_ime_key_inject: app_info.app_package is the app in front
                        if (Proto.TryGet(f.Fields, 1, out var appInfo) && Proto.TryGet(appInfo.Fields, 12, out var pkg))
                        {
                            CurrentApp = pkg.Text;
                            appReported.Set();
                        }
                        break;
                    case 40: // remote_start: started=false is sent as an empty message (proto3 default)
                        IsOn = Proto.TryGet(f.Fields, 1, out var s) && s.Value != 0;
                        started = true;
                        startedOrLost.Set();
                        break;
                }
            }
        }

        public void Dispose()
        {
            closed = true;
            ssl?.Dispose();
            tcp?.Close();
            reader?.Join(2000);
            client.Dispose();
        }
    }
}
