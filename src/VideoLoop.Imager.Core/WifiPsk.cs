using System.Security.Cryptography;
using System.Text;

namespace VideoLoop.Imager;

/// <summary>
/// Turns a Wi-Fi passphrase into the 256-bit WPA2 pre-shared key, so the card holds the key the radio
/// actually uses instead of the password you type. (Anyone with the card can still join that one network
/// with it, but the original password, which you may reuse elsewhere, is not on the card.)
/// </summary>
public static class WifiPsk
{
    /// <summary>
    /// IEEE 802.11i fixes these: PBKDF2 with HMAC-SHA1, the network name as the salt, 4096 iterations,
    /// and a 32-byte (256-bit) result. It is the same calculation as Linux's wpa_passphrase tool.
    /// </summary>
    private const int Iterations = 4096;

    private const int KeyBytes = 32;

    /// <summary>WPA2 passphrases must be 8 to 63 printable ASCII characters.</summary>
    public const int MinPassphrase = 8;

    public const int MaxPassphrase = 63;

    /// <summary>Returns the key as 64 lowercase hex digits.</summary>
    public static string Derive(string ssid, string passphrase)
    {
        if (passphrase.Length < MinPassphrase || passphrase.Length > MaxPassphrase)
        {
            throw new ArgumentException($"A WPA2 password is {MinPassphrase} to {MaxPassphrase} characters long.");
        }

        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            Encoding.UTF8.GetBytes(ssid),
            Iterations,
            HashAlgorithmName.SHA1,
            KeyBytes);
        return Convert.ToHexStringLower(key);
    }
}
