using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using TFWR_Multiplayer.Networking;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TFWR_Multiplayer.Modes
{
    public static class CodeSyncManager
    {
        public const string Mode2Name = "Mode 2: Shared Doc";

        private const float CursorSendInterval = 0.08f;      // ~12.5 Hz when moving
        private const float CursorHeartbeatInterval = 1.5f;  // keepalive over unreliable channel
        private const float ResyncCooldownSeconds = 1.0f;
        private const float WorkspaceSearchInterval = 1.5f;
        private const int MaxUdpPacketBytes = 60000;

        private static readonly Color PartnerCursorColor = new Color(0.18f, 0.85f, 1.0f, 0.95f);
        private static readonly Color PartnerBadgeBgColor = new Color(0.08f, 0.36f, 0.48f, 0.92f);

        private static readonly FieldInfo UndoPreventField = AccessTools.Field(typeof(CodeWindow), "undoPreventNextChange");
        private static readonly FieldInfo UndoStateField = AccessTools.Field(typeof(CodeWindow), "undoState");

        private static readonly Dictionary<string, string> _shadowTexts = new Dictionary<string, string>();
        private static readonly Dictionary<string, float> _lastResyncRequestTime = new Dictionary<string, float>();

        private static Workspace _workspace;
        private static float _nextWorkspaceSearchTime;
        private static bool _suppressOutgoing;
        private static bool _warnedIndentMismatch;
        private static int _remoteSpawnIndex;

        // Local cursor broadcast state
        private static string _lastSentCursorFile = "";
        private static int _lastSentCaret = -1;
        private static bool _lastSentFocused;
        private static float _nextCursorSendTime;
        private static float _nextCursorHeartbeatTime;

        // Remote cursor overlay state
        private static bool _hasPartnerCursor;
        private static string _partnerCursorFile = "";
        private static int _partnerCaretIndex;
        private static bool _partnerFocused;
        private static float _lastPartnerCursorRecvTime;

        private static GameObject _cursorRoot;
        private static RectTransform _cursorRootRt;
        private static RectTransform _cursorBarRt;
        private static RectTransform _cursorBadgeRt;
        private static TextMeshProUGUI _cursorBadgeText;
        private static Transform _cursorParent;
        private static TMP_FontAsset _cursorFont;

        public static bool IsMode2Active =>
            LobbyManager.IsConnected &&
            string.Equals(Plugin.MultiplayerMode.Value, Mode2Name, StringComparison.Ordinal);

        public static void SetWorkspace(Workspace workspace)
        {
            if (workspace != null)
                _workspace = workspace;
        }

        public static void Reset()
        {
            _shadowTexts.Clear();
            _lastResyncRequestTime.Clear();
            _suppressOutgoing = false;
            _warnedIndentMismatch = false;
            _remoteSpawnIndex = 0;

            _lastSentCursorFile = "";
            _lastSentCaret = -1;
            _lastSentFocused = false;
            _hasPartnerCursor = false;
            _partnerCursorFile = "";
            _partnerFocused = false;

            DestroyCursorOverlay();
        }

        public static void OnModeChanged(string newMode)
        {
            bool isMode2 = string.Equals(newMode, Mode2Name, StringComparison.Ordinal);
            if (!isMode2)
            {
                Reset();
                return;
            }

            if (!LobbyManager.IsConnected)
                return;

            _warnedIndentMismatch = false;

            if (LobbyManager.IsHost)
            {
                PushFullWorkspace();
            }
            else
            {
                _shadowTexts.Clear();
                SendCodeSyncRequest();
            }
        }

        public static void Update()
        {
            if (!IsMode2Active)
            {
                if (_cursorRoot != null)
                    DestroyCursorOverlay();
                return;
            }

            Workspace ws = GetWorkspace();
            if (ws == null)
                return;

            BroadcastLocalCursorIfNeeded(ws);
            UpdatePartnerCursorOverlay(ws);
        }

        // --- Outgoing local hooks (called from CodeSyncPatches) ---

        public static void OnCodeWindowLoaded(CodeWindow cw)
        {
            if (cw == null || string.IsNullOrEmpty(cw.fileName) || cw.CodeInput == null)
                return;

            if (!_shadowTexts.ContainsKey(cw.fileName))
                _shadowTexts[cw.fileName] = cw.CodeInput.text ?? "";
        }

        public static void OnCodeWindowOpened(Workspace ws, string fileName)
        {
            if (ws != null)
                _workspace = ws;

            if (ws == null || string.IsNullOrEmpty(fileName))
                return;

            CodeWindow cw;
            if (!ws.codeWindows.TryGetValue(fileName, out cw) || cw == null || cw.CodeInput == null)
                return;

            string text = cw.CodeInput.text ?? "";
            _shadowTexts[fileName] = text;

            if (!IsMode2Active || _suppressOutgoing)
                return;

            SendCodeFullSync(fileName, text);
        }

        public static void OnLocalTokensUpdated(CodeWindow cw)
        {
            if (!IsMode2Active || _suppressOutgoing || cw == null || cw.CodeInput == null || string.IsNullOrEmpty(cw.fileName))
                return;

            string newText = (cw.CodeInput.text ?? "").Replace("\r", "");
            string oldText;
            if (!_shadowTexts.TryGetValue(cw.fileName, out oldText))
            {
                // Window not yet seeded by Load/Open/FullSync; seed without emitting a spurious diff
                _shadowTexts[cw.fileName] = newText;
                return;
            }

            if (string.Equals(oldText, newText, StringComparison.Ordinal))
                return;

            ComputeDiff(oldText, newText, out int startIndex, out int deleteLen, out string insertText);
            _shadowTexts[cw.fileName] = newText;

            uint afterHash = ComputeFnv1a(newText);
            bool usesSpaces = LocalUsesSpaces();

            byte[] pkt = PacketCodec.WritePacket(PacketType.CodeEditDiff, w =>
            {
                w.Write(cw.fileName);
                w.Write(startIndex);
                w.Write(deleteLen);
                w.Write(insertText);
                w.Write(afterHash);
                w.Write(usesSpaces);
            });

            LobbyManager.ActiveTransport?.Send(NetChannels.Code, pkt, reliable: true);
        }

        public static void OnLocalFileRenamed(string oldName, string newName)
        {
            if (string.IsNullOrEmpty(oldName) || string.IsNullOrEmpty(newName) || oldName == newName)
                return;

            string cached;
            if (_shadowTexts.TryGetValue(oldName, out cached))
            {
                _shadowTexts.Remove(oldName);
                _shadowTexts[newName] = cached;
            }

            if (_partnerCursorFile == oldName)
                _partnerCursorFile = newName;

            if (_lastSentCursorFile == oldName)
                _lastSentCursorFile = newName;

            if (!IsMode2Active || _suppressOutgoing)
                return;

            byte[] pkt = PacketCodec.WritePacket(PacketType.CodeFileRename, w =>
            {
                w.Write(oldName);
                w.Write(newName);
            });

            LobbyManager.ActiveTransport?.Send(NetChannels.Code, pkt, reliable: true);
        }

        public static void OnLocalFileRemoved(string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
                return;

            _shadowTexts.Remove(fileName);
            _lastResyncRequestTime.Remove(fileName);

            if (_partnerCursorFile == fileName)
            {
                _partnerFocused = false;
                if (_cursorRoot != null)
                    _cursorRoot.SetActive(false);
            }

            if (!IsMode2Active || _suppressOutgoing)
                return;

            byte[] pkt = PacketCodec.WritePacket(PacketType.CodeFileDelete, w => w.Write(fileName));
            LobbyManager.ActiveTransport?.Send(NetChannels.Code, pkt, reliable: true);
        }

        // --- Incoming network dispatch ---

        public static void HandleCodePacket(byte[] data)
        {
            if (!IsMode2Active)
                return;

            PacketCodec.ReadPacket(data, (type, reader) =>
            {
                switch (type)
                {
                    case PacketType.CodeSyncRequest:
                        if (LobbyManager.IsHost)
                            PushFullWorkspace();
                        break;

                    case PacketType.CodeFileRequest:
                        {
                            string fileName = reader.ReadString();
                            Workspace ws = GetWorkspace();
                            CodeWindow cw;
                            if (ws != null && ws.codeWindows.TryGetValue(fileName, out cw) && cw != null && cw.CodeInput != null)
                            {
                                string text = (cw.CodeInput.text ?? "").Replace("\r", "");
                                _shadowTexts[fileName] = text;
                                SendCodeFullSync(fileName, text);
                            }
                            break;
                        }

                    case PacketType.CodeFullSync:
                        {
                            string fileName = reader.ReadString();
                            string text = (reader.ReadString() ?? "").Replace("\r", "");
                            reader.ReadUInt32(); // hash
                            bool senderUsesSpaces = reader.ReadBoolean();
                            ApplyRemoteFullSync(fileName, text, senderUsesSpaces);
                            break;
                        }

                    case PacketType.CodeEditDiff:
                        {
                            string fileName = reader.ReadString();
                            int startIndex = reader.ReadInt32();
                            int deleteLen = reader.ReadInt32();
                            string insertText = (reader.ReadString() ?? "").Replace("\r", "");
                            uint expectedAfterHash = reader.ReadUInt32();
                            bool senderUsesSpaces = reader.ReadBoolean();
                            ApplyRemoteDiff(fileName, startIndex, deleteLen, insertText, expectedAfterHash, senderUsesSpaces);
                            break;
                        }

                    case PacketType.CodeFileRename:
                        {
                            string oldName = reader.ReadString();
                            string newName = reader.ReadString();
                            ApplyRemoteRename(oldName, newName);
                            break;
                        }

                    case PacketType.CodeFileDelete:
                        {
                            string fileName = reader.ReadString();
                            ApplyRemoteDelete(fileName);
                            break;
                        }
                }
            });
        }

        public static void HandleVisualPacket(byte[] data)
        {
            if (!IsMode2Active)
                return;

            PacketCodec.ReadPacket(data, (type, reader) =>
            {
                if (type != PacketType.PartnerCursor)
                    return;

                _partnerCursorFile = reader.ReadString() ?? "";
                _partnerCaretIndex = reader.ReadInt32();
                _partnerFocused = reader.ReadBoolean();
                _hasPartnerCursor = true;
                _lastPartnerCursorRecvTime = Time.unscaledTime;
            });
        }

        // --- Applying remote changes safely ---

        private static void PushFullWorkspace()
        {
            Workspace ws = GetWorkspace();
            if (ws == null)
                return;

            int count = 0;
            foreach (KeyValuePair<string, CodeWindow> kvp in ws.codeWindows)
            {
                CodeWindow cw = kvp.Value;
                if (cw == null || cw.CodeInput == null || string.IsNullOrEmpty(kvp.Key))
                    continue;

                string text = (cw.CodeInput.text ?? "").Replace("\r", "");
                _shadowTexts[kvp.Key] = text;
                SendCodeFullSync(kvp.Key, text);
                count++;
            }

            Plugin.Log?.LogInfo($"[Multiplayer] Mode 2: pushed {count} open script(s) to partner.");
        }

        private static void SendCodeSyncRequest()
        {
            byte[] pkt = PacketCodec.WritePacket(PacketType.CodeSyncRequest);
            LobbyManager.ActiveTransport?.Send(NetChannels.Code, pkt, reliable: true);
        }

        private static void SendCodeFullSync(string fileName, string text)
        {
            string cleanText = (text ?? "").Replace("\r", "");
            uint hash = ComputeFnv1a(cleanText);
            bool usesSpaces = LocalUsesSpaces();

            byte[] pkt = PacketCodec.WritePacket(PacketType.CodeFullSync, w =>
            {
                w.Write(fileName);
                w.Write(cleanText);
                w.Write(hash);
                w.Write(usesSpaces);
            });

            if (pkt.Length > MaxUdpPacketBytes && LobbyManager.ActiveTransport is LocalhostUdpTransport)
            {
                Plugin.Log?.LogWarning($"[Multiplayer] Mode 2: '{fileName}' is {pkt.Length} bytes (exceeds loopback UDP limit).");
                return;
            }

            LobbyManager.ActiveTransport?.Send(NetChannels.Code, pkt, reliable: true);
        }

        private static void RequestFileResync(string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
                return;

            float now = Time.unscaledTime;
            float lastTime;
            if (_lastResyncRequestTime.TryGetValue(fileName, out lastTime) && now - lastTime < ResyncCooldownSeconds)
                return;

            _lastResyncRequestTime[fileName] = now;

            if (LobbyManager.IsHost)
            {
                Workspace ws = GetWorkspace();
                CodeWindow cw;
                if (ws != null && ws.codeWindows.TryGetValue(fileName, out cw) && cw != null && cw.CodeInput != null)
                {
                    string canonical = (cw.CodeInput.text ?? "").Replace("\r", "");
                    _shadowTexts[fileName] = canonical;
                    SendCodeFullSync(fileName, canonical);
                }
                return;
            }

            byte[] pkt = PacketCodec.WritePacket(PacketType.CodeFileRequest, w => w.Write(fileName));
            LobbyManager.ActiveTransport?.Send(NetChannels.Code, pkt, reliable: true);
        }

        private static void ApplyRemoteFullSync(string fileName, string text, bool senderUsesSpaces)
        {
            Workspace ws = GetWorkspace();
            if (ws == null || string.IsNullOrEmpty(fileName))
                return;

            WarnIfIndentMismatch(senderUsesSpaces);

            _suppressOutgoing = true;
            try
            {
                CodeWindow cw;
                if (ws.codeWindows.TryGetValue(fileName, out cw) && cw != null && cw.CodeInput != null)
                {
                    ApplyCodeSafe(cw, text, adjustCaret: false, 0, 0, 0);
                    _shadowTexts[fileName] = cw.CodeInput.text ?? "";
                }
                else
                {
                    Vector2 baseOffset = ws.workspaceContainer != null
                        ? -ws.workspaceContainer.anchoredPosition
                        : Vector2.zero;
                    float stagger = (_remoteSpawnIndex++ % 8) * 24f;
                    Vector2 offset = baseOffset + new Vector2(80f + stagger, -80f - stagger);

                    ws.OpenCodeWindow(fileName, text, offset, Vector2.zero);

                    if (ws.codeWindows.TryGetValue(fileName, out cw) && cw != null && cw.CodeInput != null)
                        _shadowTexts[fileName] = cw.CodeInput.text ?? "";
                    else
                        _shadowTexts[fileName] = text;
                }
            }
            finally
            {
                _suppressOutgoing = false;
            }
        }

        private static void ApplyRemoteDiff(
            string fileName,
            int startIndex,
            int deleteLen,
            string insertText,
            uint expectedAfterHash,
            bool senderUsesSpaces)
        {
            Workspace ws = GetWorkspace();
            if (ws == null || string.IsNullOrEmpty(fileName))
                return;

            WarnIfIndentMismatch(senderUsesSpaces);

            CodeWindow cw;
            if (!ws.codeWindows.TryGetValue(fileName, out cw) || cw == null || cw.CodeInput == null)
            {
                RequestFileResync(fileName);
                return;
            }

            string current = cw.CodeInput.text ?? "";
            if (startIndex < 0 || deleteLen < 0 || startIndex + deleteLen > current.Length)
            {
                RequestFileResync(fileName);
                return;
            }

            string updated = current.Remove(startIndex, deleteLen).Insert(startIndex, insertText);

            _suppressOutgoing = true;
            try
            {
                ApplyCodeSafe(cw, updated, adjustCaret: true, startIndex, deleteLen, insertText.Length);
                _shadowTexts[fileName] = cw.CodeInput.text ?? "";
            }
            finally
            {
                _suppressOutgoing = false;
            }

            // Skip auto-resync loop if indentation setting differs between peers
            if (senderUsesSpaces == LocalUsesSpaces() && ComputeFnv1a(_shadowTexts[fileName]) != expectedAfterHash)
            {
                RequestFileResync(fileName);
            }
        }

        private static void ApplyRemoteRename(string oldName, string newName)
        {
            Workspace ws = GetWorkspace();
            if (ws == null || string.IsNullOrEmpty(oldName) || string.IsNullOrEmpty(newName) || oldName == newName)
                return;

            CodeWindow cw;
            if (!ws.codeWindows.TryGetValue(oldName, out cw) || cw == null)
                return;

            _suppressOutgoing = true;
            try
            {
                cw.Rename(newName);

                string cached;
                if (_shadowTexts.TryGetValue(oldName, out cached))
                {
                    _shadowTexts.Remove(oldName);
                    _shadowTexts[newName] = cached;
                }

                if (_partnerCursorFile == oldName)
                    _partnerCursorFile = newName;
            }
            finally
            {
                _suppressOutgoing = false;
            }
        }

        private static void ApplyRemoteDelete(string fileName)
        {
            Workspace ws = GetWorkspace();
            if (ws == null || string.IsNullOrEmpty(fileName))
                return;

            CodeWindow cw;
            if (!ws.codeWindows.TryGetValue(fileName, out cw) || cw == null)
                return;

            _suppressOutgoing = true;
            try
            {
                if (cw.isExecuting && MainSim.Inst != null)
                    MainSim.Inst.StopMainExecution();

                _shadowTexts.Remove(fileName);
                _lastResyncRequestTime.Remove(fileName);

                if (_partnerCursorFile == fileName)
                {
                    _partnerFocused = false;
                    if (_cursorRoot != null)
                        _cursorRoot.SetActive(false);
                }

                Window win = cw.GetComponent<Window>();
                if (win != null)
                    win.Close();
            }
            finally
            {
                _suppressOutgoing = false;
            }
        }

        private static void ApplyCodeSafe(
            CodeWindow cw,
            string newText,
            bool adjustCaret,
            int editStart,
            int deleteLen,
            int insertLen)
        {
            if (cw == null || cw.CodeInput == null)
                return;

            string current = cw.CodeInput.text ?? "";
            if (string.Equals(current, newText, StringComparison.Ordinal))
                return;

            RectTransform inputRt = cw.CodeInput.transform as RectTransform;
            Vector2 savedScroll = inputRt != null ? inputRt.anchoredPosition : Vector2.zero;
            bool wasFocused = cw.CodeInput.isFocused;
            int prevCaret = cw.CodeInput.stringPosition;

            UndoPreventField?.SetValue(cw, true);
            cw.ApplyExternalCode(newText);

            string applied = cw.CodeInput.text ?? "";
            UndoStateField?.SetValue(cw, applied);

            if (wasFocused)
            {
                int newCaret = prevCaret;
                if (adjustCaret)
                {
                    if (prevCaret >= editStart + deleteLen)
                        newCaret = prevCaret + (insertLen - deleteLen);
                    else if (prevCaret > editStart)
                        newCaret = editStart + insertLen;
                }

                newCaret = Mathf.Clamp(newCaret, 0, applied.Length);
                cw.CodeInput.stringPosition = newCaret;
                cw.CodeInput.selectionStringFocusPosition = newCaret;
            }

            if (inputRt != null)
                inputRt.anchoredPosition = savedScroll;
        }

        // --- Cursor sync & overlay ---

        private static void BroadcastLocalCursorIfNeeded(Workspace ws)
        {
            float now = Time.unscaledTime;
            if (now < _nextCursorSendTime)
                return;

            CodeWindow focusedCw = FindFocusedCodeWindow(ws);
            string fileName = focusedCw != null ? (focusedCw.fileName ?? "") : "";
            int caret = (focusedCw != null && focusedCw.CodeInput != null) ? focusedCw.CodeInput.stringPosition : 0;
            bool focused = focusedCw != null && !focusedCw.IsMinimized();

            bool changed = fileName != _lastSentCursorFile || caret != _lastSentCaret || focused != _lastSentFocused;
            bool heartbeatDue = focused && now >= _nextCursorHeartbeatTime;

            if (!changed && !heartbeatDue)
                return;

            _lastSentCursorFile = fileName;
            _lastSentCaret = caret;
            _lastSentFocused = focused;
            _nextCursorSendTime = now + CursorSendInterval;
            _nextCursorHeartbeatTime = now + CursorHeartbeatInterval;

            byte[] pkt = PacketCodec.WritePacket(PacketType.PartnerCursor, w =>
            {
                w.Write(fileName);
                w.Write(caret);
                w.Write(focused);
            });

            LobbyManager.ActiveTransport?.Send(NetChannels.Visual, pkt, reliable: false);
        }

        private static CodeWindow FindFocusedCodeWindow(Workspace ws)
        {
            if (ws.activeWindow != null)
            {
                CodeWindow activeCw = ws.activeWindow.GetComponent<CodeWindow>();
                if (activeCw != null && activeCw.CodeInput != null && activeCw.CodeInput.isFocused)
                    return activeCw;
            }

            foreach (CodeWindow cw in ws.codeWindows.Values)
            {
                if (cw != null && cw.CodeInput != null && cw.CodeInput.isFocused)
                    return cw;
            }

            return null;
        }

        private static void UpdatePartnerCursorOverlay(Workspace ws)
        {
            bool stale = Time.unscaledTime - _lastPartnerCursorRecvTime > 6f;
            if (!Plugin.ShowPartnerCursor.Value || !_hasPartnerCursor || !_partnerFocused || stale || string.IsNullOrEmpty(_partnerCursorFile))
            {
                if (_cursorRoot != null)
                    _cursorRoot.SetActive(false);
                return;
            }

            CodeWindow cw;
            if (!ws.codeWindows.TryGetValue(_partnerCursorFile, out cw) || cw == null || cw.CodeInput == null || cw.IsMinimized())
            {
                if (_cursorRoot != null)
                    _cursorRoot.SetActive(false);
                return;
            }

            TMP_Text textComp = cw.CodeInput.textComponent;
            if (textComp == null || textComp.textInfo == null)
            {
                if (_cursorRoot != null)
                    _cursorRoot.SetActive(false);
                return;
            }

            EnsureCursorOverlay(cw.CodeInput.transform, textComp.font);

            TMP_TextInfo textInfo = textComp.textInfo;
            float lineHeight = (textInfo.lineCount > 0 && textInfo.lineInfo != null && textInfo.lineInfo.Length > 0 && textInfo.lineInfo[0].lineHeight > 1f)
                ? textInfo.lineInfo[0].lineHeight
                : Mathf.Max(14f, textComp.fontSize * 1.2f);

            string text = cw.CodeInput.text ?? "";
            int idx = Mathf.Clamp(_partnerCaretIndex, 0, text.Length);

            RectTransform codeInputRt = cw.CodeInput.GetComponent<RectTransform>();
            Vector3 codeOffset = BlinkManager.GetCodeOffset(codeInputRt);
            Vector3 worldPos;

            if (text.Length == 0 || textInfo.characterCount == 0)
            {
                Rect textRect = textComp.rectTransform.rect;
                Vector3 topLeft = new Vector3(
                    textRect.xMin + textComp.margin.x,
                    textRect.yMax - textComp.margin.y - lineHeight,
                    0f
                );
                worldPos = textComp.rectTransform.TransformPoint(topLeft) + codeOffset;
            }
            else if (idx < text.Length)
            {
                TMP_CharacterInfo ch = cw.CodeInput.GetCharacterAtSourceIndex(idx);
                worldPos = cw.CodeInput.transform.TransformPoint(ch.bottomLeft) + codeOffset;
            }
            else
            {
                TMP_CharacterInfo ch = cw.CodeInput.GetCharacterAtSourceIndex(text.Length - 1);
                if (text[text.Length - 1] == '\n')
                {
                    Rect textRect = textComp.rectTransform.rect;
                    Vector3 newLinePos = new Vector3(
                        textRect.xMin + textComp.margin.x,
                        ch.bottomLeft.y - lineHeight,
                        ch.bottomLeft.z
                    );
                    worldPos = cw.CodeInput.transform.TransformPoint(newLinePos) + codeOffset;
                }
                else
                {
                    worldPos = cw.CodeInput.transform.TransformPoint(ch.bottomRight) + codeOffset;
                }
            }

            float barWidth = Mathf.Max(2f, lineHeight * 0.1f);
            _cursorBarRt.sizeDelta = new Vector2(barWidth, lineHeight);
            _cursorBadgeRt.anchoredPosition = new Vector2(0f, lineHeight + 1f);

            string peerName = LobbyManager.ActiveTransport != null ? LobbyManager.ActiveTransport.PeerName : "Partner";
            if (string.IsNullOrEmpty(peerName))
                peerName = "Partner";

            if (_cursorBadgeText.text != peerName)
            {
                _cursorBadgeText.text = peerName;
                Vector2 pref = _cursorBadgeText.GetPreferredValues(peerName);
                float badgeFont = Mathf.Clamp(lineHeight * 0.55f, 9f, 12f);
                _cursorBadgeText.fontSize = badgeFont;
                _cursorBadgeRt.sizeDelta = new Vector2(Mathf.Clamp(pref.x + 8f, 36f, 120f), badgeFont + 4f);
            }

            _cursorRootRt.position = worldPos;
            Vector3 lp = _cursorRootRt.localPosition;
            _cursorRootRt.localPosition = new Vector3(lp.x, lp.y, 0f);
            _cursorRootRt.SetAsLastSibling();

            bool visible = true;
            if (cw.scrollViewRect != null)
            {
                Vector3 localInScroll = cw.scrollViewRect.InverseTransformPoint(worldPos);
                Rect r = cw.scrollViewRect.rect;
                visible = localInScroll.x >= r.xMin - 4f &&
                          localInScroll.x <= r.xMax + 4f &&
                          localInScroll.y >= r.yMin - 4f &&
                          localInScroll.y <= r.yMax + lineHeight + 6f;
            }

            _cursorRoot.SetActive(visible);
        }

        private static void EnsureCursorOverlay(Transform parent, TMP_FontAsset font)
        {
            if (_cursorRoot != null && _cursorParent == parent && _cursorFont == font)
                return;

            DestroyCursorOverlay();

            _cursorParent = parent;
            _cursorFont = font;

            _cursorRoot = new GameObject("MP_PartnerCursor", typeof(RectTransform));
            _cursorRoot.transform.SetParent(parent, false);
            _cursorRootRt = _cursorRoot.GetComponent<RectTransform>();
            _cursorRootRt.anchorMin = new Vector2(0.5f, 0.5f);
            _cursorRootRt.anchorMax = new Vector2(0.5f, 0.5f);
            _cursorRootRt.pivot = new Vector2(0f, 0f);
            _cursorRootRt.sizeDelta = Vector2.zero;
            _cursorRootRt.localScale = Vector3.one;
            _cursorRootRt.localRotation = Quaternion.identity;

            // Vertical caret line
            GameObject barGo = new GameObject("Bar", typeof(RectTransform), typeof(Image));
            barGo.transform.SetParent(_cursorRoot.transform, false);
            _cursorBarRt = barGo.GetComponent<RectTransform>();
            _cursorBarRt.anchorMin = Vector2.zero;
            _cursorBarRt.anchorMax = Vector2.zero;
            _cursorBarRt.pivot = new Vector2(0f, 0f);
            _cursorBarRt.anchoredPosition = Vector2.zero;
            _cursorBarRt.sizeDelta = new Vector2(2f, 20f);
            Image barImg = barGo.GetComponent<Image>();
            barImg.color = PartnerCursorColor;
            barImg.raycastTarget = false;

            // Name tag badge above caret
            GameObject badgeGo = new GameObject("Badge", typeof(RectTransform), typeof(Image));
            badgeGo.transform.SetParent(_cursorRoot.transform, false);
            _cursorBadgeRt = badgeGo.GetComponent<RectTransform>();
            _cursorBadgeRt.anchorMin = Vector2.zero;
            _cursorBadgeRt.anchorMax = Vector2.zero;
            _cursorBadgeRt.pivot = new Vector2(0f, 0f);
            _cursorBadgeRt.anchoredPosition = new Vector2(0f, 21f);
            _cursorBadgeRt.sizeDelta = new Vector2(60f, 15f);
            Image badgeImg = badgeGo.GetComponent<Image>();
            badgeImg.color = PartnerBadgeBgColor;
            badgeImg.raycastTarget = false;

            GameObject textGo = new GameObject("Name", typeof(RectTransform), typeof(TextMeshProUGUI));
            textGo.transform.SetParent(badgeGo.transform, false);
            RectTransform textRt = textGo.GetComponent<RectTransform>();
            textRt.anchorMin = Vector2.zero;
            textRt.anchorMax = Vector2.one;
            textRt.offsetMin = new Vector2(3f, 0f);
            textRt.offsetMax = new Vector2(-3f, 0f);

            _cursorBadgeText = textGo.GetComponent<TextMeshProUGUI>();
            if (font != null)
                _cursorBadgeText.font = font;
            _cursorBadgeText.color = Color.white;
            _cursorBadgeText.fontSize = 10f;
            _cursorBadgeText.alignment = TextAlignmentOptions.Center;
            _cursorBadgeText.enableWordWrapping = false;
            _cursorBadgeText.overflowMode = TextOverflowModes.Ellipsis;
            _cursorBadgeText.raycastTarget = false;
            _cursorBadgeText.text = "";
        }

        private static void DestroyCursorOverlay()
        {
            if (_cursorRoot != null)
            {
                UnityEngine.Object.Destroy(_cursorRoot);
                _cursorRoot = null;
            }

            _cursorRootRt = null;
            _cursorBarRt = null;
            _cursorBadgeRt = null;
            _cursorBadgeText = null;
            _cursorParent = null;
            _cursorFont = null;
        }

        // --- Helpers ---

        private static Workspace GetWorkspace()
        {
            if (_workspace != null)
                return _workspace;

            float now = Time.unscaledTime;
            if (now >= _nextWorkspaceSearchTime)
            {
                _nextWorkspaceSearchTime = now + WorkspaceSearchInterval;
                _workspace = UnityEngine.Object.FindObjectOfType<Workspace>();
            }

            return _workspace;
        }

        private static bool LocalUsesSpaces()
        {
            return OptionHolder.GetString("tabs to spaces", "") == "enabled";
        }

        private static void WarnIfIndentMismatch(bool senderUsesSpaces)
        {
            if (_warnedIndentMismatch || senderUsesSpaces == LocalUsesSpaces())
                return;

            _warnedIndentMismatch = true;
            Plugin.Log?.LogWarning("[Multiplayer] Mode 2: 'tabs to spaces' differs from partner! Match that setting on both games for exact cursor/diff sync.");
        }

        private static void ComputeDiff(string oldText, string newText, out int startIndex, out int deleteLen, out string insertText)
        {
            int oldLen = oldText.Length;
            int newLen = newText.Length;
            int minLen = Math.Min(oldLen, newLen);

            int prefix = 0;
            while (prefix < minLen && oldText[prefix] == newText[prefix])
                prefix++;

            int oldEnd = oldLen;
            int newEnd = newLen;
            while (oldEnd > prefix && newEnd > prefix && oldText[oldEnd - 1] == newText[newEnd - 1])
            {
                oldEnd--;
                newEnd--;
            }

            startIndex = prefix;
            deleteLen = oldEnd - prefix;
            insertText = newText.Substring(prefix, newEnd - prefix);
        }

        private static uint ComputeFnv1a(string text)
        {
            uint hash = 2166136261u;
            if (string.IsNullOrEmpty(text))
                return hash;

            for (int i = 0; i < text.Length; i++)
            {
                hash ^= text[i];
                hash *= 16777619u;
            }
            return hash;
        }
    }
}
