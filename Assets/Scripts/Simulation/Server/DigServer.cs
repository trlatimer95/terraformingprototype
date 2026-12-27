using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using Terraform.Core;

namespace Terraform.Simulation
{
    public enum DigAction : byte { Dig, Drop, Level, Mine }

    public enum DigOutcome : byte
    {
        /// <summary>The ground changed, and the player's pack with it.</summary>
        Applied,

        /// <summary>The ground's own rules said no, or there was nothing to take.</summary>
        Refused,

        OutOfReach,
        NotInSight,
        TooFast,

        /// <summary>Not something an honest client can send.</summary>
        Invalid,
    }

    /// <summary>What a player asks for. Everything in it is a claim until the server has checked it.</summary>
    public struct DigRequest
    {
        /// <summary>Counts up from one for each player. A number sent twice is answered twice and done once.</summary>
        public uint Number;
        public DigAction Action;

        /// <summary>The plot aimed at, for a shovel.</summary>
        public int Vx, Vz;

        /// <summary>The site being levelled, for Level.</summary>
        public LevelSite Site;

        /// <summary>The first solid ground under the crosshair and the way the player is looking, for a pick.</summary>
        public Vector3 Aim, Direction;

        public float Bite;
        public bool Selective;
    }

    public struct DigReply
    {
        public uint Number;
        public DigOutcome Outcome;
        public string Reason;

        /// <summary>What went into the pack, or out of it for a drop.</summary>
        public BlockMix Material;

        /// <summary>The plot that moved. Levelling picks its own.</summary>
        public int Vx, Vz;

        public bool Applied { get { return Outcome == DigOutcome.Applied; } }
    }

    /// <summary>
    /// The one way ground changes on a server: section 6 of Docs/terrain-spec.md.
    ///
    /// No camera, scene, mesh or physics. A request says who, what and where; this checks it against
    /// what the server knows of that player, applies the ground's rules, moves the material, and lists
    /// what changed so that collision and the network can catch up once an update.
    ///
    /// Everything happens on the thread that made it. The rules share scratch state between them, so
    /// two edits at once would mix up each other's material rather than fail.
    /// </summary>
    public sealed class DigServer
    {
        public sealed class Limits
        {
            public float EyeHeight = 1.6f;
            public float Reach = 5f;

            /// <summary>Room for the player having moved since they clicked, and for a plot's middle not being the point aimed at.</summary>
            public float ReachSlack = 1f;

            /// <summary>Actions a second a player can keep up, and how many can arrive at once after a pause. (tune)</summary>
            public float ActionsPerSecond = 5f;
            public float Burst = 5f;

            public float LargestBite = 1f;
            public int LargestSite = 11;
        }

        sealed class Player
        {
            public readonly MaterialPack Pack = new MaterialPack();
            public readonly DigReply[] Answers = new DigReply[Remembered];
            public Vector3 Feet;
            public uint Highest;
            public float Allowance;
            public double LastAt;
        }

        /// <summary>Replies kept for each player, so a repeat gets the first answer.</summary>
        const int Remembered = 64;

        public readonly TerrainWorld World;
        public readonly Limits Rules;

        /// <summary>Rectangles of surface and the bricks changed since the last ClearChanges.</summary>
        public readonly List<RectInt> SurfaceChanges = new List<RectInt>();
        public readonly HashSet<int> BrickChanges = new HashSet<int>();

        readonly Dictionary<int, Player> _players = new Dictionary<int, Player>();
        readonly int _thread = Thread.CurrentThread.ManagedThreadId;

        public DigServer(TerrainWorld world, Limits rules = null)
        {
            World = world;
            Rules = rules ?? new Limits();
        }

        // ---- players --------------------------------------------------------------------------

        public void Join(int player, Vector3 feet, double now)
        {
            _players[player] = new Player { Feet = feet, Allowance = Rules.Burst, LastAt = now };
        }

        public void Leave(int player) { _players.Remove(player); }

        /// <summary>Where the server has a player standing. Never taken from a request.</summary>
        public void Place(int player, Vector3 feet) { _players[player].Feet = feet; }

        public MaterialPack PackOf(int player) { return _players[player].Pack; }

        public Vector3 EyeOf(int player) { return _players[player].Feet + Vector3.up * Rules.EyeHeight; }

        // ---- requests --------------------------------------------------------------------------

        public DigReply Handle(int player, DigRequest ask, double now)
        {
            if (Thread.CurrentThread.ManagedThreadId != _thread)
                throw new System.InvalidOperationException("ground may only be changed on the thread that owns it");

            Player p;
            if (!_players.TryGetValue(player, out p)) return Answer(ask, DigOutcome.Invalid, "no such player");
            if (ask.Number == 0) return Answer(ask, DigOutcome.Invalid, "requests are numbered from one");

            DigReply earlier = p.Answers[ask.Number % Remembered];
            if (earlier.Number == ask.Number) return earlier;
            if (p.Highest >= Remembered && ask.Number <= p.Highest - Remembered) return Answer(ask, DigOutcome.Invalid, "too old to answer");

            DigReply reply = Decide(p, ask, now);
            if (reply.Number == ask.Number) p.Answers[ask.Number % Remembered] = reply;
            if (ask.Number > p.Highest) p.Highest = ask.Number;
            return reply;
        }

        DigReply Decide(Player p, DigRequest ask, double now)
        {
            p.Allowance = Mathf.Min(Rules.Burst, p.Allowance + (float)(System.Math.Max(0.0, now - p.LastAt) * Rules.ActionsPerSecond));
            p.LastAt = now;
            if (p.Allowance < 1f) return Answer(ask, DigOutcome.TooFast, "too fast");
            p.Allowance -= 1f;

            switch (ask.Action)
            {
                case DigAction.Dig: return UseShovel(p, ask, -1);
                case DigAction.Drop: return UseShovel(p, ask, +1);
                case DigAction.Level: return Level(p, ask);
                case DigAction.Mine: return Swing(p, ask);
                default: return Answer(ask, DigOutcome.Invalid, "no such action");
            }
        }

        DigReply UseShovel(Player p, DigRequest ask, int direction)
        {
            DigReply no;
            if (!MayWork(p, ask, out no)) return no;
            return Surface(ask, World.Shovel(ask.Vx, ask.Vz, direction, p.Pack), ask.Vx, ask.Vz);
        }

        DigReply Level(Player p, DigRequest ask)
        {
            if (ask.Site.Size < 1 || ask.Site.Size > Rules.LargestSite) return Answer(ask, DigOutcome.Invalid, "no such site");

            DigReply no;
            if (!MayWork(p, ask, out no)) return no;

            int vx, vz;
            SurfaceEdit edit = World.LevelOne(ask.Site, Eye(p), Rules.Reach, ask.Vx, ask.Vz, out vx, out vz, p.Pack);
            return Surface(ask, edit, vx, vz);
        }

        DigReply Swing(Player p, DigRequest ask)
        {
            float length = ask.Direction.magnitude;
            if (!Finite(ask.Aim) || !Finite(ask.Direction) || !(length > 0.5f && length < 2f)) return Answer(ask, DigOutcome.Invalid, "no such swing");
            if (!(ask.Bite >= 0.25f && ask.Bite <= Rules.LargestBite)) return Answer(ask, DigOutcome.Invalid, "no such pick");

            Vector3 eye = Eye(p);
            if (!Reaches(eye, ask.Aim)) return Answer(ask, DigOutcome.OutOfReach, "nothing within reach");
            if (!World.SolidAt(ask.Aim)) return Answer(ask, DigOutcome.Refused, "nothing there");
            if (!Sees(eye, ask.Aim)) return Answer(ask, DigOutcome.NotInSight, "something is in the way");

            Vector3 at;
            float footprint;
            World.PlanSwing(ask.Aim, ask.Direction / length, ask.Bite, true, out at, out footprint);

            DigResult dig = World.Mine(at, footprint, ask.Bite, ask.Selective, StruckSurface(eye, ask.Aim), p.Pack, ask.Aim);
            GatherBricks();

            DigReply reply = Answer(ask, dig.Yield.Total > 0 || dig.RemovedCubicMetres > 0f ? DigOutcome.Applied : DigOutcome.Refused, dig.Note);
            reply.Material = dig.Yield;
            return reply;
        }

        DigReply Surface(DigRequest ask, SurfaceEdit edit, int vx, int vz)
        {
            GatherBricks();
            if (!edit.Applied) return Answer(ask, DigOutcome.Refused, edit.Refusal);

            SurfaceChanges.Add(new RectInt(edit.VertexMinX, edit.VertexMinZ, edit.VertexMaxX - edit.VertexMinX, edit.VertexMaxZ - edit.VertexMinZ));

            DigReply reply = Answer(ask, DigOutcome.Applied, null);
            reply.Material = edit.Material;
            reply.Vx = vx;
            reply.Vz = vz;
            return reply;
        }

        // Taken after every action, because a refused edit wipes the world's own list.
        void GatherBricks()
        {
            BrickChanges.UnionWith(World.Hybrid.Dirty);
            World.Hybrid.ClearDirty();
        }

        /// <summary>Forget the changes, once collision and the network have them.</summary>
        public void ClearChanges()
        {
            SurfaceChanges.Clear();
            BrickChanges.Clear();
        }

        // ---- checks ----------------------------------------------------------------------------

        Vector3 Eye(Player p) { return p.Feet + Vector3.up * Rules.EyeHeight; }

        bool MayWork(Player p, DigRequest ask, out DigReply no)
        {
            no = new DigReply();
            if (!World.Grid.InBounds(ask.Vx, ask.Vz)) { no = Answer(ask, DigOutcome.Invalid, "no such plot"); return false; }

            Vector3 eye = Eye(p), plot = World.PlotWorld(ask.Vx, ask.Vz);
            if (!Reaches(eye, plot)) { no = Answer(ask, DigOutcome.OutOfReach, "nothing within reach"); return false; }
            if (!Sees(eye, plot)) { no = Answer(ask, DigOutcome.NotInSight, "something is in the way"); return false; }
            return true;
        }

        /// <summary>Across the ground from where the player stands, with up and down limited separately. As the player's own tool measures it.</summary>
        bool Reaches(Vector3 eye, Vector3 to)
        {
            float reach = Rules.Reach + Rules.ReachSlack, dx = to.x - eye.x, dy = to.y - eye.y, dz = to.z - eye.z;
            return dx * dx + dz * dz <= reach * reach && dy >= -(reach + 2f) && dy <= reach;
        }

        /// <summary>
        /// No ground between an eye and what it aims at. The last stretch is let off: a plot's middle can
        /// sit behind a rise in its own ground, and dug walls are drawn a little smoother than they are.
        /// </summary>
        bool Sees(Vector3 eye, Vector3 to)
        {
            const float step = 0.1f, letOff = 0.8f;
            Vector3 along = to - eye;
            float length = along.magnitude;
            if (length <= letOff) return true;

            along /= length;
            for (float t = step; t < length - letOff; t += step)
                if (World.SolidAt(eye + along * t)) return false;
            return true;
        }

        /// <summary>
        /// Whether a swing came down on open ground, and so follows the surface, or struck the wall of a
        /// pit or tunnel. Worked out here rather than believed.
        /// </summary>
        bool StruckSurface(Vector3 eye, Vector3 aim)
        {
            const float skin = 0.12f;
            int cx, cz;
            if (!World.InteractionCellAt(aim, out cx, out cz) || World.CellDugOpen(cx, cz)) return false;

            // From above ground only: a thin tunnel roof is this close to the surface too. Not simply an eye
            // higher than the aim, because ground rising in front of someone can be above their head.
            return aim.y >= World.GroundMetresAt(aim.x, aim.z) - skin && eye.y >= World.GroundMetresAt(eye.x, eye.z);
        }

        /// <summary>
        /// The first solid ground along a line of sight, without physics. For simulated players, and for
        /// anything on the server that needs to know what someone is looking at.
        /// </summary>
        public bool FirstSolid(Vector3 eye, Vector3 direction, float range, out Vector3 at)
        {
            for (float t = 0f; t <= range; t += 0.02f)
            {
                at = eye + direction * t;
                if (World.SolidAt(at)) return true;
            }
            at = eye;
            return false;
        }

        static bool Finite(Vector3 v)
        {
            float sum = v.x + v.y + v.z;
            return !float.IsNaN(sum) && !float.IsInfinity(sum);
        }

        static DigReply Answer(DigRequest ask, DigOutcome outcome, string reason)
        {
            return new DigReply { Number = ask.Number, Outcome = outcome, Reason = reason, Vx = ask.Vx, Vz = ask.Vz };
        }
    }
}
