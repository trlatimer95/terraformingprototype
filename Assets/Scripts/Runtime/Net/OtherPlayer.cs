using System.Collections.Generic;
using UnityEngine;
using Terraform.Play;
using Terraform.Span;

namespace Terraform.Net
{
    /// <summary>
    /// Somebody else, as a plain figure until there is a character model. Shown a tenth of a second late,
    /// between two places the server really had them, so they glide instead of hopping. Nothing collides
    /// with it: players pass through each other.
    /// </summary>
    public sealed class OtherPlayer
    {
        struct Heard1 { public double At; public Vector3 Feet; public float Yaw, Pitch; }

        static readonly Color[] Colours =
        {
            new Color(0.85f, 0.35f, 0.2f), new Color(0.2f, 0.5f, 0.85f), new Color(0.9f, 0.75f, 0.2f), new Color(0.6f, 0.3f, 0.7f), new Color(0.25f, 0.7f, 0.45f),
        };

        const float SwingSeconds = 0.3f;

        public readonly int Id;
        public Vector3 Feet { get; private set; }
        public double LastHeard { get; private set; }

        readonly NativeHybridBootstrap _scene;
        readonly List<Heard1> _heard = new List<Heard1>();
        readonly GameObject _go;
        readonly Transform _head, _arm;
        readonly Light _lamp;
        readonly List<Material> _materials = new List<Material>();
        int _swings = -1;
        float _swungAt = -1f;
        GUIStyle _name;

        public OtherPlayer(int id, NativeHybridBootstrap scene)
        {
            Id = id;
            _scene = scene;
            _go = new GameObject("Player " + id);

            Color colour = Colours[(id - 1) % Colours.Length];
            Part(PrimitiveType.Capsule, _go.transform, new Vector3(0f, 0.72f, 0f), new Vector3(0.55f, 0.72f, 0.4f), colour);

            _head = new GameObject("Head").transform;
            _head.SetParent(_go.transform, false);
            _head.localPosition = new Vector3(0f, 1.6f, 0f);
            Part(PrimitiveType.Sphere, _head, Vector3.zero, Vector3.one * 0.32f, new Color(0.85f, 0.68f, 0.55f));
            Part(PrimitiveType.Cube, _head, new Vector3(0f, 0.05f, 0.15f), new Vector3(0.24f, 0.07f, 0.08f), new Color(0.12f, 0.12f, 0.14f));

            _arm = new GameObject("Tool").transform;
            _arm.SetParent(_go.transform, false);
            _arm.localPosition = new Vector3(0.32f, 1.15f, 0.1f);
            Part(PrimitiveType.Cube, _arm, new Vector3(0f, 0f, 0.45f), new Vector3(0.05f, 0.05f, 0.9f), new Color(0.45f, 0.3f, 0.18f));
            Part(PrimitiveType.Cube, _arm, new Vector3(0f, 0f, 0.92f), new Vector3(0.06f, 0.3f, 0.1f), new Color(0.35f, 0.36f, 0.4f));

            _lamp = new GameObject("Headlamp").AddComponent<Light>();
            _lamp.transform.SetParent(_head, false);
            _lamp.type = LightType.Point;
            _lamp.range = 16f;
            _lamp.intensity = 1.6f;
            _lamp.color = new Color(1f, 0.93f, 0.82f);
            _lamp.enabled = false;
        }

        void Part(PrimitiveType shape, Transform parent, Vector3 at, Vector3 size, Color colour)
        {
            GameObject go = GameObject.CreatePrimitive(shape);
            Object.DestroyImmediate(go.GetComponent<Collider>());
            go.transform.SetParent(parent, false);
            go.transform.localPosition = at;
            go.transform.localScale = size;
            Material m = NativeHybridBootstrap.Lit(colour);
            if (m == null) return;
            _materials.Add(m);
            go.GetComponent<Renderer>().sharedMaterial = m;
        }

        public void Heard(double at, Vector3 feet, float yaw, float pitch, byte swings)
        {
            if (_swings >= 0 && swings != _swings) _swungAt = Time.time;
            _swings = swings;
            LastHeard = at;
            _heard.Add(new Heard1 { At = at, Feet = feet, Yaw = yaw, Pitch = pitch });
            if (_heard.Count > 60) _heard.RemoveAt(0);
        }

        /// <summary>Put them where they were at this moment of the server's clock.</summary>
        public void Show(double when)
        {
            if (_heard.Count == 0) return;
            while (_heard.Count > 2 && _heard[1].At <= when) _heard.RemoveAt(0);

            Heard1 a = _heard[0], b = _heard[_heard.Count > 1 ? 1 : 0];
            float t = b.At > a.At ? Mathf.Clamp01((float)((when - a.At) / (b.At - a.At))) : 1f;
            if ((b.Feet - a.Feet).sqrMagnitude > 9f) t = t < 1f ? 0f : 1f;     // a jump to somewhere else, not a stride

            Feet = Vector3.Lerp(a.Feet, b.Feet, t);
            _go.transform.SetPositionAndRotation(Feet, Quaternion.Euler(0f, Mathf.LerpAngle(a.Yaw, b.Yaw, t), 0f));
            float pitch = Mathf.Lerp(a.Pitch, b.Pitch, t);
            _head.localRotation = Quaternion.Euler(pitch, 0f, 0f);

            float swing = (Time.time - _swungAt) / SwingSeconds;
            _arm.localRotation = Quaternion.Euler(pitch * 0.5f - 40f + (swing >= 0f && swing < 1f ? Mathf.Sin(swing * Mathf.PI) * 75f : 0f), 0f, 0f);

            int cx, cz;
            _scene.World.ColumnAt(Feet.x, Feet.z, out cx, out cz);
            _lamp.enabled = _scene.World.Hybrid.Spans.InBounds(cx, cz) && _scene.World.Hybrid.Spans.SolidAbove(cx, cz, SpanGrid.ToMm(Feet.y + 0.2f));
        }

        public void Label(Camera cam, string name)
        {
            if (cam == null || _heard.Count == 0) return;
            Vector3 at = cam.WorldToScreenPoint(Feet + Vector3.up * 2.05f);
            if (at.z < 0.5f || at.z > 80f) return;
            if (_name == null) _name = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 14, fontStyle = FontStyle.Bold };
            var box = new Rect(at.x - 100f, Screen.height - at.y - 20f, 200f, 20f);
            _name.normal.textColor = Color.black;
            GUI.Label(new Rect(box.x + 1f, box.y + 1f, box.width, box.height), name, _name);
            _name.normal.textColor = Color.white;
            GUI.Label(box, name, _name);
        }

        public void Remove()
        {
            foreach (Material m in _materials) Object.Destroy(m);
            Object.Destroy(_go);
        }
    }
}
