using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TvPower.Core
{
    /// <summary>
    /// Pairing (port 6467, the "polo" protocol): OuterMessage protobufs over TLS. Request, options and configuration go
    /// back and forth, the TV shows a 6-hex-digit code, and the client proves it saw the code by sending
    /// SHA-256(client modulus, client exponent, server modulus, server exponent, code[2..6]); the code's first byte is
    /// that hash's first byte. Reference: androidtvremote2 (pairing.py) and its polo.proto.
    /// </summary>
    public static class Pairing
    {
        public const int Port = 6467;
        const int StatusOk = 200;

        /// <param name="readCode">Called once the code is on the TV screen; returns what the person typed.</param>
        public static void Run(Config cfg, Func<string> readCode, Action<string> say)
        {
            if (!File.Exists(Store.PathOf(Store.ClientPfx)))
            {
                Tls.CreateClient(cfg.ClientName);
                say($"created {Store.ClientPfx}");
            }
            using (X509Certificate2 client = Tls.LoadClient())
            {
                SslStream ssl = Tls.Open(cfg, Port, client, pin: false, 10_000, out TcpClient tcp, out byte[] serverRaw);
                X509Certificate2 server = null;
                try
                {
                    server = new X509Certificate2(serverRaw);
                    Send(ssl, Outer().Message(10, new ProtoWriter().String(1, "atvremote").String(2, cfg.ClientName)));
                    while (true)
                    {
                        var msg = Receive(ssl);
                        if (Proto.TryGet(msg, 11, out _))        // pairing_request_ack -> options
                            Send(ssl, Outer().Message(20, new ProtoWriter().Message(1, Encoding()).Varint(3, 1)));
                        else if (Proto.TryGet(msg, 20, out _))   // options -> configuration
                            Send(ssl, Outer().Message(30, new ProtoWriter().Message(1, Encoding()).Varint(2, 1)));
                        else if (Proto.TryGet(msg, 31, out _))   // configuration_ack: the code is on screen
                            break;
                        else
                            throw new InvalidDataException("unexpected pairing message from the TV");
                    }

                    say("the TV shows a 6-character code");
                    tcp.ReceiveTimeout = 0;   // a person is reading the code; the TV waits too
                    string code = (readCode() ?? "").Trim().ToUpperInvariant();
                    if (code.Length != 6 || !code.All(Uri.IsHexDigit))
                        throw new ArgumentException("the code is 6 characters, 0-9 and A-F");
                    byte[] secret = Secret(client, server, code);
                    if (secret[0] != byte.Parse(code.Substring(0, 2), NumberStyles.HexNumber))
                        throw new ArgumentException("that code does not match this TV (typo?)");
                    tcp.ReceiveTimeout = 10_000;
                    Send(ssl, Outer().Message(40, new ProtoWriter().Bytes(1, secret)));
                    if (!Proto.TryGet(Receive(ssl), 41, out _))
                        throw new InvalidDataException("the TV did not confirm the code");

                    // The secret hashes the server's public key, so the accepted code proves this is the TV's
                    // certificate; it is the same one on the remote port.
                    Tls.SavePin(serverRaw);
                    say("paired");
                }
                finally
                {
                    ssl.Dispose();
                    tcp.Close();
                    server?.Dispose();
                }
            }
        }

        static ProtoWriter Outer() => new ProtoWriter().Varint(1, 2).Varint(2, StatusOk);           // protocol 2, OK
        static ProtoWriter Encoding() => new ProtoWriter().Varint(1, 3).Varint(2, 6);              // hexadecimal, 6 symbols

        static void Send(SslStream ssl, ProtoWriter msg) => Framing.Write(ssl, msg.ToArray());

        static System.Collections.Generic.List<ProtoField> Receive(SslStream ssl)
        {
            var msg = Proto.Read(Framing.Read(ssl));
            ulong status = Proto.TryGet(msg, 2, out var s) ? s.Value : 0;
            if (status != StatusOk)
                throw new InvalidDataException(status == 402 ? "the TV rejected the code" : $"the TV answered with status {status}");
            return msg;
        }

        static byte[] Secret(X509Certificate2 client, X509Certificate2 server, string code)
        {
            RSAParameters c, s;
            using (RSA k = client.GetRSAPublicKey()) c = k.ExportParameters(false);
            using (RSA k = server.GetRSAPublicKey()) s = k.ExportParameters(false);
            byte[] tail = Enumerable.Range(0, 2).Select(i => byte.Parse(code.Substring(2 + i * 2, 2), NumberStyles.HexNumber)).ToArray();
            using (var sha = SHA256.Create())
            {
                foreach (byte[] part in new[] { Unsigned(c.Modulus), Unsigned(c.Exponent), Unsigned(s.Modulus), Unsigned(s.Exponent) })
                    sha.TransformBlock(part, 0, part.Length, null, 0);
                sha.TransformFinalBlock(tail, 0, tail.Length);
                return sha.Hash;
            }
        }

        /// <summary>Big-endian bytes without leading zeros, as Python's int.to_bytes((n.bit_length() + 7) // 8).</summary>
        static byte[] Unsigned(byte[] b)
        {
            int i = 0;
            while (i < b.Length - 1 && b[i] == 0) i++;
            return b.Skip(i).ToArray();
        }
    }
}
