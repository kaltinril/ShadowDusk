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
}
