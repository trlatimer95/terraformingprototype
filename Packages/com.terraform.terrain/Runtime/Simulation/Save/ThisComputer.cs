using Terraform.Core;

namespace Terraform.Save
{
    public static class ThisComputer
    {
        /// <summary>
        /// Made once on each computer and never shown. A player's things are kept under this and their name
        /// together, so nobody can have them on a server by typing the same name.
        /// </summary>
        public static string Secret
        {
            get
            {
                if (_secret != null) return _secret;
                _secret = CommandLine.Text("-secret", null) ?? UnityEngine.PlayerPrefs.GetString("secret", "");
                if (_secret != "") return _secret;
                _secret = System.Guid.NewGuid().ToString("N");
                UnityEngine.PlayerPrefs.SetString("secret", _secret);
                UnityEngine.PlayerPrefs.Save();
                return _secret;
            }
        }
        static string _secret;
    }
}
