using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using GameRuleEditor.Core;
using static PlasticPipe.PlasticProtocol.Messages.Serialization.ItemHandlerMessagesSerialization;

public static class Loader
{
    internal const string PendingPlayProjectKey = "GameRule.PendingPlayGenerationProject";
    internal const string ResumingPlayKey = "GameRule.ResumingGeneratedPlay";

    [InitializeOnLoadMethod]
    private static void InitializeAutomaticPlay()
    {
        // Legacy preferences survived closing Unity (and were shared by other projects).
        // Generation requests only belong to the current Editor session.
        EditorPrefs.DeleteKey("GameRule_AutoPlayAfterGenerate");
        EditorPrefs.DeleteKey("GameRule_PendingScriptAttach");
        EditorPrefs.DeleteKey("GameRule_ScriptAttachRetries");
        EditorApplication.update -= ContinueAutomaticPlay;
        EditorApplication.update += ContinueAutomaticPlay;
    }

    private static void ContinueAutomaticPlay()
    {
        if (!SessionState.GetBool("GameRule_AutoPlayAfterGenerate", false)) return;
        if (EditorApplication.isPlaying)
        {
            CancelAutomaticPlay();
            return;
        }
        if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling ||
            EditorApplication.isUpdating || SessionState.GetBool("GameRule_PendingScriptAttach", false) ||
            !string.IsNullOrEmpty(SessionState.GetString(PendingPlayProjectKey, ""))) return;
        if (EditorUtility.scriptCompilationFailed)
        {
            CancelAutomaticPlay();
            return;
        }
        // Consume once: a cancelled/invalid resume must not retry on every Editor update.
        SessionState.EraseBool("GameRule_AutoPlayAfterGenerate");
        SessionState.SetBool(ResumingPlayKey, true);
        EditorApplication.isPlaying = true;
    }

    internal static void CancelAutomaticPlay()
    {
        SessionState.EraseBool("GameRule_AutoPlayAfterGenerate");
        SessionState.EraseBool(ResumingPlayKey);
        SessionState.EraseString(PendingPlayProjectKey);
    }

    private static readonly string[] DefaultGameRuleTags =
    {
        "Untagged",
        "Player",
        "Enemy",
        "Obstacle"
    };

    public static void LoadJson(string fileName)
    {
        string jsonPath = Application.dataPath + "/Resources/Games/" + fileName;
        string json = File.ReadAllText(jsonPath);
        SceneJson scene = JsonUtility.FromJson<SceneJson>(json);

        // Sanitize: the JSON export strips empty arrays, so When/Do can be null after re-import
        if (scene.Cast != null)
        {
            foreach (var actor in scene.Cast)
            {
                ActorPhysicsUtility.NormalizeLegacyOverrides(actor);
                if (actor.Script == null) actor.Script = new List<SentenceJson>();
                actor.GetCustomProperties();
                foreach (var sentence in actor.Script)
                {
                    if (sentence.When == null) sentence.When = new List<string>();
                    if (sentence.Do == null) sentence.Do = new List<string>();
                }
            }
        }
        else
        {
            scene.Cast = new List<ActorJson>();
        }

        // Reject invalid imported names before replacing the scene or generated scripts.
        GameRuleProject.ValidateSceneNames(scene);

        if (scene.Gravity != null && scene.Gravity.Length >= 3)
            Physics.gravity = new Vector3(scene.Gravity[0], scene.Gravity[1], scene.Gravity[2]);

        // Preserve the descriptor order as the canonical actor evaluation order.
        // Scene instantiation reverses Cast below, but scheduler order must not be reversed.
        List<string> declarationOrder = scene.Cast.Select(actor => actor.ActorName).ToList();

        scene.Cast.Reverse();
        var newScene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        newScene.name = scene.GameName;

        // Delete default camera and light
        GameObject defaultCamera = GameObject.Find("Main Camera");
        if (defaultCamera != null) Object.DestroyImmediate(defaultCamera);
        GameObject defaultLight = GameObject.Find("Directional Light");
        if (defaultLight != null) Object.DestroyImmediate(defaultLight);

        // Instanciate GameManager from Prefab
        GameObject gameManagerPrefab = Resources.Load<GameObject>("Prefabs/GameManager");
        if (gameManagerPrefab == null)
        {
            Debug.LogError("Prefab GameManager no encontrado en Resources/Prefabs.");
            return;
        }

        GameObject gmInstance = Object.Instantiate(gameManagerPrefab);
        gmInstance.name = "GameManager";
        SoundTrackUtility.ApplyToGameManager(gmInstance, scene.SoundTrack, false);

        // Load
        CreateTags(scene.Cast);
        LoadPrefabs(scene.Cast);
        LoadScripts(scene, declarationOrder);
    }

    public static void CreateTags(List<ActorJson> actorList)
    {
        EnsureProjectTags(actorList);
    }

    /// <summary>
    /// Returns the single tag list used by actor Properties, Collision and generated scripts.
    /// Empty actor tags are intentionally ignored so they keep their existing "inherit prefab" meaning.
    /// </summary>
    public static List<string> GetProjectTags(IEnumerable<ActorJson> actors)
    {
        var result = new List<string>(DefaultGameRuleTags);
        if (actors == null) return result;

        foreach (ActorJson actor in actors)
        {
            if (actor != null && !string.IsNullOrEmpty(actor.Tag) && !result.Contains(actor.Tag))
                result.Add(actor.Tag);
        }

        return result;
    }

    public static void EnsureTagExists(string tag)
    {
        EnsureTags(new[] { tag });
    }

    public static void EnsureProjectTags(IEnumerable<ActorJson> actors)
    {
        if (actors == null) return;
        EnsureTags(actors.Where(actor => actor != null).Select(actor => actor.Tag));
    }

    /// <summary>
    /// Registers and applies a non-empty actor tag. An empty tag deliberately leaves the prefab tag unchanged.
    /// </summary>
    public static bool TryApplyTag(GameObject obj, string tag)
    {
        if (obj == null) return false;
        if (string.IsNullOrEmpty(tag)) return true;

        EnsureTagExists(tag);
        try
        {
            obj.tag = tag;
            return true;
        }
        catch (UnityException exception)
        {
            Debug.LogWarning($"Could not assign tag '{tag}' to '{obj.name}': {exception.Message}");
            return false;
        }
    }

    private static void EnsureTags(IEnumerable<string> tags)
    {
        if (tags == null) return;

        Object[] tagManagerAssets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/TagManager.asset");
        if (tagManagerAssets == null || tagManagerAssets.Length == 0)
        {
            Debug.LogError("TagManager.asset could not be loaded.");
            return;
        }

        SerializedObject tagManager = new SerializedObject(tagManagerAssets[0]);
        SerializedProperty tagsProperty = tagManager.FindProperty("tags");
        if (tagsProperty == null)
        {
            Debug.LogError("The tags property could not be found in TagManager.asset.");
            return;
        }

        HashSet<string> existingTags = new HashSet<string>(UnityEditorInternal.InternalEditorUtility.tags);
        bool changed = false;

        foreach (string tag in tags)
        {
            if (string.IsNullOrEmpty(tag) || existingTags.Contains(tag)) continue;

            int index = tagsProperty.arraySize;
            tagsProperty.InsertArrayElementAtIndex(index);
            tagsProperty.GetArrayElementAtIndex(index).stringValue = tag;
            existingTags.Add(tag);
            changed = true;
        }

        if (!changed) return;

        tagManager.ApplyModifiedProperties();
        tagManager.Update();
        AssetDatabase.SaveAssets();
    }

    private static void LoadPrefabs(List<ActorJson> actorList)
    {
        foreach (ActorJson actor in actorList)
        {
            Object prefab = AssetDatabase.LoadAssetAtPath("Assets/Resources/Prefabs/" + actor.PrefabName + ".prefab", typeof(GameObject));
            GameObject obj = (GameObject)PrefabUtility.InstantiatePrefab((GameObject)prefab);
            obj.name = actor.ActorName;

            TryApplyTag(obj, actor.Tag);
            if (actor.Position != null) obj.transform.position = new Vector3(actor.Position[0], actor.Position[1], actor.Position[2]);
            if (actor.Rotation != null) obj.transform.eulerAngles = new Vector3(actor.Rotation[0], actor.Rotation[1], actor.Rotation[2]);
            if (actor.Scale != null) obj.transform.localScale = new Vector3(actor.Scale[0], actor.Scale[1], actor.Scale[2]);
            ActorPhysicsUtility.ApplyTo(obj, actor, (GameObject)prefab);

            // Do not deactivate actors here. Generated actor scripts apply Active in Start.
            // This lets every actor run Awake and lets GameManager register the complete
            // declaration-ordered actor set before inactive actors disable themselves.
        }
        AssetDatabase.Refresh();
    }

    private static void LoadScripts(SceneJson scene, List<string> declarationOrder)
    {
        if (Directory.Exists("Assets/Resources/Scripts/"))
            Directory.Delete("Assets/Resources/Scripts/", true);
        Directory.CreateDirectory("Assets/Resources/Scripts/");

        Scripts.CreateGameManager(scene, declarationOrder);
        Scripts.Create(scene.Cast);

        // Save a flag indicating we need to attach scripts after compilation finishes
        SessionState.SetBool("GameRule_PendingScriptAttach", true);
        SessionState.SetInt("GameRule_ScriptAttachRetries", 0);

        // A prefab/scene-only edit may leave identical C# source. Still run the reload
        // callback that attaches scripts to the freshly instantiated scene and resumes Play.
        UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();
        // Force synchronous import so scripts compile before Play mode domain reload
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
    }

    // Automatically called by Unity when C# compilation finishes
    [UnityEditor.Callbacks.DidReloadScripts]
    private static void OnScriptsReloaded()
    {
        // Check if this script compilation was triggered by the Generate Scene button
        if (!SessionState.GetBool("GameRule_PendingScriptAttach", false)) return;

        int retries = SessionState.GetInt("GameRule_ScriptAttachRetries", 0);

        var scripts = Resources.LoadAll<MonoScript>("Scripts");
        int attachedCount = 0;
        int pendingCount = 0;

        foreach (var script in scripts)
        {
            System.Type scriptType = script.GetClass();
            if (scriptType == null)
            {
                // Script exists but hasn't been compiled yet — need another reload
                pendingCount++;
                continue;
            }

            GameObject obj = FindGameObjectByName(script.name);
            if (obj != null && obj.GetComponent(scriptType) == null)
            {
                obj.AddComponent(scriptType);
                attachedCount++;
            }
        }

        // Only clear the flag once all scripts resolved or we've retried enough
        if (pendingCount == 0 || retries >= 3)
        {
            SessionState.EraseBool("GameRule_PendingScriptAttach");
            SessionState.EraseInt("GameRule_ScriptAttachRetries");

            // ContinueAutomaticPlay resumes the persisted request once import/reload is idle.
        }
        else
        {
            // Keep the flag — scripts haven't compiled yet, wait for next domain reload
            SessionState.SetInt("GameRule_ScriptAttachRetries", retries + 1);
        }
    }

    /// <summary>
    /// Finds a root GameObject by name, including inactive objects.
    /// GameObject.Find() only returns active objects, so we search all root objects manually.
    /// </summary>
    private static GameObject FindGameObjectByName(string name)
    {
        // Actors created by LoadPrefabs are scene roots. A prefab child can share an
        // actor name (e.g. Player), but must never receive that actor's generated script.
        return EditorSceneManager.GetActiveScene().GetRootGameObjects()
            .FirstOrDefault(obj => obj.name == name);
    }
}
