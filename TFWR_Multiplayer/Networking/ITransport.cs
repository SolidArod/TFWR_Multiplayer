using System;

namespace TFWR_Multiplayer.Networking
{
    public static class NetChannels
    {
        public const byte Control = 0; // Reliable: handshake, mode changes, pings, economy deltas
        public const byte Code = 1;    // Reliable: Mode 2 edits & Mode 3 script pushes
        public const byte Visual = 2;  // Unreliable: Mode 1/2/3 farm snapshots
    }

    public interface ITransport : IDisposable
    {
        bool IsActive { get; }
        bool IsHost { get; }
        bool IsPeerConnected { get; }
        string LocalName { get; }
        string PeerName { get; }

        event Action OnPeerConnected;
        event Action OnPeerDisconnected;
        event Action<string> OnStatusChanged;
        event Action<string> OnLobbyModeChanged;

        bool Send(byte channel, byte[] data, bool reliable);
        void Poll(Action<byte, byte[]> onMessage);
        void InviteFriend();
        void UpdateLobbyMode(string mode);
    }
}
