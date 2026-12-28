using UnityEngine;

namespace Terraform.View
{
    /// <summary>
    /// The sea: one flat surface at sea level, reaching well past the world's edge so the horizon is
    /// water rather than a drop. Drawn only -- nothing in the simulation knows where the water is yet,
    /// so digging below sea level beside the shore does not flood, and the player walks the seabed.
    ///
    /// Underwater the camera gets a fog tint, so being below the surface reads as being in water.
    /// </summary>
    public sealed class WaterView : MonoBehaviour
    {
        public float SeaLevel { get; private set; }

        Camera _cam;
        Material _material;
        bool _under;
        bool _fogWas;
        Color _fogColourWas;
        FogMode _fogModeWas;
        float _fogDensityWas;

        public static readonly Color UnderwaterFog = new Color(0.05f, 0.22f, 0.26f);

        public bool Initialise(float seaLevel, Vector3 worldCentre, float worldMetres, Camera cam)
        {
            _cam = cam;
            SeaLevel = seaLevel;

            _material = MaterialLibrary.Build("water", MaterialLibrary.Water, MaterialLibrary.WaterShaders);
            if (_material == null) return false;

            // Twice the world on every side: from the edge of the land the far clip is reached first.
            float half = worldMetres * 2.5f;
            var mesh = new Mesh { name = "Sea" };
            mesh.vertices = new[]
            {
                new Vector3(-half, 0f, -half), new Vector3(-half, 0f, half),
                new Vector3(half, 0f, half), new Vector3(half, 0f, -half),
            };
            mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            mesh.normals = new[] { Vector3.up, Vector3.up, Vector3.up, Vector3.up };
            mesh.bounds = new Bounds(Vector3.zero, new Vector3(half * 2f, 1f, half * 2f));

            gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = gameObject.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = _material;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;

            transform.position = new Vector3(worldCentre.x, seaLevel, worldCentre.z);

            // The colour by depth reads the scene's depth, which forward rendering only makes on request.
            if (_cam != null) _cam.depthTextureMode |= DepthTextureMode.Depth;

            Debug.LogFormat("[WaterView] sea at {0:0.0} m, {1:0} m across, shader {2}", seaLevel, half * 2f, _material.shader.name);
            return true;
        }

        void LateUpdate()
        {
            if (_cam == null) return;

            bool under = _cam.transform.position.y < SeaLevel;
            if (under == _under) return;
            _under = under;

            if (under)
            {
                _fogWas = RenderSettings.fog;
                _fogColourWas = RenderSettings.fogColor;
                _fogModeWas = RenderSettings.fogMode;
                _fogDensityWas = RenderSettings.fogDensity;

                RenderSettings.fog = true;
                RenderSettings.fogMode = FogMode.Exponential;
                RenderSettings.fogColor = UnderwaterFog;
                RenderSettings.fogDensity = 0.12f;
            }
            else
            {
                RenderSettings.fog = _fogWas;
                RenderSettings.fogColor = _fogColourWas;
                RenderSettings.fogMode = _fogModeWas;
                RenderSettings.fogDensity = _fogDensityWas;
            }
        }

        void OnDestroy()
        {
            if (_under)
            {
                RenderSettings.fog = _fogWas;
                RenderSettings.fogColor = _fogColourWas;
                RenderSettings.fogMode = _fogModeWas;
                RenderSettings.fogDensity = _fogDensityWas;
            }
        }
    }
}
