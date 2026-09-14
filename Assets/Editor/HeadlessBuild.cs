using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Terraform.EditorTools
{
    /// <summary>
    /// Player builds from the command line, for the headless smoke test:
    ///
    ///   Unity.exe -batchmode -quit -projectPath . -executeMethod Terraform.EditorTools.HeadlessBuild.Build -logFile build.log
    ///   Unity.exe -batchmode -quit -projectPath . -executeMethod Terraform.EditorTools.HeadlessBuild.BuildServer -logFile build.log
    ///
    /// Build is an ordinary Windows player; run with -batchmode -nographics it has no graphics
    /// device. BuildServer is the Dedicated Server target (it needs the Dedicated Server build
    /// support module): headless by construction, UNITY_SERVER defined, and with the project's
    /// dedicated server optimisations stripping what a server should not need.
    /// </summary>
    public static class HeadlessBuild
    {
        public static void Build()
        {
            Run("Builds/Headless/Terraform.exe", StandaloneBuildSubtarget.Player);
        }

        public static void BuildServer()
        {
            Run("Builds/Server/TerraformServer.exe", StandaloneBuildSubtarget.Server);
        }

        static void Run(string Output, StandaloneBuildSubtarget subtarget)
        {
            string[] scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();

            var options = new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = Output,
                target = BuildTarget.StandaloneWindows64,
                subtarget = (int)subtarget,
                options = BuildOptions.None,
            };

            BuildReport report = BuildPipeline.BuildPlayer(options);
            Debug.Log("[HeadlessBuild] " + subtarget + " " + report.summary.result + ", " + scenes.Length + " scene(s), " +
                      report.summary.totalErrors + " error(s), to " + Output);

            EditorApplication.Exit(report.summary.result == BuildResult.Succeeded ? 0 : 1);
        }
    }
}
