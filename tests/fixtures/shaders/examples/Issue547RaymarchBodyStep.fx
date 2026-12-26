// =============================================================================
// Issue547RaymarchBodyStep.fx
// -----------------------------------------------------------------------------
// Provenance : Authored from scratch for the ShadowDusk project (issue #547).
//              Project-owned (same license as the repository).
// Purpose    : Loops whose step reads a value declared in the loop body, as a
//              raymarch's distance is. The step must stay in the body: in the
//              for-header the name is undeclared and the effect fails to load.
// Exercises  : a float index and an int index. WebGL1 refuses both loops
//              (non-constant step), so only desktop GL and WebGL2 can load this.
// =============================================================================
#if OPENGL
#define PS_SHADERMODEL ps_3_0
#else
#define PS_SHADERMODEL ps_4_0
#endif

Texture2D SpriteTexture;
sampler2D SpriteTextureSampler = sampler_state
{
    Texture = <SpriteTexture>;
};

float4 MainPS(float4 color : COLOR0, float2 uv : TEXCOORD0) : COLOR0
{
    float glow = 0.0;
    float t = 0.0;
    while (t < 6.0)
    {
        float d = length(float3(uv - 0.5, t - 3.0)) - 0.4;
        glow += exp(-4.0 * abs(d)) * 0.1;
        t += max(abs(d), 0.2);
    }

    float bands = 0.0;
    int i = (int)(uv.x * 4.0);
    [loop]
    for (; i < 16;)
    {
        int skip = 1 + (int)(uv.y * 3.0 + bands);
        bands += 0.05 * (float)skip;
        i += skip;
    }

    float4 tex = tex2D(SpriteTextureSampler, uv);
    return float4(tex.rgb * saturate(glow) + bands * 0.25, 1.0) * color;
}

technique SpriteDrawing
{
    pass P0
    {
        PixelShader = compile PS_SHADERMODEL MainPS();
    }
}
