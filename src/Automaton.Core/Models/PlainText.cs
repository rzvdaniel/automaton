using System.Globalization;
using System.Text;

namespace Automaton.Core.Models;

/// <summary>Text one person wrote and another reads: no line breaks, terminal codes or characters that hide or reorder it.</summary>
public static class PlainText
{
    public static string Clean(string? value, int maximumLength = int.MaxValue)
    {
        var result = new StringBuilder();
        foreach (var rune in (value ?? string.Empty).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            if (result.Length + rune.Utf16SequenceLength > maximumLength) return result.Append('…').ToString();
            result.Append(rune);
        }
        return result.ToString();
    }
}
