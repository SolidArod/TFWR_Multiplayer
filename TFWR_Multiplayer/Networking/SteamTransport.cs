using System;
using System.Runtime.InteropServices;
using Steamworks;
using System.Reflection;
using HarmonyLib;


namespace TFWR_Multiplayer.Networking
{
    public sealed class SteamTransport : ITransport
    {
        private const string LobbyKeyVersion = "tfwr_mp_ver";
        private const string LobbyKeyMode = "tfwr_mp_mode";

        private readonly IntPtr[] _receiveBuffer = new IntPtr[32];

        private CSteamID _localSteamId = CSteamID.Nil;
        private CSteamID _currentLobbyId = CSteamID.Nil;
        private CSteamID _partnerSteamId = CSteamID.Nil;
        private string _pendingHostMode = "Disabled";

        private CallResult<LobbyCreated_t> _lobbyCreatedResult;
        private CallResult<LobbyEnter_t> _lobbyEnterResult;
        private Callback<LobbyChatUpdate_t> _lobbyChatUpdateCb;
        private Callback<LobbyDataUpdate_t> _lobbyDataUpdateCb;
        private Callback<SteamNetworkingMessagesSessionRequest_t> _sessionRequestCb;
        private Callback<SteamNetworkingMessagesSessionFailed_t> _sessionFailedCb;

        public bool IsActive => _currentLobbyId.IsValid();
        public bool IsHost { get; private set; }
        public bool IsPeerConnected => _partnerSteamId.IsValid();
        public string LocalName { get; private set; } = "Me";
        public string PeerName { get; private set; } = "Partner";

        public event Action OnPeerConnected;
        public event Action OnPeerDisconnected;
        public event Action<string> OnStatusChanged;
        public event Action<string> OnLobbyModeChanged;

        private void EnsureCallbacks()
        {
            if (_lobbyCreatedResult != null)
                return;

            _lobbyCreatedResult = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            _lobbyEnterResult = CallResult<LobbyEnter_t>.Create(OnLobbyEntered);
            _lobbyChatUpdateCb = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
            _lobbyDataUpdateCb = Callback<LobbyDataUpdate_t>.Create(OnLobbyDataUpdate);
            _sessionRequestCb = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest);
            _sessionFailedCb = Callback<SteamNetworkingMessagesSessionFailed_t>.Create(OnSessionFailed);
        }
        private static bool IsSteamInitialized()
        {
            Type steamManagerType = AccessTools.TypeByName("SteamManager");
            if (steamManagerType == null)
                return false;

            PropertyInfo initProp = AccessTools.Property(steamManagerType, "Initialized");
            if (initProp == null)
                return false;

            object value = initProp.GetValue(null, null);
            return value is bool initialized && initialized;
        }


        private bool EnsureSteamReady()
        {
            if (!IsSteamInitialized())
            {
                OnStatusChanged?.Invoke("Steam not initialized");
                Plugin.Log?.LogWarning("[Multiplayer] SteamManager is not initialized.");
                return false;
            }

            _localSteamId = SteamUser.GetSteamID();
            LocalName = SteamFriends.GetPersonaName();
            EnsureCallbacks();
            SteamNetworkingUtils.InitRelayNetworkAccess();
            return true;
        }

        public bool HostLobby(string initialMode)
        {
            if (!EnsureSteamReady())
                return false;

            IsHost = true;
            _pendingHostMode = initialMode ?? "Disabled";
            OnStatusChanged?.Invoke("Creating Steam lobby...");

            SteamAPICall_t call = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 2);
            _lobbyCreatedResult.Set(call);
            return true;
        }

        public bool JoinLobby(CSteamID lobbyId)
        {
            if (!lobbyId.IsValid() || !EnsureSteamReady())
                return false;

            IsHost = false;
            OnStatusChanged?.Invoke("Joining Steam lobby...");

            SteamAPICall_t call = SteamMatchmaking.JoinLobby(lobbyId);
            _lobbyEnterResult.Set(call);
            return true;
        }

        public void InviteFriend()
        {
            if (!_currentLobbyId.IsValid())
            {
                Plugin.Log?.LogWarning("[Multiplayer] Host a lobby before inviting a friend.");
                return;
            }

            SteamFriends.ActivateGameOverlayInviteDialog(_currentLobbyId);
        }

        public void UpdateLobbyMode(string mode)
        {
            if (IsHost && _currentLobbyId.IsValid())
            {
                SteamMatchmaking.SetLobbyData(_currentLobbyId, LobbyKeyMode, mode ?? "Disabled");
            }
        }

        public bool Send(byte channel, byte[] data, bool reliable)
        {
            if (!_partnerSteamId.IsValid() || data == null || data.Length == 0)
                return false;

            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID(_partnerSteamId);

            int sendFlags = reliable
                ? Constants.k_nSteamNetworkingSend_Reliable
                : Constants.k_nSteamNetworkingSend_Unreliable;

            GCHandle handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                EResult result = SteamNetworkingMessages.SendMessageToUser(
                    ref identity,
                    handle.AddrOfPinnedObject(),
                    (uint)data.Length,
                    sendFlags,
                    channel
                );
                return result == EResult.k_EResultOK;
            }
            finally
            {
                handle.Free();
            }
        }

        public void Poll(Action<byte, byte[]> onMessage)
        {
            if (!_currentLobbyId.IsValid() || onMessage == null)
                return;

            for (byte ch = 0; ch <= NetChannels.Visual; ch++)
            {
                int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(ch, _receiveBuffer, _receiveBuffer.Length);
                for (int i = 0; i < count; i++)
                {
                    IntPtr ptr = _receiveBuffer[i];
                    if (ptr == IntPtr.Zero)
                        continue;

                    try
                    {
                        SteamNetworkingMessage_t msg = Marshal.PtrToStructure<SteamNetworkingMessage_t>(ptr);
                        if (msg.m_cbSize > 0 && msg.m_pData != IntPtr.Zero)
                        {
                            byte[] payload = new byte[msg.m_cbSize];
                            Marshal.Copy(msg.m_pData, payload, 0, msg.m_cbSize);
                            onMessage(ch, payload);
                        }
                    }
                    finally
                    {
                        SteamNetworkingMessage_t.Release(ptr);
                    }
                }
            }
        }

        private void OnLobbyCreated(LobbyCreated_t param, bool ioFailure)
        {
            if (ioFailure || param.m_eResult != EResult.k_EResultOK)
            {
                string msg = $"Lobby failed ({param.m_eResult})";
                Plugin.Log?.LogError($"[Multiplayer] {msg}");
                OnStatusChanged?.Invoke(msg);
                return;
            }

            _currentLobbyId = new CSteamID(param.m_ulSteamIDLobby);
            SteamMatchmaking.SetLobbyData(_currentLobbyId, LobbyKeyVersion, Plugin.PluginVersion);
            SteamMatchmaking.SetLobbyData(_currentLobbyId, LobbyKeyMode, _pendingHostMode);

            Plugin.Log?.LogInfo($"[Multiplayer] Steam lobby created: {_currentLobbyId.m_SteamID} (SteamID={_localSteamId.m_SteamID})");
            OnStatusChanged?.Invoke("Waiting for partner...");
        }

        private void OnLobbyEntered(LobbyEnter_t param, bool ioFailure)
        {
            if (ioFailure || param.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                string msg = "Failed to enter lobby";
                Plugin.Log?.LogError($"[Multiplayer] {msg} (code={param.m_EChatRoomEnterResponse})");
                OnStatusChanged?.Invoke(msg);
                return;
            }

            _currentLobbyId = new CSteamID(param.m_ulSteamIDLobby);

            // Also fires for the host right after CreateLobby; only connect to partner if another player is inside
            CSteamID other = FindPartnerInLobby();
            if (other.IsValid())
            {
                SetPartner(other);
                string lobbyMode = SteamMatchmaking.GetLobbyData(_currentLobbyId, LobbyKeyMode);
                if (!string.IsNullOrEmpty(lobbyMode))
                    OnLobbyModeChanged?.Invoke(lobbyMode);
            }
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t param)
        {
            if (param.m_ulSteamIDLobby != _currentLobbyId.m_SteamID)
                return;

            var changed = new CSteamID(param.m_ulSteamIDUserChanged);
            if (changed == _localSteamId)
                return;

            uint flags = param.m_rgfChatMemberStateChange;
            if ((flags & (uint)EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0)
            {
                SetPartner(changed);
                return;
            }

            uint leaveMask =
                (uint)EChatMemberStateChange.k_EChatMemberStateChangeLeft |
                (uint)EChatMemberStateChange.k_EChatMemberStateChangeDisconnected |
                (uint)EChatMemberStateChange.k_EChatMemberStateChangeKicked |
                (uint)EChatMemberStateChange.k_EChatMemberStateChangeBanned;

            if ((flags & leaveMask) != 0 && changed == _partnerSteamId)
            {
                ClosePartnerSession();
                OnStatusChanged?.Invoke(IsHost ? "Waiting for partner..." : "Host disconnected");
                OnPeerDisconnected?.Invoke();
            }
        }

        private void OnLobbyDataUpdate(LobbyDataUpdate_t param)
        {
            if (param.m_bSuccess == 0 || param.m_ulSteamIDLobby != _currentLobbyId.m_SteamID)
                return;

            if (!IsHost)
            {
                string mode = SteamMatchmaking.GetLobbyData(_currentLobbyId, LobbyKeyMode);
                if (!string.IsNullOrEmpty(mode))
                    OnLobbyModeChanged?.Invoke(mode);
            }
        }

        private void OnSessionRequest(SteamNetworkingMessagesSessionRequest_t param)
        {
            CSteamID requester = param.m_identityRemote.GetSteamID();
            if (_currentLobbyId.IsValid() && IsLobbyMember(requester))
            {
                SteamNetworkingMessages.AcceptSessionWithUser(ref param.m_identityRemote);
                if (!_partnerSteamId.IsValid() && requester != _localSteamId)
                    SetPartner(requester);
            }
        }

        private void OnSessionFailed(SteamNetworkingMessagesSessionFailed_t param)
        {
            Plugin.Log?.LogWarning($"[Multiplayer] Steam session failed (reason={param.m_info.m_eEndReason})");
        }

        private void SetPartner(CSteamID partner)
        {
            _partnerSteamId = partner;
            PeerName = SteamFriends.GetFriendPersonaName(partner);
            var id = new SteamNetworkingIdentity();
            id.SetSteamID(partner);
            SteamNetworkingMessages.AcceptSessionWithUser(ref id);

            Plugin.Log?.LogInfo($"[Multiplayer] Partner connected: {PeerName} ({partner.m_SteamID})");
            OnPeerConnected?.Invoke();
        }

        private void ClosePartnerSession()
        {
            if (_partnerSteamId.IsValid())
            {
                var id = new SteamNetworkingIdentity();
                id.SetSteamID(_partnerSteamId);
                SteamNetworkingMessages.CloseSessionWithUser(ref id);
                _partnerSteamId = CSteamID.Nil;
            }
        }

        private CSteamID FindPartnerInLobby()
        {
            int count = SteamMatchmaking.GetNumLobbyMembers(_currentLobbyId);
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(_currentLobbyId, i);
                if (member.IsValid() && member != _localSteamId)
                    return member;
            }
            return CSteamID.Nil;
        }

        private bool IsLobbyMember(CSteamID target)
        {
            int count = SteamMatchmaking.GetNumLobbyMembers(_currentLobbyId);
            for (int i = 0; i < count; i++)
            {
                if (SteamMatchmaking.GetLobbyMemberByIndex(_currentLobbyId, i) == target)
                    return true;
            }
            return false;
        }

        public void Dispose()
        {
            ClosePartnerSession();

            if (_currentLobbyId.IsValid())
            {
                SteamMatchmaking.LeaveLobby(_currentLobbyId);
                _currentLobbyId = CSteamID.Nil;
            }

            _lobbyCreatedResult?.Dispose();
            _lobbyEnterResult?.Dispose();
            _lobbyChatUpdateCb?.Dispose();
            _lobbyDataUpdateCb?.Dispose();
            _sessionRequestCb?.Dispose();
            _sessionFailedCb?.Dispose();

            _lobbyCreatedResult = null;
            _lobbyEnterResult = null;
            _lobbyChatUpdateCb = null;
            _lobbyDataUpdateCb = null;
            _sessionRequestCb = null;
            _sessionFailedCb = null;
        }
    }
}
