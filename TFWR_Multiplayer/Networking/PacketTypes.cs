using System;
using System.IO;
using System.Text;

namespace TFWR_Multiplayer.Networking
{
    public enum PacketType : byte
    {
        Handshake = 1,
        HandshakeAck = 2,
        ModeChanged = 3,
        Ping = 4,
        Pong = 5
    }

    public static class PacketCodec
    {
        public static byte[] WritePacket(PacketType type, Action<BinaryWriter> writeBody = null)
        {
            using (var ms = new MemoryStream())
            using (var writer = new BinaryWriter(ms, Encoding.UTF8, false))
            {
                writer.Write((byte)type);
                writeBody?.Invoke(writer);
                writer.Flush();
                return ms.ToArray();
            }
        }

        public static PacketType PeekType(byte[] data)
        {
            if (data == null || data.Length == 0)
                return 0;

            return (PacketType)data[0];
        }

        public static void ReadPacket(byte[] data, Action<PacketType, BinaryReader> readBody)
        {
            if (data == null || data.Length == 0 || readBody == null)
                return;

            using (var ms = new MemoryStream(data))
            using (var reader = new BinaryReader(ms, Encoding.UTF8, false))
            {
                PacketType type = (PacketType)reader.ReadByte();
                readBody(type, reader);
            }
        }
    }
}
