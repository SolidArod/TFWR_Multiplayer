using System;
using System.Net;
using System.Net.Sockets;

namespace TFWR_Multiplayer.Networking
{
    public sealed class LocalhostUdpTransport : ITransport
    {
        public const int HostPort = 27050;
        public const int ClientPort = 27051;
        private const int SioUdpConnReset = -1744830452;

        private UdpClient _udp;
        private IPEndPoint _remoteEndpoint;
        private bool _isPeerConnected;

        public bool IsActive => _udp != null;
        public bool IsHost { get; }
        public bool IsPeerConnected => _isPeerConnected;
        public string LocalName { get; }
        public string PeerName { get; private set; } = "Partner";

        public event Action OnPeerConnected;
        public event Action OnPeerDisconnected;
        public event Action<string> OnStatusChanged;
        public event Action<string> OnLobbyModeChanged;

        public LocalhostUdpTransport(bool isHost)
        {
            IsHost = isHost;
            LocalName = isHost ? "LocalHost" : "LocalClient";
        }

        public bool Start()
        {
            int localPort = IsHost ? HostPort : ClientPort;
            int remotePort = IsHost ? ClientPort : HostPort;

            try
            {
                _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, localPort));
                TrySuppressConnReset(_udp);
                _remoteEndpoint = new IPEndPoint(IPAddress.Loopback, remotePort);

                string status = IsHost
                    ? $"Hosting Loopback (:{localPort})"
                    : $"Joining Loopback (:{remotePort})";

                OnStatusChanged?.Invoke(status);
                Plugin.Log?.LogInfo($"[Multiplayer] {status}");

                if (!IsHost)
                {
                    _isPeerConnected = true;
                    OnPeerConnected?.Invoke();
                }

                return true;
            }
            catch (SocketException ex)
            {
                string msg = $"Loopback port {localPort} unavailable ({ex.SocketErrorCode})";
                Plugin.Log?.LogError($"[Multiplayer] {msg}");
                OnStatusChanged?.Invoke(msg);
                Dispose();
                return false;
            }
        }

        public bool Send(byte channel, byte[] data, bool reliable)
        {
            if (_udp == null || _remoteEndpoint == null || data == null)
                return false;

            try
            {
                byte[] framed = new byte[data.Length + 1];
                framed[0] = channel;
                Buffer.BlockCopy(data, 0, framed, 1, data.Length);
                _udp.Send(framed, framed.Length, _remoteEndpoint);
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        public void Poll(Action<byte, byte[]> onMessage)
        {
            if (_udp == null || onMessage == null)
                return;

            try
            {
                while (_udp.Available > 0)
                {
                    IPEndPoint sender = new IPEndPoint(IPAddress.Any, 0);
                    byte[] framed = _udp.Receive(ref sender);
                    if (framed == null || framed.Length < 2)
                        continue;

                    if (!_isPeerConnected)
                    {
                        _remoteEndpoint = sender;
                        _isPeerConnected = true;
                        OnPeerConnected?.Invoke();
                    }

                    byte channel = framed[0];
                    byte[] payload = new byte[framed.Length - 1];
                    Buffer.BlockCopy(framed, 1, payload, 0, payload.Length);
                    onMessage(channel, payload);
                }
            }
            catch (SocketException)
            {
                // Expected on Windows if peer window is not open yet
            }
        }

        public void InviteFriend()
        {
            Plugin.Log?.LogInfo("[Multiplayer] Invite is unavailable in Loopback mode — open a second game window and click 'Join Loopback'.");
        }

        public void UpdateLobbyMode(string mode)
        {
            // Mode sync runs over Control channel via LobbyManager
        }

        public void SetPeerName(string name)
        {
            if (!string.IsNullOrEmpty(name))
                PeerName = name;
        }

        private static void TrySuppressConnReset(UdpClient client)
        {
            try
            {
                client.Client.IOControl((IOControlCode)SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
            }
            catch
            {
                // Non-Windows or unsupported socket option
            }
        }

        public void Dispose()
        {
            bool wasConnected = _isPeerConnected;
            _isPeerConnected = false;

            if (_udp != null)
            {
                try { _udp.Close(); } catch { }
                _udp.Dispose();
                _udp = null;
            }

            if (wasConnected)
                OnPeerDisconnected?.Invoke();
        }
    }
}
