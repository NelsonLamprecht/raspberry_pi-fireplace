using System.Security.Cryptography;
using System.Text;

namespace VideoLoop.Imager;

/// <summary>
/// The "$6$" SHA-512 password hash that Linux keeps in /etc/shadow, so the login password can go on the SD
/// card without ever being written there in plain text. This follows Ulrich Drepper's specification
/// "Unix crypt using SHA-256 and SHA-512" (https://www.akkadia.org/drepper/SHA-crypt.txt); the step numbers
/// in the comments are the numbered steps of that document.
/// </summary>
public static class Sha512Crypt
{
    /// <summary>
    /// The specification's default number of rounds. Using the default means the hash has no "rounds=" part,
    /// which is what every Linux tool produces and accepts.
    /// </summary>
    private const int Rounds = 5000;

    /// <summary>The salt is at most 16 characters (step 2 of the spec truncates anything longer).</summary>
    private const int SaltLength = 16;

    /// <summary>SHA-512 produces 64 bytes.</summary>
    private const int DigestLength = 64;

    /// <summary>The 64 characters crypt uses for both the salt and the encoded hash ("./0-9A-Za-z").</summary>
    private const string Alphabet = "./0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>Hashes a password with a fresh random salt.</summary>
    public static string Hash(string password)
    {
        var salt = new char[SaltLength];
        for (var i = 0; i < salt.Length; i++)
        {
            salt[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        return Hash(password, new string(salt));
    }

    /// <summary>Hashes a password with a given salt. Public so the known test vectors can be checked.</summary>
    public static string Hash(string password, string salt)
    {
        if (salt.Length > SaltLength)
        {
            salt = salt[..SaltLength];
        }

        var p = Encoding.UTF8.GetBytes(password);
        var s = Encoding.UTF8.GetBytes(salt);

        // Steps 4-8: digest B = SHA512(password + salt + password).
        var b = SHA512.HashData([.. p, .. s, .. p]);

        // Steps 1-3 and 9-12: digest A starts with password + salt, then gets B repeated to the password's
        // length, then, for each bit of the password length (lowest bit first), either B (bit 1) or the
        // password (bit 0).
        using var a = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        a.AppendData(p);
        a.AppendData(s);
        AppendRepeated(a, b, p.Length);
        for (var length = p.Length; length > 0; length >>= 1)
        {
            if ((length & 1) != 0)
            {
                a.AppendData(b);
            }
            else
            {
                a.AppendData(p);
            }
        }

        var digestA = a.GetHashAndReset();

        // Steps 13-16: sequence P = SHA512(password repeated password-length times), cut to the password length.
        using var dp = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        for (var i = 0; i < p.Length; i++)
        {
            dp.AppendData(p);
        }

        var pSequence = Repeat(dp.GetHashAndReset(), p.Length);

        // Steps 17-20: sequence S = SHA512(salt repeated 16 + A[0] times), cut to the salt length.
        // The "16 +" makes sure the salt is mixed in at least 16 times even when A[0] happens to be 0.
        using var ds = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        for (var i = 0; i < 16 + digestA[0]; i++)
        {
            ds.AppendData(s);
        }

        var sSequence = Repeat(ds.GetHashAndReset(), s.Length);

        // Step 21: the slow part, 5000 rounds that each depend on the previous one, so guessing passwords
        // is expensive. The pattern of what goes in follows the round number: odd/even, divisible by 3,
        // divisible by 7.
        var c = digestA;
        using var round = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        for (var i = 0; i < Rounds; i++)
        {
            if ((i & 1) != 0)
            {
                round.AppendData(pSequence);
            }
            else
            {
                round.AppendData(c);
            }

            if (i % 3 != 0)
            {
                round.AppendData(sSequence);
            }

            if (i % 7 != 0)
            {
                round.AppendData(pSequence);
            }

            if ((i & 1) != 0)
            {
                round.AppendData(c);
            }
            else
            {
                round.AppendData(pSequence);
            }

            c = round.GetHashAndReset();
        }

        // Step 22: encode the 64 bytes as text. The bytes are taken three at a time in a fixed shuffled order
        // (the table below is copied from the specification) and each group of 24 bits becomes 4 characters.
        // 64 bytes is 21 groups of three plus one byte left over, which becomes 2 characters.
        var text = new StringBuilder("$6$").Append(salt).Append('$');
        int[,] order =
        {
            { 0, 21, 42 }, { 22, 43, 1 }, { 44, 2, 23 }, { 3, 24, 45 }, { 25, 46, 4 }, { 47, 5, 26 },
            { 6, 27, 48 }, { 28, 49, 7 }, { 50, 8, 29 }, { 9, 30, 51 }, { 31, 52, 10 }, { 53, 11, 32 },
            { 12, 33, 54 }, { 34, 55, 13 }, { 56, 14, 35 }, { 15, 36, 57 }, { 37, 58, 16 }, { 59, 17, 38 },
            { 18, 39, 60 }, { 40, 61, 19 }, { 62, 20, 41 },
        };
        for (var g = 0; g < order.GetLength(0); g++)
        {
            Encode(text, (c[order[g, 0]] << 16) | (c[order[g, 1]] << 8) | c[order[g, 2]], 4);
        }

        Encode(text, c[DigestLength - 1], 2);
        return text.ToString();
    }

    /// <summary>Appends <paramref name="digest"/> repeated until <paramref name="length"/> bytes have gone in.</summary>
    private static void AppendRepeated(IncrementalHash hash, byte[] digest, int length)
    {
        var whole = length / DigestLength;
        for (var i = 0; i < whole; i++)
        {
            hash.AppendData(digest);
        }

        hash.AppendData(digest, 0, length % DigestLength);
    }

    /// <summary>Returns <paramref name="digest"/> repeated (or cut) to exactly <paramref name="length"/> bytes.</summary>
    private static byte[] Repeat(byte[] digest, int length)
    {
        var result = new byte[length];
        for (var i = 0; i < length; i++)
        {
            result[i] = digest[i % DigestLength];
        }

        return result;
    }

    /// <summary>Writes the low 6 bits of <paramref name="value"/> as one character, <paramref name="count"/> times, shifting each time.</summary>
    private static void Encode(StringBuilder text, int value, int count)
    {
        for (var i = 0; i < count; i++)
        {
            // 0x3F keeps the lowest 6 bits: 6 bits is exactly one character of the 64-character alphabet.
            text.Append(Alphabet[value & 0x3F]);
            value >>= 6;
        }
    }
}
