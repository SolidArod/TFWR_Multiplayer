using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using TFWR_Multiplayer.Networking;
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

        private static readonly Color FallbackRowColor = new Color(0.24f, 0.27f, 0.30f, 0.58f);
        private static readonly Color FallbackButtonColor = new Color(0.37f, 0.50f, 0.09f, 1f);
        private static readonly Color FallbackDisabledButtonColor = new Color(0.55f, 0.56f, 0.58f, 0.90f);

        private static readonly FieldInfo PrefabField = AccessTools.Field(typeof(OptionMenu), "coloredButtonPrefab");
        private static readonly FieldInfo TabsContainerField = AccessTools.Field(typeof(OptionMenu), "tabsContainer");
        private static readonly FieldInfo OptionContainerField = AccessTools.Field(typeof(OptionMenu), "optionContainer");
        private static readonly FieldInfo CategoryButtonsField = AccessTools.Field(typeof(OptionMenu), "categoryButtons");
        private static readonly MethodInfo ChangeCategoryMethod = AccessTools.Method(typeof(OptionMenu), "ChangeCategory", new[] { typeof(string) });

        private static GameObject _mpPanel;
        private static RowStyle _cachedRowStyle;
        private static Action<string> _setStatusText;
        private static Action<string> _setModeText;
        private static string _statusText = "Offline";

        public static void SyncModeButtonText(string mode)
        {
            _setModeText?.Invoke(mode);
        }

        public static void SetConnectionStatus(string status)
        {
            _statusText = string.IsNullOrEmpty(status) ? "Offline" : status;
            _setStatusText?.Invoke(_statusText);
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
            ConfigureTabBar(tabsContainer);
            Plugin.Log?.LogInfo("Added 'Multiplayer' tab to Options menu.");
        }

        [HarmonyPatch("ChangeCategory", new[] { typeof(string) })]
        [HarmonyPostfix]
        public static void ChangeCategoryPostfix(OptionMenu __instance, string newCategory)
        {
            DestroyMultiplayerPanel();

            RectTransform optionContainer = OptionContainerField?.GetValue(__instance) as RectTransform;
            if (optionContainer == null)
                return;

            if (newCategory != TabName)
            {
                // Capture the live vanilla row sprite, slicing, and transparency for the current theme
                CaptureRowStyleFromContainer(optionContainer);
                return;
            }

            Component prefab = PrefabField?.GetValue(__instance) as Component;
            RectTransform tabsContainer = TabsContainerField?.GetValue(__instance) as RectTransform;
            if (prefab == null || tabsContainer == null)
                return;

            BuildMultiplayerPanel(prefab, tabsContainer, optionContainer);
        }

        private static void DestroyMultiplayerPanel()
        {
            _setStatusText = null;
            _setModeText = null;

            if (_mpPanel != null)
            {
                _mpPanel.SetActive(false);
                UnityEngine.Object.Destroy(_mpPanel);
                _mpPanel = null;
            }
        }

        private static void ConfigureTabBar(RectTransform tabsContainer)
        {
            HorizontalLayoutGroup tabsLayout = tabsContainer.GetComponent<HorizontalLayoutGroup>();
            if (tabsLayout != null)
            {
                tabsLayout.spacing = 2f;
                tabsLayout.childControlWidth = true;
                tabsLayout.childForceExpandWidth = true;
            }

            for (int i = 0; i < tabsContainer.childCount; i++)
            {
                Transform child = tabsContainer.GetChild(i);
                LayoutElement tabLayout = child.GetComponent<LayoutElement>();
                if (tabLayout == null)
                    tabLayout = child.gameObject.AddComponent<LayoutElement>();

                bool isBack = i == 0 || child.name.IndexOf("Back", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isMp = child.name == "Tab_Multiplayer";

                tabLayout.minWidth = 0f;
                tabLayout.preferredWidth = isMp ? 110f : (isBack ? 72f : 82f);
                tabLayout.flexibleWidth = isMp ? 1.35f : (isBack ? 0.9f : 1.0f);

                foreach (TextMeshProUGUI tmp in child.GetComponentsInChildren<TextMeshProUGUI>(true))
                {
                    tmp.margin = new Vector4(2f, 0f, 2f, 0f);
                    tmp.enableAutoSizing = true;
                    tmp.fontSizeMin = 6f;
                    tmp.fontSizeMax = Mathf.Clamp(tmp.fontSize, 8f, 18f);
                    tmp.overflowMode = TextOverflowModes.Ellipsis;
                }

                foreach (Text uiText in child.GetComponentsInChildren<Text>(true))
                {
                    uiText.resizeTextForBestFit = true;
                    uiText.resizeTextMinSize = 6;
                    uiText.resizeTextMaxSize = Mathf.Clamp(uiText.fontSize, 8, 18);
                }
            }

            LayoutRebuilder.ForceRebuildLayoutImmediate(tabsContainer);
        }

        private static void BuildMultiplayerPanel(
            Component buttonPrefab,
            RectTransform tabsContainer,
            RectTransform optionContainer)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(tabsContainer);

            RectTransform hostParent = FindCommonAncestor(tabsContainer, optionContainer) ?? (optionContainer.parent as RectTransform);
            if (hostParent == null)
                hostParent = optionContainer;

            Vector3[] tabCorners = new Vector3[4];
            Vector3[] parentCorners = new Vector3[4];
            Vector3[] optionCorners = new Vector3[4];
            tabsContainer.GetWorldCorners(tabCorners);
            hostParent.GetWorldCorners(parentCorners);
            optionContainer.GetWorldCorners(optionCorners);

            Vector2 tabsBottomLeft = hostParent.InverseTransformPoint(tabCorners[0]);
            Vector2 parentBottomLeft = hostParent.InverseTransformPoint(parentCorners[0]);
            Vector2 parentTopRight = hostParent.InverseTransformPoint(parentCorners[2]);
            Vector2 optBottomLeft = hostParent.InverseTransformPoint(optionCorners[0]);
            Vector2 optTopRight = hostParent.InverseTransformPoint(optionCorners[2]);

            float leftX = (optTopRight.x - optBottomLeft.x > 60f)
                ? Mathf.Max(parentBottomLeft.x + 4f, optBottomLeft.x)
                : parentBottomLeft.x + 6f;
            float rightX = (optTopRight.x - optBottomLeft.x > 60f)
                ? Mathf.Min(parentTopRight.x - 4f, optTopRight.x)
                : parentTopRight.x - 6f;

            float topY = tabsBottomLeft.y - 6f;
            float bottomY = parentBottomLeft.y + 8f;
            float availableHeight = topY - bottomY;

            if (availableHeight < 80f)
            {
                bottomY = parentBottomLeft.y + 4f;
                topY = parentTopRight.y - Mathf.Clamp(tabsContainer.rect.height + 8f, 44f, 70f);
                availableHeight = Mathf.Max(120f, topY - bottomY);
            }

            // Root viewport anchored strictly below tabsContainer
            _mpPanel = new GameObject(
                "MultiplayerPanel",
                typeof(RectTransform),
                typeof(Image),
                typeof(RectMask2D),
                typeof(ScrollRect),
                typeof(LayoutElement)
            );
            _mpPanel.transform.SetParent(hostParent, false);

            LayoutElement ignoreLayout = _mpPanel.GetComponent<LayoutElement>();
            ignoreLayout.ignoreLayout = true;

            Image hitCatcher = _mpPanel.GetComponent<Image>();
            hitCatcher.color = new Color(0f, 0f, 0f, 0f);
            hitCatcher.raycastTarget = true;

            RectTransform panelRt = _mpPanel.GetComponent<RectTransform>();
            Rect parentRect = hostParent.rect;
            panelRt.anchorMin = new Vector2(
                Mathf.InverseLerp(parentRect.xMin, parentRect.xMax, leftX),
                Mathf.InverseLerp(parentRect.yMin, parentRect.yMax, bottomY)
            );
            panelRt.anchorMax = new Vector2(
                Mathf.InverseLerp(parentRect.xMin, parentRect.xMax, rightX),
                Mathf.InverseLerp(parentRect.yMin, parentRect.yMax, topY)
            );
            panelRt.offsetMin = Vector2.zero;
            panelRt.offsetMax = Vector2.zero;
            panelRt.localScale = Vector3.one;
            panelRt.localRotation = Quaternion.identity;
            panelRt.localPosition = new Vector3(panelRt.localPosition.x, panelRt.localPosition.y, 0f);

            // Scroll content inside the clipped viewport
            GameObject contentGo = new GameObject(
                "Content",
                typeof(RectTransform),
                typeof(VerticalLayoutGroup),
                typeof(ContentSizeFitter)
            );
            contentGo.transform.SetParent(_mpPanel.transform, false);

            RectTransform contentRt = contentGo.GetComponent<RectTransform>();
            contentRt.anchorMin = new Vector2(0f, 1f);
            contentRt.anchorMax = new Vector2(1f, 1f);
            contentRt.pivot = new Vector2(0.5f, 1f);
            contentRt.offsetMin = Vector2.zero;
            contentRt.offsetMax = Vector2.zero;
            contentRt.localScale = Vector3.one;
            contentRt.localRotation = Quaternion.identity;
            contentRt.localPosition = Vector3.zero;

            const int rowCount = 9;
            const float rowSpacing = 4f;
            float rowHeight = Mathf.Clamp((availableHeight - 8f - ((rowCount - 1) * rowSpacing)) / rowCount, 28f, 44f);

            VerticalLayoutGroup vlg = contentGo.GetComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(4, 4, 4, 4);
            vlg.spacing = rowSpacing;
            vlg.childAlignment = TextAnchor.UpperCenter;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            ContentSizeFitter fitter = contentGo.GetComponent<ContentSizeFitter>();
            fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            ScrollRect scrollRect = _mpPanel.GetComponent<ScrollRect>();
            scrollRect.viewport = panelRt;
            scrollRect.content = contentRt;
            scrollRect.horizontal = false;
            scrollRect.vertical = true;
            scrollRect.movementType = ScrollRect.MovementType.Clamped;
            scrollRect.scrollSensitivity = 25f;

            ButtonStyle buttonStyle = ExtractButtonStyle(tabsContainer, buttonPrefab);
            RowStyle rowStyle = _cachedRowStyle ?? new RowStyle
            {
                Sprite = buttonStyle.Sprite,
                ImageType = buttonStyle.ImageType,
                PixelsPerUnitMultiplier = buttonStyle.PixelsPerUnitMultiplier,
                Color = FallbackRowColor
            };

            Plugin.Log?.LogInfo(string.Format(
                "[Multiplayer] Style active={0} disabled={1} btnSprite={2} rowColor={3} rowSprite={4}",
                buttonStyle.ActiveColor,
                buttonStyle.DisabledColor,
                buttonStyle.Sprite != null,
                rowStyle.Color,
                rowStyle.Sprite != null
            ));

            // 1. Mode selector
            Action<string> setMode = null;
            setMode = CreateActionRow(
                contentRt,
                rowStyle,
                buttonStyle,
                rowHeight,
                "Multiplayer Mode",
                Plugin.MultiplayerMode.Value,
                interactable: true,
                onClick: () =>
                {
                    int currentIndex = Array.IndexOf(Modes, Plugin.MultiplayerMode.Value);
                    int nextIndex = (currentIndex + 1) % Modes.Length;
                    string nextMode = Modes[nextIndex];
                    Plugin.MultiplayerMode.Value = nextMode;
                    setMode?.Invoke(nextMode);
                    LobbyManager.BroadcastModeChange(nextMode);
                    Plugin.Log?.LogInfo("[Multiplayer] Mode set to: " + nextMode);
                }
            );
            _setModeText = setMode;

            // 2. Connection status (read-only)
            _setStatusText = CreateActionRow(
                contentRt,
                rowStyle,
                buttonStyle,
                rowHeight,
                "Connection Status",
                _statusText,
                interactable: false,
                onClick: null
            );

            // 3. Lobby session buttons
            CreateActionRow(contentRt, rowStyle, buttonStyle, rowHeight, "Host Session", "Host Lobby", true, () => LobbyManager.HostSession());
            CreateActionRow(contentRt, rowStyle, buttonStyle, rowHeight, "Loopback Client", "Join Loopback", true, () => LobbyManager.JoinLoopback());
            CreateActionRow(contentRt, rowStyle, buttonStyle, rowHeight, "Invite Partner", "Invite Friend", true, () => LobbyManager.InviteFriend());
            CreateActionRow(contentRt, rowStyle, buttonStyle, rowHeight, "Disconnect", "Leave Lobby", true, () => LobbyManager.LeaveLobby());

            // 4. Option toggles
            CreateToggleRow(contentRt, rowStyle, buttonStyle, rowHeight, "Dev Loopback Test (127.0.0.1)", Plugin.DevLoopback.Value, val =>
            {
                Plugin.DevLoopback.Value = val;
                Plugin.Log?.LogInfo("[Multiplayer] Dev Loopback set to: " + val);
            });

            CreateToggleRow(contentRt, rowStyle, buttonStyle, rowHeight, "Sync Remote Audio", Plugin.SyncRemoteAudio.Value, val =>
            {
                Plugin.SyncRemoteAudio.Value = val;
            });

            CreateToggleRow(contentRt, rowStyle, buttonStyle, rowHeight, "Show Partner Cursor (Mode 2)", Plugin.ShowPartnerCursor.Value, val =>
            {
                Plugin.ShowPartnerCursor.Value = val;
            });

            LayoutRebuilder.ForceRebuildLayoutImmediate(contentRt);
        }

        private sealed class RowStyle
        {
            public Sprite Sprite;
            public Image.Type ImageType = Image.Type.Sliced;
            public float PixelsPerUnitMultiplier = 1f;
            public Color Color = FallbackRowColor;
            public Material Material;
        }

        private sealed class ButtonStyle
        {
            public Sprite Sprite;
            public Image.Type ImageType = Image.Type.Sliced;
            public float PixelsPerUnitMultiplier = 1f;
            public Color ActiveColor = FallbackButtonColor;
            public Color DisabledColor = FallbackDisabledButtonColor;
            public Material Material;
            public bool HasShadow;
            public Color ShadowColor;
            public Vector2 ShadowDistance;
            public bool ShadowUseGraphicAlpha = true;
            public TMP_FontAsset TmpFont;
            public FontStyles TmpFontStyle = FontStyles.Normal;
            public Font LegacyFont;
            public FontStyle LegacyFontStyle = FontStyle.Normal;
        }

        private static void CaptureRowStyleFromContainer(RectTransform optionContainer)
        {
            // Scan backwards so newly instantiated rows for the current tab are picked first
            for (int i = optionContainer.childCount - 1; i >= 0; i--)
            {
                Transform row = optionContainer.GetChild(i);
                if (row == null || !row.gameObject.activeSelf)
                    continue;

                Image rowImg = FindRowBackgroundImage(row);
                if (rowImg == null)
                    continue;

                _cachedRowStyle = new RowStyle
                {
                    Sprite = rowImg.sprite,
                    ImageType = rowImg.type,
                    PixelsPerUnitMultiplier = rowImg.pixelsPerUnitMultiplier,
                    Color = rowImg.color,
                    Material = rowImg.material
                };
                return;
            }
        }

        private static Image FindRowBackgroundImage(Transform rowRoot)
        {
            Image rootImg = rowRoot.GetComponent<Image>();
            if (rootImg != null && rootImg.color.a > 0.05f)
                return rootImg;

            Image[] images = rowRoot.GetComponentsInChildren<Image>(true);
            for (int i = 0; i < images.Length; i++)
            {
                Image img = images[i];
                if (img == null || img.color.a <= 0.05f)
                    continue;

                // Skip images that belong to child interactive controls (buttons, sliders, dropdowns)
                Selectable sel = img.GetComponentInParent<Selectable>();
                if (sel != null && sel.transform != rowRoot && sel.transform.IsChildOf(rowRoot))
                    continue;

                return img;
            }

            return null;
        }

        private static ButtonStyle ExtractButtonStyle(RectTransform tabsContainer, Component buttonPrefab)
        {
            ButtonStyle style = new ButtonStyle();
            bool gotActiveColor = false;
            bool gotDisabledColor = false;

            // Sample live tabs first so theme colors are already initialized
            for (int i = 0; i < tabsContainer.childCount; i++)
            {
                Transform tab = tabsContainer.GetChild(i);
                Button liveBtn = tab.GetComponent<Button>() ?? tab.GetComponentInChildren<Button>(true);
                if (liveBtn == null)
                    continue;

                Image liveImg = FindButtonImage(tab, liveBtn);
                if (liveImg != null && style.Sprite == null && liveImg.sprite != null)
                {
                    style.Sprite = liveImg.sprite;
                    style.ImageType = liveImg.type;
                    style.PixelsPerUnitMultiplier = liveImg.pixelsPerUnitMultiplier;
                    style.Material = liveImg.material;
                    CopyShadowMetadata(liveImg.gameObject, style);
                }

                if (liveBtn.interactable && !gotActiveColor && liveImg != null)
                {
                    Color c = ResolveVisibleColor(liveImg, liveBtn, isInteractable: true);
                    if (c.a > 0.2f)
                    {
                        style.ActiveColor = c;
                        gotActiveColor = true;
                    }
                }
                else if (!liveBtn.interactable && !gotDisabledColor && liveImg != null)
                {
                    Color c = ResolveVisibleColor(liveImg, liveBtn, isInteractable: false);
                    if (c.a > 0.2f)
                    {
                        style.DisabledColor = c;
                        gotDisabledColor = true;
                    }
                }

                if (style.TmpFont == null && style.LegacyFont == null)
                {
                    CopyFontMetadata(tab, style);
                }
            }

            // Fallback to prefab for sprite/font metadata only (never overwrite with uninitialized clear colors)
            if (buttonPrefab != null)
            {
                Button prefabBtn = buttonPrefab.GetComponent<Button>() ?? buttonPrefab.GetComponentInChildren<Button>(true);
                Image prefabImg = FindButtonImage(buttonPrefab.transform, prefabBtn);
                if (prefabImg != null)
                {
                    if (style.Sprite == null && prefabImg.sprite != null)
                    {
                        style.Sprite = prefabImg.sprite;
                        style.ImageType = prefabImg.type;
                        style.PixelsPerUnitMultiplier = prefabImg.pixelsPerUnitMultiplier;
                        style.Material = prefabImg.material;
                    }
                    if (!style.HasShadow)
                    {
                        CopyShadowMetadata(prefabImg.gameObject, style);
                    }
                }

                if (style.TmpFont == null && style.LegacyFont == null)
                {
                    CopyFontMetadata(buttonPrefab.transform, style);
                }
            }

            return style;
        }

        private static Image FindButtonImage(Transform root, Button btn)
        {
            if (btn != null && btn.targetGraphic is Image targetImg && targetImg != null)
                return targetImg;

            Image[] images = root.GetComponentsInChildren<Image>(true);
            for (int i = 0; i < images.Length; i++)
            {
                if (images[i] != null && images[i].sprite != null)
                    return images[i];
            }

            return images.Length > 0 ? images[0] : null;
        }

        private static Color ResolveVisibleColor(Image img, Button btn, bool isInteractable)
        {
            Color baseColor = img.color;
            if (btn != null && btn.transition == Selectable.Transition.ColorTint)
            {
                Color tint = isInteractable ? btn.colors.normalColor : btn.colors.disabledColor;
                Color multiplied = baseColor * tint;
                if (multiplied.a > 0.2f)
                    return multiplied;
            }

            return baseColor;
        }

        private static void CopyShadowMetadata(GameObject target, ButtonStyle style)
        {
            Shadow[] shadows = target.GetComponents<Shadow>();
            for (int i = 0; i < shadows.Length; i++)
            {
                if (shadows[i] != null && shadows[i].GetType() == typeof(Shadow) && shadows[i].enabled)
                {
                    style.HasShadow = true;
                    style.ShadowColor = shadows[i].effectColor;
                    style.ShadowDistance = shadows[i].effectDistance;
                    style.ShadowUseGraphicAlpha = shadows[i].useGraphicAlpha;
                    return;
                }
            }
        }

        private static void CopyFontMetadata(Transform root, ButtonStyle style)
        {
            TextMeshProUGUI srcTmp = root.GetComponentInChildren<TextMeshProUGUI>(true);
            if (srcTmp != null)
            {
                style.TmpFont = srcTmp.font;
                style.TmpFontStyle = srcTmp.fontStyle;
                return;
            }

            Text srcText = root.GetComponentInChildren<Text>(true);
            if (srcText != null)
            {
                style.LegacyFont = srcText.font;
                style.LegacyFontStyle = srcText.fontStyle;
            }
        }

        private static void CreateToggleRow(
            RectTransform container,
            RowStyle rowStyle,
            ButtonStyle buttonStyle,
            float rowHeight,
            string labelText,
            bool initialValue,
            Action<bool> onChanged)
        {
            bool current = initialValue;
            Action<string> setText = null;
            setText = CreateActionRow(
                container,
                rowStyle,
                buttonStyle,
                rowHeight,
                labelText,
                current ? "Enabled" : "Disabled",
                interactable: true,
                onClick: () =>
                {
                    current = !current;
                    setText?.Invoke(current ? "Enabled" : "Disabled");
                    onChanged?.Invoke(current);
                }
            );
        }

        private static Action<string> CreateActionRow(
            RectTransform container,
            RowStyle rowStyle,
            ButtonStyle buttonStyle,
            float rowHeight,
            string labelText,
            string buttonText,
            bool interactable,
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
            rowBg.sprite = rowStyle.Sprite;
            rowBg.type = rowStyle.Sprite != null ? rowStyle.ImageType : Image.Type.Simple;
            rowBg.pixelsPerUnitMultiplier = rowStyle.PixelsPerUnitMultiplier;
            rowBg.color = rowStyle.Color;
            if (rowStyle.Material != null)
                rowBg.material = rowStyle.Material;
            rowBg.raycastTarget = false;

            LayoutElement rowLayout = rowGo.GetComponent<LayoutElement>();
            rowLayout.minWidth = 0f;
            rowLayout.minHeight = rowHeight;
            rowLayout.preferredHeight = rowHeight;
            rowLayout.flexibleHeight = 0f;
            rowLayout.flexibleWidth = 1f;

            HorizontalLayoutGroup hlg = rowGo.GetComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(16, 16, 5, 5);
            hlg.spacing = 10f;
            hlg.childAlignment = TextAnchor.MiddleCenter;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = true;

            // Left label
            GameObject labelGo = new GameObject("Label", typeof(RectTransform), typeof(LayoutElement));
            labelGo.transform.SetParent(rowGo.transform, false);

            LayoutElement labelLayout = labelGo.GetComponent<LayoutElement>();
            labelLayout.minWidth = 0f;
            labelLayout.preferredWidth = 220f;
            labelLayout.flexibleWidth = 1.0f;

            CreateText(labelGo, buttonStyle, labelText, isButton: false);

            // Right button with guaranteed-visible colors
            GameObject btnGo = new GameObject("Btn_" + labelText, typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
            btnGo.transform.SetParent(rowGo.transform, false);

            RectTransform btnRt = btnGo.GetComponent<RectTransform>();
            btnRt.localScale = Vector3.one;
            btnRt.localRotation = Quaternion.identity;
            btnRt.localPosition = Vector3.zero;

            Image btnImg = btnGo.GetComponent<Image>();
            btnImg.sprite = buttonStyle.Sprite;
            btnImg.type = buttonStyle.Sprite != null ? buttonStyle.ImageType : Image.Type.Simple;
            btnImg.pixelsPerUnitMultiplier = buttonStyle.PixelsPerUnitMultiplier;
            btnImg.color = interactable ? buttonStyle.ActiveColor : buttonStyle.DisabledColor;
            if (buttonStyle.Material != null)
                btnImg.material = buttonStyle.Material;
            btnImg.raycastTarget = true;

            if (buttonStyle.HasShadow)
            {
                Shadow shadow = btnGo.AddComponent<Shadow>();
                shadow.effectColor = buttonStyle.ShadowColor;
                shadow.effectDistance = buttonStyle.ShadowDistance;
                shadow.useGraphicAlpha = buttonStyle.ShadowUseGraphicAlpha;
            }

            Button btn = btnGo.GetComponent<Button>();
            btn.transition = Selectable.Transition.ColorTint;
            btn.targetGraphic = btnImg;
            ColorBlock cb = ColorBlock.defaultColorBlock;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(0.88f, 0.88f, 0.88f, 1f);
            cb.pressedColor = new Color(0.70f, 0.70f, 0.70f, 1f);
            cb.selectedColor = Color.white;
            cb.disabledColor = Color.white;
            cb.colorMultiplier = 1f;
            cb.fadeDuration = 0.08f;
            btn.colors = cb;
            btn.interactable = interactable;

            LayoutElement btnLayout = btnGo.GetComponent<LayoutElement>();
            btnLayout.minWidth = 90f;
            btnLayout.preferredWidth = 200f;
            btnLayout.flexibleWidth = 0.85f;

            GameObject btnTextGo = new GameObject("Text", typeof(RectTransform));
            btnTextGo.transform.SetParent(btnGo.transform, false);

            RectTransform btnTextRt = btnTextGo.GetComponent<RectTransform>();
            btnTextRt.anchorMin = Vector2.zero;
            btnTextRt.anchorMax = Vector2.one;
            btnTextRt.offsetMin = new Vector2(6f, 2f);
            btnTextRt.offsetMax = new Vector2(-6f, -2f);
            btnTextRt.localScale = Vector3.one;
            btnTextRt.localPosition = Vector3.zero;

            Action<string> setText = CreateText(btnTextGo, buttonStyle, buttonText, isButton: true);

            if (interactable && onClick != null)
            {
                btn.onClick.AddListener(() => onClick());
            }

            return setText;
        }

        private static Action<string> CreateText(GameObject targetGo, ButtonStyle style, string text, bool isButton)
        {
            if (style.TmpFont != null)
            {
                TextMeshProUGUI tmp = targetGo.AddComponent<TextMeshProUGUI>();
                tmp.font = style.TmpFont;
                tmp.fontStyle = style.TmpFontStyle;
                tmp.color = Color.white;
                tmp.alignment = isButton ? TextAlignmentOptions.Center : TextAlignmentOptions.MidlineLeft;
                tmp.enableAutoSizing = true;
                tmp.fontSizeMin = 8f;
                tmp.fontSizeMax = 15f;
                tmp.overflowMode = TextOverflowModes.Ellipsis;
                tmp.raycastTarget = false;
                tmp.text = text;
                return val => { if (tmp != null) tmp.text = val; };
            }

            Text uiText = targetGo.AddComponent<Text>();
            if (style.LegacyFont != null)
            {
                uiText.font = style.LegacyFont;
                uiText.fontStyle = style.LegacyFontStyle;
            }
            uiText.color = Color.white;
            uiText.alignment = isButton ? TextAnchor.MiddleCenter : TextAnchor.MiddleLeft;
            uiText.resizeTextForBestFit = true;
            uiText.resizeTextMinSize = 8;
            uiText.resizeTextMaxSize = 15;
            uiText.raycastTarget = false;
            uiText.text = text;
            return val => { if (uiText != null) uiText.text = val; };
        }

        private static RectTransform FindCommonAncestor(Transform a, Transform b)
        {
            HashSet<Transform> ancestors = new HashSet<Transform>();
            for (Transform cur = a; cur != null; cur = cur.parent)
                ancestors.Add(cur);

            for (Transform cur = b; cur != null; cur = cur.parent)
            {
                if (ancestors.Contains(cur))
                    return cur as RectTransform;
            }
            return null;
        }

        private static void SetButtonText(Component buttonComp, string text)
        {
            if (buttonComp == null)
                return;

            Type type = buttonComp.GetType();
            PropertyInfo prop = AccessTools.Property(type, "Text");
            if (prop != null && prop.CanWrite)
            {
                prop.SetValue(buttonComp, text, null);
                return;
            }

            FieldInfo field = AccessTools.Field(type, "Text");
            if (field != null)
            {
                field.SetValue(buttonComp, text);
            }
        }
    }
}
