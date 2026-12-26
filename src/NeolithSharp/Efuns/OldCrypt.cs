using System.Security.Cryptography;

namespace NeolithSharp.Driver.Efuns;

// MudOS/FluffOS oldcrypt(): custom MD5-based password hash (custom_crypt.cc).
// Pure managed, cross-platform. Deprecated upstream; kept for mudlib compat.
public static class OldCrypt
{
    const int SaltLen = 4;
    const int MaxLen = 55;
    const string Magic = "xyzz";
    const string ValidSalt = "anhlklck!ggddl`l`lg`bjblodlfcljdcnhffib`c";

    // Their MD5Digest is a nonstandard variant (words byte-mirrored);
    // reproduce it exactly or salts won't match FluffOS output.
    static readonly uint[] T =
    {
        0xd76aa478,0xe8c7b756,0x242070db,0xc1bdceee,0xf57c0faf,0x4787c62a,0xa8304613,0xfd469501,
        0x698098d8,0x8b44f7af,0xffff5bb1,0x895cd7be,0x6b901122,0xfd987193,0xa679438e,0x49b40821,
        0xf61e2562,0xc040b340,0x265e5a51,0xe9b6c7aa,0xd62f105d,0x02441453,0xd8a1e681,0xe7d3fbc8,
        0x21e1cde6,0xc33707d6,0xf4d50d87,0x455a14ed,0xa9e3e905,0xfcefa3f8,0x676f02d9,0x8d2a4c8a,
        0xfffa3942,0x8771f681,0x6d9d6122,0xfde5380c,0xa4beea44,0x4bdecfa9,0xf6bb4b60,0xbebfbc70,
        0x289b7ec6,0xeaa127fa,0xd4ef3085,0x04881d05,0xd9d4d039,0xe6db99e5,0x1fa27cf8,0xc4ac5665,
        0xf4292244,0x432aff97,0xab9423a7,0xfc93a039,0x655b59c3,0x8f0ccc92,0xffeff47d,0x85845dd1,
        0x6fa87e4f,0xfe2ce6e0,0xa3014314,0x4e0811a1,0xf7537e82,0xbd3af235,0x2ad7d2bb,0xeb86d391
    };
    static uint Mirror(uint l) => (l << 24) | ((l & 0x0000ff00) << 8) | ((l & 0x00ff0000) >> 8) | (l >> 24);
    static uint F(uint x, uint y, uint z) => (x & y) | (~x & z);
    static uint G(uint x, uint y, uint z) => (x & z) | (~z & y);
    static uint H(uint x, uint y, uint z) => x ^ y ^ z;
    static uint I(uint x, uint y, uint z) => y ^ (x | ~z);

    static byte[] Digest(byte[] buf, int len)
    {
        unchecked
        {
            uint a = 0x67452301, b = 0xefcdab89, c = 0x98badcfe, d = 0x10325476;
            var block = new uint[16];
            var tmp = new byte[64];
            Array.Copy(buf, tmp, len);
            for (int i = 0; i < 16; i++)
                block[i] = BitConverter.ToUInt32(tmp, i * 4);
            for (int i = 0; i <= len / 4; i++) block[i] = Mirror(block[i]);
            block[len >> 2] |= 0x00000080u << (8 * (len % 4));
            block[14] = (uint)(len << 3);

            uint Tr(uint aa, uint bb, uint cc, uint dd, int k, int s, int i, Func<uint,uint,uint,uint> x)
            {
                aa += x(bb, cc, dd) + block[k] + T[i - 1];
                aa = (aa << s) | (aa >> (32 - s));
                aa += bb;
                return aa;
            }
            a=Tr(a,b,c,d,0,7,1,F); d=Tr(d,a,b,c,1,12,2,F); c=Tr(c,d,a,b,2,17,3,F); b=Tr(b,c,d,a,3,22,4,F);
            a=Tr(a,b,c,d,4,7,5,F); d=Tr(d,a,b,c,5,12,6,F); c=Tr(c,d,a,b,6,17,7,F); b=Tr(b,c,d,a,7,22,8,F);
            a=Tr(a,b,c,d,8,7,9,F); d=Tr(d,a,b,c,9,12,10,F); c=Tr(c,d,a,b,10,17,11,F); b=Tr(b,c,d,a,11,22,12,F);
            a=Tr(a,b,c,d,12,7,13,F); d=Tr(d,a,b,c,13,12,14,F); c=Tr(c,d,a,b,14,17,15,F); b=Tr(b,c,d,a,15,22,16,F);
            a=Tr(a,b,c,d,1,5,17,G); d=Tr(d,a,b,c,6,9,18,G); c=Tr(c,d,a,b,11,14,19,G); b=Tr(b,c,d,a,0,20,20,G);
            a=Tr(a,b,c,d,5,5,21,G); d=Tr(d,a,b,c,10,9,22,G); c=Tr(c,d,a,b,15,14,23,G); b=Tr(b,c,d,a,4,20,24,G);
            a=Tr(a,b,c,d,9,5,25,G); d=Tr(d,a,b,c,14,9,26,G); c=Tr(c,d,a,b,3,14,27,G); b=Tr(b,c,d,a,8,20,28,G);
            a=Tr(a,b,c,d,13,5,29,G); d=Tr(d,a,b,c,2,9,30,G); c=Tr(c,d,a,b,7,14,31,G); b=Tr(b,c,d,a,12,20,32,G);
            a=Tr(a,b,c,d,5,4,33,H); d=Tr(d,a,b,c,8,11,34,H); c=Tr(c,d,a,b,11,16,35,H); b=Tr(b,c,d,a,14,23,36,H);
            a=Tr(a,b,c,d,1,4,37,H); d=Tr(d,a,b,c,4,11,38,H); c=Tr(c,d,a,b,7,16,39,H); b=Tr(b,c,d,a,10,23,40,H);
            a=Tr(a,b,c,d,13,4,41,H); d=Tr(d,a,b,c,0,11,42,H); c=Tr(c,d,a,b,3,16,43,H); b=Tr(b,c,d,a,6,23,44,H);
            a=Tr(a,b,c,d,9,4,45,H); d=Tr(d,a,b,c,12,11,46,H); c=Tr(c,d,a,b,15,16,47,H); b=Tr(b,c,d,a,2,23,48,H);
            a=Tr(a,b,c,d,0,6,49,I); d=Tr(d,a,b,c,7,10,50,I); c=Tr(c,d,a,b,14,15,51,I); b=Tr(b,c,d,a,5,21,52,I);
            a=Tr(a,b,c,d,12,6,53,I); d=Tr(d,a,b,c,3,10,54,I); c=Tr(c,d,a,b,10,15,55,I); b=Tr(b,c,d,a,1,21,56,I);
            a=Tr(a,b,c,d,8,6,57,I); d=Tr(d,a,b,c,15,10,58,I); c=Tr(c,d,a,b,6,15,59,I); b=Tr(b,c,d,a,13,21,60,I);
            a=Tr(a,b,c,d,4,6,61,I); d=Tr(d,a,b,c,11,10,62,I); c=Tr(c,d,a,b,2,15,63,I); b=Tr(b,c,d,a,9,21,64,I);

            a += 0x67452301; b += 0xefcdab89; c += 0x98badcfe; d += 0x10325476;
            var outb = new byte[16];
            Array.Copy(BitConverter.GetBytes(Mirror(a)), 0, outb, 0, 4);
            Array.Copy(BitConverter.GetBytes(Mirror(b)), 0, outb, 4, 4);
            Array.Copy(BitConverter.GetBytes(Mirror(c)), 0, outb, 8, 4);
            Array.Copy(BitConverter.GetBytes(Mirror(d)), 0, outb, 12, 4);
            return outb;
        }
    }

    static int Encode(byte[] where, int offset, byte[] data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            where[offset + i * 2] = (byte)(96 + (data[i] & 0x0f));
            where[offset + 1 + i * 2] = (byte)(96 + ((data[i] >> 4) & 0x0f));
        }
        return data.Length * 2;
    }

    static void Decode(byte[] where, byte[] str, int stringBytes)
    {
        for (int i = 0; i < stringBytes; i += 2)
            where[i / 2] = (byte)((str[i] & 0x0f) | ((str[i + 1] & 0x0f) << 4));
    }

    static byte[] GetSalt(byte[] from)
    {
        var to = new byte[SaltLen];
        if (from != null)
        {
            if (from.Length > SaltLen * 2 && from[2 * SaltLen] == (byte)'!')
            {
                Decode(to, from, SaltLen * 2);
                return to;
            }
            var digest = CustomCryptRaw(from, Encoding.ASCII.GetBytes(ValidSalt));
            for (int i = 0; i < SaltLen; i++) to[i] = (byte)from.Length;
            for (int i = 0; i < digest.Length; i++)
                to[i % SaltLen] = (byte)(to[i % SaltLen] + digest[i]);
            return to;
        }
        RandomNumberGenerator.Fill(to);
        return to;
    }

    static void CrunchBuffer(byte[] buf, ref int used, byte[] addition, int addOff, int addLen)
    {
        while (addLen > 0)
        {
            if (used > 16)
            {
                var digest = Digest(buf, used);
                Array.Copy(digest, buf, 16);
                used = 16;
            }
            int crunched = Math.Min(MaxLen - used, addLen);
            Array.Copy(addition, addOff, buf, used, crunched);
            used += crunched;
            addOff += crunched;
            addLen -= crunched;
        }
    }

    // Returns raw 16-byte digest.
    static byte[] CustomCryptRaw(byte[] key, byte[] salt)
    {
        var thesalt = GetSalt(salt);
        var buffer = new byte[MaxLen];
        int used = 0;

        void AddBuffer(byte[] b, int len)
        {
            if (used + len > MaxLen) CrunchBuffer(buffer, ref used, b, 0, len);
            else { Array.Copy(b, 0, buffer, used, len); used += len; }
        }

        var keyZ = new byte[key.Length + 1];
        Array.Copy(key, keyZ, key.Length);
        AddBuffer(keyZ, keyZ.Length);
        var magicZ = Encoding.ASCII.GetBytes(Magic + "\0");
        AddBuffer(magicZ, magicZ.Length);
        AddBuffer(thesalt, thesalt.Length);

        var abuffer = (byte[])buffer.Clone();
        byte[] digest = null;
        int keyLen = key.Length;
        for (int i = 3000 + 11 * keyLen; i > 0; i--)
        {
            digest = Digest(abuffer, MaxLen);
            Array.Copy(digest, 0, abuffer, (i + keyLen) % (MaxLen - 16), 16);
        }
        AddBuffer(digest, 16);
        return Digest(buffer, MaxLen);
    }

    public static byte[] Crypt(byte[] key, byte[] saltArg)
    {
        byte[] p;
        if (saltArg != null && saltArg.Length >= 2) p = saltArg;
        else
        {
            const string choice = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ./";
            p = new byte[8];
            for (int i = 0; i < 8; i++)
                p[i] = (byte)choice[RandomNumberGenerator.GetInt32(choice.Length)];
        }
        var thesalt = GetSalt(p);
        // Recompute with the derived salt encoded as a valid salt string so
        // the raw digest matches; simpler: run raw with salt string form.
        var saltStr = new byte[SaltLen * 2 + 1];
        Encode(saltStr, 0, thesalt);
        saltStr[SaltLen * 2] = (byte)'!';
        var digest = CustomCryptRaw(key, saltStr);
        var ret = new byte[SaltLen * 2 + 1 + 32];
        int len = Encode(ret, 0, thesalt);
        ret[len++] = (byte)'!';
        Encode(ret, len, digest);
        return ret;
    }
}
