using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Skyreach.Core.Voice;

/// <summary>The STUN binding messages (RFC 8489) that ICE uses to open and keep a UDP path.</summary>
internal static class Stun
{
    public const ushort BindingRequest = 0x0001, BindingResponse = 0x0101;
    private const uint Cookie = 0x2112A442;
    private const ushort Username = 0x0006, MessageIntegrity = 0x0008, XorMappedAddress = 0x0020,
        Priority = 0x0024, UseCandidate = 0x0025, Fingerprint = 0x8028, IceControlling = 0x802A;

    public static bool IsStun(ReadOnlySpan<byte> data) =>
        data.Length >= 20 && data[0] < 2 && BinaryPrimitives.ReadUInt32BigEndian(data[4..]) == Cookie;

    public static ushort Type(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16BigEndian(data);
    public static ReadOnlySpan<byte> Transaction(ReadOnlySpan<byte> data) => data.Slice(8, 12);

    /// <summary>An ICE check. Select only one path: the server sends to the last one selected.</summary>
    public static byte[] Request(byte[] transaction, string username, string password, ulong tieBreaker, bool select)
    {
        var priority = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(priority, 0x6E001EFF); // Peer-reflexive, component 1.
        var controlling = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(controlling, tieBreaker);
        (ushort, byte[])[] attributes = [(Username, Encoding.UTF8.GetBytes(username)), (Priority, priority), (IceControlling, controlling)];
        return Build(BindingRequest, transaction, password, select ? [.. attributes, (UseCandidate, [])] : attributes);
    }

    public static byte[] Response(ReadOnlySpan<byte> transaction, System.Net.IPEndPoint from, string password)
    {
        var address = from.Address.MapToIPv4().GetAddressBytes();
        var value = new byte[8];
        value[1] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(2), (ushort)(from.Port ^ (Cookie >> 16)));
        BinaryPrimitives.WriteUInt32BigEndian(value.AsSpan(4), BinaryPrimitives.ReadUInt32BigEndian(address) ^ Cookie);
        return Build(BindingResponse, transaction.ToArray(), password, (XorMappedAddress, value));
    }

    private static byte[] Build(ushort type, byte[] transaction, string password, params (ushort Type, byte[] Value)[] attributes)
    {
        var message = new List<byte>(new byte[20]);
        void Add(ushort attribute, byte[] value)
        {
            var header = new byte[4];
            BinaryPrimitives.WriteUInt16BigEndian(header, attribute);
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), (ushort)value.Length);
            message.AddRange(header);
            message.AddRange(value);
            while (message.Count % 4 != 0) message.Add(0);
        }
        // Both checksums cover a header whose length already includes the checksum itself.
        byte[] Seal(int extra)
        {
            var bytes = message.ToArray();
            BinaryPrimitives.WriteUInt16BigEndian(bytes, type);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)(bytes.Length - 20 + extra));
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), Cookie);
            transaction.CopyTo(bytes, 8);
            return bytes;
        }
        foreach (var (attribute, value) in attributes) Add(attribute, value);
        Add(MessageIntegrity, HMACSHA1.HashData(Encoding.UTF8.GetBytes(password), Seal(24)));
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(Seal(8)) ^ 0x5354554E);
        Add(Fingerprint, crc);
        return Seal(0);
    }

    /// <summary>Whether the message was signed with this password. Unsigned messages are never trusted.</summary>
    public static bool Verify(ReadOnlySpan<byte> data, string password)
    {
        for (var offset = 20; offset + 4 <= data.Length;)
        {
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 2)..]);
            if (offset + 4 + length > data.Length) return false;
            if (BinaryPrimitives.ReadUInt16BigEndian(data[offset..]) == MessageIntegrity)
            {
                if (length != 20) return false;
                var signed = data[..offset].ToArray();
                BinaryPrimitives.WriteUInt16BigEndian(signed.AsSpan(2), (ushort)(offset - 20 + 24));
                return CryptographicOperations.FixedTimeEquals(
                    HMACSHA1.HashData(Encoding.UTF8.GetBytes(password), signed), data.Slice(offset + 4, 20));
            }
            offset += 4 + (length + 3) / 4 * 4;
        }
        return false;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        }
        return ~crc;
    }
}
