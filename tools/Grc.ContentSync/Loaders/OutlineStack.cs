namespace Grc.ContentSync.Loaders;

/// <summary>
/// Outline for appendices and official interpretations, where the order of marker kinds varies:
/// "A. → 1. → a. → i." in one appendix, "I. → a. → 1." in another, "1. → i. → A." in commentary.
/// Each new level takes the kind of the first marker that opens it, so no fixed order is assumed.
/// </summary>
public sealed class OutlineStack
{
    private static readonly MarkerType[] Kinds = [MarkerType.Digit, MarkerType.Lower, MarkerType.Roman, MarkerType.Upper];
    private readonly List<(MarkerType Type, string Marker)> _stack = [];

    public IReadOnlyList<string> Path => _stack.Select(s => s.Marker).ToList();

    public void Clear() => _stack.Clear();

    public OutlineStack Clone()
    {
        var copy = new OutlineStack();
        copy._stack.AddRange(_stack);
        return copy;
    }

    /// <summary>Places the marker and returns the full marker path to it.</summary>
    public IReadOnlyList<string> Push(string marker)
    {
        var candidates = Kinds.Where(k => MarkerStack.Fits(k, marker)).ToList();
        if (candidates.Count == 0) return Path;

        // 1. Continues an open level (deepest first): "b." after "a.", "i." after "h.".
        for (var i = _stack.Count - 1; i >= 0; i--)
        {
            var (type, current) = _stack[i];
            if (candidates.Contains(type) && MarkerStack.Next(type, current) == marker)
            {
                _stack.RemoveRange(i, _stack.Count - i);
                _stack.Add((type, marker));
                return Path;
            }
        }

        // 2. Opens a new level below the deepest one: "1." under "a.", "i." under "1.".
        //    "i" is a roman numeral here unless it continues a letter run (handled above).
        var first = candidates.Where(k => MarkerStack.IsFirst(k, marker)).ToList();
        if (first.Count > 0)
        {
            var type = first.Contains(MarkerType.Roman) ? MarkerType.Roman : first[0];
            _stack.Add((type, marker));
            return Path;
        }

        // 3. Out of sequence in the source: treat it as a sibling at the deepest level of its kind.
        for (var i = _stack.Count - 1; i >= 0; i--)
        {
            if (!candidates.Contains(_stack[i].Type)) continue;
            var type = _stack[i].Type;
            _stack.RemoveRange(i, _stack.Count - i);
            _stack.Add((type, marker));
            return Path;
        }
        _stack.Add((candidates[0], marker));
        return Path;
    }
}
