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
