using System;
using UnityEngine;
using UnityEngine.SceneManagement;
using Unity.Scripting.LifecycleManagement;

public static partial class ViceArgs
{
    /// Player: -vice-scene MiniCity | CharLab | Main boots that build scene instead of the first one (Main). Ticket #33.
    [AutoStaticsCleanup]
    public static string Scene = "";
}

/// -vice-scene in the player (ticket #33): the exe's first scene is Main (the full city with the GTA loop); this switches to
/// another build scene by name before anything in Main wakes. The Editor ignores it (Play uses the open scene).
static class SceneArg
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Pick()
    {
        if (Application.isEditor) return;
        ViceArgs.Parse();
        string want = ViceArgs.Scene;
        if (string.IsNullOrEmpty(want)) return;
        string first = SceneManager.GetActiveScene().name;
        for (int i = 0; i < SceneManager.sceneCountInBuildSettings; i++)
        {
            string path = SceneUtility.GetScenePathByBuildIndex(i);
            string name = System.IO.Path.GetFileNameWithoutExtension(path);
            if (!name.Equals(want, StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Equals(first, StringComparison.OrdinalIgnoreCase)) return;
            Debug.Log($"[Vice] scene {name} (-vice-scene) instead of {first}");
            SceneManager.LoadScene(i, LoadSceneMode.Single);
            return;
        }
        Debug.LogError($"[Vice] -vice-scene {want}: no such scene in this build; staying in {first}");
    }
}
