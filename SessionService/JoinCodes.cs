using System.Security.Cryptography;

namespace Curitor.SessionService;

/// <summary>Short join codes from an alphabet without look-alike characters (no 0/O, 1/I/L).</summary>
public static class JoinCodes
{
    public const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public static string Generate(int length)
    {
        Span<char> chars = stackalloc char[length];
        for (int i = 0; i < length; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }

    /// <summary>Upper-cases and removes spaces and dashes so "abc-234" and "ABC234" match.</summary>
    public static string Normalize(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return string.Empty;
        var sb = new System.Text.StringBuilder(code.Length);
        foreach (char c in code) if (c != ' ' && c != '-') sb.Append(char.ToUpperInvariant(c));
        return sb.ToString();
    }
}
