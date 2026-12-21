#nullable enable

using System.Text.RegularExpressions;

namespace ShadowDusk.Compiler.Sksl;

/// <summary>
/// Rewrites SPIRV-Cross's for-loop headers into the one form SkSL accepts (issue #545). SkSL,
/// like GLSL ES 1.00 Appendix A, allows only the loop index update in a for-loop's increment
/// clause, but SPIRV-Cross emits two other shapes for constant-bound loops:
/// <list type="bullet">
///   <item><b>Loop-carried copies in the header:</b> <c>for (int i = A; cond; a = b, i++, c = d)</c>.
///   The copies move to the end of the body and in front of every <c>continue</c> that belongs to
///   this loop, in their original order, leaving <c>i++</c> alone in the header. Exact: a
///   <c>continue</c> runs the increment clause, so it runs the copies first either way, and a
///   <c>break</c> skips both.</item>
///   <item><b>An empty increment clause</b> with the body ending <c>i++; continue;</c>: the
///   update moves into the header (the GL rewriter's Rule 12 shape). Exact only when no other
///   <c>continue</c> belongs to the loop, since that one did not advance the index.</item>
/// </list>
/// Anything else in an increment clause that SkSL would reject is refused (<c>SD0616</c>)
/// rather than guessed at. Also drops SPIRV-Cross's control-flow hint macros
/// (<c>SPIRV_CROSS_UNROLL</c> and kin, from HLSL <c>[unroll]</c>/<c>[loop]</c>/<c>[branch]</c>/
/// <c>[flatten]</c>): SkSL has no preprocessor, and the hints never change results.
/// </summary>
internal static class SkslLoopHeaders
{
    internal const string ErrorCode = "SD0616";

    private static readonly Regex ControlFlowMacroBlock = new(
        @"^[ \t]*#if defined\(GL_EXT_control_flow_attributes\)[^\n]*\n.*?^[ \t]*#endif[^\n]*\n?",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.Singleline);

    private static readonly Regex ControlFlowHintLine = new(
        @"^[ \t]*SPIRV_CROSS_(?:FLATTEN|BRANCH|UNROLL|LOOP)[ \t]*\r?\n",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex ControlFlowHintInline = new(
        @"\bSPIRV_CROSS_(?:FLATTEN|BRANCH|UNROLL|LOOP)\b[ \t]*", RegexOptions.Compiled);

    private static readonly Regex ForKeyword = new(@"\bfor\b", RegexOptions.Compiled);

    private static readonly Regex DeclaredIndex = new(
        @"^\s*(?:int|uint|float)\s+(?<name>\w+)\s*=(?!=)", RegexOptions.Compiled);

    /// <summary>Strips the control-flow hint macros SPIRV-Cross emits for HLSL loop/branch attributes.</summary>
    public static string StripControlFlowHints(string glsl)
    {
        string text = ControlFlowMacroBlock.Replace(glsl, "");
        text = ControlFlowHintLine.Replace(text, "");
        return ControlFlowHintInline.Replace(text, "");
    }

    /// <summary>
    /// Rewrites every for-loop header in <paramref name="text"/>. Returns the rewritten text, or
    /// null with <paramref name="failure"/> naming the header that cannot be rewritten exactly.
    /// </summary>
    public static string? Rewrite(string text, out string? failure)
    {
        failure = null;
        int searchFrom = 0;
        while (true)
        {
            Match keyword = ForKeyword.Match(text, searchFrom);
            if (!keyword.Success)
                return text;

            int forIdx = keyword.Index;
            searchFrom = forIdx + 3;
            int open = SkipWhitespace(text, forIdx + 3);
            if (open >= text.Length || text[open] != '(')
                continue;
            int close = MatchingClose(text, open, '(', ')');
            if (close < 0)
                return text; // unbalanced: not ours to judge, Skia reports it

            List<string> parts = SplitTopLevel(text[(open + 1)..close], ';');
            if (parts.Count != 3)
                continue;
            string init = parts[0], cond = parts[1];
            List<string> clauses = SplitTopLevel(parts[2], ',').Select(c => c.Trim()).ToList();
            if (clauses.Count == 1 && clauses[0].Length == 0)
                clauses.Clear();

            string header = text[forIdx..(close + 1)];
            string? index = DeclaredIndex.Match(init) is { Success: true } m ? m.Groups["name"].Value : null;

            if (clauses.Count == 1 && index is not null && IsIndexUpdate(clauses[0], index))
                continue; // already the form SkSL accepts

            int bodyOpen = SkipWhitespace(text, close + 1);
            if (bodyOpen >= text.Length || text[bodyOpen] != '{')
                return Refuse(header, "its body is not a braced block", out failure);
            int bodyClose = MatchingClose(text, bodyOpen, '{', '}');
            if (bodyClose < 0)
                return text;

            // `int i = A; for (; cond; ...)`: SPIRV-Cross hoists the index declaration out of an
            // empty init clause. Folding it back in is exact when the declaration is the statement
            // right before the loop and the index is not read after the loop.
            int declStart = -1;
            if (index is null && init.Trim().Length == 0)
            {
                int semi = forIdx - 1;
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
                return Refuse(header, "its init clause does not declare a loop index", out failure);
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
                    return Refuse(header, "its increment clause is empty and the body does not end by advancing the index", out failure);
                if (continues.Count != 1)
                    return Refuse(header, "its increment clause is empty and another 'continue' in the body does not advance the index", out failure);
                newIncrement = tail.Groups["incr"].Value.Trim();
                newInner = inner[..tail.Index].TrimEnd() + "\n" + IndentBefore(text, bodyClose);
            }
            else
            {
                // Exactly one clause updates the index. Copies before it may read the index (they
                // still run before the update once moved); copies after it must not touch it,
                // since moving them in front of the update would change what they read.
                int update = clauses.FindIndex(c => IsIndexUpdate(c, index));
                if (update < 0)
                    return Refuse(header, $"no clause of its increment is the update of the loop index '{index}'", out failure);
                string indexWord = $@"\b{Regex.Escape(index)}\b";
                if (clauses.Where((c, k) => k != update).Any(c => IsIndexUpdate(c, index) || Regex.IsMatch(c, indexWord + @"\s*(?:\+\+|--|[-+*/%]?=(?!=))")))
                    return Refuse(header, $"another clause of its increment writes the loop index '{index}'", out failure);
                if (clauses.Skip(update + 1).Any(c => Regex.IsMatch(c, indexWord)))
                    return Refuse(header, $"a clause after the update of the loop index '{index}' reads the updated index", out failure);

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

            string newHeader = $"for ({init.Trim()}; {cond.Trim()}; {newIncrement})";
            string before = declStart < 0 ? text[..forIdx] : text[..declStart];
            text = before + newHeader + text[close..bodyOpen].Substring(1) + "{" + newInner + "}" + text[(bodyClose + 1)..];
            searchFrom = before.Length + newHeader.Length;
        }
    }

    private static string? Refuse(string header, string reason, out string? failure)
    {
        failure =
            $"the loop header '{header}' cannot be converted: {reason}. SkSL (like GLSL ES 1.00 " +
            "Appendix A) allows only the loop index update in a for-loop's increment clause, and " +
            "this header could not be rewritten into that form without changing what the loop does, " +
            "so it is refused rather than guessed at. Please open an issue with the shader.";
        return null;
    }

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
