using System.Text;

namespace Automaton.Core.Logs;

/// <summary>Makes text safe for line-based log files: only a real entry starts at the beginning of a line.</summary>
public static class LogText
{
    public static string SingleEntry(string text)
    {
        if (!NeedsChange(text)) return text;
        var result = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            if (IsLineBreak(c))
                result.Append('\n').Append("    ");
            else if (char.IsControl(c) && c != '\t')
                result.Append("\\u").Append(((int)c).ToString("X4"));
            else
                result.Append(c);
        }
        return result.ToString();
    }

    private static bool IsLineBreak(char c) => c is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029';

    private static bool NeedsChange(string text)
    {
        foreach (var c in text)
            if (IsLineBreak(c) || (char.IsControl(c) && c != '\t')) return true;
        return false;
    }
}
