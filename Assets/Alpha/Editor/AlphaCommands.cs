using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Alpha.Runtime;

namespace Alpha.EditorTools
{
    /// <summary>Editor entry points: build the small room scene from code (same factory as PlayMode tests).</summary>
    public static class AlphaCommands
    {
        public const string SceneDir = "Assets/Alpha/Scenes";
        public const string ScenePath = SceneDir + "/SmallRoom.unity";
        public const string InteractionScenePath = SceneDir + "/InteractionRoom.unity";

        public static bool CreateSmallRoomScene(out string error, bool interactions = false)
        {
            error = null;
            try
            {
                if (!Directory.Exists(SceneDir)) Directory.CreateDirectory(SceneDir);
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                SmallRoom.Build(interactions);
                var target = interactions ? InteractionScenePath : ScenePath;
                EditorSceneManager.MarkSceneDirty(scene);
                if (!EditorSceneManager.SaveScene(scene, target))
                {
                    error = "scene save failed: " + target;
                    return false;
                }
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(target, true) };
                Debug.Log("SCENE_OK " + target);
                return true;
            }
            catch (System.Exception ex)
            {
                error = "scene build exception: " + ex;
                return false;
            }
        }

        [MenuItem("Alpha/Build Interaction Room")]
        public static void BuildInteractionRoomMenu()
        {
            if (!CreateSmallRoomScene(out var err, true)) Debug.LogError("SCENE_FAILED " + err);
        }

        public static void BuildInteractionRoomBatch()
        {
            bool ok = CreateSmallRoomScene(out var err, true);
            if (!ok) Debug.LogError("SCENE_FAILED " + err);
            EditorApplication.Exit(ok ? 0 : 1);
        }

        [MenuItem("Alpha/Build Small Room Scene")]
        public static void BuildSmallRoomSceneMenu()
        {
            string err;
            if (!CreateSmallRoomScene(out err)) Debug.LogError("SCENE_FAILED " + err);
        }

        /// <summary>Batchmode entry: Unity -batchmode -executeMethod Alpha.EditorTools.AlphaCommands.BuildSmallRoomSceneBatch</summary>
        public static void BuildSmallRoomSceneBatch()
        {
            string err;
            bool ok = CreateSmallRoomScene(out err);
            if (!ok) Debug.LogError("SCENE_FAILED " + err);
            EditorApplication.Exit(ok ? 0 : 1);
        }

        /// <summary>
        /// Same as Project Settings > Input System Package > Input Actions > "Create and assign a
        /// default project-wide Action Asset": copies the Input System package's own default template
        /// (Player map: Move, Look, Jump, Sprint, ...) to Assets/InputSystem_Actions.inputactions and
        /// assigns it as the project-wide actions asset (InputSystem.actions).
        /// </summary>
        public static bool EnsureProjectWideInputActions(out string error)
        {
            error = null;
            try
            {
                const string assetPath = "Assets/InputSystem_Actions.inputactions";
                const string templateAssetPath = "Packages/com.unity.inputsystem/InputSystem/Editor/ProjectWideActions/ProjectWideActionsTemplate.json";
                var asset = AssetDatabase.LoadAssetAtPath<UnityEngine.InputSystem.InputActionAsset>(assetPath);
                if (asset == null)
                {
                    var info = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(templateAssetPath);
                    if (info == null) { error = "input system package template not found"; return false; }
                    string templateFile = Path.Combine(info.resolvedPath, "InputSystem/Editor/ProjectWideActions/ProjectWideActionsTemplate.json");
                    File.WriteAllText(assetPath, File.ReadAllText(templateFile));
                    AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
                    asset = AssetDatabase.LoadAssetAtPath<UnityEngine.InputSystem.InputActionAsset>(assetPath);
                }
                if (asset == null) { error = "project-wide actions asset could not be created"; return false; }
                UnityEngine.InputSystem.InputSystem.actions = asset;
                AssetDatabase.SaveAssets();
                Debug.Log("INPUT_ACTIONS_OK " + asset.name + " actions=" + asset.actionMaps.Count + " assigned=" +
                          (UnityEngine.InputSystem.InputSystem.actions != null ? UnityEngine.InputSystem.InputSystem.actions.name : "null"));
                return true;
            }
            catch (System.Exception ex)
            {
                error = "input actions setup exception: " + ex;
                return false;
            }
        }

        [MenuItem("Alpha/Ensure Project-wide Input Actions")]
        public static void EnsureProjectWideInputActionsMenu()
        {
            string err;
            if (!EnsureProjectWideInputActions(out err)) Debug.LogError("INPUT_ACTIONS_FAILED " + err);
        }

        /// <summary>Batchmode entry: Unity -batchmode -executeMethod Alpha.EditorTools.AlphaCommands.EnsureProjectWideInputActionsBatch</summary>
        public static void EnsureProjectWideInputActionsBatch()
        {
            string err;
            bool ok = EnsureProjectWideInputActions(out err);
            if (!ok) Debug.LogError("INPUT_ACTIONS_FAILED " + err);
            EditorApplication.Exit(ok ? 0 : 1);
        }
    }
}
