// The FF channel stores unpremultiplied dye and a positive liquid amount.
// Only our private half-float snapshot uses the sign as a wet footprint.
cbuffer Draw : register(b0) { float4x4 objectToWorld; }
cbuffer Frame : register(b1) { float4x4 viewProjection : packoffset(c17); }
struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD0; };
Vertex VS(float4 xyz : POSITION, float2 uv : TEXCOORD0)
{
    Vertex o;
    o.position = mul(viewProjection, mul(objectToWorld, float4(xyz.xyz, 1)));
    o.uv = uv;
    return o;
}

Texture2D water : register(t0);
Texture2D prior : register(t1);
SamplerState sampleWater : register(s1);
SamplerState sampleMain : register(s0);
cbuffer Parameters : register(b0) { float mode : packoffset(c5); }

float4 PS(Vertex i) : SV_Target
{
    float4 old = prior.Sample(sampleMain, i.uv);
    float4 wet = water.SampleLevel(sampleWater, i.uv, 0);
    // Keep an untouched pixel verbatim. On contact, cap the remainder
    // by native water thickness. Additional hits cannot restore old dye.
    if (mode == 0) {
        if (wet.a > 0) old.a = -min(abs(old.a), wet.a);
        else if (old.a < 0) old = 0;
        return old;
    }
    // Closing a water gun session removes its temporary paint. Do not
    // carry an unfinished rinse into the persistent canvas.
    if (mode == 3) return old.a < 0 ? 0 : old;
    if (mode == 1 && wet.a > 0) return wet;
    // Hidden paint leaves dry skin and clothing dry. Only the previous
    // liquid, fading with the gun's own wet layer, is visible.
    old.a = abs(old.a);
    return old;
}
