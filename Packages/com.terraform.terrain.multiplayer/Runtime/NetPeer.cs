using System.Collections.Generic;
using Unity.Collections;
using Unity.Networking.Transport;
using Terraform.Core;

namespace Terraform.Net
{
    /// <summary>One end of one connection. The only code that touches Unity's networking package, with NetMode.Open.</summary>
    sealed class NetPeer : System.IDisposable
    {
        /// <summary>Fits a packet with room for every header.</summary>
        public const int Piece = 1100;

        /// <summary>More than any packet the library will hand over.</summary>
        const int LargestPacket = 2048;

        public readonly NetworkConnection Connection;
        public long BytesIn, BytesOut;
        public int Waiting { get { return _stream.Waiting; } }

        readonly NetworkPipeline _sure, _quick;
        readonly NetStream _stream;
        readonly byte[] _piece = new byte[LargestPacket];
        NativeArray<byte> _native = new NativeArray<byte>(LargestPacket, Allocator.Persistent);

        public NetPeer(NetworkConnection connection, NetworkPipeline sure, NetworkPipeline quick, int largest)
        {
            Connection = connection;
            _sure = sure;
            _quick = quick;
            _stream = new NetStream(largest);
        }

        /// <summary>Arrives, once and in order.</summary>
        public void Send(ByteWriter w) { _stream.Send(w.ToArray()); }
        public void Send(byte[] message) { _stream.Send(message); }

        /// <summary>May be lost, never arrives late. For things the next one replaces.</summary>
        public void SendQuick(NetworkDriver driver, ByteWriter w) { Push(driver, _quick, w.ToArray(), w.Length); }

        /// <summary>Send as much of what is waiting as the connection will take now.</summary>
        public void Flush(NetworkDriver driver)
        {
            while (_stream.Waiting > 0)
            {
                int n = _stream.Peek(_piece, Piece);
                if (!Push(driver, _sure, _piece, n)) return;     // full: the same piece goes next update
                _stream.Sent(n);
            }
        }

        bool Push(NetworkDriver driver, NetworkPipeline pipe, byte[] bytes, int length)
        {
            DataStreamWriter writer;
            if (driver.BeginSend(pipe, Connection, out writer, length) != 0) return false;
            NativeArray<byte>.Copy(bytes, _native, length);
            writer.WriteBytes(_native.GetSubArray(0, length));
            if (driver.EndSend(writer) < 0) return false;
            BytesOut += length;
            return true;
        }

        /// <summary>Take in a packet and list the whole messages it brings.</summary>
        public void Receive(DataStreamReader reader, NetworkPipeline pipe, List<byte[]> messages)
        {
            int n = reader.Length;
            if (n > LargestPacket) throw new System.IO.InvalidDataException("packet too large");
            reader.ReadBytes(_native.GetSubArray(0, n));
            BytesIn += n;
            if (pipe == _quick)
            {
                messages.Add(_native.GetSubArray(0, n).ToArray());
                return;
            }
            NativeArray<byte>.Copy(_native, _piece, n);
            _stream.Received(_piece, n, messages);
        }

        public void Dispose() { if (_native.IsCreated) _native.Dispose(); }
    }
}
