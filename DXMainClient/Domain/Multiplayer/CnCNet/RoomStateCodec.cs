#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DTAClient.Domain.Multiplayer.CnCNet;

/// <summary>
/// Shortens the fields of the game room state messages (game options, player options)
/// for the compact room state message, and turns them back into the original text.
/// </summary>
/// <remarks>
/// The IRC server charges a sender 2 seconds per line plus 1 second for every 120 bytes,
/// so shorter fields only pay off when a line gets below such a step. No table is shipped
/// with the client: numbers and hashes are written in a denser alphabet. Anything that
/// cannot be shortened safely is sent as it is. That includes player names: an earlier
/// form of the message replaced a name by a short tag that each client worked out from
/// the names of the users in the game room's channel, but a receiver whose user list
/// differed from the host's for a moment could fail to resolve it. Such tags are still
/// understood when received.
/// </remarks>
public static class RoomStateCodec
{
    /// <summary>
    /// Separates the parts (game options, player options, extra player options) of the
    /// compact room state message. It cannot appear in a nickname, and the server passes it on.
    /// </summary>
    public const char PART_SEPARATOR = '\u001f';

    public const char FIELD_SEPARATOR = ';';

    /// <summary>
    /// Starts a field that is not plain text: a number, a hash or an escaped text.
    /// </summary>
    private const char CODE_MARKER = '~';

    /// <summary>
    /// Follows <see cref="CODE_MARKER"/> for a SHA-1 hash.
    /// </summary>
    private const char HASH_MARKER = '=';

    /// <summary>
    /// Starts a player name tag. A nickname cannot start with this character.
    /// </summary>
    public const char NAME_TAG_MARKER = '@';

    private const string DIGITS = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    private const int SHA1_HEX_LENGTH = 40;
    private const int NAME_TAG_DIGITS = 2;

    /// <summary>
    /// Numbers below this are at most as long in decimal as in the coded form.
    /// </summary>
    private const int SMALLEST_CODED_NUMBER = 1000;

    /// <summary>
    /// Shortens every field of a message whose fields are separated by <see cref="FIELD_SEPARATOR"/>.
    /// </summary>
    public static string EncodeFields(string message)
    {
        string[] fields = message.Split(FIELD_SEPARATOR);

        for (int i = 0; i < fields.Length; i++)
            fields[i] = EncodeField(fields[i]);

        return string.Join(FIELD_SEPARATOR.ToString(), fields);
    }

    /// <summary>
    /// Turns a message made by <see cref="EncodeFields"/> back into the original.
    /// </summary>
    /// <exception cref="FormatException">A field is not valid.</exception>
    public static string DecodeFields(string message)
    {
        string[] fields = message.Split(FIELD_SEPARATOR);

        for (int i = 0; i < fields.Length; i++)
            fields[i] = DecodeField(fields[i]);

        return string.Join(FIELD_SEPARATOR.ToString(), fields);
    }

    /// <summary>
    /// Shortens one field. A field that would not get shorter is returned as it is.
    /// </summary>
    public static string EncodeField(string field)
    {
        if (IsCanonicalNumber(field, out int number) && number >= SMALLEST_CODED_NUMBER)
            return CODE_MARKER + ToDigits((uint)number);

        if (IsLowerCaseSHA1(field))
            return string.Concat(CODE_MARKER.ToString(), HASH_MARKER.ToString(), HexToDigits(field));

        // Plain text that looks like a coded field or a name tag is marked as text
        if (field.Length > 0 && (field[0] == CODE_MARKER || field[0] == NAME_TAG_MARKER))
            return string.Concat(CODE_MARKER.ToString(), CODE_MARKER.ToString(), field);

        return field;
    }

    /// <summary>
    /// Turns a field made by <see cref="EncodeField"/> back into the original.
    /// </summary>
    /// <exception cref="FormatException">The field is not valid.</exception>
    public static string DecodeField(string field)
    {
        if (field.Length == 0 || field[0] != CODE_MARKER)
            return field;

        if (field.Length == 1)
            throw new FormatException("Empty coded field");

        if (field[1] == CODE_MARKER)
            return field.Substring(2);

        if (field[1] == HASH_MARKER)
            return DigitsToHex(field.Substring(2));

        uint number = FromDigits(field.Substring(1));

        if (number > int.MaxValue)
            throw new FormatException("Coded number out of range");

        return number.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Gets the tag that stood for a player name in an earlier form of the compact room
    /// state message. Every client gets the same tag for the same name.
    /// </summary>
    public static string GetNameTag(string name)
    {
        // FNV-1a. string.GetHashCode differs between runs and cannot be used here.
        uint hash = 2166136261;

        foreach (byte b in Encoding.UTF8.GetBytes(name))
        {
            hash ^= b;
            hash *= 16777619;
        }

        uint folded = (hash ^ (hash >> 12) ^ (hash >> 24)) & 0xFFF;

        return NAME_TAG_MARKER + ToDigits(folded).PadLeft(NAME_TAG_DIGITS, DIGITS[0]);
    }

    /// <summary>
    /// Finds the name that a tag stands for among the given names.
    /// </summary>
    /// <returns>The name, or null if no name or more than one name has that tag.</returns>
    public static string? ResolveNameTag(string tag, IEnumerable<string> names)
    {
        string? match = null;

        foreach (string name in names)
        {
            if (GetNameTag(name) != tag)
                continue;

            if (match != null && match != name)
                return null;

            match = name;
        }

        return match;
    }

    private static bool IsCanonicalNumber(string field, out int number)
    {
        number = 0;

        // Only digits, so that decoding gives back exactly the same text
        if (field.Length == 0 || field.Length > 10 || (field.Length > 1 && field[0] == '0'))
            return false;

        foreach (char c in field)
        {
            if (c < '0' || c > '9')
                return false;
        }

        return int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static bool IsLowerCaseSHA1(string field)
    {
        if (field.Length != SHA1_HEX_LENGTH)
            return false;

        foreach (char c in field)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        }

        return true;
    }

    private static string ToDigits(uint number)
    {
        if (number == 0)
            return DIGITS[0].ToString();

        var sb = new StringBuilder();

        while (number > 0)
        {
            sb.Insert(0, DIGITS[(int)(number & 63)]);
            number >>= 6;
        }

        return sb.ToString();
    }

    private static uint FromDigits(string digits)
    {
        // Six digits hold 36 bits; a 32-bit number never needs more
        if (digits.Length == 0 || digits.Length > 6)
            throw new FormatException("Coded number has a wrong length");

        ulong number = 0;

        foreach (char c in digits)
        {
            int value = DIGITS.IndexOf(c);

            if (value < 0)
                throw new FormatException("Coded number has an unknown digit");

            number = (number << 6) | (uint)value;
        }

        if (number > uint.MaxValue)
            throw new FormatException("Coded number out of range");

        return (uint)number;
    }

    private static string HexToDigits(string hex)
    {
        // The same alphabet as DIGITS, six bits per character, no padding
        byte[] bytes = new byte[hex.Length / 2];

        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string DigitsToHex(string digits)
    {
        string base64 = digits.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');

        byte[] bytes = Convert.FromBase64String(base64);

        if (bytes.Length != SHA1_HEX_LENGTH / 2)
            throw new FormatException("Coded hash has a wrong length");

        var sb = new StringBuilder(SHA1_HEX_LENGTH);

        foreach (byte b in bytes)
            sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));

        return sb.ToString();
    }
}
