using System.IO;
using System.Text;
using System.Text.Json;

namespace AdminToolbox.Services;

public sealed record LapsSecret(string Account, string Password, DateTime? PasswordSetUtc)
{
    public override string ToString() => $"LapsSecret {{ Account = {Account} }}";
}

/// <summary>
/// Pure parsing of Windows LAPS attribute formats. No I/O, no crypto.
/// msLAPS-EncryptedPassword = 16-byte header (timestamp high, timestamp low, blob size, flags; all
/// little-endian UInt32) followed by a DPAPI-NG blob. The decrypted blob and msLAPS-Password hold
/// JSON {"n": account, "t": hex FILETIME of last rotation, "p": password}.
/// </summary>
public static class LapsPayload
{
    private const int HeaderSize = 16;

    public static byte[] ExtractEncryptedBlob(byte[] attributeValue)
    {
        if (attributeValue.Length <= HeaderSize)
            throw new InvalidDataException("msLAPS-EncryptedPassword is shorter than its header.");

        var size = BitConverter.ToUInt32(attributeValue, 8);
        if (size == 0 || size > attributeValue.Length - HeaderSize)
            throw new InvalidDataException("msLAPS-EncryptedPassword has an invalid blob size.");

        return attributeValue.AsSpan(HeaderSize, (int)size).ToArray();
    }

    /// <summary>Parses the UTF-16LE, null-terminated JSON returned by NCryptUnprotectSecret.</summary>
    public static LapsSecret ParseDecrypted(byte[] utf16) =>
        ParseJson(Encoding.Unicode.GetString(utf16).TrimEnd('\0'));

    public static LapsSecret ParseJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var password = root.TryGetProperty("p", out var p) ? p.GetString() : null;
            if (string.IsNullOrEmpty(password))
                throw new InvalidDataException("LAPS payload contains no password.");

            var account = root.TryGetProperty("n", out var n) ? n.GetString() ?? "" : "";
            DateTime? set = null;
            if (root.TryGetProperty("t", out var t)
                && long.TryParse(t.GetString(), System.Globalization.NumberStyles.HexNumber, null, out var ft))
                set = DateTime.FromFileTimeUtc(ft);

            return new LapsSecret(account, password, set);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("LAPS payload is not valid JSON.", ex);
        }
    }

    /// <summary>Converts an AD Integer8 FILETIME string to UTC. Returns null for "never" or bad input.</summary>
    public static DateTime? FromAdFileTime(string? value)
    {
        if (!long.TryParse(value, out var ft) || ft <= 0 || ft > DateTime.MaxValue.ToFileTimeUtc())
            return null;
        return DateTime.FromFileTimeUtc(ft);
    }

    public static string ToAdFileTime(DateTime utc) => utc.ToFileTimeUtc().ToString();
}
