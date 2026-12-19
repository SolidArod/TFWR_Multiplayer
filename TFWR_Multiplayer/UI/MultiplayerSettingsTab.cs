using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TFWR_Multiplayer.UI
{
    [HarmonyPatch(typeof(OptionMenu))]
    public static class MultiplayerSettingsTab
    {
        public const string TabName = "Multiplayer";

        private static readonly string[] Modes =
        {
            "Disabled",
            "Mode 1: Split Co-op",
            "Mode 2: Shared Doc",
            "Mode 3: Dual-File Drones"
        };

        private static readonly Color RowBackgroundColor = new Color(0.20f, 0.24f, 0.28f, 0.88f);

        private static readonly FieldInfo PrefabField = AccessTools.Field(typeof(OptionMenu), "coloredButtonPrefab");
        private static readonly FieldInfo TabsContainerField = AccessTools.Field(typeof(OptionMenu), "tabsContainer");
        private static readonly FieldInfo OptionContainerField = AccessTools.Field(typeof(OptionMenu), "optionContainer");
        private static readonly FieldInfo CategoryButtonsField = AccessTools.Field(typeof(OptionMenu), "categoryButtons");
        private static readonly MethodInfo ChangeCategoryMethod = AccessTools.Method(typeof(OptionMenu), "ChangeCategory", new[] { typeof(string) });

        private static Component _statusButton;
        private static string _statusText = "Offline";

        public static void SetConnectionStatus(string status)
        {
            _statusText = string.IsNullOrEmpty(status) ? "Offline" : status;
            if (_statusButton != null)
            {
                SetButtonText(_statusButton, _statusText);
            }
        }

        [HarmonyPatch(nameof(OptionMenu.Setup))]
        [HarmonyPostfix]
        public static void SetupPostfix(OptionMenu __instance)
        {
            Component prefab = PrefabField?.GetValue(__instance) as Component;
            RectTransform tabsContainer = TabsContainerField?.GetValue(__instance) as RectTransform;
            IDictionary categoryButtons = CategoryButtonsField?.GetValue(__instance) as IDictionary;

            if (categoryButtons == null || prefab == null || tabsContainer == null)
                return;

            if (categoryButtons.Contains(TabName))
                return;

            Component mpTabButton = UnityEngine.Object.Instantiate(prefab, tabsContainer);
            mpTabButton.name = "Tab_Multiplayer";
            SetButtonText(mpTabButton, TabName);

            Button button = mpTabButton.GetComponent<Button>();
            if (button != null && ChangeCategoryMethod != null)
            {
                button.onClick.AddListener(() =>
                {
                    ChangeCategoryMethod.Invoke(__instance, new object[] { TabName });
                });
            }

            categoryButtons[TabName] = mpTabButton;
            Plugin.Log?.LogInfo("Added 'Multiplayer' tab to Options menu.");
        }

        [HarmonyPatch("ChangeCategory", new[] { typeof(string) })]
        [HarmonyPostfix]
        public static void ChangeCategoryPostfix(OptionMenu __instance, string newCategory)
        {
            _statusButton = null;

            if (newCategory != TabName)
                return;

            Component prefab = PrefabField?.GetValue(__instance) as Component;
            RectTransform container = OptionContainerField?.GetValue(__instance) as RectTransform;
            if (prefab == null || container == null)
                return;

            BuildMultiplayerRows(prefab, container);
        }

        private static void BuildMultiplayerRows(Component buttonPrefab, RectTransform container)
        {
            // 1. Mode selector (cycles through modes)
            Component modeButton = null;
            modeButton = CreateActionRow(
                container,
                buttonPrefab,
                "Multiplayer Mode",
                Plugin.MultiplayerMode.Value,
                () =>
                {
                    int currentIndex = Array.IndexOf(Modes, Plugin.MultiplayerMode.Value);
                    int nextIndex = (currentIndex + 1) % Modes.Length;
                    string nextMode = Modes[nextIndex];
                    Plugin.MultiplayerMode.Value = nextMode;
                    SetButtonText(modeButton, nextMode);
                    Plugin.Log?.LogInfo("[Multiplayer] Mode set to: " + nextMode);
                }
            );

            // 2. Connection status (read-only)
            _statusButton = CreateActionRow(container, buttonPrefab, "Connection Status", _statusText, null);
            SetButtonInteractable(_statusButton, false);

            // 3. Lobby session buttons (wired to transport in the next step)
            CreateActionRow(container, buttonPrefab, "Host Session", "Host Lobby", () =>
            {
                Plugin.Log?.LogInfo(string.Format(
                    "[Multiplayer] Host Lobby clicked (Mode={0}, Loopback={1})",
                    Plugin.MultiplayerMode.Value,
                    Plugin.DevLoopback.Value
                ));
            });

            CreateActionRow(container, buttonPrefab, "Invite Partner", "Invite Friend", () =>
            {
                Plugin.Log?.LogInfo("[Multiplayer] Invite Friend clicked.");
            });

            CreateActionRow(container, buttonPrefab, "Disconnect", "Leave Lobby", () =>
            {
                Plugin.Log?.LogInfo("[Multiplayer] Leave Lobby clicked.");
                SetConnectionStatus("Offline");
            });

            // 4. Option toggles
            CreateToggleRow(container, buttonPrefab, "Dev Loopback Test (127.0.0.1)", Plugin.DevLoopback.Value, val =>
            {
                Plugin.DevLoopback.Value = val;
                Plugin.Log?.LogInfo("[Multiplayer] Dev Loopback set to: " + val);
            });

            CreateToggleRow(container, buttonPrefab, "Sync Remote Audio", Plugin.SyncRemoteAudio.Value, val =>
            {
                Plugin.SyncRemoteAudio.Value = val;
            });

            CreateToggleRow(container, buttonPrefab, "Show Partner Cursor (Mode 2)", Plugin.ShowPartnerCursor.Value, val =>
            {
                Plugin.ShowPartnerCursor.Value = val;
            });
        }

        private static void CreateToggleRow(
            RectTransform container,
            Component buttonPrefab,
            string labelText,
            bool initialValue,
            Action<bool> onChanged)
        {
            bool current = initialValue;
            Component btn = null;
            btn = CreateActionRow(
                container,
                buttonPrefab,
                labelText,
                current ? "Enabled" : "Disabled",
                () =>
                {
                    current = !current;
                    SetButtonText(btn, current ? "Enabled" : "Disabled");
                    onChanged?.Invoke(current);
                }
            );
        }

        private static Component CreateActionRow(
            RectTransform container,
            Component buttonPrefab,
            string labelText,
            string buttonText,
            Action onClick)
        {
            GameObject rowGo = new GameObject(
                "Row_" + labelText,
                typeof(RectTransform),
                typeof(Image),
                typeof(HorizontalLayoutGroup),
                typeof(LayoutElement)
            );
            rowGo.transform.SetParent(container, false);

            Image rowBg = rowGo.GetComponent<Image>();
            rowBg.color = RowBackgroundColor;

            LayoutElement rowLayout = rowGo.GetComponent<LayoutElement>();
            rowLayout.minHeight = 46f;
            rowLayout.preferredHeight = 54f;
            rowLayout.flexibleHeight = 0f;
            rowLayout.flexibleWidth = 1f;

            HorizontalLayoutGroup hlg = rowGo.GetComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(24, 24, 6, 6);
            hlg.spacing = 16f;
            hlg.childAlignment = TextAnchor.MiddleCenter;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = true;

            GameObject labelGo = new GameObject("Label", typeof(RectTransform), typeof(LayoutElement));
            labelGo.transform.SetParent(rowGo.transform, false);

            LayoutElement labelLayout = labelGo.GetComponent<LayoutElement>();
            labelLayout.minWidth = 220f;
            labelLayout.flexibleWidth = 1f;

            CopyLabelComponent(buttonPrefab, labelGo, labelText);

            Component btn = UnityEngine.Object.Instantiate(buttonPrefab, rowGo.transform);
            btn.name = "Btn_" + labelText;
            SetButtonText(btn, buttonText);

            LayoutElement btnLayout = btn.GetComponent<LayoutElement>();
            if (btnLayout == null)
            {
                btnLayout = btn.gameObject.AddComponent<LayoutElement>();
            }
            btnLayout.minWidth = 260f;
            btnLayout.preferredWidth = 360f;
            btnLayout.flexibleWidth = 0f;

            Button unityButton = btn.GetComponent<Button>();
            if (unityButton != null && onClick != null)
            {
                unityButton.onClick.AddListener(() => onClick());
            }

            return btn;
        }

        private static void CopyLabelComponent(Component buttonPrefab, GameObject labelGo, string text)
        {
            TextMeshProUGUI templateTmp = buttonPrefab.GetComponentInChildren<TextMeshProUGUI>(true);
            if (templateTmp != null)
            {
                TextMeshProUGUI tmp = labelGo.AddComponent<TextMeshProUGUI>();
                tmp.font = templateTmp.font;
                tmp.fontSize = templateTmp.fontSize;
                tmp.fontStyle = templateTmp.fontStyle;
                tmp.color = Color.white;
                tmp.alignment = TextAlignmentOptions.MidlineLeft;
                tmp.text = text;
                return;
            }

            Text templateText = buttonPrefab.GetComponentInChildren<Text>(true);
            Text uiText = labelGo.AddComponent<Text>();
            if (templateText != null)
            {
                uiText.font = templateText.font;
                uiText.fontSize = templateText.fontSize;
                uiText.fontStyle = templateText.fontStyle;
            }
            uiText.color = Color.white;
            uiText.alignment = TextAnchor.MiddleLeft;
            uiText.text = text;
        }

        private static void SetButtonText(Component buttonComp, string text)
        {
            SetButtonMember(buttonComp, "Text", text);
        }

        private static void SetButtonInteractable(Component buttonComp, bool interactable)
        {
            SetButtonMember(buttonComp, "Interactable", interactable);
        }

        private static void SetButtonMember(Component target, string memberName, object value)
        {
            if (target == null)
                return;

            Type type = target.GetType();
            PropertyInfo prop = AccessTools.Property(type, memberName);
            if (prop != null && prop.CanWrite)
            {
                prop.SetValue(target, value, null);
                return;
            }

            FieldInfo field = AccessTools.Field(type, memberName);
            if (field != null)
            {
                field.SetValue(target, value);
                return;
            }

            Plugin.Log?.LogWarning(string.Format("[Multiplayer] Member '{0}' not found on type '{1}'.", memberName, type.FullName));
        }
    }
}
