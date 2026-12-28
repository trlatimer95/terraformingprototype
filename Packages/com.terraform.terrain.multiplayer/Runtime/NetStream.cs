using System.Collections.Generic;
using System.IO;
using UnityEngine;
using Terraform.Core;

namespace Terraform.Net
{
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
            var head = new ByteWriter();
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
