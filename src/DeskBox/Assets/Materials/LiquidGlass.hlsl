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
    float2 pyramidScale;
};

Texture2D backdrop : register(t0);
Texture2D original : register(t1);
SamplerState linearClamp : register(s0);

float4 Vertex(uint id : SV_VertexID) : SV_Position
{
    return float4(id == 2 ? 3 : -1, id == 1 ? 3 : -1, 0, 1);
}

// A separable Gaussian evaluated as the outer product of two 1D kernels.
// Pair adjacent texels with bilinear filtering on both axes, so the whole
// convolution takes nine reads and needs no intermediate render target.
float3 gaussian(Texture2D source, float2 uv, float2 stepUV, float side)
{
    float center = 1 - 2 * side;
    float2 dx = float2(stepUV.x, 0);
    float2 dy = float2(0, stepUV.y);
    float3 middle = source.SampleLevel(linearClamp, uv, 0).rgb;
    float3 axes = source.SampleLevel(linearClamp, uv - dx, 0).rgb
                + source.SampleLevel(linearClamp, uv + dx, 0).rgb
                + source.SampleLevel(linearClamp, uv - dy, 0).rgb
                + source.SampleLevel(linearClamp, uv + dy, 0).rgb;
    float3 corners = source.SampleLevel(linearClamp, uv - dx - dy, 0).rgb
                   + source.SampleLevel(linearClamp, uv + dx - dy, 0).rgb
                   + source.SampleLevel(linearClamp, uv - dx + dy, 0).rgb
                   + source.SampleLevel(linearClamp, uv + dx + dy, 0).rgb;
    return middle * (center * center) + axes * (center * side) + corners * (side * side);
}

// Apply the low-pass filter BEFORE each 2:1 reduction. Texel centers are
// at +/-0.5, 1.5 and 2.5. For g(x) = exp(-x*x/2), each outer pair carries
// (g(1.5)+g(2.5))/sum(g) and samples at 1.5 + g(2.5)/(g(1.5)+g(2.5)).
float4 GaussianReduce(float4 position : SV_Position) : SV_Target
{
    float2 uv = position.xy * (2 * texel);
    return float4(gaussian(backdrop, uv, texel * 1.61920292, 0.14730774), 1);
}

// Cubic B-spline reconstruction has continuous slopes. Group the four
// non-negative weights on each axis into two bilinear reads per row.
// This avoids visible texel-sized steps along diagonal highlights.
float3 reconstruct(float2 uv, float level)
{
    float2 stepUV = texel * exp2(1 + level);
    float2 pos = uv / stepUV - 0.5;
    float2 f = frac(pos);
    float2 inv = 1 - f;
    float2 high = (1 + f * (3 + f * (3 - 2 * f))) / 6;
    float2 base = floor(pos) + 0.5;
    float2 lo = (base - inv * inv * inv / (6 * (1 - high))) * stepUV * pyramidScale;
    float2 hi = (base + 1 + f * f * f / (6 * high)) * stepUV * pyramidScale;
    float3 a = backdrop.SampleLevel(linearClamp, lo, level).rgb;
    float3 b = backdrop.SampleLevel(linearClamp, float2(hi.x, lo.y), level).rgb;
    float3 c = backdrop.SampleLevel(linearClamp, float2(lo.x, hi.y), level).rgb;
    float3 d = backdrop.SampleLevel(linearClamp, hi, level).rgb;
    return lerp(lerp(a, b, high.x), lerp(c, d, high.x), high.y);
}

float3 softSample(float2 uv, float sigma)
{
    // Each reduction adds 0.979707 px² of variance at its input scale.
    // Include 1/3 texel² for the cubic reconstruction at the chosen level.
    const float variance = 0.97970708 / 3;
    const float base = 4 * (variance + 1.0 / 3);
    float lod = 0.5 * log2((sigma * sigma + variance) / base);
    float3 color;
    [branch] if (sigma <= 0)
        color = original.SampleLevel(linearClamp, uv, 0).rgb;
    else if (lod >= 0)
    {
        float level = floor(lod);
        color = lerp(reconstruct(uv, level), reconstruct(uv, level + 1), frac(lod));
    }
    else
    {
        // Below the first level, convolve the original at native resolution.
        float w1 = exp(-0.5 / max(0.0001, sigma * sigma));
        float w2 = w1 * w1 * w1 * w1;
        float pair = w1 + w2;
        color = gaussian(original, uv, texel * (1 + w2 / max(pair, 1e-8)), pair / (1 + 2 * pair));
        [branch] if (sigma > 1)
            color = lerp(color, reconstruct(uv, 0), smoothstep(1, sqrt(base - variance), sigma));
    }
    return color;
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

    float3 filtered = color;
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
    // DWM composites the unfiltered wallpaper behind a translucent pane.
    // As blur increases, supply the filtered background for that contribution
    // so sharp lines do not leak back through. Keep tint independent and
    // taper to the unmodified desktop at full transparency or zero blur.
    float alpha = opacity * (1.58 - 0.58 * opacity);
    float fill = (1 - alpha) * smoothstep(0, 0.65, alpha) * smoothstep(0, 2, spread);
    return float4(saturate(color) * alpha + filtered * fill, alpha + fill) * saturate(distanceInside + 0.5);
}
