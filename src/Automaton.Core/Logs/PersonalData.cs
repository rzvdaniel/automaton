using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Automaton.Core.Logs;

/// <summary>Hides email addresses and the last part of public IP addresses in text written to logs.</summary>
public static partial class PersonalData
{
    public const string HiddenEmail = "[email]";

    public static string Mask(string text)
    {
        if (text.Contains('@') || text.Contains("%40", StringComparison.Ordinal))
            text = Email.Replace(text, HiddenEmail);
        if (text.Contains('.'))
            text = IPv4().Replace(text, match => IsPublic(match.Value) ? match.Groups[1].Value + ".x" : match.Value);
        if (text.Contains(':'))
            text = IPv6().Replace(text, match => MaskIPv6(match.Value));
        return text;
    }

    private static bool IsPublic(string text)
    {
        if (!IPAddress.TryParse(text, out var address)) return false;
        var b = address.GetAddressBytes();
        return !(b[0] is 0 or 10 or 127
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] is >= 64 and <= 127));
    }

    private static string MaskIPv6(string text)
    {
        if (text.EndsWith(':') && !text.EndsWith("::", StringComparison.Ordinal))
            return MaskIPv6(text[..^1]) + ":";
        if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != AddressFamily.InterNetworkV6
            || IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal)
            return text;
        var b = address.GetAddressBytes();
        return $"{b[0] << 8 | b[1]:x}:{b[2] << 8 | b[3]:x}:{b[4] << 8 | b[5]:x}::x";
    }

    // NonBacktracking: the time stays proportional to the length, also for text a visitor chose.
    private static readonly Regex Email = new(@"[\p{L}\p{N}._+-](?:\\u[0-9A-Fa-f]{4}|%[0-9A-Fa-f]{2}|[\p{L}\p{N}._+'-])*(?:@|%40)[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)*\.\p{L}{2,}",
        RegexOptions.NonBacktracking);

    [GeneratedRegex(@"(?:(?<![\p{L}\p{N}.])|(?<=%[0-9A-Fa-f]{2}))(\d{1,3}\.\d{1,3}\.\d{1,3})\.\d{1,3}(?!\d|\.\d)")]
    private static partial Regex IPv4();

    [GeneratedRegex(@"(?:(?<![\w:.])|(?<=[^0-9A-Fa-f:]:))[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?!\w|:[\w:]|\.\w)")]
    private static partial Regex IPv6();
}
