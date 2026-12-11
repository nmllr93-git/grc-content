namespace Grc.ContentSync.Loaders;

/// <summary>
/// Works out where an outline marker such as "(b)", "(2)", "(iv)" or "C." sits in a nested outline.
/// The tricky case is letters that are also roman numerals: "(i)" after "(h)" is a letter,
/// "(i)" after "(1)" is a roman numeral.
/// </summary>
public sealed class MarkerStack(params MarkerType[] levels)
{
    private readonly List<(int Level, string Marker)> _stack = [];

    public IReadOnlyList<string> Path => _stack.Select(s => s.Marker).ToList();

    public void Clear() => _stack.Clear();

    public MarkerStack Clone()
    {
        var copy = new MarkerStack(levels);
        copy._stack.AddRange(_stack);
        return copy;
    }

    /// <summary>
    /// True when the marker fits this outline without guessing: it continues an open level,
    /// or starts the next level down (or the first level, when nothing is open) at its first value.
    /// </summary>
    public bool Accepts(string marker)
    {
        var candidates = Enumerable.Range(0, levels.Length).Where(l => Fits(levels[l], marker)).ToList();
        if (candidates.Count == 0) return false;
        if (_stack.Any(s => candidates.Contains(s.Level) && Next(levels[s.Level], s.Marker) == marker)) return true;
        var deepest = _stack.Count == 0 ? -1 : _stack[^1].Level;
        return candidates.Any(l => l > deepest && IsFirst(levels[l], marker));
    }

    /// <summary>Places the marker and returns the full marker path to it.</summary>
    public IReadOnlyList<string> Push(string marker)
    {
        var candidates = Enumerable.Range(0, levels.Length).Where(l => Fits(levels[l], marker)).ToList();
        if (candidates.Count == 0) return Path;

        var deepest = _stack.Count == 0 ? -1 : _stack[^1].Level;
        int? chosen = null;

        // 1. Continues a level already open (deepest first), e.g. (b) after (a).
        foreach (var (level, current) in Enumerable.Reverse(_stack))
        {
            if (candidates.Contains(level) && Next(levels[level], current) == marker) { chosen = level; break; }
        }
        // 2. Opens the next level down, e.g. (1) after (a).
        if (chosen is null && candidates.Contains(deepest + 1) && IsFirst(levels[deepest + 1], marker)) chosen = deepest + 1;
        // 3. Opens any level when nothing is open yet, or a deeper level that starts here.
        chosen ??= candidates.FirstOrDefault(l => l > deepest && IsFirst(levels[l], marker), -1) is var c and >= 0 ? c : null;
        // 4. Out of sequence in the source: keep it at the shallowest level of its type.
        chosen ??= candidates[0];

        _stack.RemoveAll(s => s.Level >= chosen);
        _stack.Add((chosen.Value, marker));
        return Path;
    }

    internal static bool Fits(MarkerType type, string m) => type switch
    {
        // Letters run a..z, then aa..zz, then aaa..zzz.
        MarkerType.Lower => m.Length is >= 1 and <= 3 && m.All(char.IsAsciiLetterLower) && m.All(c => c == m[0]),
        MarkerType.Upper => m.Length is >= 1 and <= 3 && m.All(char.IsAsciiLetterUpper) && m.All(c => c == m[0]),
        MarkerType.Digit => m.Length <= 3 && m.All(char.IsAsciiDigit),
        MarkerType.Roman => Roman.TryParse(m, out _),
        _ => false,
    };

    internal static bool IsFirst(MarkerType type, string m) => type switch
    {
        MarkerType.Lower => m == "a",
        MarkerType.Upper => m == "A",
        MarkerType.Digit => m == "1",
        MarkerType.Roman => m == "i",
        _ => false,
    };

    /// <summary>The marker that would follow, e.g. z → aa, 9 → 10, iv → v.</summary>
    internal static string Next(MarkerType type, string m) => type switch
    {
        MarkerType.Lower or MarkerType.Upper when m[^1] is 'z' or 'Z' => new string((char)(m[0] - 25), m.Length + 1),
        MarkerType.Lower or MarkerType.Upper => new string((char)(m[0] + 1), m.Length),
        MarkerType.Digit => (int.Parse(m) + 1).ToString(),
        MarkerType.Roman => Roman.TryParse(m, out var n) ? Roman.Format(n + 1) : "",
        _ => "",
    };
}

public enum MarkerType { Lower, Upper, Digit, Roman }

internal static class Roman
{
    private static readonly (int Value, string Symbol)[] Table =
        [(1000, "m"), (900, "cm"), (500, "d"), (400, "cd"), (100, "c"), (90, "xc"), (50, "l"), (40, "xl"), (10, "x"), (9, "ix"), (5, "v"), (4, "iv"), (1, "i")];

    public static bool TryParse(string s, out int value)
    {
        value = 0;
        if (s.Length == 0 || s.Length > 8 || !s.All(c => "ivxlcdm".Contains(c))) return false;
        for (var i = 1; i < 40; i++)
            if (Format(i) == s) { value = i; return true; }
        return false;
    }

    public static string Format(int n)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var (v, sym) in Table)
            while (n >= v) { sb.Append(sym); n -= v; }
        return sb.ToString();
    }
}
