#nullable enable

using System.Text.RegularExpressions;

namespace ShadowDusk.GLSL;

/// <summary>
/// Rewrites SPIRV-Cross's for-loop headers into the one form GLSL ES 1.00 Appendix A accepts:
/// only the loop index update in the increment clause. WebGL1 and SkSL both enforce it, so the
/// MonoGame-GL rewriter (Rule 20, issue #547) and the SkSL converter (issue #545) share this.
/// SPIRV-Cross emits two other shapes for constant-bound loops:
/// <list type="bullet">
///   <item><b>Loop-carried copies in the header:</b> <c>for (int i = A; cond; a = b, i++, c = d)</c>.
///   The copies move to the end of the body and in front of every <c>continue</c> that belongs to
///   this loop, in their original order, leaving <c>i++</c> alone in the header. Exact: a
///   <c>continue</c> runs the increment clause, so it runs the copies first either way, and a
///   <c>break</c> skips both.</item>
///   <item><b>An empty increment clause</b> with the body ending <c>i++; continue;</c>: the
///   update moves into the header (the GL rewriter's Rule 12 shape). Exact only when no other
///   <c>continue</c> belongs to the loop, since that one did not advance the index, and when the
///   update reads nothing the body declares, since that is out of scope in the header.</item>
/// </list>
/// </summary>
internal static class ForLoopHeaders
{
    /// <summary>
    /// A for-loop header that cannot be rewritten, and why. <paramref name="BrokenLimit"/> is set
    /// when the loop itself breaks Appendix A, so no header would be accepted.
    /// </summary>
    internal sealed record Refusal(string Header, string Reason, string? BrokenLimit = null);

    private static readonly Regex ForKeyword = new(@"\bfor\b", RegexOptions.Compiled);

    private static readonly Regex DeclaredIndex = new(
        @"^\s*(?:int|uint|float)\s+(?<name>\w+)\s*=(?!=)", RegexOptions.Compiled);

    private static readonly Regex WrittenVariable = new(@"\w+", RegexOptions.Compiled);

    // `highp float a = 1.0, b[2]`, as a statement or a for-init. The names are the declarators' first words.
    private static readonly Regex Declaration = new(
        @"(?:^|[;{}(:]|\b(?:else|do)\b)\s*(?!(?:return|else|do)\b)(?:\w+\s+)*\w+(?:\s*\[[^\]]*\])*\s+(?<declarators>[A-Za-z_]\w*[^;{}]*)",
        RegexOptions.Compiled);

    // Any name except a called constructor or builtin (`int(4.0)`).
    private static readonly Regex NonConstant = new(@"\b[A-Za-z_]\w*\b(?!\s*\()", RegexOptions.Compiled);

    // SPIRV-Cross's macro line for an HLSL [loop]/[unroll], between a hoisted index declaration
    // and its loop.
    private static readonly Regex TrailingControlFlowHint = new(
        @"\bSPIRV_CROSS_\w+\s*$", RegexOptions.Compiled | RegexOptions.RightToLeft);

    /// <summary>
    /// Rewrites every for-loop header in <paramref name="text"/>. Returns the rewritten text, or
    /// null with <paramref name="refusal"/> naming the first header that cannot be rewritten exactly.
    /// </summary>
    public static string? RewriteAll(string text, out Refusal? refusal) =>
        Rewrite(text, leaveRefused: false, out refusal);

    /// <summary>
    /// Rewrites every for-loop header that can be rewritten exactly and leaves the others as they are.
    /// </summary>
    public static string RewriteWhereExact(string text) =>
        Rewrite(text, leaveRefused: true, out _)!;

    /// <summary>
    /// Whether the increment clause <paramref name="increment"/> is the update of the index declared
    /// in <paramref name="init"/> and nothing else.
    /// </summary>
    public static bool IncrementIsOnlyTheIndexUpdate(string init, string increment) =>
        DeclaredIndex.Match(init) is { Success: true } m && IsIndexUpdate(increment.Trim(), m.Groups["name"].Value);

    /// <summary>
    /// Whether a loop with a lone index update also has Appendix A's constant start, bound and
    /// step, with the index on the left of the comparison.
    /// </summary>
    public static bool HasConstantRange(string init, string condition, string increment)
    {
        Match declared = DeclaredIndex.Match(init);
        Match bound = Regex.Match(condition,
            $@"^\s*{Regex.Escape(declared.Groups["name"].Value)}\s*(?:[<>]=?|[=!]=)(?<value>[^<>=!&|^?]+)$");
        return declared.Success && bound.Success
            && SplitTopLevel(init, ',').Count == 1
            && !NonConstant.IsMatch(init[(init.IndexOf('=') + 1)..])
            && !NonConstant.IsMatch(bound.Groups["value"].Value)
            && !NonConstant.IsMatch(increment[(increment.IndexOf('=') + 1)..].Replace(declared.Groups["name"].Value, ""));
    }

    private static string? Rewrite(string text, bool leaveRefused, out Refusal? refusal)
    {
        refusal = null;
        int searchFrom = 0;
        while (true)
        {
            Match keyword = ForKeyword.Match(text, searchFrom);
            if (!keyword.Success)
                return text;

            searchFrom = keyword.Index + 3;
            LoopRewrite? rewrite = RewriteLoop(text, keyword.Index, out refusal);
            if (refusal is not null && !leaveRefused)
                return null;
            refusal = null;
            if (rewrite is null)
                continue;

            string head = rewrite.Before + rewrite.Header;
            text = head + rewrite.Rest;
            searchFrom = head.Length;
        }
    }

    private sealed record LoopRewrite(string Before, string Header, string Rest);

    /// <summary>
    /// The rewrite of the loop at <paramref name="forIdx"/>; null when it is not a braced for-loop
    /// that needs one, or, with <paramref name="refusal"/> set, when it cannot be rewritten exactly.
    /// </summary>
    private static LoopRewrite? RewriteLoop(string text, int forIdx, out Refusal? refusal)
    {
        refusal = null;
        int open = SkipWhitespace(text, forIdx + 3);
        if (open >= text.Length || text[open] != '(')
            return null;
        int close = MatchingClose(text, open, '(', ')');
        if (close < 0)
            return null; // unbalanced: not ours to judge, the GLSL compiler reports it

        List<string> parts = SplitTopLevel(text[(open + 1)..close], ';');
        if (parts.Count != 3)
            return null;
        string init = parts[0], cond = parts[1];
        List<string> clauses = SplitTopLevel(parts[2], ',').Select(c => c.Trim()).ToList();
        if (clauses.Count == 1 && clauses[0].Length == 0)
            clauses.Clear();

        string header = text[forIdx..(close + 1)];
        string? index = DeclaredIndex.Match(init) is { Success: true } m ? m.Groups["name"].Value : null;

        if (clauses.Count == 1 && index is not null && IsIndexUpdate(clauses[0], index))
            return null; // already the accepted form

        int bodyOpen = SkipWhitespace(text, close + 1);
        if (bodyOpen >= text.Length || text[bodyOpen] != '{')
            return Refuse(header, "its body is not a braced block", out refusal);
        int bodyClose = MatchingClose(text, bodyOpen, '{', '}');
        if (bodyClose < 0)
            return null;

        // `int i = A; for (; cond; ...)`: SPIRV-Cross hoists the index declaration out of an
        // empty init clause. Folding it back in is exact when the declaration is the statement
        // right before the loop and the index is not read after the loop.
        int declStart = -1;
        int hintStart = TrailingControlFlowHint.Match(text, 0, forIdx) is { Success: true } hint ? hint.Index : forIdx;
        if (index is null && init.Trim().Length == 0)
        {
            int semi = hintStart - 1;
            while (semi >= 0 && char.IsWhiteSpace(text[semi]))
                semi--;
            if (semi >= 0 && text[semi] == ';')
            {
                int start = semi - 1;
                while (start >= 0 && text[start] is not (';' or '{' or '}'))
                    start--;
                start++;
                Match decl = Regex.Match(text[start..semi], @"^\s*(?:int|uint|float)\s+(?<name>\w+)\s*=(?!=)[^;]*$");
                if (decl.Success &&
                    !Regex.IsMatch(text[(bodyClose + 1)..], $@"\b{Regex.Escape(decl.Groups["name"].Value)}\b"))
                {
                    index = decl.Groups["name"].Value;
                    init = text[start..semi].Trim();
                    declStart = SkipWhitespace(text, start);
                }
            }
        }

        if (index is null)
            return Refuse(header, "its init clause does not declare a loop index", out refusal);
        string inner = text[(bodyOpen + 1)..bodyClose];
        List<int> continues = OwnContinues(inner);

        string newIncrement;
        string newInner;
        if (clauses.Count == 0)
        {
            // Empty increment: the body must end advancing the index and continuing.
            Match tail = Regex.Match(inner,
                @"(?<incr>\b" + Regex.Escape(index) + @"\s*(?:\+\+|--|[-+]=\s*[^;]+?))\s*;\s*continue\s*;\s*$",
                RegexOptions.Singleline);
            if (!tail.Success)
                return Refuse(header, "its increment clause is empty and the body does not end by advancing the index", out refusal);
            if (continues.Count != 1)
                return Refuse(header, "its increment clause is empty and another 'continue' in the body does not advance the index", out refusal);
            if (WritesVariable(inner[..tail.Index], index))
            {
                refusal = new Refusal(header, $"the loop body also writes the loop index '{index}' before its last step",
                    "does not allow the body to write the loop index");
                return null;
            }
            newIncrement = tail.Groups["incr"].Value.Trim();
            if (FirstBodyLocalReadBy(newIncrement, inner[..tail.Index]) is { } local)
            {
                refusal = new Refusal(header, $"the step of the loop index '{index}' reads '{local}', which is declared in the loop body",
                    "requires a constant step");
                return null;
            }
            newInner = inner[..tail.Index].TrimEnd() + "\n" + IndentBefore(text, bodyClose);
        }
        else
        {
            // Exactly one clause updates the index. Copies before it may read the index (they
            // still run before the update once moved); copies after it must not touch it,
            // since moving them in front of the update would change what they read, nor write what
            // the update reads.
            int update = clauses.FindIndex(c => IsIndexUpdate(c, index));
            if (update < 0)
                return Refuse(header, $"no clause of its increment is the update of the loop index '{index}'", out refusal);
            string indexWord = $@"\b{Regex.Escape(index)}\b";
            if (clauses.Where((c, k) => k != update).Any(c => WritesVariable(c, index)))
                return Refuse(header, $"another clause of its increment writes the loop index '{index}'", out refusal);
            if (clauses.Skip(update + 1).Any(c => Regex.IsMatch(c, indexWord)))
                return Refuse(header, $"a clause after the update of the loop index '{index}' reads the updated index", out refusal);
            if (clauses.Skip(update + 1).Any(c => Regex.IsMatch(clauses[update], $@"\b{WrittenVariable.Match(c).Value}\b")))
                return Refuse(header, $"a clause after the update of the loop index '{index}' overwrites a value the update reads", out refusal);

            string moved = string.Join(" ", clauses.Where((_, k) => k != update).Select(c => c + ";"));
            newIncrement = clauses[update];

            // Appending after the body is dead code only when the body ends with a continue
            // of this loop (not one of an unbraced nested loop).
            string innerTrimmed = inner.TrimEnd();
            bool endsWithOwnContinue = false;
            if (continues.Count > 0 && inner.IndexOf(';', continues.Max()) + 1 == innerTrimmed.Length)
            {
                int prev = continues.Max() - 1;
                while (prev >= 0 && char.IsWhiteSpace(inner[prev]))
                    prev--;
                endsWithOwnContinue = prev < 0 || inner[prev] is ';' or '{' or '}';
            }

            // Back to front, so earlier positions stay valid.
            newInner = inner;
            foreach (int at in continues.OrderByDescending(p => p))
            {
                int prev = at - 1;
                while (prev >= 0 && char.IsWhiteSpace(newInner[prev]))
                    prev--;
                bool statementPosition = prev < 0 || newInner[prev] is ';' or '{' or '}';
                int end = newInner.IndexOf(';', at) + 1;
                string replacement = statementPosition
                    ? $"{moved} continue;"
                    : $"{{ {moved} continue; }}";
                newInner = newInner[..at] + replacement + newInner[end..];
            }

            string closeIndent = IndentBefore(text, bodyClose);
            string trimmed = newInner.TrimEnd();
            newInner = endsWithOwnContinue
                ? trimmed + "\n" + closeIndent
                : trimmed + "\n" + closeIndent + "    " + moved + "\n" + closeIndent;
        }

        if (clauses.Count == 1 && IsIndexUpdate(clauses[0], index))
            newInner = inner; // only the hoisted declaration needed folding back

        string before = declStart < 0 ? text[..forIdx] : text[..declStart] + text[hintStart..forIdx];
        return new LoopRewrite(
            before,
            $"for ({init.Trim()}; {cond.Trim()}; {newIncrement})",
            text[(close + 1)..bodyOpen] + "{" + newInner + "}" + text[(bodyClose + 1)..]);
    }

    private static LoopRewrite? Refuse(string header, string reason, out Refusal? refusal)
    {
        refusal = new Refusal(header, reason);
        return null;
    }

    /// <summary>
    /// The first name in the index update <paramref name="step"/> that <paramref name="body"/>
    /// declares at any depth, or null. Such a step cannot move to the for-header, where the name is
    /// not in scope. A step that reads an outer variable the body changes can: the header runs it
    /// at the same moment, after the body and before the condition.
    /// </summary>
    internal static string? FirstBodyLocalReadBy(string step, string body)
    {
        HashSet<string> declared = Declaration.Matches(body)
            .SelectMany(m => SplitTopLevel(m.Groups["declarators"].Value, ','))
            .Select(d => WrittenVariable.Match(d).Value)
            .ToHashSet(StringComparer.Ordinal);
        return Regex.Matches(step, @"(?<!\.)\b[A-Za-z_]\w*").Select(m => m.Value).FirstOrDefault(declared.Contains);
    }

    private static bool WritesVariable(string body, string variable) =>
        Regex.IsMatch(body, $@"(?:\+\+|--)\s*{Regex.Escape(variable)}\b|\b{Regex.Escape(variable)}\s*(?:\+\+|--|[-+*/%&|^]?=(?!=)|<<=|>>=)");

    private static bool IsIndexUpdate(string clause, string index) =>
        Regex.IsMatch(clause,
            $@"^(?:{Regex.Escape(index)}\s*(?:\+\+|--)|(?:\+\+|--)\s*{Regex.Escape(index)}|{Regex.Escape(index)}\s*[-+]=\s*[^,;]+)$");

    /// <summary>
    /// Start positions of the <c>continue</c> keywords that belong to the loop whose body is
    /// <paramref name="body"/>: those not inside a nested for/while/do.
    /// </summary>
    private static List<int> OwnContinues(string body)
    {
        var found = new List<int>();
        var loops = new Regex(@"\b(?:for|while|do|continue)\b");
        int i = 0;
        while (true)
        {
            Match m = loops.Match(body, i);
            if (!m.Success)
                return found;

            if (m.Value == "continue")
            {
                found.Add(m.Index);
                i = m.Index + m.Length;
                continue;
            }

            int p = SkipWhitespace(body, m.Index + m.Length);
            if (m.Value != "do")
            {
                if (p >= body.Length || body[p] != '(')
                {
                    i = m.Index + m.Length;
                    continue;
                }
                int close = MatchingClose(body, p, '(', ')');
                if (close < 0)
                    return found;
                p = SkipWhitespace(body, close + 1);
            }
            i = SkipStatement(body, p);
            if (m.Value == "do")
            {
                // The trailing `while (...);` of a do-loop is not a loop of its own.
                int w = SkipWhitespace(body, i);
                if (Regex.Match(body[w..], @"^while\b") is { Success: true })
                {
                    int paren = SkipWhitespace(body, w + 5);
                    int close = paren < body.Length && body[paren] == '(' ? MatchingClose(body, paren, '(', ')') : -1;
                    i = close < 0 ? w + 5 : close + 1;
                }
            }
        }
    }

    private static int SkipStatement(string s, int p)
    {
        if (p < s.Length && s[p] == '{')
        {
            int close = MatchingClose(s, p, '{', '}');
            return close < 0 ? s.Length : close + 1;
        }
        int depth = 0;
        for (int i = p; i < s.Length; i++)
        {
            char c = s[i];
            if (c is '(' or '{')
                depth++;
            else if (c is ')' or '}')
                depth--;
            else if (c == ';' && depth == 0)
                return i + 1;
        }
        return s.Length;
    }

    private static List<string> SplitTopLevel(string s, char separator)
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c is '(' or '[')
                depth++;
            else if (c is ')' or ']')
                depth--;
            else if (c == separator && depth == 0)
            {
                parts.Add(s[start..i]);
                start = i + 1;
            }
        }
        parts.Add(s[start..]);
        return parts;
    }

    private static int SkipWhitespace(string s, int p)
    {
        while (p < s.Length && char.IsWhiteSpace(s[p]))
            p++;
        return p;
    }

    private static int MatchingClose(string s, int open, char opener, char closer)
    {
        int depth = 0;
        for (int i = open; i < s.Length; i++)
        {
            if (s[i] == opener)
                depth++;
            else if (s[i] == closer && --depth == 0)
                return i;
        }
        return -1;
    }

    /// <summary>The run of spaces and tabs in front of position <paramref name="p"/> on its line.</summary>
    private static string IndentBefore(string s, int p)
    {
        int start = p;
        while (start > 0 && s[start - 1] is ' ' or '\t')
            start--;
        return s[start..p];
    }
}
