#nullable enable

using Shouldly;
using ShadowDusk.Core;
using ShadowDusk.HLSL.D3DCompiler;
using ShadowDusk.HLSL.Dxc;
using Xunit;

namespace ShadowDusk.Compiler.Tests;

/// <summary>
/// Issue #548: on the FNA target, vkd3d's temporary register error gets a hint after its own text.
/// The compiler backend is a fake that fails with a given message, so these tests are pure;
/// <c>FnaDiagnosticLocationTests</c> covers the real vkd3d.
/// </summary>
public sealed class FnaTempRegisterLimitHintTests
{
    private sealed class FailingCompiler(string code, string message) : IDxbcShaderCompiler
    {
        public Task<Result<PlatformBlob, ShaderError>> CompileAsync(
            D3DCompileRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(Compile(request, cancellationToken));

        public Result<PlatformBlob, ShaderError> Compile(
            D3DCompileRequest request, CancellationToken cancellationToken = default)
            => Result<PlatformBlob, ShaderError>.Fail(new ShaderError(
                request.SourceFileName, 7, 5, code, message,
                RawDiagnostics: $"{request.SourceFileName}:7:5: {code}: {message}"));
    }

    private static async Task<ShaderError> CompileAsync(
        PlatformTarget target, string stage, string profile, string code, string message)
    {
        string source = $$"""
            float4 Main() : {{(stage == "VertexShader" ? "POSITION0" : "COLOR0")}} { return 0; }
            technique T { pass P { {{stage}} = compile {{profile}} Main(); } }
            """;
        var result = await new EffectCompiler(dxbcCompilerFactory: () => new FailingCompiler(code, message))
            .CompileAsync(source, new CompilerOptions { Target = target, SourceFileName = "t.fx" });
        result.IsFailure.ShouldBeTrue();
        return result.Error.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("PixelShader", "ps_3_0", "Register r32 exceeds limits for shader type 0, version 3.0.",
        "This pixel shader needs more than the 32 temporary registers shader model 3 allows. FNA cannot load a newer")]
    [InlineData("VertexShader", "vs_3_0", "Register r32 exceeds limits for shader type 0x1, version 3.0.",
        "This vertex shader needs more than the 32 temporary registers shader model 3 allows. FNA cannot load a newer")]
    [InlineData("PixelShader", "ps_2_0", "Register r32 exceeds limits for shader type 0, version 2.0.",
        "This pixel shader needs more than the 12 temporary registers shader model 2 allows. Compile both shaders of the pass as shader model 3")]
    [InlineData("VertexShader", "vs_2_0", "Register r12 exceeds limits for shader type 0x1, version 2.0.",
        "This vertex shader needs more than the 12 temporary registers shader model 2 allows. Compile both shaders of the pass as shader model 3")]
    public async Task TempRegisterLimit_KeepsVkd3dsTextAndAddsTheHint(
        string stage, string profile, string vkd3dMessage, string hint)
    {
        ShaderError error = await CompileAsync(PlatformTarget.Fna, stage, profile, "E9015", vkd3dMessage);

        error.Message.ShouldStartWith($"{vkd3dMessage} {hint}", Case.Sensitive);
        (error.File, error.Line, error.Column, error.Code).ShouldBe(("t.fx", 7, 5, "E9015"));
        error.RawDiagnostics.ShouldBe($"t.fx:7:5: E9015: {vkd3dMessage}");
    }

    [Theory]
    [InlineData(PlatformTarget.Fna, "ps_3_0", "E9015", "Register t8 exceeds limits for version 3.0.")]
    [InlineData(PlatformTarget.Fna, "ps_3_0", "E5005", "Variable \"x\" is not defined.")]
    [InlineData(PlatformTarget.DirectX, "ps_4_0", "E9015", "Register r32 exceeds limits for shader type 0, version 3.0.")]
    public async Task OtherErrorsAndTargets_GetNoHint(
        PlatformTarget target, string profile, string code, string message)
    {
        ShaderError error = await CompileAsync(target, "PixelShader", profile, code, message);

        error.Message.ShouldBe(message);
    }
}
