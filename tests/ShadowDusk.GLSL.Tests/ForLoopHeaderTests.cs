#nullable enable

using ShadowDusk.Core;
using ShadowDusk.GLSL;
using Shouldly;
using Xunit;

namespace ShadowDusk.GLSL.Tests;

/// <summary>
/// For-loop headers in the MonoGame-GL output (issue #547). GLSL ES 1.00 Appendix A allows only
/// the index update in the increment clause, and WebGL1 (ANGLE) refuses anything else with
/// <c>'for' : Invalid expression</c>.
/// </summary>
public sealed class ForLoopHeaderTests
{
    // Not real SPIRV-Cross names (`_65`), so the shapes stay readable.
    private const string Head =
        "#version 140\n\nuniform sampler2D SPIRV_Cross_CombinedTS;\nin vec2 in_var_TEXCOORD0;\nout vec4 out_var_SV_Target;\n\n" +
        "void main()\n{\n    float a = 0.0;\n    float b = 0.0;\n    ";
    private const string Tail = "\n    out_var_SV_Target = vec4(a);\n}\n";

    private static string Rewrite(string loop, ShaderStage stage = ShaderStage.Pixel) =>
        MonoGameGlslRewriter.Rewrite(Head + loop + Tail, stage).Glsl;

    private static List<ShaderError> LoopWarnings(string glsl) =>
        GlslPortabilityAnalyzer.Analyze(glsl, ShaderStage.Pixel, passHasVertexShader: true, "shader.fx", "MainPS")
            .Where(f => f.Code == "SD0402").ToList();

    [Theory]
    [InlineData("for (int i = 0; i < 4; i++)\n    {\n        a = a + 1.0;\n    }")]
    [InlineData("for (int i = 3; i >= (-3); i--)\n    {\n        a = a + 1.0;\n    }")]
    [InlineData("for (float f = -2.0; f <= 2.0; f += 1.0)\n    {\n        a = a + f;\n    }")]
    [InlineData("for (int i = 0; i < 4; i += 2)\n    {\n        if (a > 2.0)\n        {\n            continue;\n        }\n        if (a > 3.0)\n        {\n            break;\n        }\n        a = a + 1.0;\n    }")]
    [InlineData("for (int i = 0; i < 4; i++)\n    {\n        for (int j = 0; j < 4; j++)\n        {\n            a = a + 1.0;\n        }\n    }")]
    // An [unroll]ed loop reaches the rewriter as straight-line code.
    [InlineData("a = a + 1.0;\n    a = a + 2.0;\n    a = a + 3.0;")]
    public void ConformingCode_IsUnchanged_AndNotWarnedAbout(string code)
    {
        string glsl = Rewrite(code);

        glsl.ShouldContain("    " + code + "\n    ps_oC0 = vec4(a);", Case.Sensitive);
        LoopWarnings(glsl).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("for (;;)", "a header-less for loop (\"for (;;)\")")]
    [InlineData("for (int i = 0; i < 4; )", "a for loop with an empty increment \u2014 the index advances in the body (\"for (int i = 0; i < 4; )\")")]
    [InlineData("while (a < 4.0)", "a while loop (\"while (a < 4.0)\")")]
    public void Sd0402_Text_NamesTheShapeAndTheStacks(string header, string shape)
    {
        ShaderError warning = LoopWarnings($"void main()\n{{\n    {header}\n    {{\n        a = a + 1.0;\n    }}\n}}\n").ShouldHaveSingleItem();

        warning.Severity.ShouldBe(ShaderErrorSeverity.Warning);
        warning.File.ShouldBe("shader.fx");
        warning.Message.ShouldBe(
            $"In pixel shader 'MainPS', the emitted GL contains {shape}, a loop shape outside GLSL ES " +
            "1.00 Appendix A. WebGL1 / KNI Reach enforce Appendix A when the effect " +
            "loads, so the effect may fail to load there with the engine's generic " +
            "\"Shader Compilation Failed\" exception (desktop GL, WebGL2, and KNI HiDef " +
            "are unaffected). If the effect targets WebGL1/Reach, rewrite the loop with " +
            "a constant bound, the index advanced in the for-header, and no other " +
            "writes to the index.");
    }

    /// <summary>Every rewrite must leave nothing for the lint: one source of truth for "conforms".</summary>
    [Theory]
    // The issue's shape.
    [InlineData(
        "for (int i = -8; i <= 8; a = b, i++)\n    {\n        b = a + 1.0;\n    }",
        "for (int i = -8; i <= 8; i++)\n    {\n        b = a + 1.0;\n        a = b;\n    }")]
    // continue runs the increment clause, so the copies go in front of it; break skips it.
    [InlineData(
        "for (int i = 0; i < 4; a = b, i++)\n    {\n        if (a > 2.0)\n        {\n            b = 0.5;\n            continue;\n        }\n        if (a > 3.0)\n        {\n            break;\n        }\n        b = a + 1.0;\n    }",
        "for (int i = 0; i < 4; i++)\n    {\n        if (a > 2.0)\n        {\n            b = 0.5;\n            a = b; continue;\n        }\n        if (a > 3.0)\n        {\n            break;\n        }\n        b = a + 1.0;\n        a = b;\n    }")]
    // Copies on both sides of the update keep their order.
    [InlineData(
        "for (int i = 3; i >= (-3); a = b, i--, b = 0.25)\n    {\n        b = a + 1.0;\n    }",
        "for (int i = 3; i >= (-3); i--)\n    {\n        b = a + 1.0;\n        a = b; b = 0.25;\n    }")]
    // A swap: the copies are order-dependent.
    [InlineData(
        "float t;\n    for (int i = 0; i < 4; t = a, a = b, b = t, i += 2)\n    {\n        b = b + 1.0;\n    }",
        "for (int i = 0; i < 4; i += 2)\n    {\n        b = b + 1.0;\n        t = a; a = b; b = t;\n    }")]
    // Nested: each loop gets its own copies, and only its own continue is touched.
    [InlineData(
        "for (int i = 0; i < 4; a = b, i++)\n    {\n        float c;\n        for (int j = 0; j < 4; b = c, j++)\n        {\n            if (i == j)\n            {\n                c = b;\n                continue;\n            }\n            c = b + 1.0;\n        }\n    }",
        "for (int i = 0; i < 4; i++)\n    {\n        float c;\n        for (int j = 0; j < 4; j++)\n        {\n            if (i == j)\n            {\n                c = b;\n                b = c; continue;\n            }\n            c = b + 1.0;\n            b = c;\n        }\n        a = b;\n    }")]
    // Two or more loop-carried values: SPIRV-Cross declares the index above the loop.
    [InlineData(
        "int i = 0;\n    for (; i < 4; a = b, i++)\n    {\n        b = a + 1.0;\n    }",
        "for (int i = 0; i < 4; i++)\n    {\n        b = a + 1.0;\n        a = b;\n    }")]
    // The same loop under HLSL [loop] / [unroll]: the hint stays in front of the loop.
    [InlineData(
        "int i = 0;\n    SPIRV_CROSS_LOOP\n    for (; i < 4; a = b, i++)\n    {\n        b = a + 1.0;\n    }",
        "SPIRV_CROSS_LOOP\n    for (int i = 0; i < 4; i++)\n    {\n        b = a + 1.0;\n        a = b;\n    }")]
    [InlineData(
        "int i = 0;\n    for (; i < 4; )\n    {\n        a = a + 1.0;\n        i++;\n        continue;\n    }",
        "for (int i = 0; i < 4; i++)\n    {\n        a = a + 1.0;\n    }")]
    public void HeaderOutsideAppendixA_IsRewrittenExactly_AndNotWarnedAbout(string loop, string expected)
    {
        string glsl = Rewrite(loop);

        glsl.ShouldContain("    " + expected + "\n    ps_oC0 = vec4(a);", Case.Sensitive);
        LoopWarnings(glsl).ShouldBeEmpty();
    }

    [Fact]
    public void VertexStage_HeaderIsRewrittenToo()
    {
        const string glsl =
            "#version 140\n\nin vec4 in_var_POSITION0;\n\nvoid main()\n{\n    float a = 0.0;\n    float b;\n" +
            "    for (int i = 0; i < 4; a = b, i++)\n    {\n        b = a + 1.0;\n    }\n" +
            "    gl_Position = in_var_POSITION0 * a;\n}\n";

        MonoGameGlslRewriter.Rewrite(glsl, ShaderStage.Vertex).Glsl.ShouldContain(
            "for (int i = 0; i < 4; i++)\n    {\n        b = a + 1.0;\n        a = b;\n    }", Case.Sensitive);
    }

    /// <summary>
    /// The copies move whatever the bound is: NVIDIA's desktop GL renders a loop with copies in the
    /// header wrong when it breaks on the first iteration (issue #547). WebGL1 still refuses the
    /// loop, and SD0402 says so.
    /// </summary>
    [Theory]
    [InlineData(
        "for (int i = 0; i < int(ps_uniforms_vec4[0].x); a = b, i++)\n    {\n        b = a + 1.0;\n    }",
        "for (int i = 0; i < int(ps_uniforms_vec4[0].x); i++)\n    {\n        b = a + 1.0;\n        a = b;\n    }")]
    [InlineData(
        "int i = 0;\n    for (; (i < 4) && (a < 0.5); a = b, i++)\n    {\n        b = a + 1.0;\n    }",
        "for (int i = 0; (i < 4) && (a < 0.5); i++)\n    {\n        b = a + 1.0;\n        a = b;\n    }")]
    // Two counters declared in the header: the one that is not the first moves with the copies.
    [InlineData(
        "for (int j = 7, i = 0; i < 5; j--, a = b, i++)\n    {\n        b = a + float(j);\n    }",
        "for (int j = 7, i = 0; i < 5; j--)\n    {\n        b = a + float(j);\n        a = b; i++;\n    }")]
    [InlineData(
        "for (int i = int(b); i < 4; a = b, i++)\n    {\n        b = a + 1.0;\n    }",
        "for (int i = int(b); i < 4; i++)\n    {\n        b = a + 1.0;\n        a = b;\n    }")]
    [InlineData(
        "for (float f = 0.0; f < 4.0; a = b, f += a)\n    {\n        b = a + 1.0;\n    }",
        "for (float f = 0.0; f < 4.0; f += a)\n    {\n        b = a + 1.0;\n        a = b;\n    }")]
    public void HeaderWithoutAConstantRange_IsRewrittenExactly_AndStillWarnedAbout(string loop, string expected)
    {
        string glsl = Rewrite(loop);

        glsl.ShouldContain("    " + expected + "\n    ps_oC0 = vec4(a);", Case.Sensitive);
        LoopWarnings(glsl).ShouldHaveSingleItem().Message.ShouldContain(
            "a for loop whose index does not run from a constant to a constant in constant steps (\"for (", Case.Sensitive);
    }

    /// <summary>No exact rewrite exists: the text stays and SD0402 says so exactly once.</summary>
    [Theory]
    // The body computes the next index.
    [InlineData("int k;\n    for (int i = 0; i < 4; a = b, i = k)\n    {\n        k = i + 1;\n        b = a + 1.0;\n    }")]
    [InlineData("int k;\n    for (int i = 0; i < 4; i = k)\n    {\n        k = i + 1;\n        a = a + 1.0;\n    }")]
    // The copy reads the updated index.
    [InlineData("for (int i = 0; i < 4; i++, a = float(i))\n    {\n        b = a + 1.0;\n    }")]
    // The update reads the value the copy after it overwrites.
    [InlineData("for (float f = 0.0; f < 4.0; f += a, a = b)\n    {\n        b = a + 1.0;\n    }")]
    // The index outlives the loop.
    [InlineData("int i = 0;\n    for (; i < 4; a = b, i++)\n    {\n        b = a + 1.0;\n    }\n    a += float(i);")]
    public void HeaderWithoutAnExactRewrite_IsLeftAsIs_AndWarnedAbout(string loop)
    {
        string glsl = Rewrite(loop);

        glsl.ShouldContain("    " + loop + "\n    ps_oC0 = vec4(a);", Case.Sensitive);
        LoopWarnings(glsl).ShouldHaveSingleItem().Severity.ShouldBe(ShaderErrorSeverity.Warning);
    }

    [Theory]
    [InlineData("for (int i = 0; i < int(ps_uniforms_vec4[0].x); i++)")]
    [InlineData("for (int i = 0; 4 > i; i++)")]
    public void Sd0402_PlainLoopWithoutAConstantBound_IsWarnedAbout(string header) =>
        LoopWarnings($"void main()\n{{\n    {header}\n    {{\n        a = a + 1.0;\n    }}\n}}\n")
            .ShouldHaveSingleItem().Message.ShouldContain($"in constant steps (\"{header}\")", Case.Sensitive);

    [Fact]
    public void ConvertibleLoopInsideOneThatIsNot_IsStillRewritten()
    {
        string glsl = Rewrite(
            "int k;\n    for (int i = 0; i < 4; a = b, i = k)\n    {\n        k = i + 2;\n        for (int j = 0; j < 4; b = a, j++)\n        {\n            a = b + 1.0;\n        }\n    }");

        glsl.ShouldContain("for (int i = 0; i < 4; a = b, i = k)", Case.Sensitive);
        glsl.ShouldContain("for (int j = 0; j < 4; j++)\n        {\n            a = b + 1.0;\n            b = a;\n        }", Case.Sensitive);
        LoopWarnings(glsl).ShouldHaveSingleItem().Message.ShouldContain(
            "a for loop whose increment clause is not just the index update (\"for (int i = 0; i < 4; a = b, i = k)\")", Case.Sensitive);
    }

    /// <summary>
    /// The step runs at the same moment in the header as at the end of the body, so it may read a
    /// value the body changes, as long as the name is declared outside the loop.
    /// </summary>
    [Theory]
    [InlineData("float f = 0.0; f < 4.0;", "f += max(b, 0.5)")]
    [InlineData("uint u = 0u; u < 4u;", "u += uint(b)")]
    [InlineData("int i = 0; i < 4;", "i += int(b)")]
    [InlineData("int i = 0; i < 4;", "i += 2")]
    public void EmptyIncrement_StepReadingOuterNames_MovesToTheHeader(string range, string step)
    {
        const string body = "b = a + 1.0;\n        a = b;";

        Rewrite($"for ({range} )\n    {{\n        {body}\n        {step};\n        continue;\n    }}")
            .ShouldContain($"{step})", Case.Sensitive);
        Rewrite($"for ({range} )\n    {{\n        {body}\n        {step};\n        continue;\n    }}")
            .ShouldNotContain("continue", Case.Sensitive);
    }

    /// <summary>
    /// A name declared in the body is not in scope in the header (a raymarch's distance, say), so
    /// the loop stays as SPIRV-Cross wrote it. Int indices take Rule 12, the others Rule 20.
    /// </summary>
    [Theory]
    [InlineData("float f = 0.0; f < 4.0;", "float d = a;", "f += max(d, 0.5)")]
    [InlineData("uint u = 0u; u < 4u;", "uint d = uint(a);", "u += d")]
    [InlineData("int i = 0; i < 4;", "int d = 1 + int(a);", "i += d")]
    [InlineData("int i = 4; i > 0;", "int d = 1 + int(a);", "i -= d")]
    [InlineData("int i = 0; i < 4;", "int d;\n        d = int(a);", "i += d")]
    [InlineData("int i = 0; i < 4;", "int c = 1, d = min(2, c), e;", "i += d")]
    [InlineData("float f = 0.0; f < 4.0;", "float c = 1.0, d = min(2.0, c), e;", "f += d")]
    [InlineData("float f = 0.0; f < 4.0;", "const highp float d = a;", "f += d")]
    [InlineData("float f = 0.0; f < 4.0;", "vec2 d = vec2(a, 1.0);", "f += d.y")]
    [InlineData("float f = 0.0; f < 4.0;", "float d[2];\n        d[0] = a;", "f += d[0]")]
    [InlineData("float f = 0.0; f < 4.0;", "float[2] d = float[2](a, a);", "f += d[1]")]
    [InlineData("float f = 0.0; f < 4.0;", "Hit d = trace(a);", "f += d.dist")]
    [InlineData("float f = 0.0; f < 4.0;", "if (a > 1.0)\n        {\n            float d = a;\n            a = d;\n        }", "f += d")]
    [InlineData("float f = 0.0; f < 4.0;", "for (int d = 0; d < 4; d++)\n        {\n            a = a + 1.0;\n        }", "f += float(d)")]
    public void EmptyIncrement_StepReadingABodyLocal_StaysInTheBody_InBothStages(string range, string declaration, string step)
    {
        string loop = $"for ({range} )\n    {{\n        {declaration}\n        a = a + 1.0;\n        {step};\n        continue;\n    }}";

        string pixel = Rewrite(loop);
        pixel.ShouldContain(loop, Case.Sensitive);
        LoopWarnings(pixel).ShouldHaveSingleItem().Message.ShouldContain("a for loop with an empty increment", Case.Sensitive);

        MonoGameGlslRewriter.Rewrite(
                "#version 140\n\nin vec4 in_var_POSITION0;\n\nvoid main()\n{\n    float a = 0.0;\n    " + loop +
                "\n    gl_Position = in_var_POSITION0 * a;\n}\n", ShaderStage.Vertex)
            .Glsl.ShouldContain(loop, Case.Sensitive);
    }
}
