using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Skyreach.Core.Configuration;

namespace Skyreach.Core.Phone;

/// <summary>An Ed25519 key pair. The ID of an endpoint is the SHA-256 of its public key, so nobody can claim the ID of another one.</summary>
internal sealed class PhoneKeys
{
    private const string Purpose = "Skyreach phone access";
    private readonly byte[] _secret;
    private readonly byte[] _public = new byte[Ed25519.PublicKeySize];

    public PhoneKeys(byte[] secret)
    {
        if (secret.Length != Ed25519.SecretKeySize) throw new ArgumentException("An Ed25519 key has 32 bytes.");
        _secret = secret;
        Ed25519.GeneratePublicKey(secret, 0, _public, 0);
        PublicKey = Base64Url.EncodeToString(_public);
        Id = IdOf(_public);
    }

    public static PhoneKeys Create() => new(RandomNumberGenerator.GetBytes(Ed25519.SecretKeySize));

    public string PublicKey { get; }
    public string Id { get; }

    public string Sign(byte[] message)
    {
        var signature = new byte[Ed25519.SignatureSize];
        Ed25519.Sign(_secret, 0, message, 0, message.Length, signature, 0);
        return Base64Url.EncodeToString(signature);
    }

    public static bool Verify(string publicKey, string signature, byte[] message) =>
        Decode(publicKey, Ed25519.PublicKeySize) is { } key && Decode(signature, Ed25519.SignatureSize) is { } sig && Ed25519.Verify(sig, 0, key, 0, message, 0, message.Length);

    /// <summary>The ID that belongs to a public key, or null when it is no key.</summary>
    public static string? IdOf(string publicKey) => Decode(publicKey, Ed25519.PublicKeySize) is { } key ? IdOf(key) : null;

    private static string IdOf(byte[] key) => Base64Url.EncodeToString(SHA256.HashData(key));

    /// <summary>A few characters of an ID, for two people or screens to compare.</summary>
    public static string Short(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..8].Insert(4, "-");

    internal static byte[]? Decode(string text, int length)
    {
        if (text.Length > 4 * length) return null;
        try { return Base64Url.DecodeFromChars(text) is { } bytes && bytes.Length == length ? bytes : null; }
        catch (FormatException) { return null; }
    }

    /// <summary>
    /// The identity of this PC. It is made once, because the phones trust it. Only this Windows user can read the file. Null when it cannot be
    /// protected or read: a new identity would silently break every pairing, so that is left to the user.
    /// </summary>
    public static PhoneKeys? Load(string path)
    {
        if (File.Exists(path))
            return JsonSerializer.Deserialize<Saved>(File.ReadAllText(path)) is { Key: { } stored } && UserSecret.Unprotect(stored, Purpose) is { } text && Decode(text, Ed25519.SecretKeySize) is { } secret ? new(secret) : null;
        var bytes = RandomNumberGenerator.GetBytes(Ed25519.SecretKeySize);
        if (UserSecret.Protect(Base64Url.EncodeToString(bytes), Purpose) is not { } safe) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new Saved(safe)));
        return new(bytes);
    }

    private sealed record Saved(string Key);
}
