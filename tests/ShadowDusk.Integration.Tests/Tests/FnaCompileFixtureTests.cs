#nullable enable

using Shouldly;
using ShadowDusk.Compiler;
using ShadowDusk.Core;
using ShadowDusk.Core.Tests.Fx2;
using Xunit;

namespace ShadowDusk.Integration.Tests.Tests;

/// <summary>
/// Phase 39 integration coverage for the FNA fx_2_0 target: <c>.fx</c> source in,
/// D3D9 Effects Framework binary (<c>0xFEFF0901</c>, <c>.fxb</c>) out, via the real
/// pipeline (vkd3d-shader SM ≤ 3 backend + <c>Fx2EffectWriter</c>), validated with the
/// MojoShader-rule <see cref="Fx2BinaryValidator"/> (source-linked from
/// <c>ShadowDusk.Core.Tests</c>).
///
/// Evidence-ladder note (docs/the-purpose.md): these are rung 1 (compiles) and rung 2
/// (structurally well-formed per MojoShader's parse rules, calibrated against the real
/// fxc goldens in <c>tests/fixtures/golden/FNA/</c>). Real MojoShader parse (rung 3) and
/// real FNA render (rung 4) are NOT covered here — proxies, not the bar.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "Fidelity")] // also runs on the PR unit lane (folds the fidelity gate into the required build-and-test job)
[Trait("Platform", "FNA")]
public sealed class FnaCompileFixtureTests
{
    private static readonly TimeSpan CompileTimeout = TestBudget.Compile;

    // -------------------------------------------------------------------------
    // Helpers (FNA-specific: TestHelpers.CompileFixtureAsync is .mgfx-shaped, so
    // these call EffectCompiler in-process directly and return the raw Result)
    // -------------------------------------------------------------------------

    private static string GoldenPath(string fileName) =>
        Path.Combine(AppContext.BaseDirectory, "fixtures", "golden", "FNA", fileName);

    private static async Task<Result<CompiledShader, ShaderError[]>> CompileFnaFileAsync(
        string sourcePath, CancellationToken ct)
    {
        string source = await File.ReadAllTextAsync(sourcePath, ct);
        return await CompileFnaSourceAsync(source, sourcePath, ct);
    }

    private static async Task<Result<CompiledShader, ShaderError[]>> CompileFnaSourceAsync(
        string source, string? sourcePath, CancellationToken ct)
    {
        var options = new CompilerOptions
        {
            Target         = PlatformTarget.Fna,
            SourceFileName = sourcePath,
            AdditionalIncludePaths = sourcePath is null
                ? Array.Empty<string>()
                : new[] { Path.GetDirectoryName(sourcePath)! },
        };

        var compiler = new EffectCompiler();
        return await compiler.CompileAsync(source, options, ct);
    }

    private static string DescribeErrors(Result<CompiledShader, ShaderError[]> result) =>
        result.IsFailure
            ? string.Join(" | ", result.Error.Select(e => $"{e.Code}: {e.Message}"))
            : "<none>";

    // -------------------------------------------------------------------------
    // A. SM3 corpus — every fixture compiles to a MojoShader-parseable fx_2_0
    // -------------------------------------------------------------------------

    public static TheoryData<string> Sm3Corpus() => new()
    {
        // PS-only effects
        "Grayscale.fx",
        "Invert.fx",
        "Sepia.fx",
        "Saturate.fx",
        "Pixelated.fx",
        "Scanlines.fx",
        "Fading.fx",
        "Dots.fx",
        "Dissolve.fx",
        "TintShader.fx",
        "BasicShader.fx",
        "BlendShader.fx",
        "ClipShader.fx",
        "ClipShaderNew.fx",
        "ClipShaderSpriteTarget.fx",
        "MultiTexture.fx",
        "MultiTextureOverlay.fx",
        "SimpleLightShader.fx",
        "SpriteAlphaTest.fx",
        "Teleport.fx",
        // VS+PS effects
        "PolygonLight.fx",
        "VertexAndPixel.fx",
        "VsTransformColorTexture.fx",
        "FnaMultiPassStates.fx",
        // Project-owned example shaders (known provenance; legacy SM3 surface)
        "examples/ExBareSamplerTex2D.fx",
        "examples/ExSamplerStateUniform.fx",
        "examples/ExDualTexture.fx",
        "examples/ExLegacyTextureDiscard.fx",
        // Issue #106 regression set: relationals / ternaries / helper functions
        // / a for-loop relational in shader bodies (formerly misparsed as FX
        // annotations -> FX0001). See docs/test-shader-corpus.md.
        "examples/ExTernaryHelper.fx",
        "examples/ExRelationalThreshold.fx",
        "examples/ExRelationalBranch.fx",
        "examples/ExLoopRelational.fx",
        // Phase 45 FX pre-parser robustness — the all-runtime (SM3 / fx_2_0) subset
        // (B3 ColorWriteEnable mask, B8 register-before-sampler_state, B9 trailing
        // sampler annotation, B4 legacy texture < annotation >;, B6 VS ': COLOR'
        // return, B7 array-indexed relational + ternary-assign in a body). B2 and B5
        // (.Sample method) are SM4-only, so they are NOT here.
        "examples/ExColorWriteMask.fx",
        "examples/ExSamplerRegisterState.fx",
        "examples/ExSamplerAnnotation.fx",
        "examples/ExLegacyTextureAnnotation.fx",
        "examples/ExVsColorReturn.fx",
        "examples/ExArrayTernaryAssign.fx",
        // Phase 56 — vkd3d 2.0/2.1 closed the SM <= 3 gaps these sat behind: SM3 loops
        // (Sd0402UniformBoundedLoop's runtime-bounded for), the int-typed ternary in
        // clip((c < x) ? -1 : 1) (DeferredSprite, ForwardLighting) and enough register
        // pressure relief for the SM2 stock effects (BasicEffect, EnvironmentMapEffect).
        "examples/Sd0402UniformBoundedLoop.fx",
        "DeferredSprite.fx",
        "ForwardLighting.fx",
        "EnvironmentMapEffect.fx",
        // B10: a free uniform named 'noise' (a GLSL reserved word). The bug was
        // OpenGL-only (SPIRV-Cross rename); on FNA 'noise' is an ordinary SM3 const,
        // so the fx_2_0 path compiles it and binds it under its original name.
        "examples/ExReservedWordUniform.fx",
        // Third-party vendored corpus (Nez, MIT — see tests/fixtures/shaders/
        // third-party/Nez/{LICENSE,NOTICE.md} and docs/test-shader-corpus.md). Only
        // the ALL-RUNTIME subset (compiles on GL + DX + FNA) is folded into the SM3
        // census here; the DX/FNA-leaning vendored shaders (Crosshatch, Noise,
        // PaletteCycler, Reflection) are covered by ThirdPartyShaderCorpusTests on
        // their classified targets only.
        "third-party/Nez/Bevels.fx",
        "third-party/Nez/BloomCombine.fx",       // helper fn adjustSaturation()
        "third-party/Nez/BloomExtract.fx",
        "third-party/Nez/GaussianBlur.fx",       // literal-bounded for-loop over array uniforms
        "third-party/Nez/HeatDistortion.fx",     // 2nd sampler with AddressU/V=Wrap sampler_state
        "third-party/Nez/Letterbox.fx",          // VPOS screen-space + relational if
        "third-party/Nez/PixelGlitch.fx",        // helper fn hash11()
        "third-party/Nez/SpriteBlinkEffect.fx",
        "third-party/Nez/SpriteLines.fx",        // VPOS + float modulo, two techniques
        "third-party/Nez/Twist.fx",              // relational if(dist<radius) + sin/cos
        "third-party/Nez/Vignette.fx",
        // Phase 49 — Gum's own sample shaders (MIT — see third-party/Gum/{LICENSE,
        // NOTICE.md}). Only the all-runtime one is folded in here: Grayscale compiles
        // on GL + DX + FNA. KniInCode-Shader.fx is FNA-ONLY (legacy D3D9 effect syntax
        // the modern GL/DX path rejects) so it lives only in ThirdPartyShaderCorpusTests'
        // FnaShaders set, and Apos.Shapes is GL+DX only (no SM3/FNA profile branch).
        "third-party/Gum/MonoGameInCode-Grayscale.fx",
    };

    [FnaTheory]
    [MemberData(nameof(Sm3Corpus))]
    public async Task Corpus_Fna_CompilesToValidFx2Binary(string fx)
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        var result = await CompileFnaFileAsync(TestHelpers.FixturePath(fx), cts.Token);

        result.IsSuccess.ShouldBeTrue($"'{fx}' is in the SM ≤ 3 FNA corpus and must compile; errors: {DescribeErrors(result)}");

        Func<Fx2ParsedEffect> parse = () => Fx2BinaryValidator.Parse(result.Value.Data);
        Fx2ParsedEffect effect = Should.NotThrow(parse, $"'{fx}' must produce an fx_2_0 binary that satisfies every MojoShader parse rule");

        effect.Techniques.ShouldNotBeEmpty($"'{fx}' declares at least one technique");
        effect.Shaders.ShouldNotBeEmpty($"'{fx}' declares at least one compiled shader pass");

        foreach (Fx2ParsedShader shader in effect.Shaders)
        {
            uint kind = shader.VersionToken >> 16;
            (kind is 0xFFFF or 0xFFFE).ShouldBeTrue($"shader version token 0x{shader.VersionToken:X8} in '{fx}' must be a D3D9 " +
                         "pixel (0xFFFF) or vertex (0xFFFE) token stream");
            (shader.VersionToken & 0xFFFF).ShouldBeLessThanOrEqualTo(0x0300u, customMessage: $"shader version token 0x{shader.VersionToken:X8} in '{fx}' must be SM ≤ 3 " +
                         "(MojoShader's hard ceiling)");
        }
    }

    // -------------------------------------------------------------------------
    // A2. Multi-pass / multi-technique structure — FnaMultiPassStates.fx is the
    //     one fixture combining two techniques, a two-pass technique, in-pass
    //     render states, a VS+PS pass, a float4 uniform, and a sampler→texture
    //     binding; pin the full validator-observed structure.
    // -------------------------------------------------------------------------

    [FnaFact]
    public async Task FnaMultiPassStates_Fna_StructureRoundTripsThroughValidator()
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        var result = await CompileFnaFileAsync(
            TestHelpers.FixturePath("FnaMultiPassStates.fx"), cts.Token);
        result.IsSuccess.ShouldBeTrue($"errors: {DescribeErrors(result)}");

        Fx2ParsedEffect effect = Fx2BinaryValidator.Parse(result.Value.Data);

        // Two techniques, declared names, source order.
        effect.Techniques.Select(t => t.Name).ShouldBe(new[] {"MultiPass", "SinglePass"});
        // The first technique declares two passes, in source order.
        effect.Techniques[0].Passes.Select(p => p.Name).ShouldBe(new[] {"Blend", "Solid"});
        effect.Techniques[1].Passes.Select(p => p.Name).ShouldBe(new[] { "Only" });

        // The state-bearing pass: render states in the D3D9 value domain
        // (docs/fx2-binary-format.md §8.2) plus both shader-binding states.
        Fx2ParsedPass blend = effect.Techniques[0].Passes[0];
        blend.States
            .Where(s => s.DwordValue is not null)
            .Select(s => (s.Operation, s.DwordValue!.Value))
            .ShouldBe(new[]
            {
                (13, 1u), // AlphaBlendEnable = TRUE   → D3DRS_ALPHABLENDENABLE, TRUE
                (6, 5u),  // SrcBlend  = SRCALPHA      → D3DRS_SRCBLEND,  D3DBLEND_SRCALPHA
                (7, 6u),  // DestBlend = INVSRCALPHA   → D3DRS_DESTBLEND, D3DBLEND_INVSRCALPHA
                (8, 1u),  // CullMode  = NONE          → D3DRS_CULLMODE,  D3DCULL_NONE
            }, ignoreOrder: true, customMessage: "each in-pass render state must arrive as its (op, D3D9 value) pair");
        blend.States.Where(s => s.Operation == 146).ShouldHaveSingleItem("the pass compiles a vertex shader (VertexShader state)");
        blend.States.Where(s => s.Operation == 147).ShouldHaveSingleItem("the pass compiles a pixel shader (PixelShader state)");
        // Full deterministic state order: render states first (the large-object shader
        // records back-reference the 146/147 state indices, so shader states come last).
        blend.States.Select(s => s.Operation).ShouldBe(new[] {13, 6, 7, 8, 146, 147});

        // The other passes are PS-only and state-free.
        effect.Techniques[0].Passes[1].States.Select(s => s.Operation).ShouldBe(new[] { 147 });
        effect.Techniques[1].Passes[0].States.Select(s => s.Operation).ShouldBe(new[] { 147 });

        // Sampler→texture name map (the usage==1 large-object record).
        effect.SamplerTextureMap.Count().ShouldBe(1);
        effect.SamplerTextureMap["TexSampler"].ShouldBe("SceneTexture");

        // One embedded shader object per compiled pass-stage binding, no sharing:
        // Blend (VS+PS) + Solid (PS) + Only (PS) = 4.
        effect.Shaders.Count().ShouldBe(4, customMessage: "every pass-stage binding embeds its own shader object");
        effect.Shaders.Count(s => s.Stage == ShaderStage.Vertex).ShouldBe(1);
        effect.Shaders.Count(s => s.Stage == ShaderStage.Pixel).ShouldBe(3);
    }

    // -------------------------------------------------------------------------
    // B. Determinism — same source, two compiler instances, byte-identical bytes
    // -------------------------------------------------------------------------

    // Grayscale = the simplest PS-only case; FnaMultiPassStates = the structural worst
    // case (two techniques, two passes, VS+PS, in-pass states, sampler→texture map) —
    // exactly where dictionary-order or emission-order nondeterminism would hide.
    [FnaTheory]
    [InlineData("Grayscale.fx")]
    [InlineData("FnaMultiPassStates.fx")]
    public async Task Corpus_Fna_CompiledTwice_IsByteIdentical(string fx)
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        string path = TestHelpers.FixturePath(fx);
        var first  = await CompileFnaFileAsync(path, cts.Token);
        var second = await CompileFnaFileAsync(path, cts.Token);

        first.IsSuccess.ShouldBeTrue($"errors: {DescribeErrors(first)}");
        second.IsSuccess.ShouldBeTrue($"errors: {DescribeErrors(second)}");

        second.Value.Data.ShouldBe(first.Value.Data, customMessage: "same shader source + same target must produce byte-identical output " +
                     "(Core Design Constraint 3: ShadowDusk's own determinism)");
    }

    // -------------------------------------------------------------------------
    // C. Golden structural cross-check (rung-2 calibration) — our .fxb vs fxc's
    // -------------------------------------------------------------------------

    [FnaTheory]
    [InlineData("minimal")]
    [InlineData("textured")]
    [InlineData("matrix")] // Phase 40: square float4x4 — the typedef dims-order calibration
    public async Task Golden_Fna_OutputStructurallyEquivalentToFxc(string name)
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        var result = await CompileFnaFileAsync(GoldenPath($"{name}.fx"), cts.Token);
        result.IsSuccess.ShouldBeTrue($"golden source '{name}.fx' must compile for FNA; errors: {DescribeErrors(result)}");

        byte[] goldenBytes = await File.ReadAllBytesAsync(GoldenPath($"{name}.fxb"), cts.Token);
        Fx2ParsedEffect ours   = Fx2BinaryValidator.Parse(result.Value.Data);
        Fx2ParsedEffect golden = Fx2BinaryValidator.Parse(goldenBytes);

        // Structural equivalence, never byte equality — different compilers (vkd3d vs fxc)
        // legitimately produce different bytecode and layout (docs/the-purpose.md).
        ours.Parameters.Select(p => (p.Name, p.Class, p.Type)).ShouldBe(
            golden.Parameters.Select(p => (p.Name, p.Class, p.Type)), ignoreOrder: true, customMessage: "the parameter table (name/class/type) must match fxc's so FNA binds identically");

        ours.Techniques.Select(t => t.Name).ShouldBe(
            golden.Techniques.Select(t => t.Name), customMessage: "technique names and order must match fxc's");

        for (int t = 0; t < golden.Techniques.Count; t++)
        {
            Fx2ParsedTechnique ot = ours.Techniques[t];
            Fx2ParsedTechnique gt = golden.Techniques[t];

            ot.Passes.Select(p => p.Name).ShouldBe(
                gt.Passes.Select(p => p.Name), customMessage: $"pass names of technique '{gt.Name}' must match fxc's");

            for (int p = 0; p < gt.Passes.Count; p++)
            {
                ot.Passes[p].States.Select(s => s.Operation).ShouldBe(
                    gt.Passes[p].States.Select(s => s.Operation), ignoreOrder: true, customMessage: $"pass '{gt.Passes[p].Name}' must carry the same state operations as fxc's output");
            }
        }

        ours.SamplerTextureMap.ShouldBe(golden.SamplerTextureMap, ignoreOrder: true, customMessage: "the sampler→texture name map drives FNA's texture binding and must match fxc's");

        ours.Shaders.Select(s => (s.Stage, s.VersionToken)).ShouldBe(
            golden.Shaders.Select(s => (s.Stage, s.VersionToken)), ignoreOrder: true, customMessage: "the same shader stages at the same SM versions must be embedded " +
                     "(the literal ps_2_0 profile in the source is honored as written)");
    }

    /// <summary>
    /// Initializer defaults must survive to the FNA runtime: every numeric parameter's value blob in
    /// ShadowDusk's <c>.fxb</c> must equal, byte for byte, the blob <c>D3DCompile fx_2_0</c> (fxc)
    /// writes for the same source.
    ///
    /// <para>Before this fix the writer emitted zeros for every matrix and array default (only
    /// scalars and vectors were propagated), so <c>float2x2 M = 0.5 * I</c> read as zero in real FNA
    /// and <c>float4 Colors[2] = {red, green}</c> read as two zero vectors, where fxc's build reads
    /// the initializers. The fixtures in <c>fixtures/golden/FNA/defaults</c> cover every matrix shape
    /// (2x2, 3x3, 4x4, row_major), arrays of scalars, vectors, int, bool and matrices; the goldens
    /// are the <c>d3dcompiler_47</c> fx_2_0 oracle's output (the path proven byte-identical to
    /// <c>fxc.exe</c>) of the same <c>.fx</c> files with <c>#define OPENGL 1</c> prepended, as the
    /// <c>validation/FnaValidation</c> reference arm does. Real-engine proof: the
    /// <c>FnaValidation -- defaults</c> gate.</para>
    /// </summary>
    [FnaTheory]
    [InlineData("DefaultsTint")]
    [InlineData("DefaultsScale")]
    [InlineData("DefaultsVec2Mat2")]
    [InlineData("DefaultsIntBool")]
    [InlineData("DefaultsArray")]
    [InlineData("DefaultsMatrices")]
    [InlineData("DefaultsArrays")]
    [InlineData("DefaultsNoInit")]
    public async Task Golden_Fna_InitializerDefaultBlobsEqualFxcByteForByte(string name)
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        var result = await CompileFnaFileAsync(GoldenPath($"defaults/{name}.fx"), cts.Token);
        result.IsSuccess.ShouldBeTrue($"fixture '{name}.fx' must compile for FNA; errors: {DescribeErrors(result)}");

        Fx2ParsedEffect ours = Fx2BinaryValidator.Parse(result.Value.Data);
        Fx2ParsedEffect golden = Fx2BinaryValidator.Parse(
            await File.ReadAllBytesAsync(GoldenPath($"defaults/{name}.fxb"), cts.Token));

        var goldenNumeric = golden.Parameters.Where(p => p.NumericBytes is not null).ToList();
        goldenNumeric.ShouldNotBeEmpty("the fixture must declare numeric parameters");

        foreach (Fx2ParsedParameter expected in goldenNumeric)
        {
            Fx2ParsedParameter actual = ours.Parameters.Single(p => p.Name == expected.Name);

            actual.NumericBytes.ShouldBe(expected.NumericBytes,
                $"parameter '{expected.Name}' default value blob must equal fxc's, byte for byte");
            (actual.Type, actual.Rows, actual.Columns, actual.Elements).ShouldBe(
                (expected.Type, expected.Rows, expected.Columns, expected.Elements),
                $"parameter '{expected.Name}' shape must match fxc's (type, rows, columns, elements)");
        }

        // Non-vacuous: apart from the no-initializer control, fxc's blobs carry real data, so the
        // byte comparison above cannot pass on two all-zero blobs.
        if (name != "DefaultsNoInit")
            goldenNumeric.ShouldContain(p => p.NumericBytes!.Any(b => b != 0),
                "the oracle's blobs must be non-zero or this test proves nothing");
    }

    /// <summary>
    /// A sampler parameter's <c>D3DXPARAMETER_TYPE</c> comes from what the source DECLARED, which
    /// is `fxc`'s rule and what FNA binds against.
    ///
    /// <para>vkd3d infers a dimensioned type from how the sampler is USED instead, so a bare
    /// <c>sampler s0</c> read with <c>tex2D</c> came back as <c>SAMPLER2D</c> (12) where `fxc`
    /// records <c>SAMPLER</c> (10). The bare-<c>sampler</c> arm is pinned against a real `fxc`
    /// golden by <see cref="Golden_Fna_OutputStructurallyEquivalentToFxc"/> ("textured"), which is
    /// what caught the divergence; this theory covers the dimensioned arms, which have no golden.
    /// </para>
    /// </summary>
    [FnaTheory]
    // The DISCRIMINATING pair: identical tex2D usage, different declaration, so a
    // usage-inferred type would collapse both to SAMPLER2D. This is the actual bug.
    [InlineData("sampler", "tex2D(s0, uv)", 10)]                    // D3DXPT_SAMPLER
    [InlineData("sampler2D", "tex2D(s0, uv)", 12)]                  // D3DXPT_SAMPLER2D
    // The remaining rows of the mapping table. These must sample through their own
    // intrinsic (tex2D on a 3D/cube sampler is a type error), so they pin the table, not
    // the declaration-vs-usage distinction.
    [InlineData("sampler3D", "tex3D(s0, float3(uv, 0))", 13)]       // D3DXPT_SAMPLER3D
    [InlineData("samplerCUBE", "texCUBE(s0, float3(uv, 0))", 14)]   // D3DXPT_SAMPLERCUBE
    public async Task SamplerParameter_IsTypedFromTheDeclaration_NotFromUsage(
        string declaredType, string sampleExpression, int expectedType)
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        string source = $$"""
            texture t;
            {{declaredType}} s0 = sampler_state { Texture = <t>; MipFilter = LINEAR; };
            float4 PSMain(float2 uv : TEXCOORD0) : COLOR { return {{sampleExpression}}; }
            technique T { pass P { PixelShader = compile ps_2_0 PSMain(); } }
            """;

        var result = await CompileFnaSourceAsync(source, sourcePath: null, cts.Token);
        result.IsSuccess.ShouldBeTrue($"a '{declaredType}' declaration must compile for FNA; errors: {DescribeErrors(result)}");

        Fx2ParsedEffect effect = Fx2BinaryValidator.Parse(result.Value.Data);
        Fx2ParsedParameter sampler = effect.Parameters.Single(p => p.Name == "s0");

        sampler.Class.ShouldBe(4, "a sampler is an OBJECT-class parameter");
        sampler.Type.ShouldBe(expectedType,
            $"'{declaredType} s0' must be recorded as D3DXPARAMETER_TYPE {expectedType} — the DECLARED " +
            "type, as fxc records it, not the type vkd3d infers from the tex2D usage");
    }

    // -------------------------------------------------------------------------
    // D. Failure paths — SM4-style sources fail loudly, never silently degrade
    // -------------------------------------------------------------------------

    // Plain [Fact], NOT [FnaFact]: the profile policy fires BEFORE any vkd3d call
    // (ResolveFnaProfile precedes the compile), so this failure path needs no native
    // and must stay covered on vkd3d-less machines and in CI.
    [Fact]
    public async Task Textured_Fna_LiteralSm4Profile_FailsWithSd0300()
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        // The root textured.fx declares literal `compile vs_4_0` / `compile ps_4_0` —
        // above MojoShader's vs_3_0/ps_3_0 ceiling, so the FNA profile policy rejects it.
        var result = await CompileFnaFileAsync(TestHelpers.FixturePath("textured.fx"), cts.Token);

        result.IsFailure.ShouldBeTrue("a literal SM4+ profile under the FNA target must fail loudly, not silently degrade");
        result.Error.ShouldContain(e => e.Code == "SD0300", $"the documented FNA profile-policy error is SD0300; got: {DescribeErrors(result)}");
        result.Error.First(e => e.Code == "SD0300").Message.ShouldContain("Shader Model 2–3", Case.Sensitive, "the diagnostic must tell the user what the FNA target supports (SM1 is " +
                     "rejected too — vkd3d 2.1 SM1 gaps; never validated)");
    }

    // Plain [Fact] — same rationale as above: fails before vkd3d.
    [Fact]
    public async Task LiteralLevel91Profile_Fna_FailsWithSd0300()
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        // ps_4_0_level_9_1 (the MonoGame Reach profile) is NOT in KnownProfiles, but its
        // SM major digit is 4 — the FNA profile policy is a shape test precisely so such
        // literals still classify as SM4+ and fail loudly instead of silently downgrading.
        // The body is plain D3D9-style HLSL: only the profile token is at issue.
        const string source = """
            float4 PSMain() : COLOR
            {
                return float4(1, 1, 1, 1);
            }

            technique T
            {
                pass P
                {
                    PixelShader = compile ps_4_0_level_9_1 PSMain();
                }
            }
            """;

        var result = await CompileFnaSourceAsync(source, sourcePath: null, cts.Token);

        result.IsFailure.ShouldBeTrue("a literal ps_4_0_level_9_1 profile is above MojoShader's SM3 ceiling");
        result.Error.ShouldContain(e => e.Code == "SD0300", $"the documented FNA profile-policy error is SD0300; got: {DescribeErrors(result)}");
        result.Error.First(e => e.Code == "SD0300").Message.ShouldContain("ps_4_0_level_9_1", Case.Sensitive, "the diagnostic must name the offending profile as written");
    }

    [FnaFact]
    public async Task DuplicateRenderStateKey_Fna_LastAssignmentWins()
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        // fxc semantics: assigning the same state twice in a pass is legal and the last
        // assignment wins (CW = D3DCULL_CW = 2, then NONE = D3DCULL_NONE = 1).
        const string source = """
            float4 PSMain() : COLOR
            {
                return float4(0, 0, 1, 1);
            }

            technique T
            {
                pass P
                {
                    CullMode = CW;
                    CullMode = NONE;
                    PixelShader = compile ps_2_0 PSMain();
                }
            }
            """;

        var result = await CompileFnaSourceAsync(source, sourcePath: null, cts.Token);

        result.IsSuccess.ShouldBeTrue($"a duplicated render-state key must compile (last wins, fxc semantics); " +
                     $"errors: {DescribeErrors(result)}");

        Fx2ParsedPass pass = Fx2BinaryValidator.Parse(result.Value.Data).Techniques[0].Passes[0];
        var cullStates = pass.States.Where(s => s.Operation == 8).ToList();
        cullStates.Count().ShouldBe(1, customMessage: "the duplicated CullMode must collapse to one state record");
        cullStates[0].DwordValue.ShouldBe(1u, customMessage: "the LAST assignment (NONE = D3DCULL_NONE = 1) wins, not CW (2)");
    }

    // Fixtures that sit past what vkd3d implements for SM ≤ 3: a vector store through a
    // runtime index (ParameterTypes.fx) and SM2 register pressure (SkinnedEffect.fx).
    //
    // The contract pinned here is the loud-failure half: the compile FAILS (never silently
    // degrades or substitutes a compiler) and the diagnostic names the offending source
    // file. vkd3d's own message comes through verbatim with a real line, and since issue
    // #202 that line is the author's rather than vkd3d's drifted one —
    // FnaDiagnosticLocationTests pins the exact location on these same two fixtures.
    //
    // The cases move when the pin does. vkd3d 2.1 implemented SM3 loops and the int-typed
    // ternary in `clip((c < x) ? -1 : 1)`, so DeferredSprite.fx, ForwardLighting.fx and the
    // Apos.Shapes revisions moved out of here and into the compiling corpus.
    [FnaTheory]
    [InlineData("third-party/MonoGame/ParameterTypes.fx")]
    [InlineData("SkinnedEffect.fx")]
    public async Task UnsupportedSm3Construct_Fna_FailsLoudlyOnVkd3dGap(string fx)
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        var result = await CompileFnaFileAsync(TestHelpers.FixturePath(fx), cts.Token);

        result.IsFailure.ShouldBeTrue($"'{fx}' sits past what vkd3d implements at SM ≤ 3");
        result.Error.ShouldNotBeEmpty("the failure must surface diagnostics");
        result.Error.ShouldContain(e => Path.GetFileName(e.File) == Path.GetFileName(fx), "the diagnostic must name the offending source file");
        result.Error.ShouldAllBe(e => !string.IsNullOrWhiteSpace(e.Message), customMessage: "every surfaced error must carry a message, not be swallowed");
    }

    [FnaFact]
    public async Task InlineSm4StyleSource_Fna_FailsLoudly()
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        // SM4-style HLSL (Texture2D + SamplerState + .Sample) with a literal ps_4_0
        // profile: the FNA target must reject it outright.
        const string sm4Source = """
            Texture2D t;
            SamplerState s;

            float4 PSMain(float2 uv : TEXCOORD0) : SV_Target
            {
                return t.Sample(s, uv);
            }

            technique T
            {
                pass P
                {
                    PixelShader = compile ps_4_0 PSMain();
                }
            }
            """;

        var result = await CompileFnaSourceAsync(sm4Source, sourcePath: null, cts.Token);

        result.IsFailure.ShouldBeTrue("SM4-style source must fail loudly under the FNA target, never silently degrade");
        result.Error.ShouldNotBeEmpty("the failure must carry diagnostics");
    }

    [FnaFact]
    public async Task InlineTextureObjectAtPs30_Fna_FailsLoudlyAsSD0303()
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        // Issue #230: the same DX10-style texture object, but at a legal SM3 profile. vkd3d
        // accepts it and folds the pair into one texture-typed "s+t" sampler; written as-is
        // that effect crashed real FNA on the first draw ("Unhandled sampler state!"), and
        // fxc /T fx_2_0 refuses the source outright. It must fail at compile time instead.
        const string source = """
            Texture2D t;
            SamplerState s;

            float4 PSMain(float2 uv : TEXCOORD0) : COLOR0
            {
                return t.Sample(s, uv);
            }

            technique T
            {
                pass P
                {
                    PixelShader = compile ps_3_0 PSMain();
                }
            }
            """;

        var result = await CompileFnaSourceAsync(source, sourcePath: null, cts.Token);

        result.IsFailure.ShouldBeTrue("a texture object at ps_3_0 must not ship an effect FNA crashes on");
        ShaderError error = result.Error.ShouldHaveSingleItem();
        error.Code.ShouldBe("SD0303");
        error.Message.ShouldContain("t.Sample(s, ...)", Case.Sensitive);
        error.Message.ShouldContain("sampler2D s = sampler_state { Texture = <t>; }", Case.Sensitive);
        error.Message.ShouldContain("tex2D(s, uv)", Case.Sensitive);
        error.Line.ShouldBe(6, "located at the sampling call");
    }

    [FnaTheory]
    [InlineData("Texture2D", "t.SampleLevel(s, uv, 0)", "tex2Dlod(s,")]
    [InlineData("Texture2D", "t.SampleGrad(s, uv, ddx(uv), ddy(uv))", "tex2Dgrad(s,")]
    [InlineData("TextureCube", "t.Sample(s, float3(uv, 1))", "texCUBE(s, uv)")]
    [InlineData("Texture3D", "t.Sample(s, float3(uv, 0.5))", "tex3D(s, uv)")]
    public async Task InlineTextureObjectShapes_Fna_SD0303AdviceMatchesTheShape(string type, string call, string advice)
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        string source = $$"""
            {{type}} t;
            SamplerState s;

            float4 PSMain(float2 uv : TEXCOORD0) : COLOR0
            {
                return {{call}};
            }

            technique T { pass P { PixelShader = compile ps_3_0 PSMain(); } }
            """;

        var result = await CompileFnaSourceAsync(source, sourcePath: null, cts.Token);

        result.IsFailure.ShouldBeTrue();
        ShaderError error = result.Error.ShouldHaveSingleItem();
        error.Code.ShouldBe("SD0303");
        error.Message.ShouldContain(advice, Case.Sensitive);
        error.Line.ShouldBe(6);
    }

    // -------------------------------------------------------------------------
    // E. CTAB-binding sanity — the MojoShader strcmp-bind invariant, asserted
    //    explicitly for documentation value (the validator also enforces it)
    // -------------------------------------------------------------------------

    [FnaFact]
    public async Task TintShader_Fna_CtabConstantsBindToParametersByExactName()
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        // TintShader.fx has a float4 uniform (TintColor) and a texture+sampler pair —
        // both CTAB constant kinds (FLOAT4 and SAMPLER register sets).
        var result = await CompileFnaFileAsync(TestHelpers.FixturePath("TintShader.fx"), cts.Token);
        result.IsSuccess.ShouldBeTrue($"errors: {DescribeErrors(result)}");

        Fx2ParsedEffect effect = Fx2BinaryValidator.Parse(result.Value.Data);

        var parameterNames = effect.Parameters.Select(p => p.Name).ToList();
        foreach (Fx2ParsedShader shader in effect.Shaders)
        {
            shader.CtabConstantNames.ShouldBeSubsetOf(parameterNames, customMessage: "MojoShader binds every CTAB constant to an effect parameter by exact " +
                         "strcmp name match — a miss is release-mode memory corruption in FNA");
        }
    }

    // -------------------------------------------------------------------------
    // F. Negative state values through the FULL FNA path (lexer fix): the lexer
    //    historically swallowed '-' (no Minus token), so 'DepthBias = -0.5;'
    //    silently compiled as 0.5 and 'MipMapLodBias = -2;' as 2 — wrong bytes
    //    in the shipped .fxb.
    // -------------------------------------------------------------------------

    // D3DRS_DEPTHBIAS / D3DSAMP_MIPMAPLODBIAS op numbers in the fx_2_0 state
    // records (docs/fx2-binary-format.md; mirrored from Fx2EffectBuilder).
    private const int RsDepthBiasOp     = 98;
    private const int OpMipMapLodBiasOp = 172;

    [FnaFact]
    public async Task NegativeStateValues_Fna_SurviveIntoTheFx2Binary()
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        const string source = """
            texture SpriteTexture;
            sampler TexSampler = sampler_state
            {
                Texture = <SpriteTexture>;
                MipMapLodBias = -2;
            };

            float4 PSMain(float2 uv : TEXCOORD0) : COLOR0
            {
                return tex2D(TexSampler, uv);
            }

            technique T
            {
                pass P
                {
                    DepthBias = -0.5;
                    PixelShader = compile ps_2_0 PSMain();
                }
            }
            """;

        var result = await CompileFnaSourceAsync(source, sourcePath: null, cts.Token);
        result.IsSuccess.ShouldBeTrue($"errors: {DescribeErrors(result)}");

        Fx2ParsedEffect effect = Fx2BinaryValidator.Parse(result.Value.Data);

        // Pass render state: DepthBias = -0.5 must serialize the float bits of -0.5,
        // not +0.5 (the silently-wrong pre-fix output).
        Fx2ParsedState depthBias = effect.Techniques.Single().Passes.Single().States
            .Where(s => s.Operation == RsDepthBiasOp).ShouldHaveSingleItem();
        depthBias.DwordValue.ShouldBe(BitConverter.SingleToUInt32Bits(-0.5f));
        depthBias.DwordValue.ShouldNotBe(BitConverter.SingleToUInt32Bits(0.5f));

        // Sampler state: MipMapLodBias = -2 must serialize the float bits of -2.
        var samplerStates = effect.Parameters
            .SelectMany(p => p.SamplerStates)
            .Where(s => s.Operation == OpMipMapLodBiasOp)
            .ToList();
        samplerStates.ShouldHaveSingleItem().DwordValue.ShouldBe(BitConverter.SingleToUInt32Bits(-2.0f));
    }

    // -------------------------------------------------------------------------
    // SD0306 (issue #505): FNA reads a non-symmetric column-major default transposed
    // -------------------------------------------------------------------------

    [Fact]
    public async Task NonSymmetricColumnMajorDefaults_WarnSD0306_AndRowMajorIsNotNamed()
    {
        using var cts = new CancellationTokenSource(CompileTimeout);

        var result = await CompileFnaFileAsync(GoldenPath(Path.Combine("defaults", "DefaultsMatrices.fx")), cts.Token);

        result.IsSuccess.ShouldBeTrue(DescribeErrors(result));
        ShaderError warning = result.Value.Warnings.Where(w => w.Code == "SD0306").ShouldHaveSingleItem();
        warning.Message.ShouldContain("'M2', 'M3', 'M4'", Case.Sensitive);
        warning.Message.ShouldNotContain("'M4r'", Case.Sensitive);
    }

    [Fact]
    public async Task IdentityMatrixDefault_DoesNotWarnSD0306()
    {
        const string source = """
            float4x4 M = float4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);
            float4 MainPS(float4 color : COLOR0) : COLOR0 { return mul(color, M); }
            technique T { pass P0 { PixelShader = compile ps_3_0 MainPS(); } };
            """;
        using var cts = new CancellationTokenSource(CompileTimeout);

        var result = await CompileFnaSourceAsync(source, null, cts.Token);

        result.IsSuccess.ShouldBeTrue(DescribeErrors(result));
        result.Value.Warnings.ShouldNotContain(w => w.Code == "SD0306");
    }

    // -------------------------------------------------------------------------
    // Temporaries read before anything wrote them: MojoShader refuses to load those
    // -------------------------------------------------------------------------

    /// <summary>
    /// Each source assigns its result on every path, and fxc compiles it to a shader that writes
    /// before it reads. vkd3d turns the first conditional assignment into <c>n = c ? a : n</c>,
    /// which reads <c>n</c> before anything wrote it.
    /// </summary>
    [FnaTheory]
    [InlineData("""
        float2 F(float2 t) { if (t.x > a) return t; [branch] if (t.y > c) return b; return t + b; }
        """, "PixelShader = compile ps_3_0 PS()")]
    [InlineData("""
        float2 F(float2 t) { float2 n; bool q = t.x > a; [flatten] if (q) n = t; [branch] if (!q) n = b; return n; }
        """, "PixelShader = compile ps_3_0 PS()")]
    [InlineData("""
        float2 F(float2 t) { if (t.x > a) return t; [branch] if (t.y > c) return b; return t + b; }
        """, "VertexShader = compile vs_3_0 VS()")]
    public async Task ConditionalFirstAssignment_Fna_WritesEveryTemporaryBeforeReadingIt(string function, string stage)
    {
        string source = $$"""
            float a; float2 b; float c;
            {{function}}
            float4 PS(float2 t : TEXCOORD0) : COLOR0 { return float4(F(t), 0, 1); }
            float4 VS(float2 t : TEXCOORD0) : POSITION0 { return float4(F(t), 0, 1); }
            technique T { pass P { {{stage}}; } }
            """;
        using var cts = new CancellationTokenSource(CompileTimeout);

        var result = await CompileFnaSourceAsync(source, null, cts.Token);

        result.IsSuccess.ShouldBeTrue(DescribeErrors(result));
        Should.NotThrow(() => Fx2BinaryValidator.Parse(result.Value.Data));
    }
}
