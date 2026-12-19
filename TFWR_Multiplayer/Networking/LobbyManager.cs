using HarmonyLib;
using Steamworks;
using System;
using System.Reflection;
using TFWR_Multiplayer.Modes;
using TFWR_Multiplayer.UI;
using UnityEngine;

namespace TFWR_Multiplayer.Networking
{
    public static class LobbyManager
    {
        private const float PingIntervalSeconds = 2f;

        private static ITransport _transport;
        private static Callback<GameLobbyJoinRequested_t> _joinRequestedCb;
        private static float _nextPingTime;
        private static int _lastRttMs = -1;

        public static ITransport ActiveTransport => _transport;
        public static bool IsConnected => _transport != null && _transport.IsPeerConnected;
        public static bool IsHost => _transport != null && _transport.IsHost;

        public static void RegisterSteamInviteListener()
        {
            if (_joinRequestedCb != null || Plugin.DevLoopback.Value)
                return;

            _joinRequestedCb = Callback<GameLobbyJoinRequested_t>.Create(param =>
            {
                Plugin.Log?.LogInfo($"[Multiplayer] Accepting Steam lobby invite: {param.m_steamIDLobby.m_SteamID}");
                JoinSteamLobby(param.m_steamIDLobby);
            });
        }

        public static void HostSession()
        {
            LeaveLobby();

            if (Plugin.DevLoopback.Value)
            {
                var local = new LocalhostUdpTransport(isHost: true);
                AttachTransport(local);
                if (!local.Start())
                    LeaveLobby();
                return;
            }

            var steam = new SteamTransport();
            AttachTransport(steam);
            if (!steam.HostLobby(Plugin.MultiplayerMode.Value))
                LeaveLobby();
        }

        public static void JoinLoopback()
        {
            if (!Plugin.DevLoopback.Value)
            {
                MultiplayerSettingsTab.SetConnectionStatus("Enable Dev Loopback first");
                return;
            }

            LeaveLobby();
            var local = new LocalhostUdpTransport(isHost: false);
            AttachTransport(local);
            if (!local.Start())
                LeaveLobby();
        }

        public static void JoinSteamLobby(CSteamID lobbyId)
        {
            LeaveLobby();
            var steam = new SteamTransport();
            AttachTransport(steam);
            if (!steam.JoinLobby(lobbyId))
                LeaveLobby();
        }

        public static void InviteFriend()
        {
            if (_transport == null)
            {
                MultiplayerSettingsTab.SetConnectionStatus("Host a lobby first");
                return;
            }

            _transport.InviteFriend();
        }

        public static void BroadcastModeChange(string newMode)
        {
            if (_transport == null)
            {
                CodeSyncManager.OnModeChanged(newMode);
                return;
            }

            _transport.UpdateLobbyMode(newMode);

            if (_transport.IsHost && _transport.IsPeerConnected)
            {
                byte[] pkt = PacketCodec.WritePacket(PacketType.ModeChanged, w => w.Write(newMode ?? "Disabled"));
                _transport.Send(NetChannels.Control, pkt, reliable: true);
            }

            CodeSyncManager.OnModeChanged(newMode);
        }

        public static void LeaveLobby()
        {
            CodeSyncManager.Reset();

            if (_transport != null)
            {
                _transport.Dispose();
                _transport = null;
            }

            _lastRttMs = -1;
            MultiplayerSettingsTab.SetConnectionStatus("Offline");
        }

        public static void Update()
        {
            if (_transport == null)
                return;

            _transport.Poll(HandleIncomingMessage);
            CodeSyncManager.Update();

            if (_transport != null && _transport.IsPeerConnected && Time.unscaledTime >= _nextPingTime)
            {
                _nextPingTime = Time.unscaledTime + PingIntervalSeconds;
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                byte[] ping = PacketCodec.WritePacket(PacketType.Ping, w => w.Write(nowMs));
                _transport.Send(NetChannels.Control, ping, reliable: false);
            }
        }

        public static void Shutdown()
        {
            LeaveLobby();
            _joinRequestedCb?.Dispose();
            _joinRequestedCb = null;
        }

        private static void AttachTransport(ITransport transport)
        {
            _transport = transport;
            _transport.OnStatusChanged += MultiplayerSettingsTab.SetConnectionStatus;
            _transport.OnLobbyModeChanged += ApplyRemoteMode;

            _transport.OnPeerConnected += () =>
            {
                _nextPingTime = Time.unscaledTime + 0.5f;
                SendHandshake();
            };

            _transport.OnPeerDisconnected += () =>
            {
                _lastRttMs = -1;
                CodeSyncManager.Reset();
                Plugin.Log?.LogInfo("[Multiplayer] Peer disconnected.");
            };
        }

        private static void SendHandshake()
        {
            byte[] pkt = PacketCodec.WritePacket(PacketType.Handshake, w =>
            {
                w.Write(Plugin.PluginVersion);
                w.Write(_transport.LocalName ?? "Player");
                w.Write(Plugin.MultiplayerMode.Value);
            });
            _transport.Send(NetChannels.Control, pkt, reliable: true);
        }

        private static void HandleIncomingMessage(byte channel, byte[] data)
        {
            if (channel == NetChannels.Code)
            {
                CodeSyncManager.HandleCodePacket(data);
                return;
            }

            if (channel == NetChannels.Visual)
            {
                CodeSyncManager.HandleVisualPacket(data);
                return;
            }

            if (channel != NetChannels.Control)
                return;

            PacketCodec.ReadPacket(data, (type, reader) =>
            {
                switch (type)
                {
                    case PacketType.Handshake:
                        {
                            string remoteVer = reader.ReadString();
                            string remoteName = reader.ReadString();
                            reader.ReadString(); // remote mode (host is authoritative)

                            if (_transport is LocalhostUdpTransport udp)
                                udp.SetPeerName(remoteName);

                            if (remoteVer != Plugin.PluginVersion)
                            {
                                Plugin.Log?.LogWarning($"[Multiplayer] Version mismatch! Local={Plugin.PluginVersion}, Remote={remoteVer}");
                                MultiplayerSettingsTab.SetConnectionStatus($"Version mismatch ({remoteVer})");
                                return;
                            }

                            if (_transport.IsHost)
                            {
                                byte[] ack = PacketCodec.WritePacket(PacketType.HandshakeAck, w =>
                                {
                                    w.Write(Plugin.PluginVersion);
                                    w.Write(_transport.LocalName ?? "Host");
                                    w.Write(Plugin.MultiplayerMode.Value);
                                });
                                _transport.Send(NetChannels.Control, ack, reliable: true);
                            }

                            UpdateConnectedStatus(remoteName);
                            Plugin.Log?.LogInfo($"[Multiplayer] Handshake complete with {remoteName} (v{remoteVer})");
                            break;
                        }
                    case PacketType.HandshakeAck:
                        {
                            string hostVer = reader.ReadString();
                            string hostName = reader.ReadString();
                            string hostMode = reader.ReadString();

                            if (_transport is LocalhostUdpTransport udp)
                                udp.SetPeerName(hostName);

                            if (hostVer != Plugin.PluginVersion)
                            {
                                MultiplayerSettingsTab.SetConnectionStatus($"Version mismatch ({hostVer})");
                                return;
                            }

                            UpdateConnectedStatus(hostName);
                            ApplyRemoteMode(hostMode);
                            Plugin.Log?.LogInfo($"[Multiplayer] Joined {hostName} (Mode={hostMode})");
                            break;
                        }
                    case PacketType.ModeChanged:
                        {
                            string newMode = reader.ReadString();
                            if (!_transport.IsHost)
                                ApplyRemoteMode(newMode);
                            break;
                        }
                    case PacketType.Ping:
                        {
                            long sentMs = reader.ReadInt64();
                            byte[] pong = PacketCodec.WritePacket(PacketType.Pong, w => w.Write(sentMs));
                            _transport.Send(NetChannels.Control, pong, reliable: false);
                            break;
                        }
                    case PacketType.Pong:
                        {
                            long sentMs = reader.ReadInt64();
                            _lastRttMs = (int)Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sentMs);
                            UpdateConnectedStatus(_transport.PeerName);
                            break;
                        }
                }
            });
        }

        private static void ApplyRemoteMode(string mode)
        {
            if (string.IsNullOrEmpty(mode))
                return;

            Plugin.MultiplayerMode.Value = mode;
            MultiplayerSettingsTab.SyncModeButtonText(mode);
            CodeSyncManager.OnModeChanged(mode);
            Plugin.Log?.LogInfo($"[Multiplayer] Synced mode from host: {mode}");
        }

        private static void UpdateConnectedStatus(string partnerName)
        {
            string label = string.IsNullOrEmpty(partnerName) ? "Partner" : partnerName;
            string status = _lastRttMs >= 0
                ? $"Connected: {label} ({_lastRttMs} ms)"
                : $"Connected: {label}";
            MultiplayerSettingsTab.SetConnectionStatus(status);
        }
    }

    [HarmonyPatch]
    public static class SteamManagerInvitePatch
    {
        [HarmonyPrepare]
        public static bool Prepare()
        {
            return TargetMethod() != null;
        }

        [HarmonyTargetMethod]
        public static MethodBase TargetMethod()
        {
            Type steamManagerType = AccessTools.TypeByName("SteamManager");
            return steamManagerType != null
                ? AccessTools.Method(steamManagerType, "Awake")
                : null;
        }

        [HarmonyPostfix]
        public static void Postfix(bool ___m_bInitialized)
        {
            if (___m_bInitialized)
                LobbyManager.RegisterSteamInviteListener();
        }
    }
}
