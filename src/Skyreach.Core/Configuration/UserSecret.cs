using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Skyreach.Core.Configuration;

/// <summary>
/// Keeps a secret in a file so that only this Windows user on this PC can read it (DPAPI). Nothing is stored in another way: where
/// that is not possible, <see cref="Protect"/> returns null.
/// </summary>
internal static partial class UserSecret
{
    /// <param name="purpose">What the secret is for. It can only be read back for the same purpose.</param>
    public static string? Protect(string secret, string purpose) =>
        OperatingSystem.IsWindows() && Transform(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(purpose), protect: true) is { } data ? Convert.ToHexStringLower(data) : null;

    public static string? Unprotect(string stored, string purpose)
    {
        if (!OperatingSystem.IsWindows() || stored.Length == 0) return null;
        try { return Transform(Convert.FromHexString(stored), Encoding.UTF8.GetBytes(purpose), protect: false) is { } plain ? Encoding.UTF8.GetString(plain) : null; }
        catch (FormatException) { return null; }
    }

    /// <summary>The data that another program protected for this user, without a purpose.</summary>
    [SupportedOSPlatform("windows")]
    public static byte[]? Unprotect(byte[] data) => Transform(data, [], protect: false);

    [SupportedOSPlatform("windows")]
    private static unsafe byte[]? Transform(byte[] data, byte[] purpose, bool protect)
    {
        fixed (byte* pointer = data, extra = purpose)
        {
            var input = new Blob { Size = data.Length, Data = (nint)pointer };
            var entropy = new Blob { Size = purpose.Length, Data = (nint)extra };
            var entropyPointer = purpose.Length > 0 ? (nint)(&entropy) : 0;
            Blob output;
            if (!(protect ? CryptProtectData(ref input, 0, entropyPointer, 0, 0, UiForbidden, out output)
                    : CryptUnprotectData(ref input, 0, entropyPointer, 0, 0, UiForbidden, out output))) return null;
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                new Span<byte>((void*)output.Data, output.Size).Clear();
                LocalFree(output.Data);
            }
        }
    }

    private const int UiForbidden = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public nint Data;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}
