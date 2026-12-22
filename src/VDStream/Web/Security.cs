using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace VDStream.Web;

public sealed class AccessControl
{
    // Unambiguous alphabet (no 0/O, 1/I/L) for codes that are read aloud or typed by hand.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public string Token { get; }
    public string DisplayCode { get; }

    public AccessControl()
    {
        var chars = new char[8];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        Token = new string(chars);
        DisplayCode = Token[..4] + "-" + Token[4..];
    }

    public static string Normalize(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToUpperInvariant(ch));
        }
        return sb.ToString();
    }

    public bool Validate(string? input)
    {
        var normalized = Normalize(input);
        if (normalized.Length != Token.Length) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(normalized), Encoding.ASCII.GetBytes(Token));
    }
}

public static class NetUtil
{
    public static bool IsLoopback(IPAddress? address)
    {
        if (address == null) return false;
        if (IPAddress.IsLoopback(address)) return true;
        return address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4());
    }

    public static string NormalizeRemote(IPAddress? address)
    {
        if (address == null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.ToString();
    }
}
