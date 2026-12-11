using System;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TvPower.Core
{
    public sealed class NeedPairingException : Exception
    {
        public NeedPairingException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>
    /// TLS to the TV with the paired client certificate. The TV's certificate is self-signed and the same on both
    /// ports, so instead of a CA check it is pinned in tv-server.cer: pairing writes it (the pairing code proves it,
    /// since the secret hashes the server's public key), and a remote connection without a pin saves the first one
    /// it sees (trust on first use, for a pin that was lost). Later connections must present the same certificate.
    /// </summary>
    public static class Tls
    {
        public static string PinPath => Store.PathOf("tv-server.cer");
        const int MinCertBytes = 100;   // a shorter pin file is a broken write, not a certificate

        public static X509Certificate2 LoadClient()
        {
            string path = Store.PathOf(Store.ClientPfx);
            if (!File.Exists(path)) throw new NeedPairingException($"no {Store.ClientPfx} beside the exe: run 'tvpower pair' first");
            // DefaultKeySet: the key goes to a temporary user key container that Dispose removes. A process killed
            // before Dispose leaves that container behind; EphemeralKeySet would avoid it but SChannel cannot use
            // ephemeral keys for client authentication on .NET Framework.
            return new X509Certificate2(path, (string)null, X509KeyStorageFlags.DefaultKeySet);
        }

        public static void CreateClient(string name)
        {
            using (RSA rsa = RSA.Create(2048))
            {
                var req = new CertificateRequest(new X500DistinguishedName("CN=" + name), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, false));
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName(name);
                req.CertificateExtensions.Add(san.Build());
                using (X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10)))
                    WriteAtomic(Store.PathOf(Store.ClientPfx), cert.Export(X509ContentType.Pfx));
            }
        }

        /// <summary>
        /// Opens TLS to host:port. pin true checks the TV's certificate against tv-server.cer (saving it when there is
        /// none); false accepts any, for pairing, and hands its bytes back in <paramref name="serverCert"/>.
        /// </summary>
        public static SslStream Open(Config cfg, int port, X509Certificate2 client, bool pin, int timeoutMs,
                                     out TcpClient tcp, out byte[] serverCert)
        {
            tcp = new TcpClient { SendTimeout = timeoutMs, ReceiveTimeout = timeoutMs };
            byte[] pinned = pin ? ReadPin() : null, seen = null;
            bool pinMismatch = false;
            try
            {
                try
                {
                    if (!tcp.ConnectAsync(cfg.Host, port).Wait(timeoutMs))
                        throw new TimeoutException($"no answer from {cfg.Host}:{port} within {timeoutMs / 1000} s");
                }
                catch (AggregateException e)
                {
                    throw new IOException($"cannot connect to {cfg.Host}:{port}: {e.GetBaseException().Message}", e.GetBaseException());
                }
                var ssl = new SslStream(tcp.GetStream(), false,
                    (sender, cert, chain, errors) =>
                    {
                        if (cert == null) return false;
                        seen = cert.GetRawCertData();
                        pinMismatch = pinned != null && !pinned.SequenceEqual(seen);
                        return !pinMismatch;
                    },
                    (sender, host, local, remote, issuers) => client);
                try
                {
                    // SslProtocols.None: the protocol versions Windows allows (TLS 1.2 / 1.3).
                    ssl.AuthenticateAsClient(cfg.Host, new X509CertificateCollection { client }, SslProtocols.None, false);
                }
                catch (Exception e) when (e is AuthenticationException || e is IOException)
                {
                    ssl.Dispose();
                    if (pinMismatch)
                        throw new NeedPairingException(
                            $"the TV at {cfg.Host}:{port} presented a different certificate than the pinned tv-server.cer. " +
                            "If the TV was reset or another device now has this address, pair again ('tvpower pair').", e);
                    if (IsNetworkFailure(e))
                        throw new IOException($"network error during the TLS handshake with {cfg.Host}:{port}: {e.GetBaseException().Message}", e);
                    // The TV ends the handshake when it does not know the client certificate.
                    throw new NeedPairingException($"the TV refused the TLS handshake on port {port} ({e.GetBaseException().Message}); pair again ('tvpower pair')", e);
                }
                if (pin && pinned == null) TrySavePin(seen);
                serverCert = seen;
                return ssl;
            }
            catch
            {
                tcp.Close();
                throw;
            }
        }

        /// <summary>A reset, timeout or dropped socket (a TV waking up, a Wi-Fi blip) is worth retrying; a refusal is not.</summary>
        public static bool IsNetworkFailure(Exception e)
        {
            for (Exception x = e; x != null; x = x.InnerException)
                if (x is SocketException || x is TimeoutException || x is ObjectDisposedException) return true;
            return false;
        }

        /// <summary>
        /// A TLS-level failure (an SSPI error from SChannel) that is not a network one. Over TLS 1.3 the TV checks the
        /// client certificate after the handshake, so an unknown certificate shows up as this on the first read.
        /// </summary>
        public static bool IsTlsRefusal(Exception e)
        {
            if (e == null || IsNetworkFailure(e)) return false;
            for (Exception x = e; x != null; x = x.InnerException)
                if (x is System.ComponentModel.Win32Exception || x is AuthenticationException) return true;
            return false;
        }

        static byte[] ReadPin()
        {
            try
            {
                byte[] b = File.ReadAllBytes(PinPath);
                return b.Length >= MinCertBytes ? b : null;
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        }

        static void TrySavePin(byte[] cert)
        {
            try
            {
                WriteAtomic(PinPath, cert);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"warning: could not save {PinPath}: {e.Message}");
            }
        }

        /// <summary>Pairing: the code check has proven this certificate, so it replaces the pin.</summary>
        public static void SavePin(byte[] cert) => WriteAtomic(PinPath, cert);

        /// <summary>Write beside the target and move it into place, so a crash never leaves half a file.</summary>
        static void WriteAtomic(string path, byte[] data)
        {
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, data);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
    }
}
