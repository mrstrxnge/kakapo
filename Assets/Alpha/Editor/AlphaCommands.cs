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

        public static bool CreateSmallRoomScene(out string error)
        {
            error = null;
            try
            {
                if (!Directory.Exists(SceneDir)) Directory.CreateDirectory(SceneDir);
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                SmallRoom.Build();
                EditorSceneManager.MarkSceneDirty(scene);
                if (!EditorSceneManager.SaveScene(scene, ScenePath))
                {
                    error = "scene save failed: " + ScenePath;
                    return false;
                }
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
                Debug.Log("SCENE_OK " + ScenePath);
                return true;
            }
            catch (System.Exception ex)
            {
                error = "scene build exception: " + ex;
                return false;
            }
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
    }
}
