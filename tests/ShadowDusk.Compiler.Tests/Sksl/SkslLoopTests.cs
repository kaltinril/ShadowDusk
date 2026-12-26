#nullable enable

using ShadowDusk.Compiler.Sksl;
using SkiaSharp;
using Shouldly;
using Xunit;

namespace ShadowDusk.Compiler.Tests.Sksl;

/// <summary>
/// Constant-bound loops in the SkSL converter (issue #545). Every shape is converted, handed to
/// real Skia's own compiler (<c>SKRuntimeEffect.CreateShader</c>), rendered on the CPU raster
/// over a known sparse alpha image, and compared with the HLSL's math computed here (±2/255,
/// SkSL's half precision). The accumulators are order-dependent where a shape allows it, so a
/// loop-carried value updated at the wrong point (the bug class a for-header rewrite risks)
/// changes the picture.
/// </summary>
public sealed class SkslLoopTests
{
    private const int Size = 16;
    private const int Tolerance = 2;
    private const float Reach = 2f;

    // Sparse texels with distinct alphas, so each offset's contribution is identifiable.
    private static readonly (int X, int Y, byte A)[] Texels =
    [
        (5, 8, 255), (10, 8, 128), (8, 5, 64), (8, 11, 200), (7, 7, 32), (9, 9, 160),
    ];

    private const string Prelude = """
        Texture2D SpriteTexture;
        SamplerState SpriteTextureSampler;
        float2 TexelSize;
        float Reach;
        float S(float2 uv, float2 o) { return SpriteTexture.Sample(SpriteTextureSampler, uv + o * TexelSize).a; }
        float4 MainPS(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
        {
            float acc = 0;

        """;

    private const string Postlude = """

            return float4(acc, acc, acc, 1);
        }
        technique T { pass P { PixelShader = compile ps_3_0 MainPS(); } }
        """;

    /// <summary>A loop shape: HLSL body (<c>{U}</c> marks where <c>[unroll]</c> goes) and its math.</summary>
    private sealed record Shape(string Body, Func<int, int, float> Expected);

    private static readonly Dictionary<string, Shape> Shapes = new()
    {
        ["carried"] = new(
            "{U} for (int i = -3; i <= 3; i++) { if (abs(float(i)) <= Reach) acc = max(acc, S(uv, float2(i, 0))); }",
            (x, y) => Range(-3, 3).Where(i => Math.Abs(i) <= Reach).Max(i => A(x + i, y))),
        ["nested"] = new(
            "{U} for (int y = -2; y <= 2; y++) { {U} for (int x = -2; x <= 2; x++) { " +
            "if (abs(float(x)) <= Reach - 1 && abs(float(y)) <= Reach) acc = max(acc, S(uv, float2(x, y))); } }",
            (x, y) => Range(-2, 2).SelectMany(oy => Range(-1, 1).Select(ox => A(x + ox, y + oy))).Max()),
        ["continue"] = new(
            "{U} for (int i = -3; i <= 3; i++) { if (i == 0) continue; " +
            "if (abs(float(i)) <= Reach) acc = acc * 0.5 + S(uv, float2(i, 0)) * 0.5; }",
            (x, y) => Fold(Range(-3, 3).Where(i => i != 0 && Math.Abs(i) <= Reach), i => A(x + i, y))),
        ["break"] = new(
            "{U} for (int i = 0; i < 8; i++) { if (float(i) > Reach) break; acc = acc * 0.5 + S(uv, float2(0, i)) * 0.5; }",
            (x, y) => Fold(Range(0, 2), i => A(x, y + i))),
        ["step2"] = new(
            "{U} for (int i = -4; i <= 4; i += 2) { acc = acc * 0.5 + S(uv, float2(i, 0)) * 0.5; }",
            (x, y) => Fold(new[] { -4, -2, 0, 2, 4 }, i => A(x + i, y))),
        ["down"] = new(
            "{U} for (int i = 3; i >= -3; i--) { if (abs(float(i)) <= Reach) acc = acc * 0.5 + S(uv, float2(i, 0)) * 0.5; }",
            (x, y) => Fold(Range(-3, 3).Reverse().Where(i => Math.Abs(i) <= Reach), i => A(x + i, y))),
        ["twoCarried"] = new(
            "float m = 0; {U} for (int i = -2; i <= 2; i++) { float s = S(uv, float2(0, i)); " +
            "if (s > m) { m = s; acc = float(i + 3) / 8.0; } }",
            (x, y) =>
            {
                float m = 0, acc = 0;
                foreach (int i in Range(-2, 2))
                {
                    float s = A(x, y + i);
                    if (s > m) { m = s; acc = (i + 3) / 8f; }
                }
                return acc;
            }),
        ["breakTwoCarried"] = new(
            "float m = 0; {U} for (int i = -2; i <= 2; i++) { float s = S(uv, float2(i, 0)); " +
            "if (s > 0.9) break; if (s > m) { m = s; acc = float(i + 3) / 8.0; } }",
            (x, y) =>
            {
                float m = 0, acc = 0;
                foreach (int i in Range(-2, 2))
                {
                    float s = A(x + i, y);
                    if (s > 0.9f) break;
                    if (s > m) { m = s; acc = (i + 3) / 8f; }
                }
                return acc;
            }),
        ["floatIndex"] = new(
            "{U} for (float f = -2; f <= 2; f += 1) { if (abs(f) <= Reach) acc = acc * 0.5 + S(uv, float2(f, 0)) * 0.5; }",
            (x, y) => Fold(Range(-2, 2), i => A(x + i, y))),
        ["unconditional"] = new(
            "{U} for (int i = 0; i < 4; i++) { acc += S(uv, float2(i, 0)) * 0.25; }",
            (x, y) => Range(0, 3).Sum(i => A(x + i, y)) * 0.25f),
    };

    // DXC leaves "continue", "break" and "floatIndex" as loops even under [unroll], so only these
    // reach Skia loop-free today.
    public static TheoryData<string> UnrolledShapes =>
        ["carried", "nested", "step2", "down", "twoCarried", "unconditional"];

    /// <summary>
    /// Pinning: an <c>[unroll]</c>ed constant-bound loop leaves no loop for SkSL to judge, converts
    /// today and renders the HLSL's math. A for-header rewrite must not change that path.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnrolledShapes))]
    public void UnrolledLoop_ConvertsToLoopFreeSksl_ThatRendersTheHlslMath(string shape)
    {
        string sksl = Convert(Shapes[shape].Body.Replace("{U}", "[unroll]", StringComparison.Ordinal));

        sksl.ShouldNotContain("for (", Case.Sensitive);
        AssertRendersExpected(sksl, Shapes[shape].Expected);
    }

    public static TheoryData<string, bool> LoopShapes()
    {
        var data = new TheoryData<string, bool>();
        foreach (string shape in Shapes.Keys)
            data.Add(shape, false);
        // [unroll] that DXC does not honor still reaches the mapper as a loop.
        data.Add("continue", true);
        data.Add("break", true);
        data.Add("floatIndex", true);
        return data;
    }

    /// <summary>
    /// Issue #545: a loop that reaches SkSL as a loop converts to a header Skia accepts (only the
    /// index update in the increment clause) and renders the HLSL's math, including loops with
    /// <c>continue</c>, <c>break</c>, nesting, several loop-carried values, any step and a float
    /// index.
    /// </summary>
    [Theory]
    [MemberData(nameof(LoopShapes))]
    public void Loop_ConvertsToAHeaderSkiaAccepts_AndRendersTheHlslMath(string shape, bool unroll)
    {
        string sksl = Convert(Shapes[shape].Body.Replace("{U}", unroll ? "[unroll]" : "", StringComparison.Ordinal));

        sksl.ShouldContain("for (", Case.Sensitive);
        AssertRendersExpected(sksl, Shapes[shape].Expected);
    }

    /// <summary>The issue's own shader (Outline.slang) with its two <c>[unroll]</c> lines removed.</summary>
    [Fact]
    public void IssueOutline_WithoutUnroll_KeepsTheLoops_WithOnlyTheIndexUpdateInEachHeader()
    {
        var converted = ShaderConverter.ConvertToSksl(
            OutlineSlang.Replace("[unroll]", "", StringComparison.Ordinal),
            new SkslConvertOptions { SourceName = "Outline.slang" }, "Outline.slang");
        converted.IsSuccess.ShouldBeTrue(
            converted.IsFailure ? string.Join(" | ", converted.Error.Select(e => $"{e.Code}: {e.Message}")) : "");
        string sksl = converted.Value.SkslText;

        var headers = System.Text.RegularExpressions.Regex.Matches(sksl, @"for \((?<init>[^;]*);(?<cond>[^;]*);(?<incr>[^)]*)\)");
        headers.Count.ShouldBe(2, sksl);
        foreach (System.Text.RegularExpressions.Match h in headers)
            h.Groups["incr"].Value.ShouldMatch(@"^\s*_\d+\+\+\s*$", $"header '{h.Value}' still carries more than the index update\n{sksl}");

        using SKRuntimeEffect? effect = SKRuntimeEffect.CreateShader(sksl, out string errors);
        effect.ShouldNotBeNull($"Skia's own compiler rejected the emission:\n{errors}\n--- SkSL ---\n{sksl}");
        errors.ShouldBeNullOrEmpty();
    }

    [Fact]
    public void IssueOutline_RendersTheSameWithAndWithoutUnroll()
    {
        string Convert(string source)
        {
            var converted = ShaderConverter.ConvertToSksl(source, new SkslConvertOptions { SourceName = "Outline.slang" }, "Outline.slang");
            converted.IsSuccess.ShouldBeTrue(
                converted.IsFailure ? string.Join(" | ", converted.Error.Select(e => $"{e.Code}: {e.Message}")) : "");
            return converted.Value.SkslText;
        }

        SKBitmap Render(string sksl)
        {
            using SKRuntimeEffect? effect = SKRuntimeEffect.CreateShader(sksl, out string errors);
            effect.ShouldNotBeNull($"{errors}\n--- SkSL ---\n{sksl}");
            using var child = new SKBitmap(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul));
            child.Erase(SKColors.Transparent);
            foreach ((int x, int y, byte a) in Texels)
                child.SetPixel(x, y, new SKColor(a, a, a, a));
            using SKShader childShader = child.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
            var uniforms = new SKRuntimeEffectUniforms(effect)
            {
                ["TexelSize"] = new[] { 1f / Size, 1f / Size },
                ["OutlineRed"] = 255f, ["OutlineGreen"] = 64f, ["OutlineBlue"] = 0f,
                ["Thickness"] = 2f, ["PixelSize"] = 1f,
                [SkslGlslMapper.ResolutionUniform] = new[] { (float)Size, Size },
                [SkslGlslMapper.ColorUniform] = new[] { 1f, 1f, 1f, 1f },
            };
            var children = new SKRuntimeEffectChildren(effect) { ["SpriteTexture"] = childShader };
            using SKShader shader = effect.ToShader(uniforms, children);
            var bitmap = new SKBitmap(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(bitmap);
            using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
            canvas.DrawRect(new SKRect(0, 0, Size, Size), paint);
            return bitmap;
        }

        using SKBitmap unrolled = Render(Convert(OutlineSlang));
        using SKBitmap looped = Render(Convert(OutlineSlang.Replace("[unroll]", "", StringComparison.Ordinal)));

        int outlined = 0;
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                SKColor a = unrolled.GetPixel(x, y), b = looped.GetPixel(x, y);
                if (a.Green == 64 && a.Alpha == 255)
                    outlined++;
                Math.Max(Math.Max(Math.Abs(a.Red - b.Red), Math.Abs(a.Green - b.Green)),
                         Math.Max(Math.Abs(a.Blue - b.Blue), Math.Abs(a.Alpha - b.Alpha)))
                    .ShouldBeLessThanOrEqualTo(Tolerance, $"pixel ({x},{y}): unrolled {a}, looped {b}");
            }
        }
        outlined.ShouldBeGreaterThan(0, "test bug: no outline pixel rendered, so the comparison proves nothing");
    }

    [Theory]
    [InlineData("[branch]")]
    [InlineData("[flatten]")]
    public void BranchAttribute_ConvertsWithoutSpirvCrossHintMacros(string attribute)
    {
        string sksl = Convert(attribute + " if (Reach > 1.0) { acc = S(uv, float2(1, 0)); }");

        sksl.ShouldNotContain("SPIRV_CROSS", Case.Sensitive);
        sksl.ShouldNotContain("#", Case.Sensitive);
        AssertRendersExpected(sksl, (x, y) => A(x + 1, y));
    }

    // The two mapper-level cases below are shapes SPIRV-Cross is not known to emit; built by hand
    // so the refusal is pinned.
    private const string GlslHead = "#version 450\nlayout(location = 0) out vec4 out_var_SV_Target;\nvoid main()\n{\n    float a;\n    float b;\n    a = 0.0;\n";
    private const string GlslTail = "    out_var_SV_Target = vec4(a);\n}\n";

    [Fact]
    public void Mapper_MovesEveryCarriedCopyToTheBodyEnd_AndBeforeEachContinueOfThisLoopOnly()
    {
        string glsl = GlslHead +
            "    float c;\n    float d;\n" +
            "    for (int i = 0; i < 4; a = b, c = d, i++)\n    {\n" +
            "        if (a > 1.0)\n        {\n            b = a;\n            continue;\n        }\n" +
            "        for (int j = 0; j < 2; j++)\n        {\n            if (c > 0.0)\n            {\n                continue;\n            }\n            d = c + 1.0;\n        }\n" +
            "        b = a + 1.0;\n    }\n" + GlslTail;

        var mapped = SkslGlslMapper.Map(glsl, [], new HashSet<string>(), "hand.glsl");
        mapped.IsSuccess.ShouldBeTrue(mapped.IsFailure ? string.Join(" | ", mapped.Error.Select(e => $"{e.Code}: {e.Message}")) : "");
        string sksl = mapped.Value.SkslText;

        sksl.ShouldContain("for (int i = 0; i < 4; i++)", Case.Sensitive);
        sksl.ShouldContain("b = a;\n            a = b; c = d; continue;", Case.Sensitive);
        sksl.ShouldContain("b = a + 1.0;\n        a = b; c = d;\n    }", Case.Sensitive);
        // The inner loop's continue belongs to the inner loop: it gets nothing.
        sksl.ShouldContain("{\n                continue;\n            }", Case.Sensitive);
        sksl.ShouldContain("for (int j = 0; j < 2; j++)", Case.Sensitive);
    }

    [Fact]
    public void Mapper_MovesCopiesFromBothSidesOfTheIndexUpdate_InOrder()
    {
        // SPIRV-Cross's shape for a loop with a break and two carried values.
        string glsl = GlslHead + "    float c;\n    float d;\n" +
            "    for (int i = 0; i < 4; a = b, i++, c = d)\n    {\n        b = a + 1.0;\n        d = c + float(i);\n    }\n" + GlslTail;

        var mapped = SkslGlslMapper.Map(glsl, [], new HashSet<string>(), "hand.glsl");
        mapped.IsSuccess.ShouldBeTrue(mapped.IsFailure ? string.Join(" | ", mapped.Error.Select(e => $"{e.Code}: {e.Message}")) : "");

        mapped.Value.SkslText.ShouldContain("for (int i = 0; i < 4; i++)", Case.Sensitive);
        mapped.Value.SkslText.ShouldContain("d = c + float(i);\n        a = b; c = d;\n    }", Case.Sensitive);
    }

    [Theory]
    [InlineData("if (b > 2.0) continue;", "if (b > 2.0) { a = b; continue; }\n        a = b;\n    }")]
    [InlineData("for (int j = 0; j < 2; j++) continue;", "for (int j = 0; j < 2; j++) continue;\n        a = b;\n    }")]
    [InlineData("while (b > 100.0) continue;", "while (b > 100.0) continue;\n        a = b;\n    }")]
    public void Mapper_StillAppendsTheCopies_WhenTheBodyEndsWithAContinueThatDoesNotAlwaysRun(string last, string expected)
    {
        string glsl = GlslHead +
            "    for (int i = 0; i < 4; a = b, i++)\n    {\n        b = a + 1.0;\n        " + last + "\n    }\n" + GlslTail;

        var mapped = SkslGlslMapper.Map(glsl, [], new HashSet<string>(), "hand.glsl");
        mapped.IsSuccess.ShouldBeTrue(mapped.IsFailure ? string.Join(" | ", mapped.Error.Select(e => $"{e.Code}: {e.Message}")) : "");

        mapped.Value.SkslText.ShouldContain(expected, Case.Sensitive);
    }

    [Theory]
    [InlineData("for (int i = 0; i < 4; i++, a = float(i))\n    {\n        b = a + 1.0;\n    }\n", "i++, a = float(i)")]
    [InlineData("for (int i = 0; i < 4; a = b, b++)\n    {\n        b = a + 1.0;\n    }\n", "a = b, b++")]
    [InlineData("for (int i = 0; i < 4; )\n    {\n        b = a + 1.0;\n        a = b;\n    }\n", "for (int i = 0; i < 4; )")]
    [InlineData("int i = 0;\n    for (; i < 4; a = b, i++)\n    {\n        b = a + 1.0;\n    }\n    a = float(i);\n", "for (; i < 4; a = b, i++)")]
    public void Mapper_RefusesAForHeaderItCannotRewriteExactly(string loop, string named)
    {
        var mapped = SkslGlslMapper.Map(GlslHead + "    " + loop + GlslTail, [], new HashSet<string>(), "hand.glsl");

        mapped.IsFailure.ShouldBeTrue(mapped.IsSuccess ? mapped.Value.SkslText : "");
        var error = mapped.Error.Single();
        error.Code.ShouldBe("SD0616");
        error.Message.ShouldContain(named, Case.Sensitive);
    }

    // ---- Pins for the header rewrite itself, at mapper level. ----

    [Theory]
    // Already the accepted form: not one character moves, loop body included.
    [InlineData(
        "for (int i = 0; i < 4; i++)\n    {\n        if (a > 2.0)\n        {\n            continue;\n        }\n        a = a + 1.0;\n    }",
        "for (int i = 0; i < 4; i++)\n    {\n        if (a > 2.0)\n        {\n            continue;\n        }\n        a = a + 1.0;\n    }")]
    // A break skips the increment clause, so it gets no copies.
    [InlineData(
        "for (int i = 0; i < 4; a = b, i++)\n    {\n        if (a > 2.0)\n        {\n            break;\n        }\n        b = a + 1.0;\n    }",
        "for (int i = 0; i < 4; i++)\n    {\n        if (a > 2.0)\n        {\n            break;\n        }\n        b = a + 1.0;\n        a = b;\n    }")]
    // A swap: the copies are order-dependent.
    [InlineData(
        "float t;\n    for (int i = 0; i < 4; t = a, a = b, b = t, i++)\n    {\n        b = b + 1.0;\n    }",
        "for (int i = 0; i < 4; i++)\n    {\n        b = b + 1.0;\n        t = a; a = b; b = t;\n    }")]
    // The body already ends with this loop's own continue: nothing is appended after it.
    [InlineData(
        "for (int i = 0; i < 4; a = b, i++)\n    {\n        b = a + 1.0;\n        continue;\n    }",
        "for (int i = 0; i < 4; i++)\n    {\n        b = a + 1.0;\n        a = b; continue;\n    }")]
    // SPIRV-Cross declares the index above the loop: folded back in.
    [InlineData(
        "int i = 0;\n    for (; i < 4; a = b, i++)\n    {\n        b = a + 1.0;\n    }",
        "for (int i = 0; i < 4; i++)\n    {\n        b = a + 1.0;\n        a = b;\n    }")]
    [InlineData(
        "int i = 0;\n    for (; i < 4; i++)\n    {\n        a = a + 1.0;\n    }",
        "for (int i = 0; i < 4; i++)\n    {\n        a = a + 1.0;\n    }")]
    // Empty increment clause: the update at the end of the body moves into the header.
    [InlineData(
        "for (int i = 0; i < 4; )\n    {\n        a = a + 1.0;\n        i++;\n        continue;\n    }",
        "for (int i = 0; i < 4; i++)\n    {\n        a = a + 1.0;\n    }")]
    [InlineData(
        "int i = 0;\n    for (; i < 4; )\n    {\n        a = a + 1.0;\n        i += 2;\n        continue;\n    }",
        "for (int i = 0; i < 4; i += 2)\n    {\n        a = a + 1.0;\n    }")]
    public void Mapper_ForHeaderRewrite_EmitsExactly(string loop, string expected)
    {
        var mapped = SkslGlslMapper.Map(GlslHead + "    " + loop + "\n" + GlslTail, [], new HashSet<string>(), "hand.glsl");
        mapped.IsSuccess.ShouldBeTrue(mapped.IsFailure ? string.Join(" | ", mapped.Error.Select(e => $"{e.Code}: {e.Message}")) : "");

        mapped.Value.SkslText.ShouldContain("    " + expected + "\n", Case.Sensitive);
    }

    [Theory]
    [InlineData("for (int i = 0; i < 4; a = b, i++)\n        b = a + 1.0;", "for (int i = 0; i < 4; a = b, i++)", "its body is not a braced block")]
    [InlineData("a = 0.0;\n    for (; a < 4.0; a = b)\n    {\n        b = a + 1.0;\n    }", "for (; a < 4.0; a = b)", "its init clause does not declare a loop index")]
    [InlineData("for (int i = 0; i < 4; )\n    {\n        b = a + 1.0;\n    }", "for (int i = 0; i < 4; )", "its increment clause is empty and the body does not end by advancing the index")]
    [InlineData("for (int i = 0; i < 4; )\n    {\n        if (a > 1.0)\n        {\n            continue;\n        }\n        i++;\n        continue;\n    }", "for (int i = 0; i < 4; )", "its increment clause is empty and another 'continue' in the body does not advance the index")]
    [InlineData("for (int i = 0; i < 4; a = b, b++)\n    {\n        b = a + 1.0;\n    }", "for (int i = 0; i < 4; a = b, b++)", "no clause of its increment is the update of the loop index 'i'")]
    [InlineData("for (int i = 0; i < 4; i = int(a), i++)\n    {\n        b = a + 1.0;\n    }", "for (int i = 0; i < 4; i = int(a), i++)", "another clause of its increment writes the loop index 'i'")]
    [InlineData("for (int i = 0; i < 4; i++, a = float(i))\n    {\n        b = a + 1.0;\n    }", "for (int i = 0; i < 4; i++, a = float(i))", "a clause after the update of the loop index 'i' reads the updated index")]
    [InlineData("for (float i = 0.0; i < 4.0; i += a, a = b)\n    {\n        b = a + 1.0;\n    }", "for (float i = 0.0; i < 4.0; i += a, a = b)", "a clause after the update of the loop index 'i' overwrites a value the update reads")]
    public void Mapper_Refusal_NamesTheHeaderAndTheReason(string loop, string header, string reason)
    {
        var mapped = SkslGlslMapper.Map(GlslHead + "    " + loop + "\n" + GlslTail, [], new HashSet<string>(), "hand.glsl");

        mapped.IsFailure.ShouldBeTrue(mapped.IsSuccess ? mapped.Value.SkslText : "");
        var error = mapped.Error.Single();
        error.Code.ShouldBe("SD0616");
        error.Message.ShouldBe(
            $"the loop header '{header}' cannot be converted: {reason}. SkSL (like GLSL ES 1.00 " +
            "Appendix A) allows only the loop index update in a for-loop's increment clause, and " +
            "this header could not be rewritten into that form without changing what the loop does, " +
            "so it is refused rather than guessed at. Please open an issue with the shader.");
    }

    /// <summary>SkSL forbids these loops themselves, so the message names the rule, not a failed conversion.</summary>
    [Theory]
    [InlineData(
        "for (int i = 0; i < 4; )\n    {\n        i += int(a);\n        a = a + 1.0;\n        i++;\n        continue;\n    }",
        "for (int i = 0; i < 4; )",
        "the loop body also writes the loop index 'i' before its last step. SkSL (like GLSL ES 1.00 Appendix A) does not allow the body to write the loop index")]
    [InlineData(
        "for (float f = 0.0; f < 4.0; )\n    {\n        float d = a;\n        a = d + 1.0;\n        f += max(d, 0.5);\n        continue;\n    }",
        "for (float f = 0.0; f < 4.0; )",
        "the step of the loop index 'f' reads 'd', which is declared in the loop body. SkSL (like GLSL ES 1.00 Appendix A) requires a constant step")]
    [InlineData(
        "for (int i = 0; i < 4; )\n    {\n        int c = 1, d = 1 + int(a);\n        a = a + 1.0;\n        i += d;\n        continue;\n    }",
        "for (int i = 0; i < 4; )",
        "the step of the loop index 'i' reads 'd', which is declared in the loop body. SkSL (like GLSL ES 1.00 Appendix A) requires a constant step")]
    public void Mapper_LoopSkslForbids_IsRefusedWithTheRule(string loop, string header, string reason)
    {
        var mapped = SkslGlslMapper.Map(GlslHead + "    " + loop + "\n" + GlslTail, [], new HashSet<string>(), "hand.glsl");

        mapped.IsFailure.ShouldBeTrue(mapped.IsSuccess ? mapped.Value.SkslText : "");
        var error = mapped.Error.Single();
        error.Code.ShouldBe("SD0616");
        error.Message.ShouldBe(
            $"the loop header '{header}' cannot be converted: {reason}. Rewrite the loop to advance " +
            "the index once per iteration by a constant.");
    }

    [Fact]
    public void IdentifierStartingWithFor_PassesThroughUnchanged()
    {
        // Pinning: a word that merely starts with "for" is not a loop keyword.
        const string fx = """
            float4 forward;
            float4 MainPS(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target { return forward * uv.x; }
            technique T { pass P { PixelShader = compile ps_3_0 MainPS(); } }
            """;
        string sksl = ConvertFx(fx);

        sksl.ShouldContain("uniform vec4 forward;", Case.Sensitive);
        sksl.ShouldContain("forward * _sd_uv.x", Case.Sensitive);
        using SKRuntimeEffect? effect = SKRuntimeEffect.CreateShader(sksl, out string errors);
        effect.ShouldNotBeNull($"{errors}\n--- SkSL ---\n{sksl}");
    }

    private const string OutlineSlang = """
        Texture2D SpriteTexture;
        SamplerState SpriteTextureSampler;
        float2 TexelSize;
        float OutlineRed;
        float OutlineGreen;
        float OutlineBlue;
        float Thickness = 1.0;
        float PixelSize;

        struct VertexShaderOutput
        {
            float4 Position : SV_POSITION;
            float4 Color : COLOR0;
            float2 TextureCoordinates : TEXCOORD0;
        };

        [shader("fragment")]
        float4 MainPS(VertexShaderOutput input) : COLOR0
        {
            float4 sprite = SpriteTexture.Sample(SpriteTextureSampler, input.TextureCoordinates);
            float reach = clamp(floor(Thickness + 0.5), 0.0, 8.0);
            float2 step = TexelSize * max(1.0, floor(PixelSize + 0.5));
            float neighborAlpha = 0.0;
            [unroll]
            for (int y = -8; y <= 8; y++)
            {
                [unroll]
                for (int x = -8; x <= 8; x++)
                {
                    float2 offset = float2(x, y);
                    float2 uv = input.TextureCoordinates + offset * step;
                    bool inside = uv.x >= 0.0 && uv.x <= 1.0 && uv.y >= 0.0 && uv.y <= 1.0;
                    if (inside && reach > 0.5 && abs(offset.x) <= reach && abs(offset.y) <= reach)
                    {
                        neighborAlpha = max(neighborAlpha, SpriteTexture.Sample(SpriteTextureSampler, uv).a);
                    }
                }
            }
            float3 color = float3(OutlineRed, OutlineGreen, OutlineBlue) / 255.0;
            float4 outline = float4(color, 1.0) * neighborAlpha;
            float4 result = sprite + outline * (1.0 - sprite.a);
            return result * input.Color;
        }
        """;

    internal static string Convert(string body) => ConvertFx(Prelude + body + Postlude);

    private static string ConvertFx(string fx)
    {
        var converted = SkslConverter.Convert(fx, new SkslConvertOptions { SourceName = "loop.fx" });
        converted.IsSuccess.ShouldBeTrue(
            converted.IsFailure ? string.Join(" | ", converted.Error.Select(e => $"{e.Code}: {e.Message}")) : "");
        return converted.Value.SkslText;
    }

    internal static void AssertRendersExpected(string sksl, Func<int, int, float> expected)
    {
        using SKRuntimeEffect? effect = SKRuntimeEffect.CreateShader(sksl, out string errors);
        effect.ShouldNotBeNull($"Skia's own compiler rejected the emission:\n{errors}\n--- SkSL ---\n{sksl}");

        using var childBitmap = new SKBitmap(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul));
        childBitmap.Erase(SKColors.Transparent);
        foreach ((int x, int y, byte a) in Texels)
            childBitmap.SetPixel(x, y, new SKColor(255, 255, 255, a));
        // Decal: a sample past the edge reads transparent, matching A() below.
        using SKShader child = childBitmap.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);

        var uniforms = new SKRuntimeEffectUniforms(effect)
        {
            ["TexelSize"] = new[] { 1f / Size, 1f / Size },
            ["Reach"] = Reach,
            [SkslGlslMapper.ResolutionUniform] = new[] { (float)Size, Size },
        };
        var children = new SKRuntimeEffectChildren(effect) { ["SpriteTexture"] = child };

        using SKShader shader = effect.ToShader(uniforms, children);
        using var bitmap = new SKBitmap(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src })
            canvas.DrawRect(new SKRect(0, 0, Size, Size), paint);

        int lit = 0, worst = 0;
        string worstAt = "";
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                byte want = (byte)Math.Round(Math.Clamp(expected(x, y), 0f, 1f) * 255);
                byte got = bitmap.GetPixel(x, y).Red;
                if (want > Tolerance)
                    lit++;
                int d = Math.Abs(got - want);
                if (d > worst) { worst = d; worstAt = $"({x},{y}) expected {want} rendered {got}"; }
            }
        }

        lit.ShouldBeGreaterThan(0, "test bug: the expectation is black everywhere, so it cannot tell a dropped loop from a working one");
        worst.ShouldBeLessThanOrEqualTo(Tolerance, $"worst pixel {worstAt}\n--- SkSL ---\n{sksl}");
    }

    private static float A(int x, int y)
    {
        foreach ((int tx, int ty, byte a) in Texels)
        {
            if (tx == x && ty == y)
                return a / 255f;
        }
        return 0f;
    }

    private static IEnumerable<int> Range(int from, int to) => Enumerable.Range(from, to - from + 1);

    /// <summary><c>acc = acc * 0.5 + s * 0.5</c> over the offsets, in order.</summary>
    private static float Fold(IEnumerable<int> offsets, Func<int, float> sample)
    {
        float acc = 0;
        foreach (int i in offsets)
            acc = acc * 0.5f + sample(i) * 0.5f;
        return acc;
    }
}
