using System.Globalization;

namespace ToDooo.Helpers;

internal static class StickyNumberedList
{
    internal static (int Start, int Length, string Replacement)? Enter(string text, int caret)
    {
        // Only continue at the end of a logical line, not in the middle of an item.
        if (caret <= 0 || caret > text.Length ||
            (caret < text.Length && text[caret] is not ('\r' or '\n')))
        {
            return null;
        }

        var start = caret;
        while (start > 0 && text[start - 1] is not ('\r' or '\n')) start--;
        var line = text.AsSpan(start, caret - start);
        var indent = 0;
        while (indent < line.Length && line[indent] is ' ' or '\t') indent++;
        var dot = indent;
        while (dot < line.Length && char.IsAsciiDigit(line[dot])) dot++;
        if (dot == indent || dot == line.Length || line[dot] != '.') return null;

        var body = dot + 1;
        while (body < line.Length && line[body] is ' ' or '\t') body++;
        if (body == line.Length) return (start, line.Length, string.Empty);

        var digits = line[indent..dot];
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number == int.MaxValue)
        {
            return null;
        }

        var next = (number + 1).ToString(CultureInfo.InvariantCulture).PadLeft(digits.Length, '0');
        return (caret, 0, string.Concat("\r", line[..indent], next, line[dot..body]));
    }
}
