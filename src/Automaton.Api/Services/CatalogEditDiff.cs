using System.Text;

namespace Automaton.Api.Services;

/// <summary>A small line diff of the owner's edit against the installed catalog file: changed lines with two lines of context.</summary>
internal static class CatalogEditDiff
{
    private const int MaxLines = 2000;
    private const int Context = 2;

    public static string Lines(string before, string after)
    {
        var a = Split(before);
        var b = Split(after);
        if (a.Length > MaxLines || b.Length > MaxLines) return "The file is too long to show a diff.";
        return Format(Operations(a, b));
    }

    private static string[] Split(string text) => text.Length == 0 ? [] : text.Replace("\r\n", "\n").Split('\n');

    private static List<(char Mark, string Text)> Operations(string[] a, string[] b)
    {
        var table = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                table[i, j] = a[i] == b[j] ? table[i + 1, j + 1] + 1 : Math.Max(table[i + 1, j], table[i, j + 1]);
        var ops = new List<(char Mark, string Text)>();
        int x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y]) { ops.Add((' ', a[x])); x++; y++; }
            else if (y < b.Length && (x == a.Length || table[x, y + 1] >= table[x + 1, y])) { ops.Add(('+', b[y])); y++; }
            else { ops.Add(('-', a[x])); x++; }
        }
        return ops;
    }

    private static string Format(List<(char Mark, string Text)> ops)
    {
        var keep = new bool[ops.Count];
        for (var i = 0; i < ops.Count; i++)
            if (ops[i].Mark != ' ')
                for (var k = Math.Max(0, i - Context); k <= Math.Min(ops.Count - 1, i + Context); k++) keep[k] = true;
        var text = new StringBuilder();
        var gap = false;
        for (var i = 0; i < ops.Count; i++)
        {
            if (!keep[i]) { gap = text.Length > 0; continue; }
            if (gap) { text.Append("...\n"); gap = false; }
            text.Append(ops[i].Mark).Append(' ').Append(ops[i].Text).Append('\n');
        }
        return text.ToString().TrimEnd('\n');
    }
}
