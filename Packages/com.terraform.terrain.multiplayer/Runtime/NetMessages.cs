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
        public const int Version = 6;
        public const ushort Port = 7777;

        public static void WriteDig(ByteWriter w, DigRequest q)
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
            if (q.Action == DigAction.Flatten) w.UShort(q.Site.TargetRaw);
            if (q.Action != DigAction.Level) return;
            w.Signed(q.Site.X0);
            w.Signed(q.Site.Z0);
            w.Count(q.Site.Size);
            w.UShort(q.Site.TargetRaw);
        }

        public static DigRequest ReadDig(ByteReader r)
        {
            var q = new DigRequest { Number = r.UInt(), Action = (DigAction)r.Byte() };
            if (q.Action > DigAction.Flatten) throw new InvalidDataException("no such action");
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
            if (q.Action == DigAction.Flatten) q.Site.TargetRaw = r.UShort();
            if (q.Action == DigAction.Level)
                q.Site = new LevelSite { X0 = r.Signed(), Z0 = r.Signed(), Size = r.Int(), TargetRaw = r.UShort() };
            return q;
        }

        /// <summary>The answer, with the whole pack rather than what was added, so it cannot drift.</summary>
        public static void WriteReply(ByteWriter w, DigReply reply, IMaterialStore pack)
        {
            w.Count(reply.Number);
            w.Byte((byte)reply.Outcome);
            w.Text(reply.Reason);
            w.Count(reply.Material.Bits);
            w.Signed(reply.Vx);
            w.Signed(reply.Vz);
            for (int m = 0; m < SpanMaterials.Solids; m++) w.Signed(pack[m]);
        }

        public static DigReply ReadReply(ByteReader r, int[] pack)
        {
            var reply = new DigReply { Number = r.UInt(), Outcome = (DigOutcome)r.Byte(), Reason = r.Text(), Material = new BlockMix { Bits = r.Long() }, Vx = r.Signed(), Vz = r.Signed() };
            for (int m = 0; m < SpanMaterials.Solids; m++) pack[m] = r.Signed();
            return reply;
        }
    }
}
