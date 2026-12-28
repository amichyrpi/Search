// Compile as ps_2_0 using the Windows SDK, entry point main.
sampler2D behind : register(s0);
float2 stepSize : register(c0);   // reciprocal panel dimensions, in DIPs
float radius : register(c1);

// A soft meniscus around the rounded rectangle. Only the blurred page
// under the edge is displaced. No text or foreground control is sampled.
float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 centered = uv - 0.5;
    float2 q = (abs(centered) - 0.5) / stepSize + radius;
    float2 positive = max(q, 0.0);
    float edge = length(positive) + min(max(q.x, q.y), 0.0) - radius;
    float rim = saturate(1.0 + edge / 13.0);
    float2 normal = positive * rsqrt(max(dot(positive, positive), 0.01));
    float2 bend = sign(centered) * normal * (5.0 * rim * rim) * stepSize;
    return tex2D(behind, uv - bend);
}
