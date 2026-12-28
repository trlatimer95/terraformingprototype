using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Terraform.Net
{
    /// <summary>Writes a message. Small numbers take few bytes, because nearly every number here is small.</summary>
    public sealed class NetWriter
    {
        readonly List<byte> _bytes = new List<byte>(256);

        public int Length { get { return _bytes.Count; } }
        public void Clear() { _bytes.Clear(); }
        public byte[] ToArray() { return _bytes.ToArray(); }

        public void Byte(byte v) { _bytes.Add(v); }
        public void Bool(bool v) { _bytes.Add(v ? (byte)1 : (byte)0); }
        public void Bytes(byte[] v) { _bytes.AddRange(v); }
        public void Bytes(NetWriter v) { _bytes.AddRange(v._bytes); }
        public void Bytes(byte[] v, int from, int count) { _bytes.AddRange(new System.ArraySegment<byte>(v, from, count)); }
        public void UShort(ushort v) { _bytes.Add((byte)v); _bytes.Add((byte)(v >> 8)); }

        /// <summary>Seven bits a byte, so under 128 takes one.</summary>
        public void Count(ulong v)
        {
            while (v >= 0x80) { _bytes.Add((byte)(v | 0x80)); v >>= 7; }
            _bytes.Add((byte)v);
        }

        public void Count(int v) { Count(checked((ulong)v)); }

        /// <summary>A number that may be negative, still short when it is near zero.</summary>
        public void Signed(long v) { Count((ulong)((v << 1) ^ (v >> 63))); }

        public void Float(float v) { _bytes.AddRange(System.BitConverter.GetBytes(v)); }
        public void Double(double v) { _bytes.AddRange(System.BitConverter.GetBytes(v)); }
        public void Vector(Vector3 v) { Float(v.x); Float(v.y); Float(v.z); }

        public void Text(string v)
        {
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(v ?? "");
            Count(utf8.Length);
            _bytes.AddRange(utf8);
        }
    }

    /// <summary>
    /// Reads a message. Anything malformed throws InvalidDataException, never reads past the end and never
    /// makes room for more than the message could hold: what arrives may have been written by anyone.
    /// </summary>
    public sealed class NetReader
    {
        readonly byte[] _bytes;
        readonly int _end;
        int _at;

        public NetReader(byte[] bytes) : this(bytes, bytes.Length) { }
        public NetReader(byte[] bytes, int length) { _bytes = bytes; _end = length; }

        public int Left { get { return _end - _at; } }

        /// <summary>Another reader from this point on, leaving this one where it is.</summary>
        public NetReader Again() { return new NetReader(_bytes, _end) { _at = _at }; }

        int Take(int n)
        {
            if (n < 0 || n > Left) throw new InvalidDataException("message ends early");
            int at = _at;
            _at += n;
            return at;
        }

        public void Skip(int bytes) { Take(bytes); }
        public byte Byte() { return _bytes[Take(1)]; }
        public bool Bool() { return Byte() != 0; }
        public ushort UShort() { int i = Take(2); return (ushort)(_bytes[i] | _bytes[i + 1] << 8); }

        public ulong Long()
        {
            ulong v = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                byte b = Byte();
                v |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80) return v;
            }
            throw new InvalidDataException("number too long");
        }

        public int Int()
        {
            ulong v = Long();
            if (v > int.MaxValue) throw new InvalidDataException("number too large");
            return (int)v;
        }

        public uint UInt()
        {
            ulong v = Long();
            if (v > uint.MaxValue) throw new InvalidDataException("number too large");
            return (uint)v;
        }

        /// <summary>How many things follow, each at least this many bytes.</summary>
        public int Items(int smallest)
        {
            int n = Int();
            if ((long)n * smallest > Left) throw new InvalidDataException("more items than the message holds");
            return n;
        }

        public int Signed()
        {
            ulong v = Long();
            long s = (long)(v >> 1) ^ -(long)(v & 1);
            if (s < int.MinValue || s > int.MaxValue) throw new InvalidDataException("number too large");
            return (int)s;
        }

        public float Float() { return System.BitConverter.ToSingle(_bytes, Take(4)); }
        public double Double() { return System.BitConverter.ToDouble(_bytes, Take(8)); }
        public Vector3 Vector() { return new Vector3(Float(), Float(), Float()); }

        public string Text()
        {
            int n = Items(1);
            return System.Text.Encoding.UTF8.GetString(_bytes, Take(n), n);
        }
    }

    /// <summary>
    /// Cuts messages into pieces a packet can carry, and puts them back together. It needs a connection
    /// that delivers everything once and in order; it does not care which library provides that.
    /// </summary>
    public sealed class NetStream
    {
        readonly int _largest;
        readonly Queue<byte[]> _out = new Queue<byte[]>();
        int _outAt;
        readonly List<byte> _in = new List<byte>();

        /// <param name="largest">Longest message to accept, so a hostile sender cannot fill our memory.</param>
        public NetStream(int largest) { _largest = largest; }

        /// <summary>Bytes waiting to be sent.</summary>
        public int Waiting { get; private set; }

        public void Send(byte[] message)
        {
            var head = new NetWriter();
            head.Count(message.Length);
            byte[] length = head.ToArray();
            _out.Enqueue(length);
            _out.Enqueue(message);
            Waiting += length.Length + message.Length;
        }

        /// <summary>The next piece, without using it up: call Sent once the connection has taken it.</summary>
        public int Peek(byte[] into, int room)
        {
            int n = 0, skip = _outAt;
            foreach (byte[] part in _out)
            {
                int take = Mathf.Min(part.Length - skip, room - n);
                System.Array.Copy(part, skip, into, n, take);
                n += take;
                skip = 0;
                if (n == room) break;
            }
            return n;
        }

        public void Sent(int n)
        {
            Waiting -= n;
            _outAt += n;
            while (_out.Count > 0 && _outAt >= _out.Peek().Length) _outAt -= _out.Dequeue().Length;
        }

        /// <summary>Take in a piece, and hand over every message it completes.</summary>
        public void Received(byte[] piece, int length, List<byte[]> messages)
        {
            for (int i = 0; i < length; i++) _in.Add(piece[i]);

            int at = 0;
            while (at < _in.Count)
            {
                int size = 0, shift = 0, p = at;
                bool whole = false;
                while (p < _in.Count && !whole)
                {
                    byte b = _in[p++];
                    size |= (b & 0x7F) << shift;
                    shift += 7;
                    whole = b < 0x80;
                    if (!whole && shift > 21) throw new InvalidDataException("message too long");
                }
                if (!whole) break;
                if (size > _largest) throw new InvalidDataException("message too long");
                if (_in.Count - p < size) break;

                messages.Add(_in.GetRange(p, size).ToArray());
                at = p + size;
            }
            if (at > 0) _in.RemoveRange(0, at);
        }
    }
}
