using System.Globalization;

namespace RepoNLauncher.Services.VirtualBle;

/// <summary>Bluetooth UUIDs and bytes, as they're typed, shown and sent.</summary>
public static class BleBytes
{
    // The UUIDs Bluetooth writes with 4 or 8 digits are this one with those digits in front.
    private const string BaseSuffix = "-0000-1000-8000-00805f9b34fb";

    public static Guid Uuid(ushort shortUuid) => Guid.Parse($"0000{shortUuid:x4}{BaseSuffix}");

    public static bool TryParseUuid(string? text, out Guid uuid)
    {
        text = (text ?? "").Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (text.Length is 4 or 8 && text.All(char.IsAsciiHexDigit))
            text = text.PadLeft(8, '0') + BaseSuffix;
        return Guid.TryParse(text, out uuid);
    }

    /// <summary>180F for a UUID Bluetooth has a short form of, otherwise all of it.</summary>
    public static string ShortUuid(Guid uuid)
    {
        var text = uuid.ToString();
        return text.StartsWith("0000") && text.EndsWith(BaseSuffix) ? text[4..8].ToUpperInvariant() : text;
    }

    /// <summary>The UUID as it's sent: 2 bytes when it has a short form, otherwise 16, the last byte first.</summary>
    public static byte[] UuidBytes(Guid uuid)
    {
        var all = uuid.ToByteArray(bigEndian: true);
        var bytes = ShortUuid(uuid).Length == 4 ? all[2..4] : all;
        Array.Reverse(bytes);
        return bytes;
    }

    public static Guid UuidFromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 2) return Uuid((ushort)(bytes[0] | bytes[1] << 8));
        var all = bytes.ToArray();
        Array.Reverse(all);
        return new Guid(all, bigEndian: true);
    }

    public static string Hex(IEnumerable<byte> bytes) => string.Join(' ', bytes.Select(b => b.ToString("X2")));

    /// <summary>Reads A5 A5 03, A5A503 or 0xA5, 0xA5. Null when it isn't hex; no bytes when it's empty.</summary>
    public static byte[]? ParseHex(string? text) =>
        ParsePattern(text) is { } bytes && bytes.All(b => b != null) ? bytes.Select(b => b!.Value).ToArray() : null;

    /// <summary>As <see cref="ParseHex"/>, with ?? for any byte, which is null here.</summary>
    public static byte?[]? ParsePattern(string? text)
    {
        var digits = (text ?? "").Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        digits = new string(digits.Where(c => !char.IsWhiteSpace(c) && c is not (',' or '-' or ':')).ToArray());
        if (digits.Length % 2 != 0) return null;

        var bytes = new byte?[digits.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            var pair = digits.Substring(i * 2, 2);
            if (pair == "??") continue;
            if (!byte.TryParse(pair, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)) return null;
            bytes[i] = value;
        }
        return bytes;
    }
}
