using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Terraform.EditorTools
{
    /// <summary>
    /// Materials imported from a project on another render pipeline -- an HDRP Gaia world brought
    /// into this built-in one -- arrive pointing at shader graphs this project does not have, and draw
    /// magenta. This moves them onto built-in shaders, keeping their textures: bark and other solid
    /// surfaces onto Standard, anything that was alpha-cut (needles, leaves, grass) onto the
    /// double-sided foliage shader.
    ///
    /// Only materials whose shader is missing are touched; anything that already renders is left alone.
    ///
    ///   Terraform > Fix Materials With Missing Shaders   (everything under Assets)
    ///   Unity.exe -batchmode -quit -projectPath . -executeMethod Terraform.EditorTools.ForeignMaterials.FromCommandLine [-folder Assets/X]
    /// </summary>
    public static class ForeignMaterials
    {
        const string FoliageShader = "Terraform/Foliage Cutout";

        [MenuItem("Terraform/Fix Materials With Missing Shaders")]
        static void FromMenu()
        {
            int fixedCount = Fix("Assets");
            EditorUtility.DisplayDialog("Fix Materials", fixedCount + " material(s) moved onto built-in shaders. See the console for the list.", "OK");
        }

        public static void FromCommandLine()
        {
            string[] args = System.Environment.GetCommandLineArgs();
            int i = System.Array.IndexOf(args, "-folder");
            Fix(i >= 0 && i + 1 < args.Length ? args[i + 1] : "Assets");

            i = System.Array.IndexOf(args, "-previewScene");
            if (i >= 0 && i + 1 < args.Length) Preview(args[i + 1], args[i + 2]);

            EditorApplication.Exit(0);
        }

        public static int Fix(string folder)
        {
            Shader standard = Shader.Find("Standard");
            Shader foliage = Shader.Find(FoliageShader);
            if (standard == null || foliage == null)
            {
                Debug.LogErrorFormat("[ForeignMaterials] missing a target shader: Standard {0}, {1} {2}", standard != null, FoliageShader, foliage != null);
                return 0;
            }

            int count = 0;
            foreach (string guid in AssetDatabase.FindAssets("t:Material", new[] { folder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (!path.EndsWith(".mat")) continue;

                var m = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (m == null || !Missing(m.shader)) continue;

                // Read from what the material saved, not through the material: with its shader missing,
                // Unity reports it as having no properties at all, so GetTexture finds nothing.
                var saved = new SerializedObject(m);
                Texture albedo = SavedTexture(saved, "_MainTex", "_BaseColorMap", "_BaseMap");
                Texture normal = SavedTexture(saved, "_BumpMap", "_NormalMap");
                bool cutout = SavedFloat(saved, "_AlphaCutoffEnable") > 0.5f || SavedFloat(saved, "_AlphaClip") > 0.5f;
                float cutoff = Mathf.Max(SavedFloat(saved, "_Cutoff"), SavedFloat(saved, "_AlphaCutoff"));
                if (cutout && cutoff <= 0f) cutoff = 0.5f;

                m.shader = cutout ? foliage : standard;
                m.SetTexture("_MainTex", albedo);
                m.SetTexture("_BumpMap", normal);
                m.SetColor("_Color", Color.white);
                m.SetFloat("_Glossiness", 0.05f);

                if (cutout)
                {
                    m.SetFloat("_Cutoff", cutoff);
                    m.renderQueue = -1;
                }
                else
                {
                    m.SetFloat("_Metallic", 0f);
                    if (normal != null) m.EnableKeyword("_NORMALMAP");
                }

                m.enableInstancing = true;
                EditorUtility.SetDirty(m);
                count++;

                Debug.LogFormat("[ForeignMaterials] {0} -> {1} (albedo {2}, normal {3}{4})", path, m.shader.name,
                                albedo != null ? albedo.name : "none", normal != null ? normal.name : "none",
                                cutout ? ", cutoff " + cutoff : "");
            }

            AssetDatabase.SaveAssets();
            Debug.LogFormat("[ForeignMaterials] {0} material(s) under {1} moved onto built-in shaders", count, folder);
            return count;
        }

        static bool Missing(Shader s)
        {
            return s == null || s.name == "Hidden/InternalErrorShader" || !s.isSupported;
        }

        static Texture SavedTexture(SerializedObject saved, params string[] names)
        {
            SerializedProperty list = saved.FindProperty("m_SavedProperties.m_TexEnvs");
            foreach (string n in names)
            {
                for (int i = 0; i < list.arraySize; i++)
                {
                    SerializedProperty entry = list.GetArrayElementAtIndex(i);
                    if (entry.FindPropertyRelative("first").stringValue != n) continue;
                    var texture = entry.FindPropertyRelative("second.m_Texture").objectReferenceValue as Texture;
                    if (texture != null) return texture;
                }
            }
            return null;
        }

        static float SavedFloat(SerializedObject saved, string name)
        {
            SerializedProperty list = saved.FindProperty("m_SavedProperties.m_Floats");
            for (int i = 0; i < list.arraySize; i++)
            {
                SerializedProperty entry = list.GetArrayElementAtIndex(i);
                if (entry.FindPropertyRelative("first").stringValue == name) return entry.FindPropertyRelative("second").floatValue;
            }
            return 0f;
        }

        /// <summary>A picture of the first tree on the terrain, to check by eye without opening the editor.</summary>
        static void Preview(string scenePath, string pngPath)
        {
            EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);

            Terrain found = null;
            TreeInstance tree = default(TreeInstance);
            foreach (Terrain t in Object.FindObjectsByType<Terrain>(FindObjectsSortMode.None))
            {
                if (t.terrainData.treeInstanceCount == 0) continue;
                found = t;
                tree = t.terrainData.GetTreeInstance(t.terrainData.treeInstanceCount / 2);
                break;
            }

            if (found == null)
            {
                Debug.LogWarning("[ForeignMaterials] no trees on any terrain to preview");
                return;
            }

            Vector3 at = found.transform.position + Vector3.Scale(tree.position, found.terrainData.size);
            var sun = new GameObject("Preview Sun").AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.transform.rotation = Quaternion.Euler(40f, 30f, 0f);

            var cam = new GameObject("Preview Camera").AddComponent<Camera>();
            cam.transform.position = at + new Vector3(-22f, 9f, -22f);
            cam.transform.LookAt(at + Vector3.up * 7f);
            cam.farClipPlane = 2000f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.55f, 0.7f, 0.9f);

            var rt = new RenderTexture(1280, 720, 24);
            cam.targetTexture = rt;
            cam.Render();

            RenderTexture.active = rt;
            var shot = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
            shot.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            shot.Apply();
            RenderTexture.active = null;

            Directory.CreateDirectory(Path.GetDirectoryName(pngPath));
            File.WriteAllBytes(pngPath, WorldBaker.EncodePng(shot));
            Debug.LogFormat("[ForeignMaterials] preview of the tree at {0} on {1} ({2} trees) saved to {3}", at, found.name, found.terrainData.treeInstanceCount, pngPath);
        }
    }
}
