using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Save
{
    /// <summary>What is kept of a player between visits.</summary>
    public sealed class SavedPlayer
    {
        public string Name;
        public readonly int[] Units = new int[SpanMaterials.Solids];
        public Vector3 Feet;
        public float Yaw;
    }

    /// <summary>A place where the map was changed under ground that players had already worked.</summary>
    public struct MapClash
    {
        public Vector3 Middle;
        public float Metres;            // how far across
        public int Plots;
        public float LargestDifference; // between the new map and what was kept, in metres
        public bool Dug;                // a pit or tunnel is part of it
    }

    /// <summary>
    /// A world on disk: section 8 of Docs/terrain-spec.md. The same for a server and for playing alone.
    ///
    /// The ground notes every plot, column and block that is written. Commit puts what they hold now, and
    /// the packs that changed with them, into the log as one record, and only then may anyone be told.
    /// So whatever a player has been told survives the game being killed at any moment. A power cut can
    /// lose the last second: another thread pushes the log onto the disk itself about that often.
    ///
    /// When the log has grown, that thread also merges it into a new snapshot. It works from the files,
    /// never from the running world, so nobody waits for it.
    /// </summary>
    public sealed class WorldSave : IDisposable
    {
        const string Magic = "TerraformSave";
        const int Format = 1;

        /// <summary>A log this long is merged into the snapshot, or a quarter of the snapshot if that is longer.</summary>
        public static long SmallestMerge = 16 << 20;
        const long LargestMerge = 64 << 20;

        readonly string _folder;
        readonly TerrainWorld _world;
        readonly HybridWorld _hybrid;
        readonly byte[] _header;
        FileStream _lock, _log;
        int _number;
        long _logBytes;
        bool _failed;

        readonly HashSet<int> _plots = new HashSet<int>(), _columns = new HashSet<int>(), _cells = new HashSet<int>(), _bricks = new HashSet<int>();
        readonly HashSet<long> _blocks = new HashSet<long>();
        readonly Dictionary<ulong, SavedPlayer> _players = new Dictionary<ulong, SavedPlayer>();
        readonly HashSet<ulong> _changedPlayers = new HashSet<ulong>();
        readonly ByteWriter _record = new ByteWriter(), _body = new ByteWriter();

        /// <summary>There was something here already.</summary>
        public bool Restored { get; private set; }

        /// <summary>The map had changed since this was saved.</summary>
        public bool MapChanged { get; private set; }
        public readonly List<MapClash> Clashes = new List<MapClash>();

        /// <summary>Plots that no longer match the map, for whoever draws the surface.</summary>
        public readonly List<int> RestoredPlots = new List<int>();

        public string Folder { get { return _folder; } }
        public long BytesWritten { get; private set; }
        public int Merges { get { return _merges; } }
        volatile int _merges;

        /// <summary>Set when a merge fails. The log still has everything, so play can go on, but someone should look.</summary>
        public volatile string Trouble;

        // ---- opening --------------------------------------------------------------------------

        /// <summary>Whether a folder has ground saved in it.</summary>
        public static bool Exists(string folder)
        {
            return Directory.Exists(folder) && (Directory.GetFiles(folder, "ground.*.snap").Length > 0 || Directory.GetFiles(folder, "changes.*.log").Length > 0);
        }

        /// <summary>
        /// Put back whatever is saved in a folder and go on saving there. The world must be as the map
        /// made it, with its veins laid. Throws, changing no file, if the save is damaged or not this world's.
        /// </summary>
        public WorldSave(string folder, TerrainWorld world, string map, ulong mapFingerprint)
        {
            _folder = folder;
            _world = world;
            _hybrid = world.Hybrid;
            _header = Header(map, mapFingerprint);
            Directory.CreateDirectory(folder);
            TakeLock();
            try
            {
                if (!world.Grid.Tracking) world.Grid.TrackChanges();
                Load(map, mapFingerprint);
                Watch();
                StartLog();
            }
            catch
            {
                if (_log != null) _log.Dispose();
                _lock.Dispose();
                throw;
            }

            _thread = new Thread(Background) { IsBackground = true, Name = "World save", Priority = System.Threading.ThreadPriority.BelowNormal };
            _thread.Start();
        }

        /// <summary>Two games writing one world would ruin it. The system lets go of this even if the game is killed.</summary>
        void TakeLock()
        {
            for (int tries = 0; ; tries++)
            {
                try
                {
                    _lock = new FileStream(Path.Combine(_folder, "in-use.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    return;
                }
                catch (IOException)
                {
                    if (tries >= 20) throw new IOException("this world is already open in another copy of the game");
                    Thread.Sleep(250);     // a server that was just closed may still be letting go
                }
            }
        }

        byte[] Header(string map, ulong fingerprint)
        {
            var w = new ByteWriter();
            w.Text(Magic);
            w.Count(Format);
            w.Text(map);
            w.Count(fingerprint);
            w.Count(_hybrid.Ore != null ? _hybrid.Ore.Seed : 0u);
            w.Count(_world.Grid.CellsX);
            w.Count(_world.Grid.CellsZ);
            w.Float(_world.Grid.CellSize);
            w.Count(_hybrid.ColumnsPerCell);
            w.Count(_hybrid.CellsPerBrick);
            w.Count(_world.Settings.SurfaceDetail);
            w.Signed(_hybrid.Spans.FloorMm);
            return w.ToArray();
        }

        /// <summary>The map version a file was written for, once everything else about it is known to fit.</summary>
        ulong Check(byte[] saved, string map, string file)
        {
            var r = new ByteReader(saved);
            string no = null;
            if (r.Text() != Magic) throw new InvalidDataException(file + " is not a saved world");
            int format = r.Int();
            if (format != Format) throw new InvalidDataException(file + " was saved by a different version of the game (format " + format + ", this one reads " + Format + ")");
            string of = r.Text();
            ulong fingerprint = r.Long();
            uint seed = r.UInt();
            HeightGrid g = _world.Grid;
            if (of != map) no = "it was dug on the map '" + of + "', not '" + map + "'";
            else if (seed != (_hybrid.Ore != null ? _hybrid.Ore.Seed : 0u)) no = "it belongs to different veins from the ones in ore.map";
            else if (r.Int() != g.CellsX || r.Int() != g.CellsZ || r.Float() != g.CellSize) no = "the map has changed size";
            else if (r.Int() != _hybrid.ColumnsPerCell || r.Int() != _hybrid.CellsPerBrick || r.Int() != _world.Settings.SurfaceDetail
                     || r.Signed() != _hybrid.Spans.FloorMm) no = "it was saved with different ground settings";
            if (no != null) throw new InvalidDataException("this saved world cannot be used here: " + no);
            return fingerprint;
        }

        static string Snapshot(string folder, int n) { return Path.Combine(folder, "ground." + n.ToString("000000") + ".snap"); }
        static string Log(string folder, int n) { return Path.Combine(folder, "changes." + n.ToString("000000") + ".log"); }

        static List<int> Numbers(string folder, string before, string after)
        {
            var found = new List<int>();
            foreach (string path in Directory.GetFiles(folder, before + "*" + after))
            {
                string name = Path.GetFileName(path);
                int n;
                if (name.Length > before.Length + after.Length && int.TryParse(name.Substring(before.Length, name.Length - before.Length - after.Length), out n)) found.Add(n);
            }
            found.Sort();
            return found;
        }

        void Load(string map, ulong fingerprint)
        {
            List<int> snaps = Numbers(_folder, "ground.", ".snap"), logs = Numbers(_folder, "changes.", ".log");
            _snapshot = snaps.Count > 0 ? snaps[snaps.Count - 1] : 0;
            logs.RemoveAll(n => n <= _snapshot);           // merged already; a crash came before they were cleared away
            _number = _snapshot;

            for (int i = 0; i < logs.Count; i++)
                if (logs[i] != _snapshot + 1 + i) throw new InvalidDataException("the save file changes." + (_snapshot + 1 + i).ToString("000000") + ".log is missing");

            ulong? was = null;
            var plots = new Dictionary<int, Plot>();
            if (_snapshot > 0) ReadFile(Snapshot(_folder, _snapshot), false, true, map, ref was, plots);
            for (int i = 0; i < logs.Count; i++)
            {
                string path = Log(_folder, logs[i]);
                bool newest = i == logs.Count - 1;
                long whole = ReadFile(path, newest, false, map, ref was, plots);
                if (newest && whole == 0) File.Delete(path);      // the crash came as it was being made
                else _number = logs[i];
            }

            // Read in full before anything below writes: a damaged save must be left as it was found.
            Restored = was.HasValue;
            MapChanged = Restored && was.Value != fingerprint;
            PutPlots(plots);
            if (MapChanged) NewMap(was.Value, logs);
            else ClearAway();
        }

        int _snapshot;

        /// <summary>Returns how much of it was whole. A torn end is cut off, so it cannot be taken for damage later.</summary>
        long ReadFile(string path, bool mayBeTorn, bool snapshot, string map, ref ulong? fingerprint, Dictionary<int, Plot> plots)
        {
            long whole;
            bool torn;
            using (var file = new SaveFile.Reader(path, mayBeTorn))
            {
                byte[] content;
                if (file.Next(out content))
                {
                    ulong of = Check(content, map, Path.GetFileName(path));
                    if (fingerprint.HasValue && fingerprint.Value != of) throw new InvalidDataException("the save files are for different versions of the map");
                    fingerprint = of;

                    bool ended = false;
                    while (!ended && file.Next(out content))
                    {
                        if (snapshot && content.Length > 0 && content[0] == (byte)SaveKind.End) ended = true;
                        else Apply(new ByteReader(content), plots);
                    }
                    if (snapshot && !ended) throw new InvalidDataException("the save file " + Path.GetFileName(path) + " is cut short");
                }
                else if (!mayBeTorn) throw new InvalidDataException("the save file " + Path.GetFileName(path) + " is empty");
                whole = file.Whole;
                torn = file.Torn;
            }
            if (torn && whole > 0)
            {
                Debug.LogWarningFormat("[WorldSave] {0} ends part way through a change nobody had been told about. That change is dropped.", Path.GetFileName(path));
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Write)) file.SetLength(whole);
            }
            return whole;
        }

        struct Plot { public ushort Map, Now; }

        readonly List<MaterialSpan> _spans = new List<MaterialSpan>();

        void Apply(ByteReader r, Dictionary<int, Plot> plots)
        {
            HeightGrid g = _world.Grid;
            while (r.Left > 0)
            {
                var kind = (SaveKind)r.Byte();
                ulong id = r.Long();
                int after = r.Items(1);
                after = r.Left - after;
                switch (kind)
                {
                    case SaveKind.Plot:
                        plots[Index(id, g.VertsX * g.VertsZ)] = new Plot { Map = r.UShort(), Now = r.UShort() };
                        break;

                    case SaveKind.Brick:
                        _hybrid.ReceiveCeded(Index(id, _hybrid.BricksX * _hybrid.BricksZ));
                        break;

                    case SaveKind.RockHead:
                        _hybrid.RestoreRockHead(Index(id, g.CellsX * g.CellsZ), r.Signed());
                        break;

                    case SaveKind.Column:
                        int surface = r.Signed();
                        _spans.Clear();
                        int bottom = _hybrid.Spans.FloorMm;
                        for (int n = r.Items(3); n > 0; n--)
                        {
                            bottom += r.Int();
                            int top = bottom + r.Int();
                            _spans.Add(new MaterialSpan(bottom, top, r.Byte()));
                            bottom = top;
                        }
                        _hybrid.RestoreColumn(Index(id, _hybrid.Spans.ColumnsX * _hybrid.Spans.ColumnsZ), surface, _spans);
                        break;

                    case SaveKind.Block:
                        _hybrid.Blocks.Put((long)id, new BlockMix { Bits = r.Long() });
                        break;

                    case SaveKind.Player:
                        var p = new SavedPlayer { Name = r.Text() };
                        for (int m = 0; m < p.Units.Length; m++) p.Units[m] = r.Signed();
                        p.Feet = r.Vector();
                        p.Yaw = r.Float();
                        _players[id] = p;
                        break;

                    default: throw new InvalidDataException("the save holds something this version of the game does not know");
                }
                if (r.Left != after) throw new InvalidDataException("the save holds an entry of the wrong size");
            }
        }

        static int Index(ulong id, int count)
        {
            if (id >= (ulong)count) throw new InvalidDataException("the save is about ground outside this world");
            return (int)id;
        }

        // ---- a changed map --------------------------------------------------------------------

        /// <summary>
        /// Worked ground keeps its shape. On the map it was dug on that is simply its height; on a newer one,
        /// a plot the map moved as well keeps what players had, and is listed for somebody to look at.
        /// </summary>
        void PutPlots(Dictionary<int, Plot> plots)
        {
            HeightGrid g = _world.Grid;
            var moved = new Dictionary<int, int>();
            foreach (KeyValuePair<int, Plot> p in plots)
            {
                int vx = p.Key % g.VertsX, vz = p.Key / g.VertsX;
                ushort map = g.GetStored(vx, vz);
                if (map != p.Value.Map && map != p.Value.Now) moved[p.Key] = (map & HeightGrid.MaxRaw) - (p.Value.Now & HeightGrid.MaxRaw);
                if (map == p.Value.Now) continue;
                g.SetStored(vx, vz, p.Value.Now);
                RestoredPlots.Add(p.Key);
            }
            if (moved.Count > 0) GatherClashes(moved);
        }

        /// <summary>Plots next to each other, or nearly, are one place to go and look at.</summary>
        void GatherClashes(Dictionary<int, int> moved)
        {
            const int near = 3;
            HeightGrid g = _world.Grid;
            var left = new HashSet<int>(moved.Keys);
            var next = new Stack<int>();
            foreach (int start in moved.Keys)
            {
                if (!left.Remove(start)) continue;
                int x0 = int.MaxValue, z0 = int.MaxValue, x1 = 0, z1 = 0, plots = 0, most = 0;
                bool dug = false;
                next.Push(start);
                while (next.Count > 0)
                {
                    int i = next.Pop(), vx = i % g.VertsX, vz = i / g.VertsX;
                    plots++;
                    most = Mathf.Max(most, Mathf.Abs(moved[i]));
                    x0 = Mathf.Min(x0, vx); x1 = Mathf.Max(x1, vx);
                    z0 = Mathf.Min(z0, vz); z1 = Mathf.Max(z1, vz);
                    dug |= _hybrid.CellCeded(Mathf.Min(vx, g.CellsX - 1), Mathf.Min(vz, g.CellsZ - 1));
                    for (int z = Mathf.Max(0, vz - near); z <= Mathf.Min(g.CellsZ, vz + near); z++)
                        for (int x = Mathf.Max(0, vx - near); x <= Mathf.Min(g.CellsX, vx + near); x++)
                            if (left.Remove(z * g.VertsX + x)) next.Push(z * g.VertsX + x);
                }
                int mx = (x0 + x1) / 2, mz = (z0 + z1) / 2;
                Clashes.Add(new MapClash
                {
                    Middle = g.VertexWorld(mx, mz), Metres = Mathf.Max(x1 - x0, z1 - z0) * g.CellSize, Plots = plots,
                    LargestDifference = HeightGrid.ToMetres(most), Dug = dug,
                });
            }
            Clashes.Sort((a, b) => b.LargestDifference.CompareTo(a.LargestDifference));
        }

        /// <summary>Keep the save as it was, then write a whole new one against the new map.</summary>
        void NewMap(ulong was, List<int> logs)
        {
            string keep = Path.Combine(_folder, "before map change " + (_number + 1).ToString("000000"));
            Directory.CreateDirectory(keep);
            if (_snapshot > 0) File.Copy(Snapshot(_folder, _snapshot), Path.Combine(keep, Path.GetFileName(Snapshot(_folder, _snapshot))), true);
            foreach (int n in logs) if (File.Exists(Log(_folder, n))) File.Copy(Log(_folder, n), Path.Combine(keep, Path.GetFileName(Log(_folder, n))), true);

            var said = new System.Text.StringBuilder();
            said.AppendFormat("The map changed ({0:x16} before, saved again from {1:yyyy-MM-dd HH:mm}).\r\n", was, DateTime.Now);
            said.AppendFormat("Ground nobody had worked now follows the new map. {0} worked place(s) differ from it and kept their old shape:\r\n\r\n", Clashes.Count);
            foreach (MapClash c in Clashes)
                said.AppendFormat(System.Globalization.CultureInfo.InvariantCulture, "  x {0:0}, z {1:0}, height {2:0.0}: {3} plots across {4:0} m, up to {5:0.0} m apart{6}\r\n",
                                  c.Middle.x, c.Middle.z, c.Middle.y, c.Plots, c.Metres, c.LargestDifference, c.Dug ? ", with a pit or tunnel" : "");
            said.AppendFormat("\r\nThe save from before is in the folder '{0}'.\r\n\r\n", Path.GetFileName(keep));
            File.AppendAllText(Path.Combine(_folder, "map changes to check.txt"), said.ToString());

            _number++;
            WriteWhole(Snapshot(_folder, _number));
            _snapshot = _number;
            ClearAway();
        }

        /// <summary>The whole world as one snapshot, straight from memory. For when nobody is playing yet.</summary>
        public void WriteWhole(string path)
        {
            HeightGrid g = _world.Grid;
            var plots = new HashSet<int>();
            foreach (KeyValuePair<int, ushort> v in g.Changed) plots.Add(v.Key);
            var cells = new List<int>();
            foreach (KeyValuePair<int, int> c in _hybrid.StoredRockHeads) { cells.Add(c.Key); Hold(c.Key, plots); }

            string part = path + ".part";
            using (var to = new SaveFile.SnapshotWriter(part, _header))
            {
                foreach (int i in Sorted(plots)) to.Add(SaveKind.Plot, (ulong)i, PlotBody(i));
                for (int b = 0; b < _hybrid.BricksX * _hybrid.BricksZ; b++)
                    if (_hybrid.BrickCeded(b % _hybrid.BricksX, b / _hybrid.BricksX)) to.Add(SaveKind.Brick, (ulong)b, Empty());
                foreach (int c in Sorted(cells)) to.Add(SaveKind.RockHead, (ulong)c, RockBody(c));
                foreach (int c in Sorted(_hybrid.StoredColumns)) to.Add(SaveKind.Column, (ulong)c, ColumnBody(c));
                var blocks = new List<long>();
                foreach (KeyValuePair<long, BlockMix> b in _hybrid.Blocks.Changed) blocks.Add(b.Key);
                foreach (long b in Sorted(blocks)) to.Add(SaveKind.Block, (ulong)b, BlockBody(b));
                foreach (ulong p in Sorted(_players.Keys)) to.Add(SaveKind.Player, p, PlayerBody(p));
                to.Finish();
            }
            Replace(part, path);
        }

        static T[] Sorted<T>(IEnumerable<T> of)
        {
            var all = new List<T>(of).ToArray();
            Array.Sort(all);
            return all;
        }

        static void Replace(string part, string path)
        {
            if (File.Exists(path)) File.Delete(path);
            File.Move(part, path);
        }

        /// <summary>
        /// The plots a cell's shape is drawn from. They are saved with it, even unmoved, or a new map could
        /// lift the ground around a mine and tear it open.
        /// </summary>
        void Hold(int cell, HashSet<int> plots)
        {
            HeightGrid g = _world.Grid;
            int cx = cell % g.CellsX, cz = cell / g.CellsX;
            for (int z = Mathf.Max(0, cz - 1); z <= Mathf.Min(g.CellsZ, cz + 2); z++)
                for (int x = Mathf.Max(0, cx - 1); x <= Mathf.Min(g.CellsX, cx + 2); x++) plots.Add(z * g.VertsX + x);
        }

        // ---- what each entry holds ------------------------------------------------------------

        ByteWriter Empty() { _body.Clear(); return _body; }

        ByteWriter PlotBody(int i)
        {
            int vx = i % _world.Grid.VertsX, vz = i / _world.Grid.VertsX;
            _body.Clear();
            _body.UShort(_world.Grid.OriginalRaw(vx, vz));
            _body.UShort(_world.Grid.GetStored(vx, vz));
            return _body;
        }

        ByteWriter RockBody(int cell)
        {
            _body.Clear();
            _body.Signed(_hybrid.RockHeadMm(cell % _hybrid.Ground.CellsX, cell / _hybrid.Ground.CellsX));
            return _body;
        }

        ByteWriter ColumnBody(int column)
        {
            int x = column % _hybrid.Spans.ColumnsX, z = column / _hybrid.Spans.ColumnsX;
            SpanColumn spans = _hybrid.Spans.Column(x, z);
            _body.Clear();
            _body.Signed(_hybrid.TopMm(x, z));
            _body.Count(spans.Count);
            int bottom = _hybrid.Spans.FloorMm;
            foreach (MaterialSpan s in spans)
            {
                _body.Count(s.BottomMm - bottom);
                _body.Count(s.TopMm - s.BottomMm);
                _body.Byte(s.Material);
                bottom = s.TopMm;
            }
            return _body;
        }

        ByteWriter BlockBody(long key)
        {
            BlockMix mix;
            _hybrid.Blocks.TryChanged(key, out mix);
            _body.Clear();
            _body.Count(mix.Bits);
            return _body;
        }

        ByteWriter PlayerBody(ulong key)
        {
            SavedPlayer p = _players[key];
            _body.Clear();
            _body.Text(p.Name);
            foreach (int n in p.Units) _body.Signed(n);
            _body.Vector(p.Feet);
            _body.Float(p.Yaw);
            return _body;
        }

        // ---- players --------------------------------------------------------------------------

        /// <summary>Which saved player someone is: the secret their copy of the game keeps, and the name they play under.</summary>
        public static ulong PlayerKey(string secret, string name)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] h = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(secret + "\n" + (name ?? "").Trim().ToLowerInvariant()));
                return BitConverter.ToUInt64(h, 0) & SaveFile.LargestId;
            }
        }

        public SavedPlayer PlayerOf(ulong key)
        {
            SavedPlayer p;
            return _players.TryGetValue(key, out p) ? p : null;
        }

        /// <summary>What a player has and where they stand, to go with the next Commit.</summary>
        public void Note(ulong key, string name, IMaterialStore pack, Vector3 feet, float yaw)
        {
            SavedPlayer p;
            if (!_players.TryGetValue(key, out p)) _players[key] = p = new SavedPlayer();
            p.Name = name;
            for (int m = 0; m < p.Units.Length; m++) p.Units[m] = pack[m];
            p.Feet = feet;
            p.Yaw = yaw;
            _changedPlayers.Add(key);
        }

        // ---- writing --------------------------------------------------------------------------

        void Watch()
        {
            _world.Grid.Touched = _plots;
            _hybrid.Spans.Touched = _columns;
            _hybrid.TouchedCells = _cells;
            _hybrid.TouchedBricks = _bricks;
            _hybrid.Blocks.Touched = _blocks;
        }

        void StartLog()
        {
            _number++;
            var log = new FileStream(Log(_folder, _number), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite, 1);
            var w = new ByteWriter();
            w.Bytes(_header);
            byte[] first = SaveFile.Frame(w);
            log.Write(first, 0, first.Length);
            log.Flush();
            _logBytes = first.Length;
            _log = log;
        }

        public bool Waiting { get { return _plots.Count + _columns.Count + _cells.Count + _bricks.Count + _blocks.Count + _changedPlayers.Count > 0; } }

        /// <summary>
        /// Save everything since the last one, as one record: ground and packs together, or neither. Once it
        /// returns, losing the game loses none of it. If it throws, nobody may be told any of it happened.
        /// </summary>
        public void Commit()
        {
            if (_failed) throw new IOException("this world can no longer be saved");
            if (!Waiting) return;

            foreach (int cell in _cells) Hold(cell, _plots);

            _watch.Restart();
            _record.Clear();
            foreach (int i in _plots) SaveFile.Entry(_record, SaveKind.Plot, (ulong)i, PlotBody(i));
            foreach (int b in _bricks) SaveFile.Entry(_record, SaveKind.Brick, (ulong)b, Empty());
            foreach (int c in _cells) SaveFile.Entry(_record, SaveKind.RockHead, (ulong)c, RockBody(c));
            foreach (int c in _columns) SaveFile.Entry(_record, SaveKind.Column, (ulong)c, ColumnBody(c));
            foreach (long b in _blocks) SaveFile.Entry(_record, SaveKind.Block, (ulong)b, BlockBody(b));
            foreach (ulong p in _changedPlayers) SaveFile.Entry(_record, SaveKind.Player, p, PlayerBody(p));

            byte[] record = SaveFile.Frame(_record);
            LastGatherMs = _watch.Elapsed.TotalMilliseconds;
            LastSyncing = _syncing;
            try
            {
                _log.Write(record, 0, record.Length);
                _log.Flush();
            }
            catch
            {
                _failed = true;            // whatever part of it was written is a torn end, and must stay the end
                throw;
            }
            LastWriteMs = _watch.Elapsed.TotalMilliseconds - LastGatherMs;
            LastBytes = record.Length;
            _logBytes += record.Length;
            BytesWritten += record.Length;
            _plots.Clear(); _bricks.Clear(); _cells.Clear(); _columns.Clear(); _blocks.Clear(); _changedPlayers.Clear();

            lock (_gate)
            {
                _toSync = Log(_folder, _number);
                if (_merging || _logBytes < _mergeAt) return;
                _merging = true;
            }
            Turn();
        }

        readonly System.Diagnostics.Stopwatch _watch = new System.Diagnostics.Stopwatch();
        volatile bool _syncing;

        /// <summary>Where the last Commit's time went.</summary>
        public double LastGatherMs { get; private set; }
        public double LastWriteMs { get; private set; }
        public int LastBytes { get; private set; }
        public bool LastSyncing { get; private set; }

        /// <summary>Go on in a new log, and hand the finished ones to the other thread.</summary>
        void Turn()
        {
            FileStream finished = _log;
            int upTo = _number;
            try { StartLog(); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Trouble = "a new save file could not be started: " + e.Message;
                _number = upTo;
                _log = finished;
                lock (_gate) { _merging = false; _mergeAt = _logBytes * 2; }
                return;
            }
            finished.Dispose();
            lock (_gate) { _mergeUpTo = upTo; }
            _wake.Set();
        }

        // ---- the other thread -----------------------------------------------------------------

        readonly Thread _thread;
        readonly object _gate = new object();
        readonly AutoResetEvent _wake = new AutoResetEvent(false);
        string _toSync;
        bool _merging, _closing;
        int _mergeUpTo;
        long _mergeAt = SmallestMerge;

        void Background()
        {
            while (true)
            {
                _wake.WaitOne(1000);
                string sync;
                int upTo;
                bool closing;
                lock (_gate) { sync = _toSync; _toSync = null; upTo = _mergeUpTo; _mergeUpTo = 0; closing = _closing; }

                if (sync != null)
                {
                    // A second handle on the same file: pushing it to the disk can take a while, and must not hold up a Commit.
                    _syncing = true;
                    try { using (var file = new FileStream(sync, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) file.Flush(true); }
                    catch (IOException) { lock (_gate) if (_toSync == null && File.Exists(sync)) _toSync = sync; }
                    _syncing = false;
                }
                if (upTo > 0) MergeUpTo(upTo);
                if (closing) return;
            }
        }

        void MergeUpTo(int upTo)
        {
            long next = SmallestMerge;
            try
            {
                var logs = new List<string>();
                for (int n = _snapshot + 1; n <= upTo; n++) logs.Add(Log(_folder, n));
                string path = Snapshot(_folder, upTo), part = path + ".part";
                SaveFile.Merge(_snapshot > 0 ? Snapshot(_folder, _snapshot) : null, logs, part);
                Replace(part, path);
                _snapshot = upTo;
                next = Math.Min(LargestMerge, Math.Max(SmallestMerge, new FileInfo(path).Length / 4));
                ClearAway();
                _merges++;
                Trouble = null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
            {
                Trouble = "the save could not be tidied up: " + e.Message;
            }
            lock (_gate) { _merging = false; _mergeAt = next; }
        }

        /// <summary>Remove what the newest snapshot already holds.</summary>
        void ClearAway()
        {
            foreach (int n in Numbers(_folder, "ground.", ".snap")) if (n < _snapshot) TryDelete(Snapshot(_folder, n));
            foreach (int n in Numbers(_folder, "changes.", ".log")) if (n <= _snapshot) TryDelete(Log(_folder, n));
            foreach (string part in Directory.GetFiles(_folder, "ground.*.snap.part")) TryDelete(part);
        }

        static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }                     // looked at again next time
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>Close it properly, with everything on the disk. A game that is killed loses nothing by missing this.</summary>
        public void Dispose()
        {
            if (_log == null) return;
            try { if (!_failed) Commit(); }
            finally
            {
                lock (_gate) _closing = true;
                _wake.Set();
                _thread.Join();
                try { _log.Flush(true); } catch (IOException) { }
                _log.Dispose();
                _log = null;
                _lock.Dispose();
                if (_world.Grid.Touched == _plots)
                {
                    _world.Grid.Touched = null;
                    _hybrid.Spans.Touched = null;
                    _hybrid.TouchedCells = null;
                    _hybrid.TouchedBricks = null;
                    _hybrid.Blocks.Touched = null;
                }
            }
        }
    }
}
