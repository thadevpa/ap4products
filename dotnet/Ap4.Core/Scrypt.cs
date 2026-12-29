// scrypt (RFC 7914), compatible with Node's crypto.scryptSync(password, salt, 64) defaults (N=16384, r=8, p=1),
// so password hashes stored by the old Node server keep working.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Ap4.Core;

public static class Scrypt
{
    public static byte[] Derive(byte[] password, byte[] salt, int n = 16384, int r = 8, int p = 1, int dkLen = 64)
    {
        int blockSize = 128 * r;
        var b = Rfc2898DeriveBytes.Pbkdf2(password, salt, 1, HashAlgorithmName.SHA256, p * blockSize);
        var x = new uint[32 * r];
        var v = new uint[32 * r * n];
        var tmp = new uint[32 * r];
        for (int i = 0; i < p; i++)
        {
            var span = b.AsSpan(i * blockSize, blockSize);
            for (int k = 0; k < x.Length; k++) x[k] = BinaryPrimitives.ReadUInt32LittleEndian(span[(k * 4)..]);
            RoMix(x, v, tmp, r, n);
            for (int k = 0; k < x.Length; k++) BinaryPrimitives.WriteUInt32LittleEndian(span[(k * 4)..], x[k]);
        }
        return Rfc2898DeriveBytes.Pbkdf2(password, b, 1, HashAlgorithmName.SHA256, dkLen);
    }

    static void RoMix(uint[] x, uint[] v, uint[] tmp, int r, int n)
    {
        int len = 32 * r;
        for (int i = 0; i < n; i++)
        {
            Array.Copy(x, 0, v, i * len, len);
            BlockMix(x, tmp, r);
        }
        for (int i = 0; i < n; i++)
        {
            int j = (int)(x[(2 * r - 1) * 16] & (uint)(n - 1));
            for (int k = 0; k < len; k++) x[k] ^= v[j * len + k];
            BlockMix(x, tmp, r);
        }
    }

    static void BlockMix(uint[] b, uint[] y, int r)
    {
        Span<uint> x = stackalloc uint[16];
        b.AsSpan((2 * r - 1) * 16, 16).CopyTo(x);
        for (int i = 0; i < 2 * r; i++)
        {
            for (int k = 0; k < 16; k++) x[k] ^= b[i * 16 + k];
            Salsa208(x);
            // even blocks go to the first half, odd blocks to the second half
            int dst = (i / 2 + (i % 2) * r) * 16;
            x.CopyTo(y.AsSpan(dst, 16));
        }
        Array.Copy(y, b, 32 * r);
    }

    static uint R(uint a, int b) => (a << b) | (a >> (32 - b));

    static void Salsa208(Span<uint> b)
    {
        Span<uint> x = stackalloc uint[16];
        b.CopyTo(x);
        for (int i = 0; i < 8; i += 2)
        {
            x[4] ^= R(x[0] + x[12], 7); x[8] ^= R(x[4] + x[0], 9); x[12] ^= R(x[8] + x[4], 13); x[0] ^= R(x[12] + x[8], 18);
            x[9] ^= R(x[5] + x[1], 7); x[13] ^= R(x[9] + x[5], 9); x[1] ^= R(x[13] + x[9], 13); x[5] ^= R(x[1] + x[13], 18);
            x[14] ^= R(x[10] + x[6], 7); x[2] ^= R(x[14] + x[10], 9); x[6] ^= R(x[2] + x[14], 13); x[10] ^= R(x[6] + x[2], 18);
            x[3] ^= R(x[15] + x[11], 7); x[7] ^= R(x[3] + x[15], 9); x[11] ^= R(x[7] + x[3], 13); x[15] ^= R(x[11] + x[7], 18);
            x[1] ^= R(x[0] + x[3], 7); x[2] ^= R(x[1] + x[0], 9); x[3] ^= R(x[2] + x[1], 13); x[0] ^= R(x[3] + x[2], 18);
            x[6] ^= R(x[5] + x[4], 7); x[7] ^= R(x[6] + x[5], 9); x[4] ^= R(x[7] + x[6], 13); x[5] ^= R(x[4] + x[7], 18);
            x[11] ^= R(x[10] + x[9], 7); x[8] ^= R(x[11] + x[10], 9); x[9] ^= R(x[8] + x[11], 13); x[10] ^= R(x[9] + x[8], 18);
            x[12] ^= R(x[15] + x[14], 7); x[13] ^= R(x[12] + x[15], 9); x[14] ^= R(x[13] + x[12], 13); x[15] ^= R(x[14] + x[13], 18);
        }
        for (int i = 0; i < 16; i++) b[i] += x[i];
    }

    /// <summary>"salt:hash" (hex), same format as the Node version.</summary>
    public static string HashPassword(string pw)
    {
        var salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var hash = Derive(Encoding.UTF8.GetBytes(pw), Encoding.UTF8.GetBytes(salt));
        return $"{salt}:{Convert.ToHexStringLower(hash)}";
    }

    public static bool VerifyPassword(string pw, string? stored)
    {
        var parts = (stored ?? "").Split(':');
        if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0) return false;
        byte[] a;
        try { a = Convert.FromHexString(parts[1]); } catch { return false; }
        var b = Derive(Encoding.UTF8.GetBytes(pw), Encoding.UTF8.GetBytes(parts[0]));
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
