#nullable enable

using System;

namespace ShadowDusk.Core;

/// <summary>
/// The temporary register limit of the FNA target's shader models, and the wording for a shader
/// that runs into it. Two places report it: vkd3d's own <c>E9015</c>, and
/// <see cref="D3d9BytecodePatcher"/> when the shader leaves it no register (issue #548).
/// </summary>
internal static class D3d9TempRegisters
{
    public static int Limit(int shaderModel) => shaderModel >= 3 ? 32 : 12;

    /// <summary>
    /// Adds what the limit is and what to do about it after vkd3d's
    /// <c>Register rN exceeds limits for shader type T, version M.m.</c>, whose text stays
    /// verbatim. Any other error is returned unchanged.
    /// </summary>
    /// <remarks>
    /// vkd3d prints that text only for temporaries (<c>validate_register_limits</c> in
    /// <c>d3dbc.c</c>). Its other <c>E9015</c> messages are about other registers.
    /// </remarks>
    public static ShaderError ExplainLimit(ShaderError error, ShaderStage stage, int shaderModel)
    {
        if (error.Code != "E9015" ||
            !error.Message.StartsWith("Register r", StringComparison.Ordinal) ||
            !error.Message.Contains(" exceeds limits for shader type ", StringComparison.Ordinal))
        {
            return error;
        }

        return error with
        {
            Message = $"{error.Message} This {Name(stage)} shader needs more than the {Limit(shaderModel)} " +
                      $"temporary registers shader model {shaderModel} allows. {Advice(shaderModel)}",
        };
    }

    /// <summary>The message for a shader that leaves the MojoShader patch no register.</summary>
    public static string NoneLeftMessage(ShaderStage stage, int shaderModel, int highestUsed) =>
        $"This {Name(stage)} shader is out of temporary registers: it uses them up to r{highestUsed}, " +
        $"shader model {shaderModel} allows {Limit(shaderModel)} (r0 to r{Limit(shaderModel) - 1}), and ShadowDusk needs " +
        $"a free one to rewrite texkill/texld into the form FNA's MojoShader loads. {Advice(shaderModel)}";

    private static string Advice(int shaderModel) => shaderModel >= 3
        ? "FNA cannot load a newer shader model, so simplify the shader or split it into several techniques."
        : "Compile both shaders of the pass as shader model 3 (vs_3_0 and ps_3_0), which allows 32 and is the " +
          "newest FNA can load, or simplify the shader or split it into several techniques.";

    private static string Name(ShaderStage stage) => stage == ShaderStage.Vertex ? "vertex" : "pixel";
}
