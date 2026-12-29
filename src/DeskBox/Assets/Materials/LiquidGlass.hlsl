// All coordinates are physical pixels. The compositor can place a drawing
// surface anywhere in its atlas; desktop coordinates have a separate origin.
cbuffer Lens : register(b0)
{
    float2 atlasOrigin;
    float2 extent;
    float2 desktopOrigin;
    float2 texel;
    float radius;
    float dpi;
    float strength;
    float opacity;
    float3 tint;
    float dark;
    float blur;
};

Texture2D backdrop : register(t0);
Texture2D original : register(t1);
SamplerState linearClamp : register(s0);

float4 Vertex(uint id : SV_VertexID) : SV_Position
{
    return float4(id == 2 ? 3 : -1, id == 1 ? 3 : -1, 0, 1);
}

// Adjacent screen pixels are averaged on the GPU before any lens is drawn.
// The entire pyramid is shared by all widgets, including during a drag.
float4 Downsample(float4 position : SV_Position) : SV_Target
{
    return backdrop.SampleLevel(linearClamp, position.xy / extent, 0);
}

// Match the spacing to a filtered mip so fine textures never form repeated
// dots. Sample a sharper level at the lip, where the scene is compressed.
float3 softSample(float2 uv, float spread)
{
    // Clear glass bypasses the half-resolution pyramid entirely.
    float3 rgb = 0;
    [branch] if (spread > 0)
    {
        float lod = log2(max(1, spread * 0.57));
        float2 delta = texel * spread * 0.64;
        rgb = 2 * backdrop.SampleLevel(linearClamp, uv, lod).rgb;
        rgb += backdrop.SampleLevel(linearClamp, uv + delta, lod).rgb;
        rgb += backdrop.SampleLevel(linearClamp, uv - delta, lod).rgb;
        delta.y = -delta.y;
        rgb += backdrop.SampleLevel(linearClamp, uv + delta, lod).rgb;
        rgb += backdrop.SampleLevel(linearClamp, uv - delta, lod).rgb;
        rgb *= 1.0 / 6;
    }
    [branch] if (spread < 2)
        rgb = lerp(original.SampleLevel(linearClamp, uv, 0).rgb, rgb, spread * 0.5);
    return rgb;
}

float4 Pixel(float4 position : SV_Position) : SV_Target
{
    float2 local = position.xy - atlasOrigin;
    float2 halfSize = extent * 0.5;
    float2 p = local - halfSize;
    float limit = min(halfSize.x, halfSize.y);
    float r = min(radius, limit);
    float2 side = halfSize - abs(p);
    float2 q = r - side;
    float distanceInside = r - length(max(q, 0)) - min(max(q.x, q.y), 0);
    float inset = max(0, distanceInside);
    float band = min(limit * 0.72, (7.0 + 12.0 * strength) * dpi);
    float edge = saturate(1 - inset / max(band, 1));
    float2 uv = (desktopOrigin + local) * texel;
    float2 normal = 0;
    float2 shift = 0;
    [branch] if (edge > 0)
    {
        // A softened corner normal avoids a diagonal seam even with square corners.
        float2 slope = max(0, min(limit, max(r * 1.4, band)) - side);
        slope = slope * slope * sign(p);
        normal = slope * rsqrt(max(dot(slope, slope), 0.0001));
        float travel = min(limit * 0.78, dpi * (6.0 + 30.0 * strength));
        shift = normal * (travel * edge * edge * (0.46 + 0.54 * edge)) * texel;
        uv -= shift;
    }

    float spread = dpi * (24 * blur) * (1 - 0.54 * edge);
    float3 color = softSample(uv, spread);
    [branch] if (edge > 0.25)
    {
        // Keep the green ray centered. Separate red and blue most at curved
        // corners, tapering continuously into the undistorted reading area.
        float corner = abs(normal.x * normal.y) * 2;
        float2 fringe = shift * (0.028 + 0.072 * strength) * (1 + 0.26 * corner);
        float weight = smoothstep(0.25, 0.92, edge) * (0.48 + 0.28 * strength) * (1 - 0.72 * blur);
        color.rb = lerp(color.rb, float2(softSample(uv - fringe, spread * 0.56).r,
                                         softSample(uv + fringe, spread * 0.56).b), weight);
    }

    // Compress the end of the luminance range that competes with text.
    // A dark wallpaper retains its chroma in dark mode and vice versa.
    float luma = dot(color, float3(0.2126, 0.7152, 0.0722));
    color = lerp(luma.xxx, color, 1.055);
    float contrast = smoothstep(0.18, 0.96, dark > 0.5 ? luma : 1 - luma);
    // Keep luminance compensation continuous all the way through the bevel:
    // reducing the veil near the rim would create a dark inner ring in light mode.
    float3 neutral = lerp(tint, dark > 0.5 ? float3(0.12, 0.13, 0.15) : float3(1, 1, 1), 0.78);
    float veil = 0.038 + 0.075 * strength + contrast * (0.43 + 0.16 * blur);
    color = lerp(color, neutral, veil);

    // Two soft light sources. Glints concentrate at the opposing corners
    // and taper to a translucent hairline along the flat sides.
    float front = dot(normal, float2(-0.60, -0.80));
    float glint = pow(saturate(front), 4) + 0.70 * pow(saturate(-front), 5);
    float depth = inset / dpi;
    float lip = 1 - smoothstep(0.25, 1.03, abs(depth - 0.62));
    float illumination = saturate(0.55 - dot(p / extent, float2(0.42, 0.76)));
    float reflection = 0.035 * illumination + 0.046 * edge * edge * glint
                     + lip * (0.095 + 0.54 * glint) + exp2(-depth * 0.88) * 0.06;
    color = lerp(color, lerp(color, 1, 0.86), saturate(reflection));
    float alpha = opacity * (1.58 - 0.58 * opacity) * saturate(distanceInside + 0.5);
    return float4(saturate(color) * alpha, alpha);
}
