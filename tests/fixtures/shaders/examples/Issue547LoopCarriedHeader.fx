// =============================================================================
// Issue547LoopCarriedHeader.fx
// -----------------------------------------------------------------------------
// Provenance : Authored from scratch for the ShadowDusk project (issue #547).
//              Project-owned (same license as the repository).
// Purpose    : Loops that DXC keeps as loops and that carry values from one
//              iteration to the next. SPIRV-Cross puts those copies in the
//              for-header, which WebGL1 refuses ("'for' : Invalid expression").
// Exercises  : nested loops with `continue`, and a loop with `break` and two
//              carried values. Every result depends on the iteration order.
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
    float4 glow = tex2D(SpriteTextureSampler, uv);
    for (int y = -2; y <= 2; y++)
    {
        for (int x = -2; x <= 2; x++)
        {
            if (x == y)
                continue;
            float4 s = tex2D(SpriteTextureSampler, uv + float2(x, y) * 0.02);
            glow = lerp(glow, max(glow, s), 0.25);
        }
    }

    float reach = 0.0;
    float tint = 0.0;
    for (int i = 0; i < 8; i++)
    {
        reach += 0.15;
        if (reach > uv.x)
            break;
        if (reach > tint)
            tint = tint * 0.5 + 0.2;
    }

    return float4(glow.rgb * (0.5 + tint), glow.a) * color;
}

technique SpriteDrawing
{
    pass P0
    {
        PixelShader = compile PS_SHADERMODEL MainPS();
    }
}
