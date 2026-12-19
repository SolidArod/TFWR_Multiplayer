using BepInEx;
using BepInEx.Logging;
using HarmonyLib;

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

        private void Awake()
        {
            Log = Logger;
            HarmonyInstance = new Harmony(PluginGuid);
            HarmonyInstance.PatchAll();

            Log.LogInfo($"{PluginName} v{PluginVersion} loaded!");
        }
    }
}
