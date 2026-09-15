using UnityEngine;

namespace Terraform.Play
{
    /// <summary>
    /// Where the player starts, and which way they face. Drag it around in the Scene view: it draws as
    /// a person-sized capsule with an arrow for the facing, so it can be placed on terrain by eye.
    ///
    /// Only X, Z and the facing matter -- the player is stood on whatever the ground is there. Baked
    /// worlds sit at the same coordinates as the terrain they were baked from, so a spawn placed on the
    /// source terrain is exactly where the player appears. A spawn in the scene being played wins;
    /// otherwise the baked world's (recorded when it was baked from a scene holding one); otherwise
    /// the demonstration mine.
    /// </summary>
    public sealed class PlayerSpawn : MonoBehaviour
    {
        public static PlayerSpawn Find()
        {
            return FindFirstObjectByType<PlayerSpawn>();
        }

        public float Yaw { get { return transform.eulerAngles.y; } }

        /// <summary>Put the marker on the ground under it (or above it, if it has sunk in).</summary>
        [ContextMenu("Drop To Ground")]
        public void DropToGround()
        {
            Vector3 p = transform.position;
            RaycastHit hit;
            if (Physics.Raycast(new Vector3(p.x, p.y + 2000f, p.z), Vector3.down, out hit, 5000f, ~0, QueryTriggerInteraction.Ignore))
            {
                transform.position = hit.point;
                return;
            }

            // Edit mode has no physics scene for terrain until it is touched; sample the terrain directly.
            foreach (Terrain t in Terrain.activeTerrains)
            {
                Vector3 o = t.transform.position, s = t.terrainData.size;
                if (p.x < o.x || p.z < o.z || p.x > o.x + s.x || p.z > o.z + s.z) continue;
                transform.position = new Vector3(p.x, t.SampleHeight(p) + o.y, p.z);
                return;
            }
        }

        void OnDrawGizmos()
        {
            Vector3 feet = transform.position;
            Vector3 forward = Quaternion.Euler(0f, Yaw, 0f) * Vector3.forward;

            Gizmos.color = new Color(0.2f, 1f, 0.45f, 0.9f);
            const float radius = 0.4f, height = 1.8f;
            Gizmos.DrawWireSphere(feet + Vector3.up * radius, radius);
            Gizmos.DrawWireSphere(feet + Vector3.up * (height - radius), radius);
            for (int i = 0; i < 4; i++)
            {
                Vector3 side = Quaternion.Euler(0f, i * 90f, 0f) * Vector3.forward * radius;
                Gizmos.DrawLine(feet + side + Vector3.up * radius, feet + side + Vector3.up * (height - radius));
            }

            // Facing, at eye height, and a tall pole so it can be found from far off.
            Vector3 eye = feet + Vector3.up * 1.6f;
            Gizmos.DrawLine(eye, eye + forward * 1.5f);
            Gizmos.DrawLine(eye + forward * 1.5f, eye + forward * 1.1f + Quaternion.Euler(0f, 90f, 0f) * forward * 0.25f);
            Gizmos.DrawLine(eye + forward * 1.5f, eye + forward * 1.1f - Quaternion.Euler(0f, 90f, 0f) * forward * 0.25f);

            Gizmos.color = new Color(0.2f, 1f, 0.45f, 0.35f);
            Gizmos.DrawLine(feet, feet + Vector3.up * 60f);

#if UNITY_EDITOR
            UnityEditor.Handles.Label(feet + Vector3.up * 2.3f, "Player Spawn");
#endif
        }
    }
}
