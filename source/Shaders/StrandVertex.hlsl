// The constants use the Unity 6 URP column-major layout selected by build_strand.py.
cbuffer Frame : register(b0)
{
    float4x4 unity_MatrixVP : packoffset(c78);
};
cbuffer Draw : register(b1)
{
    float4x4 unity_ObjectToWorld : packoffset(c0);
    float4x4 unity_WorldToObject : packoffset(c4);
};

struct Attributes
{
    float4 position : POSITION;
    float3 normal : NORMAL;
    float4 uv : TEXCOORD0;
    float4 uv1 : TEXCOORD1;
    float4 uv2 : TEXCOORD2;
    float4 tangent : TANGENT;
};

struct Varyings
{
    float4 p : SV_POSITION;
    float3 pos : TEXCOORD0;
    float4 spare : TEXCOORD1;
    float4 uv : TEXCOORD5;
    float4 t : TEXCOORD6;
    float4 n : TEXCOORD7;
    float4 b : TEXCOORD8;
};

Varyings main(Attributes vertex)
{
    Varyings o = (Varyings)0;
    o.pos = mul(unity_ObjectToWorld, float4(vertex.position.xyz, 1)).xyz;
    o.p = mul(unity_MatrixVP, float4(o.pos, 1));
    o.n.xyz = normalize(mul(vertex.normal, (float3x3)unity_WorldToObject));
    o.uv.xy = vertex.uv.xy;
    o.spare.x = vertex.tangent.w;
    return o;
}
