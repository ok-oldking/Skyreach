using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Skyreach.Core.Voice;

/// <summary>One direction of SRTP with AES128_CM_HMAC_SHA1_80 (RFC 3711), the profile every WebRTC peer supports.</summary>
internal sealed class Srtp : IDisposable
{
    public const int KeyLength = 16, SaltLength = 14, TagLength = 10;
    private readonly Aes _cipher;
    private readonly byte[] _authKey;
    private readonly byte[] _salt;
    // The rollover counter extends the 16-bit sequence number, separately for each source.
    private readonly Dictionary<uint, long> _highest = [];

    public Srtp(byte[] masterKey, byte[] masterSalt)
    {
        _cipher = CreateCipher(DeriveKey(masterKey, masterSalt, 0, KeyLength));
        _authKey = DeriveKey(masterKey, masterSalt, 1, 20);
        _salt = DeriveKey(masterKey, masterSalt, 2, SaltLength);
    }

    private static Aes CreateCipher(byte[] key)
    {
        var aes = Aes.Create();
        aes.Key = key;
        return aes;
    }

    internal static byte[] DeriveKey(byte[] masterKey, byte[] masterSalt, byte label, int length)
    {
        using var aes = CreateCipher(masterKey);
        var iv = new byte[16];
        masterSalt.CopyTo(iv, 0);
        iv[7] ^= label;
        var key = new byte[length];
        ApplyKeystream(aes, iv, key);
        return key;
    }

    private static void ApplyKeystream(Aes aes, Span<byte> iv, Span<byte> data)
    {
        Span<byte> block = stackalloc byte[16];
        for (int offset = 0, counter = 0; offset < data.Length; offset += 16, counter++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(iv[14..], (ushort)counter);
            aes.EncryptEcb(iv, block, PaddingMode.None);
            var part = data[offset..Math.Min(offset + 16, data.Length)];
            for (var i = 0; i < part.Length; i++) part[i] ^= block[i];
        }
    }

    private void Crypt(Span<byte> payload, uint source, long index)
    {
        Span<byte> iv = stackalloc byte[16];
        iv.Clear();
        _salt.CopyTo(iv);
        Span<byte> mask = stackalloc byte[10];
        BinaryPrimitives.WriteUInt32BigEndian(mask, source);
        BinaryPrimitives.WriteUInt16BigEndian(mask[4..], (ushort)(index >> 32));
        BinaryPrimitives.WriteUInt32BigEndian(mask[6..], (uint)index);
        for (var i = 0; i < mask.Length; i++) iv[i + 4] ^= mask[i];
        ApplyKeystream(_cipher, iv, payload);
    }

    private void Tag(ReadOnlySpan<byte> packet, long index, Span<byte> tag)
    {
        Span<byte> rollover = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(rollover, (uint)(index >> 16));
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA1, _authKey);
        hmac.AppendData(packet);
        hmac.AppendData(rollover);
        Span<byte> hash = stackalloc byte[20];
        hmac.GetHashAndReset(hash);
        hash[..TagLength].CopyTo(tag);
    }

    private long Index(uint source, ushort sequence)
    {
        if (!_highest.TryGetValue(source, out var highest)) return sequence;
        var index = (highest & ~0xFFFFL) | sequence;
        if (index - highest > 0x8000 && index >= 0x10000) index -= 0x10000;
        else if (highest - index > 0x8000) index += 0x10000;
        return index;
    }

    /// <summary>Encrypts an RTP packet with a plain 12-byte header.</summary>
    public byte[] Protect(ReadOnlySpan<byte> packet)
    {
        var source = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]);
        var index = Index(source, BinaryPrimitives.ReadUInt16BigEndian(packet[2..]));
        var output = new byte[packet.Length + TagLength];
        packet.CopyTo(output);
        Crypt(output.AsSpan(12, packet.Length - 12), source, index);
        Tag(output.AsSpan(0, packet.Length), index, output.AsSpan(packet.Length));
        _highest[source] = Math.Max(index, _highest.GetValueOrDefault(source));
        return output;
    }

    /// <summary>Checks and decrypts a packet. Returns null when it is malformed or was not sent by the peer.</summary>
    public RtpPacket? Unprotect(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12 + TagLength || data[0] >> 6 != 2) return null;
        var packet = data[..^TagLength];
        var header = 12 + (packet[0] & 15) * 4;
        if ((packet[0] & 16) != 0)
        {
            if (packet.Length < header + 4) return null;
            header += 4 + BinaryPrimitives.ReadUInt16BigEndian(packet[(header + 2)..]) * 4;
        }
        if (packet.Length < header) return null;
        var source = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]);
        var index = Index(source, BinaryPrimitives.ReadUInt16BigEndian(packet[2..]));
        Span<byte> tag = stackalloc byte[TagLength];
        Tag(packet, index, tag);
        if (!CryptographicOperations.FixedTimeEquals(tag, data[^TagLength..])) return null;
        _highest[source] = Math.Max(index, _highest.GetValueOrDefault(source));
        var payload = packet[header..].ToArray();
        Crypt(payload, source, index);
        if ((packet[0] & 32) != 0)
        {
            if (payload.Length == 0 || payload[^1] == 0 || payload[^1] > payload.Length) return null;
            payload = payload[..^payload[^1]];
        }
        return new RtpPacket(source, index, packet[1] & 127, payload);
    }

    public void Dispose() => _cipher.Dispose();
}

/// <param name="Index">The sequence number, extended so it never wraps.</param>
internal sealed record RtpPacket(uint Source, long Index, int PayloadType, byte[] Payload);
