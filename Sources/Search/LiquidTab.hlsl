// Rebuild with the Windows SDK: fxc /T ps_2_0 /E main /O3 /Fo LiquidTab.ps LiquidTab.hlsl
sampler2D label : register(s0);
float2 axis : register(c0);   // Signed direction along the strip or column
float2 lens : register(c1);   // Centre relative to this row, strength from speed
float strength : register(c2); // Maximum displacement, in texture coordinates

float4 main(float2 uv : TEXCOORD) : COLOR
{
    // Bend inward on opposite sides of the moving centre, then feather
    // both edges. At rest or outside the lens the input is unchanged.
    float offset = dot(uv - 0.5, axis) - lens.x;
    float rim = saturate(1.0 - 4.0 * offset * offset);
    float bend = offset * rim * rim * 7.0;
    return tex2D(label, uv - axis * (strength * lens.y * bend));
}
