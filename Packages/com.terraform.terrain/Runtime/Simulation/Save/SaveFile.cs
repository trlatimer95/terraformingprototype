using System;
using System.Collections.Generic;
using System.IO;
using Terraform.Core;

namespace Terraform.Save
{
    /// <summary>What a saved entry is about. The numbers are in every save file, so they never change meaning.</summary>
    public enum SaveKind : byte
    {
        End = 0,
        Plot = 1,       // the map's height there and the height now
        Brick = 2,      // dug ground
        RockHead = 3,   // where a cell's rock began when its ground was first stored
        Column = 4,
        Block = 5,
        Player = 6,
    }

    /// <summary>
    /// The files a world is saved in. Both kinds are a row of records, each with its length and a
    /// checksum, so half a record left by a crash is recognised and never read as ground. A record holds
    /// whole entries: a kind, a number saying which plot, column or block, and what it holds now.
    ///
    /// A log has one record for each update of the game, in the order they happened. A snapshot has every
    /// entry once, in order of kind and number, which lets a log be merged into one a piece at a time,
    /// without the world itself and without holding the whole snapshot in memory.
    /// </summary>
    public static class SaveFile
    {
        public const int HeadBytes = 12;
        const uint LengthMark = 0x5AFE6071;
        const int LargestRecord = 1 << 28;
        const int SnapshotRecord = 1 << 16;

        static readonly uint[] Table = MakeTable();

        static uint[] MakeTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[i] = c;
            }
            return table;
        }

        static uint Checksum(byte[] bytes, int from, int count)
        {
            uint c = 0xFFFFFFFFu;
            for (int i = from; i < from + count; i++) c = Table[(c ^ bytes[i]) & 0xFF] ^ (c >> 8);
            return ~c;
        }

        /// <summary>A record ready to be written in one go.</summary>
        public static byte[] Frame(ByteWriter content)
        {
            byte[] inside = content.ToArray();
            var record = new byte[HeadBytes + inside.Length];
            Put(record, 0, (uint)inside.Length);
            Put(record, 4, (uint)inside.Length ^ LengthMark);
            Put(record, 8, Checksum(inside, 0, inside.Length));
            Buffer.BlockCopy(inside, 0, record, HeadBytes, inside.Length);
            return record;
        }

        static void Put(byte[] into, int at, uint v)
        {
            into[at] = (byte)v; into[at + 1] = (byte)(v >> 8); into[at + 2] = (byte)(v >> 16); into[at + 3] = (byte)(v >> 24);
        }

        // ---- entries --------------------------------------------------------------------------

        public static void Entry(ByteWriter w, SaveKind kind, ulong id, ByteWriter body)
        {
            w.Byte((byte)kind);
            w.Count(id);
            w.Count(body.Length);
            w.Bytes(body);
        }

        const int KindShift = 60;
        public const ulong LargestId = (1UL << KindShift) - 1;

        /// <summary>Sorts by kind, then by number.</summary>
        static ulong Key(byte kind, ulong id)
        {
            if (kind == 0 || kind > 15 || id > LargestId) throw new InvalidDataException("not a saved entry");
            return (ulong)kind << KindShift | id;
        }

        // ---- reading --------------------------------------------------------------------------

        /// <summary>Records in order, one in memory at a time. False at the end of the file.</summary>
        public sealed class Reader : IDisposable
        {
            readonly FileStream _file;
            readonly string _name;
            readonly bool _mayBeTorn;
            readonly byte[] _head = new byte[HeadBytes];

            /// <summary>Where the last whole record ended.</summary>
            public long Whole { get; private set; }

            /// <summary>The file stopped part way through a record, which nobody was ever told about.</summary>
            public bool Torn { get; private set; }

            /// <param name="mayBeTorn">The newest log, which a crash can cut short. Anywhere else that is damage.</param>
            public Reader(string path, bool mayBeTorn)
            {
                _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                _name = Path.GetFileName(path);
                _mayBeTorn = mayBeTorn;
            }

            public bool Next(out byte[] content)
            {
                content = null;
                long left = _file.Length - Whole;
                if (left == 0 || Torn) return false;
                if (left < HeadBytes) return Cut();

                Fill(_head, HeadBytes);
                uint length = BitConverter.ToUInt32(_head, 0), check = BitConverter.ToUInt32(_head, 4), sum = BitConverter.ToUInt32(_head, 8);
                if ((length ^ LengthMark) != check || length > LargestRecord)
                {
                    // A power cut can leave space that was set aside but never filled in.
                    if (length == 0 && check == 0 && sum == 0 && OnlyZeros()) return Cut();
                    throw Damaged();
                }
                if (length > left - HeadBytes) return Cut();

                content = new byte[length];
                Fill(content, content.Length);
                if (Checksum(content, 0, content.Length) != sum)
                {
                    content = null;
                    if (length == left - HeadBytes) return Cut();
                    throw Damaged();
                }
                Whole += HeadBytes + length;
                return true;
            }

            bool Cut()
            {
                if (!_mayBeTorn) throw Damaged();
                Torn = true;
                return false;
            }

            bool OnlyZeros()
            {
                for (int b = _file.ReadByte(); b >= 0; b = _file.ReadByte()) if (b != 0) return false;
                return true;
            }

            InvalidDataException Damaged() { return new InvalidDataException("the save file " + _name + " is damaged at byte " + Whole); }

            void Fill(byte[] into, int count)
            {
                for (int at = 0; at < count;)
                {
                    int n = _file.Read(into, at, count - at);
                    if (n == 0) throw Damaged();
                    at += n;
                }
            }

            public void Dispose() { _file.Dispose(); }
        }

        // ---- snapshots ------------------------------------------------------------------------

        /// <summary>Writes entries that come in order, then an end mark so a snapshot cut short can never pass for a whole one.</summary>
        public sealed class SnapshotWriter : IDisposable
        {
            readonly FileStream _file;
            readonly ByteWriter _record = new ByteWriter();
            ulong _last;
            long _entries;
            int _waiting;

            public SnapshotWriter(string path, byte[] header)
            {
                _file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
                var w = new ByteWriter();
                w.Bytes(header);
                Write(w);
            }

            public void Add(SaveKind kind, ulong id, ByteWriter body)
            {
                Follows(Key((byte)kind, id));
                Entry(_record, kind, id, body);
                if (_record.Length >= SnapshotRecord) Spill();
            }

            internal void Add(ulong key, byte[] from, int at, int count)
            {
                Follows(key);
                _record.Bytes(from, at, count);
                if (_record.Length >= SnapshotRecord) Spill();
            }

            void Follows(ulong key)
            {
                if (key <= _last) throw new InvalidDataException("snapshot entries are out of order");
                _last = key;
                _entries++;
            }

            void Spill() { Write(_record); _record.Clear(); }

            void Write(ByteWriter w)
            {
                byte[] record = Frame(w);
                _file.Write(record, 0, record.Length);

                // A bit at a time. Hundreds of megabytes handed to the system at once can make it hold up
                // every other write until the disk catches up, and one of those is the log players wait for.
                if ((_waiting += record.Length) < 8 << 20) return;
                _file.Flush(true);
                _waiting = 0;
            }

            /// <summary>Everything is on the disk itself when this returns, not only on its way there.</summary>
            public void Finish()
            {
                if (_record.Length > 0) Spill();
                _record.Byte((byte)SaveKind.End);
                _record.Count((ulong)_entries);
                Spill();
                _file.Flush(true);
            }

            public void Dispose() { _file.Dispose(); }
        }

        struct Slice { public byte[] In; public int At, Count; }

        /// <summary>
        /// A snapshot with newer logs laid over it, as a new file. Touches no part of the running world,
        /// so it can happen on another thread while people dig.
        /// </summary>
        public static void Merge(string snapshot, IList<string> logs, string into)
        {
            var newest = new Dictionary<ulong, Slice>();
            byte[] header = null;
            foreach (string log in logs)
            {
                using (var file = new Reader(log, false))
                {
                    byte[] content;
                    if (!file.Next(out content)) throw new InvalidDataException("the save file " + Path.GetFileName(log) + " has no beginning");
                    if (header == null) header = content;
                    else if (!Same(header, content)) throw new InvalidDataException("the save files belong to different worlds");
                    while (file.Next(out content)) Slices(content, (key, slice) => newest[key] = slice);
                }
            }

            var keys = new ulong[newest.Count];
            newest.Keys.CopyTo(keys, 0);
            Array.Sort(keys);

            int n = 0;
            using (var to = new SnapshotWriter(into, header))
            {
                if (snapshot != null)
                {
                    using (var file = new Reader(snapshot, false))
                    {
                        byte[] content;
                        if (!file.Next(out content) || !Same(header, content)) throw new InvalidDataException("the save files belong to different worlds");
                        bool ended = false;
                        while (file.Next(out content))
                        {
                            if (content.Length > 0 && content[0] == (byte)SaveKind.End) { ended = true; break; }
                            Slices(content, (key, old) =>
                            {
                                for (; n < keys.Length && keys[n] < key; n++) Add(to, keys[n], newest[keys[n]]);
                                if (n < keys.Length && keys[n] == key) { Add(to, key, newest[key]); n++; }
                                else Add(to, key, old);
                            });
                        }
                        if (!ended) throw new InvalidDataException("the save file " + Path.GetFileName(snapshot) + " is cut short");
                    }
                }
                for (; n < keys.Length; n++) Add(to, keys[n], newest[keys[n]]);
                to.Finish();
            }
        }

        static void Add(SnapshotWriter to, ulong key, Slice s) { to.Add(key, s.In, s.At, s.Count); }

        static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        static void Slices(byte[] content, Action<ulong, Slice> each)
        {
            var r = new ByteReader(content);
            while (r.Left > 0)
            {
                int from = content.Length - r.Left;
                byte kind = r.Byte();
                ulong id = r.Long();
                r.Skip(r.Items(1));
                each(Key(kind, id), new Slice { In = content, At = from, Count = content.Length - r.Left - from });
            }
        }
    }
}
