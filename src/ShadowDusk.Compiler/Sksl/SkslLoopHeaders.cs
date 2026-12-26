#nullable enable

using System.Text.RegularExpressions;
using ShadowDusk.GLSL;

namespace ShadowDusk.Compiler.Sksl;

/// <summary>
/// The SkSL side of <see cref="ForLoopHeaders"/> (issue #545): a header Skia would reject and that
/// cannot be rewritten exactly is refused (<c>SD0616</c>) rather than guessed at. Also drops
/// SPIRV-Cross's control-flow hint macros (<c>SPIRV_CROSS_UNROLL</c> and kin, from HLSL
/// <c>[unroll]</c>/<c>[loop]</c>/<c>[branch]</c>/<c>[flatten]</c>): SkSL has no preprocessor, and
/// the hints never change results.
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
        string? rewritten = ForLoopHeaders.RewriteAll(text, out ForLoopHeaders.Refusal? refusal);
        failure = refusal switch
        {
            null => null,
            { BrokenLimit: { } limit } =>
                $"the loop header '{refusal.Header}' cannot be converted: {refusal.Reason}. SkSL (like GLSL ES 1.00 " +
                $"Appendix A) {limit}. Rewrite the loop to advance the index once per iteration by a constant.",
            _ =>
                $"the loop header '{refusal.Header}' cannot be converted: {refusal.Reason}. SkSL (like GLSL ES 1.00 " +
                "Appendix A) allows only the loop index update in a for-loop's increment clause, and " +
                "this header could not be rewritten into that form without changing what the loop does, " +
                "so it is refused rather than guessed at. Please open an issue with the shader.",
        };
        return rewritten;
    }
}
