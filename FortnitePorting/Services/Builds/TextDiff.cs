using System.Text;

namespace FortnitePorting.Services;

/// <summary>One hunk of a unified diff.</summary>
public sealed class DiffHunk
{
    /// <summary>1-based first line of the hunk in the old file.</summary>
    public int OldStart { get; set; }

    public int OldLines { get; set; }

    /// <summary>1-based first line of the hunk in the new file.</summary>
    public int NewStart { get; set; }

    public int NewLines { get; set; }

    /// <summary>The hunk's lines, each prefixed with <c>' '</c>, <c>'-'</c> or <c>'+'</c>.</summary>
    public List<string> Lines { get; set; } = [];

    /// <summary>The <c>@@ -a,b +c,d @@</c> header for this hunk.</summary>
    public string Header => $"@@ -{OldStart},{OldLines} +{NewStart},{NewLines} @@";
}

/// <summary>Result of diffing two texts line by line.</summary>
public sealed class LineDiffResult
{
    public int OldLineCount { get; set; }
    public int NewLineCount { get; set; }
    public int AddedLines { get; set; }
    public int RemovedLines { get; set; }

    /// <summary>True when the two texts are identical line for line.</summary>
    public bool Identical => AddedLines == 0 && RemovedLines == 0;

    /// <summary>True when the hunk list was cut short because the file changed too much.</summary>
    public bool Truncated { get; set; }

    public List<DiffHunk> Hunks { get; set; } = [];

    /// <summary>The whole diff rendered as unified-diff text.</summary>
    public string ToUnifiedDiff(string oldLabel, string newLabel)
    {
        var sb = new StringBuilder();
        sb.Append("--- ").AppendLine(oldLabel);
        sb.Append("+++ ").AppendLine(newLabel);
        foreach (var hunk in Hunks)
        {
            foreach (var line in hunk.Lines)
            {
                sb.AppendLine(line);
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// Line-level diffing used by the changelist endpoints.
/// <para>
/// Myers' linear-space algorithm, the one <c>git diff</c> uses: its cost follows the number of changed
/// lines rather than the product of the two file lengths, so an asset export of 140,000 lines with a few
/// thousand changes is aligned in a fraction of a second. Like git, it settles for a good split instead of
/// the best one when a region differs a lot, which may list a few more lines than strictly necessary but
/// never a wrong one. The total work is capped as well; a region reached after that is reported as replaced
/// wholesale, and the result is marked truncated.
/// </para>
/// </summary>
public static class TextDiff
{
    /// <summary>Comparison steps one diff may take (a few seconds) before the rest is reported wholesale.</summary>
    private const long MaxSteps = 2_000_000_000;

    /// <summary>Edits searched from each end of a region before its best split so far is taken.</summary>
    private const int MaxEditsPerSplit = 2048;

    public static LineDiffResult Compute(string oldText, string newText, int contextLines = 3, int maxHunks = 20_000)
    {
        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(newText);
        return Compute(oldLines, newLines, contextLines, maxHunks);
    }

    public static LineDiffResult Compute(string[] oldLines, string[] newLines, int contextLines = 3, int maxHunks = 20_000)
    {
        var result = new LineDiffResult
        {
            OldLineCount = oldLines.Length,
            NewLineCount = newLines.Length
        };

        // Trim the identical head and tail: an asset export usually differs in a handful of places.
        var prefix = 0;
        var maxPrefix = Math.Min(oldLines.Length, newLines.Length);
        while (prefix < maxPrefix && oldLines[prefix] == newLines[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        var maxSuffix = Math.Min(oldLines.Length, newLines.Length) - prefix;
        while (suffix < maxSuffix &&
               oldLines[oldLines.Length - 1 - suffix] == newLines[newLines.Length - 1 - suffix])
        {
            suffix++;
        }

        var oldMid = oldLines[prefix..(oldLines.Length - suffix)];
        var newMid = newLines[prefix..(newLines.Length - suffix)];

        if (oldMid.Length == 0 && newMid.Length == 0)
        {
            return result; // identical
        }

        var script = BuildScript(oldMid, newMid, out var gaveUp);
        result.Truncated = gaveUp;

        result.AddedLines = script.Count(x => x.Op == '+');
        result.RemovedLines = script.Count(x => x.Op == '-');

        if (result.AddedLines == 0 && result.RemovedLines == 0)
        {
            return result;
        }

        // Re-attach the trimmed head/tail as context so hunk line numbers are absolute.
        var full = new List<(char Op, string Line)>(script.Count + prefix + suffix);
        for (var i = 0; i < prefix; i++)
        {
            full.Add((' ', oldLines[i]));
        }

        full.AddRange(script);
        for (var i = suffix; i > 0; i--)
        {
            full.Add((' ', oldLines[^i]));
        }

        result.Hunks = BuildHunks(full, contextLines, maxHunks, out var truncatedHunks);
        result.Truncated |= truncatedHunks;
        return result;
    }

    /// <summary>Splits text into lines, tolerating CRLF, LF and CR endings.</summary>
    public static string[] SplitLines(string text)
        => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    /// <summary>Aligns the two texts and returns the ' '/'-'/'+' edit script, removals before additions.</summary>
    private static List<(char Op, string Line)> BuildScript(string[] a, string[] b, out bool gaveUp)
    {
        // Lines are compared many times over, so equal lines get equal numbers first.
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var aligner = new Aligner(Number(a, ids), Number(b, ids));
        aligner.Align(0, a.Length, 0, b.Length);
        gaveUp = aligner.GaveUp;

        var script = new List<(char, string)>(Math.Max(a.Length, b.Length));
        int x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && aligner.Removed[x])
            {
                script.Add(('-', a[x++]));
            }
            else if (y < b.Length && aligner.Added[y])
            {
                script.Add(('+', b[y++]));
            }
            else
            {
                script.Add((' ', a[x++]));
                y++;
            }
        }

        return script;
    }

    private static int[] Number(string[] lines, Dictionary<string, int> ids)
    {
        var numbers = new int[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            if (!ids.TryGetValue(lines[i], out var id))
            {
                ids[lines[i]] = id = ids.Count;
            }

            numbers[i] = id;
        }

        return numbers;
    }

    /// <summary>Myers' divide-and-conquer diff: find the middle of a shortest edit path, split there, repeat.</summary>
    private sealed class Aligner(int[] a, int[] b)
    {
        public readonly bool[] Removed = new bool[a.Length];
        public readonly bool[] Added = new bool[b.Length];
        public bool GaveUp;

        // Furthest x reached on each diagonal, searching from the start and from the end.
        private readonly int[] _forward = new int[a.Length + b.Length + 3];
        private readonly int[] _backward = new int[a.Length + b.Length + 3];
        private long _steps;

        public void Align(int aFrom, int aTo, int bFrom, int bTo)
        {
            while (true)
            {
                while (aFrom < aTo && bFrom < bTo && a[aFrom] == b[bFrom])
                {
                    aFrom++;
                    bFrom++;
                }

                while (aFrom < aTo && bFrom < bTo && a[aTo - 1] == b[bTo - 1])
                {
                    aTo--;
                    bTo--;
                }

                if (aFrom == aTo || bFrom == bTo)
                {
                    break;
                }

                if (!TrySplit(aFrom, aTo, bFrom, bTo, out var x, out var y))
                {
                    GaveUp = true;
                    break;
                }

                // Recurse into the smaller half and loop on the other, so the stack stays shallow.
                if (x - aFrom + (y - bFrom) < aTo - x + (bTo - y))
                {
                    Align(aFrom, x, bFrom, y);
                    aFrom = x;
                    bFrom = y;
                }
                else
                {
                    Align(x, aTo, y, bTo);
                    aTo = x;
                    bTo = y;
                }
            }

            Array.Fill(Removed, true, aFrom, aTo - aFrom);
            Array.Fill(Added, true, bFrom, bTo - bFrom);
        }

        /// <summary>
        /// Finds a point on a shortest (or, past <see cref="MaxEditsPerSplit"/>, a short) edit path inside the region. Both ends of the region
        /// differ and neither side is empty (the caller trimmed it). False once the work limit is reached.
        /// </summary>
        private bool TrySplit(int aFrom, int aTo, int bFrom, int bTo, out int splitX, out int splitY)
        {
            // Diagonals are numbered x - y; the arrays are shifted so the lowest one lands on index 1.
            var shift = b.Length + 1;
            int lowest = aFrom - bTo, highest = aTo - bFrom;
            int forwardStart = aFrom - bFrom, backwardStart = aTo - bTo;
            var odd = ((forwardStart - backwardStart) & 1) != 0;
            int forwardLow = forwardStart, forwardHigh = forwardStart;
            int backwardLow = backwardStart, backwardHigh = backwardStart;
            _forward[shift + forwardStart] = aFrom;
            _backward[shift + backwardStart] = aTo;

            for (var edits = 1; ; edits++)
            {
                // One more edit from the start. The sentinels keep a diagonal outside the searched band
                // from ever being the better neighbour.
                if (forwardLow > lowest) _forward[shift + --forwardLow - 1] = -1;
                else forwardLow++;
                if (forwardHigh < highest) _forward[shift + ++forwardHigh + 1] = -1;
                else forwardHigh--;

                for (var k = forwardHigh; k >= forwardLow; k -= 2)
                {
                    var below = _forward[shift + k - 1];
                    var above = _forward[shift + k + 1];
                    var x = below >= above ? below + 1 : above;
                    var y = x - k;
                    while (x < aTo && y < bTo && a[x] == b[y])
                    {
                        x++;
                        y++;
                        _steps++;
                    }

                    _forward[shift + k] = x;
                    if (odd && k >= backwardLow && k <= backwardHigh && _backward[shift + k] <= x)
                    {
                        (splitX, splitY) = (x, y);
                        return true;
                    }
                }

                // One more edit from the end.
                if (backwardLow > lowest) _backward[shift + --backwardLow - 1] = int.MaxValue;
                else backwardLow++;
                if (backwardHigh < highest) _backward[shift + ++backwardHigh + 1] = int.MaxValue;
                else backwardHigh--;

                for (var k = backwardHigh; k >= backwardLow; k -= 2)
                {
                    var below = _backward[shift + k - 1];
                    var above = _backward[shift + k + 1];
                    var x = below < above ? below : above - 1;
                    var y = x - k;
                    while (x > aFrom && y > bFrom && a[x - 1] == b[y - 1])
                    {
                        x--;
                        y--;
                        _steps++;
                    }

                    _backward[shift + k] = x;
                    if (!odd && k >= forwardLow && k <= forwardHigh && x <= _forward[shift + k])
                    {
                        (splitX, splitY) = (x, y);
                        return true;
                    }
                }

                if (edits >= MaxEditsPerSplit)
                {
                    (splitX, splitY) = FurthestPoint(aFrom, aTo, bFrom, bTo, shift, forwardLow, forwardHigh, backwardLow, backwardHigh);
                    return true;
                }

                _steps += forwardHigh - forwardLow + (backwardHigh - backwardLow) + 2;
                if (_steps > MaxSteps)
                {
                    splitX = splitY = 0;
                    return false;
                }
            }
        }

        /// <summary>The point that got furthest through the region, from whichever end did better.</summary>
        private (int X, int Y) FurthestPoint(int aFrom, int aTo, int bFrom, int bTo, int shift,
            int forwardLow, int forwardHigh, int backwardLow, int backwardHigh)
        {
            (int X, int Y) forward = (aFrom, bFrom), backward = (aTo, bTo);
            for (var k = forwardLow; k <= forwardHigh; k += 2)
            {
                // A path may have run past the edge of the region; the nearest point inside it still counts.
                var x = Math.Min(_forward[shift + k], aTo);
                var y = x - k;
                if (y > bTo) (x, y) = (bTo + k, bTo);
                if (x >= aFrom && y >= bFrom && x + y > forward.X + forward.Y) forward = (x, y);
            }

            for (var k = backwardLow; k <= backwardHigh; k += 2)
            {
                var x = Math.Max(_backward[shift + k], aFrom);
                var y = x - k;
                if (y < bFrom) (x, y) = (bFrom + k, bFrom);
                if (x <= aTo && y <= bTo && x + y < backward.X + backward.Y) backward = (x, y);
            }

            return forward.X - aFrom + (forward.Y - bFrom) >= aTo - backward.X + (bTo - backward.Y) ? forward : backward;
        }
    }

    /// <summary>Groups an edit script into unified-diff hunks with the requested context.</summary>
    private static List<DiffHunk> BuildHunks(List<(char Op, string Line)> script, int contextLines,
        int maxHunks, out bool truncated)
    {
        truncated = false;
        var hunks = new List<DiffHunk>();

        // Line number of each script entry in the old and the new file (1-based).
        var oldNo = new int[script.Count];
        var newNo = new int[script.Count];
        var oldCursor = 0;
        var newCursor = 0;
        for (var i = 0; i < script.Count; i++)
        {
            var op = script[i].Op;
            oldNo[i] = op == '+' ? oldCursor : ++oldCursor;
            newNo[i] = op == '-' ? newCursor : ++newCursor;
        }

        var index = 0;
        while (index < script.Count)
        {
            if (script[index].Op == ' ')
            {
                index++;
                continue;
            }

            if (hunks.Count >= maxHunks)
            {
                truncated = true;
                break;
            }

            var start = Math.Max(0, index - contextLines);
            var end = index;

            // Extend while the next change is close enough to share this hunk's context.
            while (end < script.Count)
            {
                var nextChange = -1;
                for (var probe = end + 1; probe < script.Count && probe <= end + (contextLines * 2) + 1; probe++)
                {
                    if (script[probe].Op != ' ')
                    {
                        nextChange = probe;
                        break;
                    }
                }

                if (nextChange < 0)
                {
                    break;
                }

                end = nextChange;
            }

            var stop = Math.Min(script.Count - 1, end + contextLines);

            var hunk = new DiffHunk
            {
                OldStart = FirstLineNumber(script, oldNo, start, stop, '+'),
                NewStart = FirstLineNumber(script, newNo, start, stop, '-')
            };

            for (var i = start; i <= stop; i++)
            {
                var (op, line) = script[i];
                hunk.Lines.Add(op + line);
                if (op != '+')
                {
                    hunk.OldLines++;
                }

                if (op != '-')
                {
                    hunk.NewLines++;
                }
            }

            hunks.Add(hunk);
            index = stop + 1;
        }

        return hunks;
    }

    /// <summary>First line number in the range that exists on the requested side (skipping <paramref name="skipOp"/>).</summary>
    private static int FirstLineNumber(List<(char Op, string Line)> script, int[] numbers, int start, int stop, char skipOp)
    {
        for (var i = start; i <= stop; i++)
        {
            if (script[i].Op != skipOp)
            {
                return numbers[i];
            }
        }

        // The whole hunk is made of lines that do not exist on this side; point just past the last one.
        return start > 0 ? numbers[start - 1] + 1 : 1;
    }
}
