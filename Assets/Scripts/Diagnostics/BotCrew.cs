using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Debug = UnityEngine.Debug;

namespace Terraform.Play
{
    /// <summary>
    /// How test players behave: miners who dig mines they can walk in and out of, a group shovelling one
    /// patch of ground, and people walking about. ServerPlay runs them inside a server; NetSwarm runs them
    /// as players with connections of their own. Neither changes what they try to do.
    /// </summary>
    public abstract class BotCrew : MonoBehaviour
    {
        protected enum Role { Walker, Shoveller, Miner }

        protected sealed class Mine
        {
            public Vector3 Mouth;
            public Vector3 Heading;
            public readonly List<Vector3> Ramp = new List<Vector3>();
            public bool RampDone;
        }

        protected sealed class Bot
        {
            public int Id;
            public Role Role;
            public PlayerBody Body;
            public uint Number;

            // Walking.
            public Vector3 Home;
            public Vector3 To;
            public float Radius;
            public float Wait;
            public Vector3 Wish;
            public bool Jump;
            public float NextAct;
            public ushort Level;

            // Mining. Path runs from the mouth to the face; At is the place on it the body is making for.
            public Mine Mine;
            public bool Leads;
            public readonly List<Vector3> Path = new List<Vector3>();
            public int At;
            public Vector3 Heading;
            public int Straight;
            public int SwingsHere;
            public int Hauling;            // 0 digging, 1 on the way out, 2 on the way back
            public float NextHaul;

            // Being stuck, and being in the ground.
            public Vector3 LastSpot;
            public float LastMoved;
            public float InGround;
        }

        protected int _players = 100, _mines = 3, _miners = 2, _group = 20, _seed = 1, _tick = 30;
        protected float _radius = 12f, _minutes = 5f, _break;


        protected DiggableTerrain _scene;
        protected DigServer _server;
        protected System.Random _random;
        protected readonly List<Bot> _bots = new List<Bot>();
        protected readonly List<Mine> _mineList = new List<Mine>();
        protected float _started = -1f;
        protected Vector3 _groupAt;
        protected int _swings, _swingsMissed, _shovels, _refused, _denied, _metres, _trips, _stuck, _jammed, _touches, _spoiled;

        protected abstract Bot Add(int id, Role role, Vector3 at, float radius, float now);
        protected abstract DigReply Ask(Bot b, DigRequest ask, float now);
        protected abstract void Move(Bot b, Vector3 to);

        protected static void Say(string format, params object[] args) { Debug.Log("[PLAY] " + string.Format(format, args)); }

        /// <summary>Choose where everything goes and put everyone in place.</summary>
        protected void Lay(float now)
        {
            // Somewhere with room for the mines and the group.
            Vector3 centre = Vector3.zero, group = Vector3.zero;
            for (int attempt = 0; attempt < 500; attempt++)
            {
                centre = Land(null, 0f);
                _mineList.Clear();
                for (int t = 0; t < 400 && _mineList.Count < _mines; t++)
                {
                    Vector3 at = Cell(centre + new Vector3(Range(-48f, 48f), 0f, Range(-48f, 48f)));
                    if (!Good(at, 2.5f) || _mineList.Exists(m => Flat(m.Mouth - at) < 45f || Flat(m.Mouth - at) > 98f)) continue;
                    _mineList.Add(new Mine { Mouth = at, Heading = Uphill(at) });
                }
                bool placed = false;
                for (int t = 0; t < 200 && !placed; t++)
                {
                    group = centre + new Vector3(Range(-110f, 110f), 0f, Range(-110f, 110f));
                    group.y = _scene.World.GroundMetresAt(group.x, group.z);
                    placed = Good(group, 2.5f) && !_mineList.Exists(m => Flat(m.Mouth - group) < 50f + _radius);
                }
                if (_mineList.Count == _mines && placed) break;
            }

            _groupAt = group;
            int id = 0;
            foreach (Mine m in _mineList)
                for (int i = 0; i < _miners && id < _players; i++)
                {
                    Bot b = Add(id++, Role.Miner, m.Mouth - m.Heading * (1 + i * 2), 3f, now);
                    b.Mine = m;
                    b.Leads = i == 0;
                    b.Heading = m.Heading;
                    b.NextHaul = now + Range(60f, 90f);
                    b.Path.Add(Stand(m.Mouth - m.Heading));
                    b.NextAct = now + 1f;
                }

            ushort level = 0;
            int gx, gz;
            if (_scene.Grid.WorldToNearestVertex(group, out gx, out gz)) level = _scene.Grid.GetRaw(gx, gz);
            for (int i = 0; i < _group && id < _players; i++)
            {
                Bot b = Add(id++, Role.Shoveller, group + new Vector3(Range(-_radius, _radius), 0f, Range(-_radius, _radius)), _radius, now);
                b.Home = group;
                b.Level = level;
            }

            while (id < _players) Add(id++, Role.Walker, Land(_bots, 100f), 60f, now);
        }

        protected Vector3 Land(List<Bot> others, float apart)
        {
            HeightGrid grid = _scene.Grid;
            float across = grid.CellsX * grid.CellSize;
            for (int attempt = 0; attempt < 5000; attempt++)
            {
                var at = new Vector3(grid.Origin.x + Range(200f, across - 200f), 0f, grid.Origin.z + Range(200f, across - 200f));
                at.y = _scene.World.GroundMetresAt(at.x, at.z);
                if (Good(at, 3f) && (others == null || !others.Exists(o => Flat(o.Home - at) < apart))) return at;
            }
            return new Vector3(grid.Origin.x + across * 0.5f, 0f, grid.Origin.z + across * 0.5f);
        }

        protected bool Good(Vector3 at, float rise)
        {
            float sea = _scene.Water != null ? _scene.Water.SeaLevel : float.MinValue, h = _scene.World.GroundMetresAt(at.x, at.z);
            if (h < sea + 4f) return false;
            for (int i = 0; i < 4; i++)
                if (Mathf.Abs(_scene.World.GroundMetresAt(at.x + (i < 2 ? (i * 2 - 1) * 4f : 0f), at.z + (i < 2 ? 0f : (i * 2 - 5) * 4f)) - h) > rise) return false;
            return true;
        }

        protected Vector3 Uphill(Vector3 at)
        {
            Vector3 best = Vector3.right;
            float highest = float.MinValue;
            foreach (Vector3 d in Ways)
            {
                float h = _scene.World.GroundMetresAt(at.x + d.x * 12f, at.z + d.z * 12f);
                if (h > highest) { highest = h; best = d; }
            }
            return best;
        }

        protected static readonly Vector3[] Ways = { Vector3.right, Vector3.forward, Vector3.left, Vector3.back };

        protected Vector3 Cell(Vector3 at)
        {
            HeightGrid g = _scene.Grid;
            at.x = g.Origin.x + (Mathf.Floor((at.x - g.Origin.x) / g.CellSize) + 0.5f) * g.CellSize;
            at.z = g.Origin.z + (Mathf.Floor((at.z - g.Origin.z) / g.CellSize) + 0.5f) * g.CellSize;
            return Stand(at);
        }

        protected Vector3 Stand(Vector3 at) { at.y = _scene.World.GroundMetresAt(at.x, at.z); return at; }

        protected static float Flat(Vector3 v) { return Mathf.Sqrt(v.x * v.x + v.z * v.z); }

        protected float Range(float min, float max) { return min + (float)_random.NextDouble() * (max - min); }

        // ---- what each does -----------------------------------------------------------------------------

        protected void Think(Bot b, float now, float dt)
        {
            b.Wish = Vector3.zero;
            b.Body.Speed = 4.5f;

            if (b.Role == Role.Miner) { ThinkMiner(b, now); return; }

            if (now >= b.NextAct)
            {
                Shovel(b, now);
                b.NextAct = now + (b.Role == Role.Shoveller ? Range(0.8f, 1.6f) : Range(6f, 14f));
            }

            Vector3 to = b.To - b.Body.Feet;
            to.y = 0f;
            if (to.magnitude < 0.6f || Blocked(b, now, 4f))
            {
                b.Wait = b.Role == Role.Shoveller ? now + Range(1f, 4f) : now + Range(0f, 1f);
                b.To = b.Home + new Vector3(Range(-b.Radius, b.Radius), 0f, Range(-b.Radius, b.Radius));
                b.LastMoved = Mathf.Max(b.LastMoved, b.Wait);
                return;
            }
            if (now < b.Wait) return;

            b.Wish = to.normalized;
            if (b.Role == Role.Walker && b.Id % 3 == 0) b.Body.Speed = 8.5f;
            if (_random.NextDouble() < dt * 0.1) b.Jump = true;
            if (Blocked(b, now, 0.7f) && b.Body.Grounded) b.Jump = true;
        }

        /// <summary>Whether a body that wants to move has hardly done so for a while.</summary>
        protected static bool Blocked(Bot b, float now, float seconds)
        {
            if (Flat(b.Body.Feet - b.LastSpot) > 0.35f)
            {
                b.LastSpot = b.Body.Feet;
                b.LastMoved = Mathf.Max(b.LastMoved, now);
            }
            return now - b.LastMoved > seconds;
        }

        /// <summary>-loadFlatten has the shovellers press flatten too. Off by default, so runs compare with older ones.</summary>
        readonly bool _flatten = CommandLine.Has("-loadFlatten");

        protected void Shovel(Bot b, float now)
        {
            var ask = new DigRequest();
            Vector3 feet = b.Body.Feet;
            if (!_scene.Grid.WorldToNearestVertex(feet + new Vector3(Range(-3f, 3f), 0f, Range(-3f, 3f)), out ask.Vx, out ask.Vz)) return;

            double kind = _random.NextDouble();
            ask.Action = kind < 0.35 ? DigAction.Dig : kind < 0.7 ? DigAction.Drop : kind < 0.85 || !_flatten ? DigAction.Level : DigAction.Flatten;
            ask.Site = new LevelSite { X0 = ask.Vx - 2, Z0 = ask.Vz - 2, Size = 5, TargetRaw = b.Level };
            if (Ask(b, ask, now).Applied) _shovels++;
        }

        // ---- mining -----------------------------------------------------------------------------------------

        protected const int RampMetres = 11;

        protected void ThinkMiner(Bot b, float now)
        {
            Mine m = b.Mine;

            // The second miner waits outside until there is a way down, then takes a gallery of their own.
            if (!b.Leads && b.Path.Count == 1)
            {
                if (!m.RampDone) { b.LastMoved = now; return; }
                b.Path.AddRange(m.Ramp);
            }

            int end = b.Path.Count - 1;
            if (b.Hauling == 0 && now >= b.NextHaul && b.Path.Count > 4) b.Hauling = 1;

            Vector3 to = b.Path[b.At] - b.Body.Feet;
            to.y = 0f;
            if (to.magnitude < 0.2f)
            {
                if (b.Hauling == 1)
                {
                    if (b.At > 0) b.At--;
                    else { b.Hauling = 2; _touches++; }
                }
                else if (b.At < end) b.At++;
                else
                {
                    if (b.Hauling == 2) { b.Hauling = 0; b.NextHaul = now + Range(60f, 90f); _trips++; }
                    b.LastMoved = now;
                    if (now >= b.NextAct) Dig(b, now);
                    return;
                }
                to = b.Path[b.At] - b.Body.Feet;
                to.y = 0f;
            }

            b.Wish = Vector3.ClampMagnitude(to / 0.15f, 1f);   // slows into each spot rather than orbiting it
            if (Blocked(b, now, 0.7f) && b.Body.Grounded) b.Jump = true;
            if (Blocked(b, now, 6f)) Unstick(b, now, "in its mine, place " + b.At + " of " + end + (b.Hauling == 0 ? "" : ", walking " + (b.Hauling == 1 ? "out" : "back")));
        }

        protected void Unstick(Bot b, float now, string where)
        {
            _stuck++;
            Vector3 f = b.Body.Feet, want = b.Path[b.At];
            float other = float.MaxValue;
            foreach (Bot o in _bots) if (o != b) other = Mathf.Min(other, (o.Body.Feet - f).magnitude);
            if (other < 0.9f) _jammed++;
            if (_stuck <= 15) Say("  STUCK: miner {0} {1}, nearest body {8:0.00} m, at ({2:0.00}, {3:0.00}, {4:0.00}), wants ({5:0.00}, {6:0.00}, {7:0.00})", b.Id, where, f.x, f.y, f.z, want.x, want.y, want.z, other);
            Move(b, want + Vector3.up * 0.3f);
            b.LastMoved = now;
            b.LastSpot = b.Body.Feet;
        }

        /// <summary>One swing at the next metre, or, when it is clear, the next metre becomes part of the way.</summary>
        protected void Dig(Bot b, float now)
        {
            Vector3 last = b.Path[b.Path.Count - 1];
            bool ramp = b.Leads && !b.Mine.RampDone;
            Vector3 next = last + b.Heading;
            next.y = last.y - (ramp ? 0.5f : 0f);

            float surface = _scene.World.GroundMetresAt(next.x, next.z);
            // Near the surface, open to the sky: a skin of turf overhead would only be left hanging.
            // On a ramp, headroom is for someone still standing on the step above.
            float room = ramp ? 3f : 2.2f;
            float top = surface - next.y < room + 1.2f ? surface - next.y : room;

            for (float middle = Mathf.Max(1.5f, Mathf.Ceil(top) - 0.5f); middle > 0f; middle -= 1f)
            {
                bool solid = false;
                var scrap = Vector3.zero;
                for (float up = middle + 0.45f; up > middle - 0.5f && !solid; up -= 0.15f)
                    for (int j = 0; j < 9 && !solid; j++)
                    {
                        if (up < 0.2f || up > top) continue;   // a lip that low is stepped over
                        scrap = new Vector3(next.x + (j % 3 - 1) * 0.4f, next.y + up, next.z + (j / 3 - 1) * 0.4f);
                        solid = _scene.World.SolidAt(scrap);
                    }
                if (!solid) continue;
                if (b.SwingsHere >= 14) break;   // not coming out: turn away from it

                Swing(b, next, middle, scrap, now);
                b.SwingsHere++;
                b.NextAct = now + Range(0.7f, 1f);
                return;
            }

            if (b.SwingsHere >= 14)
            {
                _spoiled++;
                b.SwingsHere = 0;
                Turn(b);
                return;
            }

            b.SwingsHere = 0;
            b.Path.Add(next);
            b.At = b.Path.Count - 1;
            _metres++;

            if (ramp)
            {
                b.Mine.Ramp.Add(next);
                if (b.Mine.Ramp.Count >= RampMetres) { b.Mine.RampDone = true; b.Straight = 3; }
                return;
            }
            if (--b.Straight <= 0) Turn(b);
        }

        protected void Swing(Bot b, Vector3 next, float middle, Vector3 scrap, float now)
        {
            // Aim so that the cut, which goes in past what was struck, is centred where it is wanted.
            Vector3 eye = _server.EyeOf(b.Id), face = next - b.Heading * 0.45f, dir = Vector3.down;
            float want = next.y + middle, y = want;
            for (int i = 0; i < 4; i++)
            {
                dir = (new Vector3(face.x, y, face.z) - eye).normalized;
                y = want - dir.y * 0.35f;
            }

            var ask = new DigRequest { Action = DigAction.Mine, Bite = 1f, Direction = dir };
            bool full = _server.FirstSolid(eye, dir, 3f, out ask.Aim) && Mathf.Abs(ask.Aim.x - next.x) < 0.5f && Mathf.Abs(ask.Aim.z - next.z) < 0.5f
                        && Mathf.Abs(ask.Aim.y + dir.y * 0.35f - want) < 0.3f;
            if (!full)
            {
                // Something left in a corner, or a high floor in the way: chip at that instead.
                ask.Direction = (scrap - eye).normalized;
                ask.Bite = 0.5f;
                if (!_server.FirstSolid(eye, ask.Direction, 3.5f, out ask.Aim)) { _swingsMissed++; return; }
            }
            if (Ask(b, ask, now).Applied) _swings++;
        }

        /// <summary>A new heading for a level gallery, never back under the ramp and never far away.</summary>
        protected void Turn(Bot b)
        {
            Vector3 foot = b.Mine.Ramp[b.Mine.Ramp.Count - 1], here = b.Path[b.Path.Count - 1];
            for (int attempt = 0; attempt < 30; attempt++)
            {
                Vector3 way = Ways[_random.Next(4)];
                int length = _random.Next(4, 10);
                Vector3 there = here + way * length - foot;
                if (Vector3.Dot(way, b.Heading) < -0.5f || Vector3.Dot(there, b.Mine.Heading) < -0.5f || Flat(there) > 22f) continue;
                b.Heading = way;
                b.Straight = length;
                return;
            }
            b.Heading = -b.Heading;   // boxed in: go back over its own way
            b.Straight = 5;
        }
    }
}
