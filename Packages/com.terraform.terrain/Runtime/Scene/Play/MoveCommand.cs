using System.IO;
using UnityEngine;
using Terraform.Core;

namespace Terraform.Play
{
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
        public void Write(ByteWriter w)
        {
            w.UShort(Time);
            w.UShort(Heading);
            w.Byte(Pitch);
            w.Byte((byte)((X + 1) | (Z + 1) << 2 | (Jump ? 16 : 0) | (Sprint ? 32 : 0)));
        }

        public static MoveCommand Read(ByteReader r, uint number)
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
