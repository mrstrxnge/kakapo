using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Alpha.EditorTools
{
    /// <summary>
    /// Reproducible macOS player build: embeds a build stamp (version, git short sha, dirty flag,
    /// build time) as Resources/BuildStamp.txt before BuildPipeline runs, then builds from the
    /// pinned scene. Exits non-zero on failure.
    /// </summary>
    public static class BuildTools
    {
        public const string ProductVersion = "0.0.1";
        public const string OutputPath = "out/player/Kakapo.app";

        private static string RunGit(string projectDir, string arguments, out int exitCode)
        {
            exitCode = -1;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = arguments,
                    WorkingDirectory = projectDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return null;
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                    exitCode = p.ExitCode;
                    return p.ExitCode == 0 ? output.Trim() : null;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static string WriteBuildStamp(string projectDir, out string git, out bool dirty)
        {
            int statusCode;
            string status = RunGit(projectDir, "status --porcelain", out statusCode);
            dirty = statusCode != 0 || !string.IsNullOrEmpty(status);
            int shaCode;
            string sha = RunGit(projectDir, "rev-parse --short HEAD", out shaCode);
            git = shaCode == 0 && !string.IsNullOrEmpty(sha) ? sha : "unknown";

            Directory.CreateDirectory("Assets/Alpha/Resources");
            string stamp = "{\"kind\":\"build_stamp\",\"version\":\"" + ProductVersion + "\",\"git\":\"" + git +
                           "\",\"dirty\":" + (dirty ? "true" : "false") + ",\"built_utc\":\"" +
                           DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + "\"}\n";
            File.WriteAllText("Assets/Alpha/Resources/BuildStamp.txt", stamp, new UTF8Encoding(false));
            return stamp.Trim();
        }

        [MenuItem("Alpha/Build macOS Player")]
        public static void BuildMacOSMenu()
        {
            int code = BuildMacOSInternal();
            if (code != 0) Debug.LogError("BUILD_FAILED code " + code);
        }

        /// <summary>Batchmode entry: Unity -batchmode -nographics -executeMethod Alpha.EditorTools.BuildTools.BuildMacOS</summary>
        public static void BuildMacOS()
        {
            int code = BuildMacOSInternal();
            EditorApplication.Exit(code);
        }

        private static int BuildMacOSInternal()
        {
            try
            {
                string projectDir = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string git;
                bool dirty;
                string stamp = WriteBuildStamp(projectDir, out git, out dirty);
                AssetDatabase.Refresh();

                bool interactions = Environment.GetEnvironmentVariable("KAKAPO_FOUNDATION_ROOM") != "1";
                string scenePath = interactions ? AlphaCommands.InteractionScenePath : AlphaCommands.ScenePath;
                if (!File.Exists(scenePath))
                {
                    string sceneError;
                    if (!AlphaCommands.CreateSmallRoomScene(out sceneError, interactions))
                    {
                        Debug.LogError("BUILD_FAILED " + sceneError);
                        return 1;
                    }
                }

                PlayerSettings.bundleVersion = ProductVersion;
                Directory.CreateDirectory("out/player");

                bool auditBuild = Environment.GetEnvironmentVariable("KAKAPO_DEVELOPMENT_AUDIT") == "1";
                string targetPath = auditBuild ? "out/audit-player/Kakapo.app" : OutputPath;
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath));
                var options = new BuildPlayerOptions
                {
                    scenes = new[] { scenePath },
                    locationPathName = targetPath,
                    target = BuildTarget.StandaloneOSX,
                    options = auditBuild ? BuildOptions.Development : BuildOptions.None,
                    extraScriptingDefines = auditBuild ? new[] { "KAKAPO_AUDIT_PROBE" } : Array.Empty<string>(),
                };
                BuildReport report = BuildPipeline.BuildPlayer(options);
                BuildSummary summary = report.summary;
                Debug.Log("BUILD_RESULT " + summary.result + " errors=" + summary.totalErrors + " size_bytes=" + summary.totalSize +
                          " time_s=" + summary.totalTime.TotalSeconds.ToString("F1"));
                if (summary.result != BuildResult.Succeeded)
                {
                    Debug.LogError("BUILD_FAILED result=" + summary.result);
                    return 1;
                }
                Debug.Log("BUILD_OK " + stamp);
                return 0;
            }
            catch (Exception ex)
            {
                Debug.LogError("BUILD_EXCEPTION " + ex);
                return 2;
            }
        }
    }
}
