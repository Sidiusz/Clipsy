Texture2D<float4> frame : register(t0);
Texture2D<uint> pointer : register(t1);
SamplerState linearClamp : register(s0);
cbuffer Layout : register(b0)
{
    int2 origin, size;
    int2 pointerOrigin, pointerSize;
    uint2 target;
    uint mask;
    uint reserved;
};

float3 WithCursor(int2 p)
{
    p = clamp(p, origin, origin + size - 1);
    float3 bg = frame.Load(int3(p, 0)).rgb;
    int2 local = p - pointerOrigin;
    if (any(local < 0) || any(local >= pointerSize)) return bg;
    uint value = pointer.Load(int3(local, 0));
    uint3 rgb = (value >> uint3(16, 8, 0)) & 255;
    uint a = value >> 24;
    if (mask)
    {
        if (a != 0) rgb ^= (uint3)round(bg * 255);
        return rgb * (1.0 / 255);
    }
    // На некоторых GPU интерполяция 8-битной альфы у границы округления
    // отличается на единицу. Применяем ту же целую арифметику, что и для снимка.
    uint3 base = (uint3)round(bg * 255);
    return ((base * (255 - a) + rgb * a + 127) / 255) * (1.0 / 255);
}

float4 VideoPS(float4 position : SV_Position) : SV_Target
{
    if (all(uint2(size) == target))
        return float4(WithCursor(origin + int2(position.xy)), 1);
    float2 sampleAt = origin + position.xy * ((float2)size / (float2)target);
    // Сэмплер должен видеть только выделенную область, даже при увеличении.
    sampleAt = clamp(sampleAt, origin + .5, origin + size - .5);
    [branch] if (pointerSize.x > 0 && all(sampleAt >= pointerOrigin - .5) &&
        all(sampleAt <= pointerOrigin + pointerSize + .5))
    {
        // Сначала накладываем указатель, затем фильтруем итог. Так маски
        // и полупрозрачные края ведут себя как у полноразмерного снимка.
        int2 p = (int2)floor(sampleAt - .5);
        float2 f = frac(sampleAt - .5);
        float3 a = lerp(WithCursor(p), WithCursor(p + int2(1, 0)), f.x);
        float3 b = lerp(WithCursor(p + int2(0, 1)), WithCursor(p + int2(1, 1)), f.x);
        return float4(lerp(a, b, f.y), 1);
    }
    uint w, h;
    frame.GetDimensions(w, h);
    return float4(frame.SampleLevel(linearClamp, sampleAt / float2(w, h), 0).rgb, 1);
}
