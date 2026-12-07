namespace VideoLoop.Imager;

/// <summary>
/// Compares Debian package versions exactly the way dpkg does ("epoch:upstream-revision"), so that when
/// Debian and Raspberry Pi both offer a package we pick the same one apt would: the higher version.
/// The rules are in Debian Policy section 5.6.12.
/// </summary>
public static class DebVersion
{
    public static int Compare(string a, string b)
    {
        var (epochA, upstreamA, revisionA) = Split(a);
        var (epochB, upstreamB, revisionB) = Split(b);
        if (epochA != epochB)
        {
            return epochA.CompareTo(epochB);
        }

        var upstream = ComparePart(upstreamA, upstreamB);
        if (upstream != 0)
        {
            return upstream;
        }

        return ComparePart(revisionA, revisionB);
    }

    /// <summary>
    /// Checks one versioned dependency such as "libc6 (>= 2.38)". The operators are dpkg's:
    /// &lt;&lt; strictly less, &lt;= less or equal, = equal, &gt;= greater or equal, &gt;&gt; strictly greater.
    /// </summary>
    public static bool Satisfies(string version, string op, string wanted)
    {
        var c = Compare(version, wanted);
        return op switch
        {
            "<<" => c < 0,
            "<=" or "<" => c <= 0,
            "=" => c == 0,
            ">=" or ">" => c >= 0,
            ">>" => c > 0,
            _ => throw new FormatException($"Unknown version operator '{op}'"),
        };
    }

    private static (long Epoch, string Upstream, string Revision) Split(string version)
    {
        long epoch = 0;
        var colon = version.IndexOf(':');
        if (colon > 0)
        {
            epoch = long.Parse(version[..colon]);
            version = version[(colon + 1)..];
        }

        // The revision is whatever follows the LAST hyphen; the upstream version may itself contain hyphens.
        var dash = version.LastIndexOf('-');
        return dash >= 0 ? (epoch, version[..dash], version[(dash + 1)..]) : (epoch, version, "");
    }

    /// <summary>
    /// dpkg's comparison: alternate between a run of non-digits (compared character by character with the
    /// special order below) and a run of digits (compared as numbers), until one side differs.
    /// </summary>
    private static int ComparePart(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length || j < b.Length)
        {
            // Non-digit run.
            while ((i < a.Length && !char.IsAsciiDigit(a[i])) || (j < b.Length && !char.IsAsciiDigit(b[j])))
            {
                var ca = i < a.Length && !char.IsAsciiDigit(a[i]) ? Order(a[i]) : 0;
                var cb = j < b.Length && !char.IsAsciiDigit(b[j]) ? Order(b[j]) : 0;
                if (ca != cb)
                {
                    return ca.CompareTo(cb);
                }

                if (i < a.Length && !char.IsAsciiDigit(a[i]))
                {
                    i++;
                }

                if (j < b.Length && !char.IsAsciiDigit(b[j]))
                {
                    j++;
                }
            }

            // Digit run: skip leading zeros, then the longer number is bigger, then compare digit by digit.
            while (i < a.Length && a[i] == '0')
            {
                i++;
            }

            while (j < b.Length && b[j] == '0')
            {
                j++;
            }

            int startA = i, startB = j;
            while (i < a.Length && char.IsAsciiDigit(a[i]))
            {
                i++;
            }

            while (j < b.Length && char.IsAsciiDigit(b[j]))
            {
                j++;
            }

            var lengthA = i - startA;
            var lengthB = j - startB;
            if (lengthA != lengthB)
            {
                return lengthA.CompareTo(lengthB);
            }

            var digits = string.CompareOrdinal(a, startA, b, startB, lengthA);
            if (digits != 0)
            {
                return Math.Sign(digits);
            }
        }

        return 0;
    }

    /// <summary>
    /// dpkg's character order: "~" sorts before everything, even the end of the string (so 1.0~rc1 is older
    /// than 1.0); then the end of the string (0); then letters; then all other characters. The +256 lifts
    /// non-letters above every letter, as dpkg does.
    /// </summary>
    private static int Order(char c)
    {
        if (c == '~')
        {
            return -1;
        }

        if (char.IsAsciiLetter(c))
        {
            return c;
        }

        return c + 256;
    }
}
