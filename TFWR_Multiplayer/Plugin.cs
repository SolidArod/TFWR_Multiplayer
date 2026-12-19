using BepInEx;
using BepInEx.Logging;
using BepInEx.Configuration;
using HarmonyLib;
using TFWR_Multiplayer.Networking;

namespace TFWR_Multiplayer
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInProcess("TheFarmerWasReplaced.exe")]
    // Uncomment and match your TFWR_MultiFarm [BepInPlugin] GUID once confirmed:
    // [BepInDependency("your.multifarm.guid", BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.solidarod.tfwr.multiplayer";
        public const string PluginName = "TFWR Multiplayer";
        public const string PluginVersion = "0.1.0";

        public static ManualLogSource Log { get; private set; }
        public static Harmony HarmonyInstance { get; private set; }

        public static ConfigEntry<string> MultiplayerMode { get; private set; }
        public static ConfigEntry<bool> DevLoopback { get; private set; }
        public static ConfigEntry<bool> SyncRemoteAudio { get; private set; }
        public static ConfigEntry<bool> ShowPartnerCursor { get; private set; }

        private void Update()
        {
            LobbyManager.Update();
        }

        private void OnDestroy()
        {
            LobbyManager.Shutdown();
        }

        private void Awake()
        {
            Log = Logger;
            HarmonyInstance = new Harmony(PluginGuid);

            MultiplayerMode = Config.Bind(
                "Multiplayer",
                "Mode",
                "Disabled",
                "Active multiplayer mode (Disabled, Mode 1: Split Co-op, Mode 2: Shared Doc, Mode 3: Dual-File Drones)."
            );
            DevLoopback = Config.Bind(
                "Multiplayer",
                "DevLoopback",
                false,
                "Use localhost UDP instead of Steam for single-PC testing."
            );
            SyncRemoteAudio = Config.Bind(
                "Multiplayer",
                "SyncRemoteAudio",
                false,
                "Play audio triggered by your partner's farm."
            );
            ShowPartnerCursor = Config.Bind(
                "Multiplayer",
                "ShowPartnerCursor",
                true,
                "Show your partner's caret and name tag in Mode 2."
            );

            HarmonyInstance.PatchAll();

            Log.LogInfo($"{PluginName} v{PluginVersion} loaded!");
        }
    }
}
