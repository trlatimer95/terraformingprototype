using System.IO;
using UnityEditor;
using UnityEngine;
using Terraform.Save;

namespace Terraform.EditorTools
{
    /// <summary>
    /// Terraform > Saved Worlds. Play in the editor always goes on with the world called Editor. Starting a
    /// new one sets the old one aside under another name; nothing here deletes anything.
    /// </summary>
    public static class SavedWorlds
    {
        const string Menu = "Terraform/Saved Worlds/";

        [MenuItem(Menu + "Start a New World for Play in the Editor", priority = 0)]
        public static void NewEditor() { SetAside("Editor"); }

        [MenuItem(Menu + "Start a New World for the Test Server", priority = 1)]
        public static void NewServer() { SetAside("Test server"); }

        [MenuItem(Menu + "Show Folder", priority = 20)]
        public static void Show()
        {
            Directory.CreateDirectory(Worlds.Root);
            EditorUtility.RevealInFinder(Worlds.Root);
        }

        [MenuItem(Menu + "Start a New World for Play in the Editor", true)]
        static bool NotPlaying() { return !Application.isPlaying; }

        static void SetAside(string name)
        {
            string from = Worlds.Folder(name);
            if (!Directory.Exists(from)) { Tell("The next one will be new already."); return; }
            string to = name + " until " + System.DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss");
            try { Directory.Move(from, Worlds.Folder(to)); }
            catch (IOException e) { Tell("The world is still in use. Stop the game or server first.\n\n" + e.Message); return; }
            Tell("The next one will be new. The old one is kept as '" + to + "'.");
        }

        static void Tell(string what) { EditorUtility.DisplayDialog("Saved worlds", what, "OK"); }
    }
}
