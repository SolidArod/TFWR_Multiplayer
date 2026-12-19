using HarmonyLib;
using UnityEngine;

namespace TFWR_Multiplayer.Modes
{
    [HarmonyPatch(typeof(CodeWindow))]
    public static class CodeWindowSyncPatches
    {
        [HarmonyPatch(nameof(CodeWindow.Load), new[] { typeof(string), typeof(bool) })]
        [HarmonyPostfix]
        public static void LoadPostfix(CodeWindow __instance)
        {
            CodeSyncManager.OnCodeWindowLoaded(__instance);
        }

        [HarmonyPatch(nameof(CodeWindow.UpdateTokens))]
        [HarmonyPostfix]
        public static void UpdateTokensPostfix(CodeWindow __instance, bool __result)
        {
            if (__result)
                CodeSyncManager.OnLocalTokensUpdated(__instance);
        }
    }

    [HarmonyPatch(typeof(Workspace))]
    public static class WorkspaceSyncPatches
    {
        [HarmonyPatch("Start")]
        [HarmonyPostfix]
        public static void StartPostfix(Workspace __instance)
        {
            CodeSyncManager.SetWorkspace(__instance);
        }

        [HarmonyPatch(nameof(Workspace.OpenCodeWindow), new[] { typeof(string), typeof(string), typeof(Vector2), typeof(Vector2) })]
        [HarmonyPostfix]
        public static void OpenCodeWindowPostfix(Workspace __instance, string fileName)
        {
            CodeSyncManager.OnCodeWindowOpened(__instance, fileName);
        }

        [HarmonyPatch(nameof(Workspace.RenameWindow), new[] { typeof(Window), typeof(string) })]
        [HarmonyPrefix]
        public static void RenameWindowPrefix(Window window, out string __state)
        {
            __state = (window != null && window.GetComponent<CodeWindow>() != null)
                ? window.windowName
                : null;
        }

        [HarmonyPatch(nameof(Workspace.RenameWindow), new[] { typeof(Window), typeof(string) })]
        [HarmonyPostfix]
        public static void RenameWindowPostfix(Window window, string newWindowName, string __state)
        {
            if (!string.IsNullOrEmpty(__state) && window != null)
                CodeSyncManager.OnLocalFileRenamed(__state, newWindowName);
        }

        [HarmonyPatch(nameof(Workspace.RemoveWindow), new[] { typeof(Window) })]
        [HarmonyPrefix]
        public static void RemoveWindowPrefix(Workspace __instance, Window window)
        {
            if (__instance == null || !__instance.gameObject.activeInHierarchy || window == null)
                return;

            CodeWindow cw = window.GetComponent<CodeWindow>();
            if (cw != null)
                CodeSyncManager.OnLocalFileRemoved(cw.fileName);
        }
    }
}
