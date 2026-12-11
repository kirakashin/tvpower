using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TvPower.Core
{
    /// <summary>Just enough protobuf for the Android TV remote and pairing messages: varints and length-delimited fields.</summary>
    public sealed class ProtoWriter
    {
        readonly MemoryStream ms = new MemoryStream();

        public ProtoWriter Varint(int field, ulong value)
        {
            Key(field, 0);
            WriteVarint(ms, value);
            return this;
        }

        public ProtoWriter Bytes(int field, byte[] data)
        {
            Key(field, 2);
            WriteVarint(ms, (ulong)data.Length);
            ms.Write(data, 0, data.Length);
            return this;
        }

        public ProtoWriter String(int field, string s) => Bytes(field, Encoding.UTF8.GetBytes(s));
        public ProtoWriter Message(int field, ProtoWriter m) => Bytes(field, m.ToArray());
        public byte[] ToArray() => ms.ToArray();

        void Key(int field, int wireType) => WriteVarint(ms, (ulong)((field << 3) | wireType));

        public static void WriteVarint(Stream s, ulong v)
        {
            while (v >= 0x80)
            {
                s.WriteByte((byte)(v | 0x80));
                v >>= 7;
            }
            s.WriteByte((byte)v);
        }
    }

    public readonly struct ProtoField
    {
        public readonly int Number;
        public readonly ulong Value;   // wire type 0
        public readonly byte[] Data;   // wire type 2, else null

        public ProtoField(int number, ulong value, byte[] data)
        {
            Number = number;
            Value = value;
            Data = data;
        }

        public string Text => Data == null ? "" : Encoding.UTF8.GetString(Data);
        public List<ProtoField> Fields => Data == null ? new List<ProtoField>() : Proto.Read(Data);
    }

    public static class Proto
    {
        /// <summary>The top-level fields of one message. Fixed-size fields (wire types 1 and 5) are skipped.</summary>
        public static List<ProtoField> Read(byte[] buf)
        {
            var fields = new List<ProtoField>();
            int pos = 0;
            while (pos < buf.Length)
            {
                ulong key = ReadVarint(buf, ref pos);
                int number = (int)(key >> 3);
                switch ((int)(key & 7))
                {
                    case 0:
                        fields.Add(new ProtoField(number, ReadVarint(buf, ref pos), null));
                        break;
                    case 2:
                        ulong len = ReadVarint(buf, ref pos);
                        if (len > (ulong)(buf.Length - pos)) throw new InvalidDataException("truncated field");
                        var data = new byte[len];
                        Buffer.BlockCopy(buf, pos, data, 0, (int)len);
                        pos += (int)len;
                        fields.Add(new ProtoField(number, 0, data));
                        break;
                    case 1:
                        pos += 8;
                        break;
                    case 5:
                        pos += 4;
                        break;
                    default:
                        throw new InvalidDataException("unsupported wire type " + (key & 7));
                }
                if (pos > buf.Length) throw new InvalidDataException("truncated field");
            }
            return fields;
        }

        public static bool TryGet(List<ProtoField> fields, int number, out ProtoField field)
        {
            foreach (var f in fields)
                if (f.Number == number)
                {
                    field = f;
                    return true;
                }
            field = default;
            return false;
        }

        public static ulong ReadVarint(byte[] b, ref int pos)
        {
            ulong r = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                if (pos >= b.Length) throw new InvalidDataException("truncated varint");
                byte x = b[pos++];
                r |= (ulong)(x & 0x7F) << shift;
                if ((x & 0x80) == 0) return r;
            }
            throw new InvalidDataException("varint too long");
        }
    }

    /// <summary>Messages on the wire are prefixed with their length as a varint.</summary>
    public static class Framing
    {
        const int MaxMessage = 1 << 20;

        public static void Write(Stream s, byte[] msg)
        {
            var ms = new MemoryStream(msg.Length + 5);
            ProtoWriter.WriteVarint(ms, (ulong)msg.Length);
            ms.Write(msg, 0, msg.Length);
            s.Write(ms.GetBuffer(), 0, (int)ms.Length);
            s.Flush();
        }

        public static byte[] Read(Stream s)
        {
            long len = 0;
            for (int shift = 0; ; shift += 7)
            {
                if (shift > 28) throw new InvalidDataException("bad message length");
                int b = s.ReadByte();
                if (b < 0) throw new EndOfStreamException("the TV closed the connection");
                len |= (long)(b & 0x7F) << shift;
                if (len > MaxMessage) throw new InvalidDataException("message too large");
                if ((b & 0x80) == 0) break;
            }
            var buf = new byte[(int)len];
            for (int off = 0; off < buf.Length;)
            {
                int n = s.Read(buf, off, buf.Length - off);
                if (n <= 0) throw new EndOfStreamException("the TV closed the connection");
                off += n;
            }
            return buf;
        }
    }
}
