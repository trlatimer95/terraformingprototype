using UnityEngine;
using Terraform.Core;
using Terraform.Play;

namespace Terraform.Net
{
    /// <summary>Other players' whereabouts, in centimetres from the one being told: about eleven bytes each when near.</summary>
    static class StateFormat
    {
        public delegate void Other(int id, Vector3 feet, float yaw, float pitch, byte swings);

        static Vector3Int Cm(Vector3 v) { return Vector3Int.RoundToInt(v * 100f); }

        public static void WriteOther(ByteWriter w, Vector3 from, int id, Vector3 feet, MoveCommand facing, byte swings)
        {
            Vector3Int d = Cm(feet) - Cm(from);
            w.Count(id);
            w.Signed(d.x);
            w.Signed(d.y);
            w.Signed(d.z);
            w.UShort(facing.Heading);
            w.Byte(facing.Pitch);
            w.Byte(swings);
        }

        /// <summary>They fill the rest of the message.</summary>
        public static void ReadOthers(ByteReader r, Vector3 from, Other each)
        {
            Vector3Int o = Cm(from);
            while (r.Left > 0)
            {
                int id = r.Int();
                var at = new Vector3(r.Signed() + o.x, r.Signed() + o.y, r.Signed() + o.z) * 0.01f;
                each(id, at, r.UShort() * (360f / 65536f), (r.Byte() - 128) * (90f / 127f), r.Byte());
            }
        }
    }
}
