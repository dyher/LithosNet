using System.Security.Cryptography;
using System.Text;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// Unix crypt(3) compatible hashing, managed so it works on every platform
/// (Android/iOS included, where libc crypt may not exist).
/// Implements SHA-512-crypt ($6$, the FluffOS default). Other formats
/// (DES, $1$, $5$, bcrypt) use the platform libcrypt when available.
/// </summary>
public static class UnixCrypt
{
    const string Alphabet = "./0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    public static string Crypt(string password, string seed)
    {
        if (string.IsNullOrEmpty(seed))
            return Sha512Crypt(password, RandomSalt(16), 5000);
        if (seed.StartsWith("$6$"))
        {
            var parts = seed.Split('$');
            int rounds = 5000;
            string salt;
            if (parts.Length > 2 && parts[2].StartsWith("rounds="))
            {
                int.TryParse(parts[2].Substring(7), out rounds);
                salt = parts.Length > 3 ? parts[3] : "";
            }
            else salt = parts.Length > 2 ? parts[2] : "";
            if (salt.Length > 16) salt = salt.Substring(0, 16);
            return Sha512Crypt(password, salt, rounds);
        }
        // Legacy formats: platform libcrypt if present.
        string native = TryNativeCrypt(password, seed);
        if (native != null) return native;
        return Sha512Crypt(password, RandomSalt(16), 5000);
    }

    static string RandomSalt(int len)
    {
        var bytes = RandomNumberGenerator.GetBytes(len);
        var sb = new StringBuilder(len);
        foreach (byte b in bytes) sb.Append(Alphabet[b % 64]);
        return sb.ToString();
    }

    public static string Sha512Crypt(string password, string salt, int rounds)
    {
        if (rounds < 1000) rounds = 1000;
        if (rounds > 999999999) rounds = 999999999;
        byte[] pw = Encoding.UTF8.GetBytes(password);
        byte[] sa = Encoding.UTF8.GetBytes(salt);

        byte[] digestB;
        using (var sha = SHA512.Create())
        {
            sha.TransformBlock(pw, 0, pw.Length, null, 0);
            sha.TransformBlock(sa, 0, sa.Length, null, 0);
            sha.TransformFinalBlock(pw, 0, pw.Length);
            digestB = sha.Hash;
        }

        byte[] digestA;
        using (var sha = SHA512.Create())
        {
            sha.TransformBlock(pw, 0, pw.Length, null, 0);
            sha.TransformBlock(sa, 0, sa.Length, null, 0);
            int cnt = pw.Length;
            while (cnt > 64) { sha.TransformBlock(digestB, 0, 64, null, 0); cnt -= 64; }
            sha.TransformBlock(digestB, 0, cnt, null, 0);
            for (int i = pw.Length; i > 0; i >>= 1)
            {
                if ((i & 1) != 0) sha.TransformBlock(digestB, 0, 64, null, 0);
                else sha.TransformBlock(pw, 0, pw.Length, null, 0);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            digestA = sha.Hash;
        }

        byte[] pBytes;
        using (var sha = SHA512.Create())
        {
            for (int i = 0; i < pw.Length; i++) sha.TransformBlock(pw, 0, pw.Length, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            pBytes = Repeat(sha.Hash, pw.Length);
        }

        byte[] sBytes;
        using (var sha = SHA512.Create())
        {
            for (int i = 0; i < 16 + digestA[0]; i++) sha.TransformBlock(sa, 0, sa.Length, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            sBytes = Repeat(sha.Hash, sa.Length);
        }

        byte[] c = digestA;
        for (int round = 0; round < rounds; round++)
        {
            using var sha = SHA512.Create();
            if ((round & 1) != 0) sha.TransformBlock(pBytes, 0, pBytes.Length, null, 0);
            else sha.TransformBlock(c, 0, 64, null, 0);
            if (round % 3 != 0) sha.TransformBlock(sBytes, 0, sBytes.Length, null, 0);
            if (round % 7 != 0) sha.TransformBlock(pBytes, 0, pBytes.Length, null, 0);
            if ((round & 1) != 0) sha.TransformBlock(c, 0, 64, null, 0);
            else sha.TransformBlock(pBytes, 0, pBytes.Length, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            c = sha.Hash;
        }

        var sb = new StringBuilder();
        sb.Append("$6$");
        if (rounds != 5000) sb.Append("rounds=").Append(rounds).Append('$');
        sb.Append(salt).Append('$');
        // Permuted base64 output (Drepper's SHA-crypt spec).
        int[] order = { 0,21,42, 22,43,1, 44,2,23, 3,24,45, 25,46,4, 47,5,26, 6,27,48,
                        28,49,7, 50,8,29, 9,30,51, 31,52,10, 53,11,32, 12,33,54,
                        34,55,13, 56,14,35, 15,36,57, 37,58,16, 59,17,38, 18,39,60,
                        40,61,19, 62,20,41 };
        for (int i = 0; i < order.Length; i += 3)
        {
            int v = (c[order[i]] << 16) | (c[order[i + 1]] << 8) | c[order[i + 2]];
            for (int k = 0; k < 4; k++) { sb.Append(Alphabet[v & 0x3f]); v >>= 6; }
        }
        int last = c[63];
        for (int k = 0; k < 2; k++) { sb.Append(Alphabet[last & 0x3f]); last >>= 6; }
        return sb.ToString();
    }

    static byte[] Repeat(byte[] hash, int length)
    {
        if (length == 0) return Array.Empty<byte>();
        var result = new byte[length];
        for (int i = 0; i < length; i++) result[i] = hash[i % hash.Length];
        return result;
    }

    [System.Runtime.InteropServices.DllImport("crypt", EntryPoint = "crypt", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    static extern IntPtr NativeCrypt(string key, string salt);

    static string TryNativeCrypt(string password, string seed)
    {
        try
        {
            IntPtr p = NativeCrypt(password, seed);
            if (p == IntPtr.Zero) return null;
            string r = System.Runtime.InteropServices.Marshal.PtrToStringAnsi(p);
            return string.IsNullOrEmpty(r) || r.StartsWith("*") ? null : r;
        }
        catch { return null; }
    }
}
