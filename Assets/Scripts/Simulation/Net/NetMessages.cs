using System.IO;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Net
{
    /// <summary>The first byte of every message. Change NetFormat.Version when any of them changes shape.</summary>
    public enum NetMessage : byte
    {
        // player to server
        Hello = 1, Dig, Moves, NextVein, Place, Proof,

        // server to player
        Welcome = 32, Refused, Ground, Joined, Answers, Digest, Note, State, Challenge, Names,
    }

    public static class NetFormat
    {
        public const int Version = 3;
        public const ushort Port = 7777;

        public static void WriteDig(NetWriter w, DigRequest q)
        {
            w.Byte((byte)NetMessage.Dig);
            w.Count(q.Number);
            w.Byte((byte)q.Action);
            if (q.Action == DigAction.Mine)
            {
                w.Vector(q.Aim);
                w.Vector(q.Direction);
                w.Float(q.Bite);
                w.Bool(q.Selective);
                return;
            }
            w.Signed(q.Vx);
            w.Signed(q.Vz);
            if (q.Action != DigAction.Level) return;
            w.Signed(q.Site.X0);
            w.Signed(q.Site.Z0);
            w.Count(q.Site.Size);
            w.UShort(q.Site.TargetRaw);
        }

        public static DigRequest ReadDig(NetReader r)
        {
            var q = new DigRequest { Number = r.UInt(), Action = (DigAction)r.Byte() };
            if (q.Action > DigAction.Mine) throw new InvalidDataException("no such action");
            if (q.Action == DigAction.Mine)
            {
                q.Aim = r.Vector();
                q.Direction = r.Vector();
                q.Bite = r.Float();
                q.Selective = r.Bool();
                return q;
            }
            q.Vx = r.Signed();
            q.Vz = r.Signed();
            if (q.Action == DigAction.Level)
                q.Site = new LevelSite { X0 = r.Signed(), Z0 = r.Signed(), Size = r.Int(), TargetRaw = r.UShort() };
            return q;
        }

        /// <summary>The answer, with the whole pack rather than what was added, so it cannot drift.</summary>
        public static void WriteReply(NetWriter w, DigReply reply, MaterialPack pack)
        {
            w.Count(reply.Number);
            w.Byte((byte)reply.Outcome);
            w.Text(reply.Reason);
            w.Count(reply.Material.Bits);
            w.Signed(reply.Vx);
            w.Signed(reply.Vz);
            for (int m = 0; m < SpanMaterials.Solids; m++) w.Signed(pack[m]);
        }

        public static DigReply ReadReply(NetReader r, int[] pack)
        {
            var reply = new DigReply { Number = r.UInt(), Outcome = (DigOutcome)r.Byte(), Reason = r.Text(), Material = new BlockMix { Bits = r.Long() }, Vx = r.Signed(), Vz = r.Signed() };
            for (int m = 0; m < SpanMaterials.Solids; m++) pack[m] = r.Signed();
            return reply;
        }
    }

    /// <summary>
    /// One frame of a player's movement: keys and heading, never a position. The player's game and the
    /// server both run it, so each is rounded here once and both sides walk with the same numbers.
    /// </summary>
    public struct MoveCommand
    {
        public uint Number;

        /// <summary>How long it lasted, in hundredths of a millisecond.</summary>
        public ushort Time;
        public ushort Heading;
        public byte Pitch;
        public sbyte X, Z;
        public bool Jump, Sprint;

        public const float Longest = 0.1f;

        public float Seconds { get { return Time * 0.00001f; } }
        public float Yaw { get { return Heading * (360f / 65536f); } }
        public float PitchDegrees { get { return (Pitch - 128) * (90f / 127f); } }

        public static MoveCommand From(float seconds, float yaw, float pitch, float x, float z, bool jump, bool sprint)
        {
            return new MoveCommand
            {
                Time = (ushort)Mathf.Clamp(Mathf.RoundToInt(seconds * 100000f), 0, ushort.MaxValue),
                Heading = (ushort)(Mathf.RoundToInt(Mathf.Repeat(yaw, 360f) * (65536f / 360f)) & 0xFFFF),
                Pitch = (byte)(128 + Mathf.Clamp(Mathf.RoundToInt(pitch * (127f / 90f)), -127, 127)),
                X = (sbyte)(x > 0.1f ? 1 : x < -0.1f ? -1 : 0),
                Z = (sbyte)(z > 0.1f ? 1 : z < -0.1f ? -1 : 0),
                Jump = jump,
                Sprint = sprint,
            };
        }

        /// <summary>Six bytes. The number is not here: they are sent in runs that count up by one.</summary>
        public void Write(NetWriter w)
        {
            w.UShort(Time);
            w.UShort(Heading);
            w.Byte(Pitch);
            w.Byte((byte)((X + 1) | (Z + 1) << 2 | (Jump ? 16 : 0) | (Sprint ? 32 : 0)));
        }

        public static MoveCommand Read(NetReader r, uint number)
        {
            var c = new MoveCommand { Number = number, Time = r.UShort(), Heading = r.UShort(), Pitch = r.Byte() };
            byte keys = r.Byte();
            if ((keys & 3) == 3 || (keys >> 2 & 3) == 3) throw new InvalidDataException("no such move");
            c.X = (sbyte)((keys & 3) - 1);
            c.Z = (sbyte)((keys >> 2 & 3) - 1);
            c.Jump = (keys & 16) != 0;
            c.Sprint = (keys & 32) != 0;
            return c;
        }
    }
}
