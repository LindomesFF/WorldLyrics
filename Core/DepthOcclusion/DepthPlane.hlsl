struct VertexInput { float3 position : POSITION; float2 uv : TEXCOORD; float4 color : COLOR; };
struct Varying { float4 position : SV_Position; float2 uv : TEXCOORD; float4 color : COLOR; };
Varying PlaneVS(VertexInput v)
{
    Varying o;
    o.position = float4(v.position, 1);
    o.uv = v.uv;
    o.color = v.color;
    return o;
}
Texture2D<float4> image : register(t0);
SamplerState imageSampler : register(s0);
float4 PlanePS(Varying input) : SV_Target
{
    return image.Sample(imageSampler, input.uv) * input.color;
}
float4 ResolveVS(uint id : SV_VertexID) : SV_Position
{
    return float4(id == 2 ? 3 : -1, id == 1 ? 3 : -1, 0, 1);
}
float4 ClearPS() : SV_Target { return 0; }
cbuffer Crop : register(b0) { int2 origin; int2 extent; };
float4 ResolvePS(float4 pixel : SV_Position) : SV_Target
{
    if (any(int2(pixel.xy) >= extent)) return 0;
    float4 c = image.Load(int3(int2(pixel.xy) + origin, 0));
    return float4(c.a > 0 ? c.rgb / c.a : float3(0,0,0), c.a);
}
