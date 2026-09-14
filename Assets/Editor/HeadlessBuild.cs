using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Terraform.EditorTools
{
    /// <summary>
    /// A player build from the command line, for the headless smoke test:
    ///
    ///   Unity.exe -batchmode -quit -projectPath . -executeMethod Terraform.EditorTools.HeadlessBuild.Build -logFile build.log
    ///
    /// An ordinary Windows player, not the Dedicated Server target, which needs its own build
    /// support module. Run with -batchmode -nographics it has no graphics device, which is the
    /// part of being a server that the terrain cares about.
    /// </summary>
    public static class HeadlessBuild
    {
        const string Output = "Builds/Headless/Terraform.exe";

        public static void Build()
        {
            string[] scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();

            var options = new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = Output,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None,
            };

            BuildReport report = BuildPipeline.BuildPlayer(options);
            Debug.Log("[HeadlessBuild] " + report.summary.result + ", " + scenes.Length + " scene(s), " +
                      report.summary.totalErrors + " error(s), to " + Output);

            EditorApplication.Exit(report.summary.result == BuildResult.Succeeded ? 0 : 1);
        }
    }
}
