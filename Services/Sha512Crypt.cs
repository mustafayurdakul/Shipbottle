using System.Security.Cryptography;
using System.Text;

namespace Shipbottle.Services;

// SHA-512 crypt ("$6$"), the password hash format Ubuntu stores in /etc/shadow.
// Follows Ulrich Drepper's specification with the default 5000 rounds.
public static class Sha512Crypt
{
    private const string Itoa64 = "./0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    private const int Rounds = 5000;

    public static string Hash(string password) =>
        Hash(password, RandomNumberGenerator.GetString(Itoa64, 16));

    public static string Hash(string password, string salt)
    {
        byte[] p = Encoding.UTF8.GetBytes(password);
        byte[] s = Encoding.UTF8.GetBytes(salt.Length > 16 ? salt[..16] : salt);

        byte[] b = SHA512.HashData(p.Concat(s).Concat(p).ToArray());

        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        h.AppendData(p);
        h.AppendData(s);
        for (int i = p.Length; i > 0; i -= 64) h.AppendData(b, 0, Math.Min(i, 64));
        for (int i = p.Length; i > 0; i >>= 1) h.AppendData((i & 1) != 0 ? b : p);
        byte[] c = h.GetHashAndReset();

        for (int i = 0; i < p.Length; i++) h.AppendData(p);
        byte[] pSeq = Repeat(h.GetHashAndReset(), p.Length);

        for (int i = 0; i < 16 + c[0]; i++) h.AppendData(s);
        byte[] sSeq = Repeat(h.GetHashAndReset(), s.Length);

        for (int r = 0; r < Rounds; r++)
        {
            h.AppendData((r & 1) != 0 ? pSeq : c);
            if (r % 3 != 0) h.AppendData(sSeq);
            if (r % 7 != 0) h.AppendData(pSeq);
            h.AppendData((r & 1) != 0 ? c : pSeq);
            c = h.GetHashAndReset();
        }

        var sb = new StringBuilder("$6$").Append(Encoding.UTF8.GetString(s)).Append('$');
        for (int n = 0; n < 21; n++)
        {
            // Byte order of the encoding is fixed by the specification: (n, n+21, n+42) rotated by n % 3.
            int[] idx = [n, n + 21, n + 42];
            int rot = n % 3;
            Encode(sb, c[idx[rot]], c[idx[(rot + 1) % 3]], c[idx[(rot + 2) % 3]], 4);
        }
        Encode(sb, 0, 0, c[63], 2);
        return sb.ToString();
    }

    private static byte[] Repeat(byte[] digest, int length)
    {
        var result = new byte[length];
        for (int i = 0; i < length; i++) result[i] = digest[i % digest.Length];
        return result;
    }

    private static void Encode(StringBuilder sb, byte b2, byte b1, byte b0, int chars)
    {
        int w = (b2 << 16) | (b1 << 8) | b0;
        for (int i = 0; i < chars; i++, w >>= 6) sb.Append(Itoa64[w & 0x3f]);
    }
}
