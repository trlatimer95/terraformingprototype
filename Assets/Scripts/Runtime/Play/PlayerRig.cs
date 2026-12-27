using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.Span;
using Terraform.View;

namespace Terraform.Play
{
    /// <summary>
    /// The player's body in the scene: a character controller with a head, a camera and a headlamp,
    /// a set of viewpoints to jump between, and the handover between terrain and brick collision.
    /// </summary>
    public sealed class PlayerRig : MonoBehaviour
    {
        struct ViewPoint
        {
            public string Name;
            public Vector3 At;
            public float Yaw;

            public ViewPoint(string name, float x, float y, float z, float yaw)
            {
                Name = name; At = new Vector3(x, y, z); Yaw = yaw;
            }
        }

        public FirstPersonController Player { get; private set; }
        public Transform Head { get; private set; }
        public Camera Cam { get; private set; }

        /// <summary>Keeps the controller off, for runs that place the camera themselves.</summary>
        [System.NonSerialized] public bool Hold;

        public string ViewName { get { return _views == null ? "-" : _views[_view].Name; } }

        TerrainWorld _world;
        TiledTerrainView _surface;
        DugGroundRenderer _dug;
        Light _lamp;
        ViewPoint[] _views;
        int _view;
        int _deposit = -1;

        /// <summary>Make the player the first time; after that, only point it at a rebuilt world.</summary>
        public void Build(TerrainWorld world, TiledTerrainView surface, DugGroundRenderer dug, float eyeHeight)
        {
            _world = world;
            _surface = surface;
            _dug = dug;

            if (Player != null) return;

            var go = new GameObject("Player");

            // The eye is inside the capsule, and whether a ray starting there hits it depends on
            // rounding: it did not at the spawn, and did at most places O jumps to, so every swing
            // was aimed at the player's own head. Still collides with everything; only aim skips it.
            go.layer = LayerMask.NameToLayer("Ignore Raycast");
            go.transform.SetParent(transform, false);

            var cc = go.AddComponent<CharacterController>();
            cc.height = 1.8f;
            cc.radius = 0.3f;
            cc.center = new Vector3(0f, 0.9f, 0f);
            cc.slopeLimit = 55f;
            cc.stepOffset = 0.45f;
            cc.skinWidth = 0.02f;

            Head = new GameObject("Head").transform;
            Head.SetParent(go.transform, false);
            Head.localPosition = new Vector3(0f, eyeHeight, 0f);

            Player = go.AddComponent<FirstPersonController>();
            Player.Head = Head;

            var lampGo = new GameObject("Headlamp");
            lampGo.transform.SetParent(Head, false);
            _lamp = lampGo.AddComponent<Light>();
            _lamp.type = LightType.Point;
            _lamp.range = 16f;
            _lamp.intensity = 1.6f;
            _lamp.color = new Color(1f, 0.93f, 0.82f);
            _lamp.shadows = LightShadows.None;
            _lamp.enabled = false;

            // Take over whatever camera the scene has, tagged or not: a second camera at the same depth
            // draws over the player's view with a fixed one.
            Cam = Camera.main;
            if (Cam == null) Cam = FindFirstObjectByType<Camera>();
            if (Cam != null) foreach (Camera other in FindObjectsByType<Camera>(FindObjectsSortMode.None))
                if (other != Cam) other.enabled = false;
            if (Cam == null)
            {
                var camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                Cam = camGo.AddComponent<Camera>();
            }

            Cam.transform.SetParent(Head, false);
            Cam.transform.localPosition = Vector3.zero;
            Cam.transform.localRotation = Quaternion.identity;
            Cam.nearClipPlane = 0.05f;
            Cam.farClipPlane = 400f;
        }

        /// <summary>The viewpoints H cycles through. With a spawn, it is the first and where the player starts.</summary>
        public void SetViews(DemoMine.Site site, bool hasSpawn = false, Vector3 spawn = default(Vector3), float spawnYaw = 0f)
        {
            var views = new System.Collections.Generic.List<ViewPoint>();
            if (hasSpawn)
            {
                float ground = _world.GroundMetresAt(spawn.x, spawn.z);
                views.Add(new ViewPoint("spawn", spawn.x, ground + 1f, spawn.z, spawnYaw));
            }

            views.AddRange(new[]
            {
                new ViewPoint("the bench", site.X - 2.5f, site.Floor + 1f, site.Z, 90f),
                new ViewPoint("inside the adit", site.X + 3.5f, site.Floor + 0.6f, site.Z, 90f),
                new ViewPoint("the drift", site.X + 5.5f, site.Floor - 0.6f, site.Z + 5f, 0f),
                new ViewPoint("on the roof", site.X + 3.5f, site.Floor + 12f, site.Z, 90f),
                new ViewPoint("far off - watch the seam", site.X - 40f, site.Floor + 14f, site.Z, 90f),
            });
            _views = views.ToArray();
        }

        public void NextView() { GoTo(_view + 1); }

        public void GoTo(int index)
        {
            if (Player == null || _views == null) return;

            _view = ((index % _views.Length) + _views.Length) % _views.Length;
            ViewPoint view = _views[_view];

            int cx, cz;
            _world.ColumnAt(view.At.x, view.At.z, out cx, out cz);

            float ground = view.At.y;
            if (_world.Hybrid.Spans.InBounds(cx, cz))
            {
                int open = _world.Hybrid.Spans.OpenTopNear(cx, cz, SpanGrid.ToMm(view.At.y));
                ground = open != int.MinValue ? SpanGrid.ToMetres(open) : _world.GroundMetresAt(view.At.x, view.At.z);
            }

            Teleport(new Vector3(view.At.x, ground + 0.4f, view.At.z), Quaternion.Euler(0f, view.Yaw, 0f));
        }

        /// <summary>Stand on the surface above the next deposit. Returns what to tell the player.</summary>
        public string GoToNextDeposit()
        {
            if (_world.Deposits.Count == 0) return "no deposits in this world";

            _deposit = (_deposit + 1) % _world.Deposits.Count;
            OreField.Found d = _world.Deposits[_deposit];

            float surface = _world.GroundMetresAt(d.X, d.Z);
            Teleport(new Vector3(d.X, surface + 1f, d.Z), Player.transform.rotation);

            // Deposits are measured from the rock head, so add the soil: how far down from where I stand.
            float soil = _world.SoilThicknessAt(d.X, d.Z);
            return string.Format("{0} {1} of {2}: dig {3:0.0} m ({4:0.0} m soil + {5:0.0} m rock), then it runs {6} for {7:0} m",
                                 SpanMaterials.Names[d.Material], _deposit + 1, _world.Deposits.Count,
                                 soil + d.Depth, soil, d.Depth, TerrainWorld.HeadingName(d.Heading), d.Length);
        }

        void Teleport(Vector3 position, Quaternion rotation)
        {
            var cc = Player.GetComponent<CharacterController>();
            if (cc != null) cc.enabled = false;

            Player.enabled = false;
            Player.transform.SetPositionAndRotation(position, rotation);
            Player.enabled = true;

            if (cc != null) cc.enabled = true;
        }

        /// <summary>Per frame: controller on or off, collider handover, headlamp underground.</summary>
        public void Tick(bool inputBlocked)
        {
            if (Player == null) return;

            Player.enabled = !inputBlocked && !Hold;

            // The terrain's own collider stops at a hole, so over dug ground the brick takes over.
            Vector3 p = Player.transform.position;
            Collider brick = _dug.ColliderAt(p);
            Player.TerrainCollider = brick != null ? brick : _surface.ColliderAt(p.x, p.z);

            int cx, cz;
            _world.ColumnAt(p.x, p.z, out cx, out cz);
            _lamp.enabled = _world.Hybrid.Spans.InBounds(cx, cz) && _world.Hybrid.Spans.SolidAbove(cx, cz, SpanGrid.ToMm(p.y + 0.2f));
        }
    }
}
