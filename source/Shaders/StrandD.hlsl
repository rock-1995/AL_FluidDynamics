cbuffer Scene:register(b0){float4 g[133];};
cbuffer Liquid:register(b1){float4 m[8];};
Texture2D<float4> background : register(t1);
SamplerState bilinear : register(s0);
struct In {
    float4 p : SV_POSITION;
    float3 pos : TEXCOORD0;
    float4 spare : TEXCOORD1;
    float4 uv : TEXCOORD5;
    float4 t : TEXCOORD6;
    float4 n : TEXCOORD7;
    float4 b : TEXCOORD8;
};
float panel(float3 R, float3 axis, float2 size, float spread){
    float3 right=normalize(cross(float3(0,1,0),axis));
    float3 up=cross(axis,right);
    float2 uv=abs(float2(dot(R,right),dot(R,up)));
    float2 mask=1-smoothstep(size-spread,size+spread,uv);
    return mask.x*mask.y*smoothstep(.1,.45,dot(R,axis));
}
// Fixed studio lights. R is a world-space reflection vector, independent of tint opacity.
float3 lightRig(float3 R){
    float3 c=lerp(float3(.06,.024,.016),float3(.48,.65,.78),smoothstep(-.4,.95,R.y));
    c*=.14+.7*smoothstep(-.15,.42,R.y);
    c+=float3(1,.93,.84)*panel(R,normalize(float3(-.79,.39,.62)),float2(.18,.63),.055)*26;
    c+=float3(.72,.89,1)*panel(R,normalize(float3(.86,.02,-.6)),float2(.125,.78),.04)*12;
    c+=float3(.99,.88,.72)*panel(R,normalize(float3(.34,-.67,.82)),float2(.37,.067),.04)*6;
    c+=float3(.6,.81,1)*panel(R,normalize(float3(-.46,.75,-.53)),float2(.81,.17),.064)*4.65;
    c+=float3(.8,.96,1)*panel(R,normalize(float3(.19,.85,.39)),float2(.72,.14),.045)*7.5;
    return c;
}

float peak(float3 c) { return max(c.r, max(c.g,c.b)); }

// m[1] = clear liquid tint and body fraction. m[2] = white tint and opacity.
// m[3] = refraction limit, highlight gain, overall fade, density multiplier.
// m[4].x = the current camera has an opaque scene texture.
float4 main(In input):SV_TARGET{
    float3 V=normalize(g[21].xyz-input.pos);
    float3 N=input.n.xyz * rsqrt(max(1.e-10,dot(input.n.xyz,input.n.xyz)));
    // At a bend or a taper the interpolated normal can cross the horizon
    // even on front-facing triangles. This must not create an opaque patch.
    float d=saturate(abs(dot(V,N)));
    float3 R=reflect(-V,N);
    float3 light=1.3*lightRig(R)*(.0204+.16*pow(1-d,5))*m[3].y;
    // Bound the studio panels in linear space before bloom. Attenuate the
    // underlying colour by reflected radiance only. No light means no cover.
    float3 spec=light*(.72/(.72+peak(light)));
    float cover=peak(spec);

    // Half chord in mm. Keep a clear rim, separate fine threads from drops
    // and leave headroom for several overlapping translucent surfaces.
    float path=max(0,input.uv.x*d*m[3].w);
    // UV.y is -1 for the material setting, or a per-liquid opacity in [0,1].
    float opacity=input.uv.y<0 ? m[2].w : saturate(input.uv.y);
    float white=.90*opacity*(path*path)/(path*path+1.65*1.65);
    float tint=m[1].a*(1-white);
    float a=white+tint;
    float3 result=m[2].rgb*white+m[1].rgb*tint;
    result=result*(1-cover)+spec;
    a+=(1-a)*cover;

    float sizePx=rsqrt(max(1.e-7,max(dot(ddx(N),ddx(N)),dot(ddy(N),ddy(N)))));
    if(m[4].x>0 && m[3].x>0){
        precise float2 uv=input.p.xy/g[3].xy;
        float2 Nview=float2(dot(N,float3(g[66].x,g[67].x,g[68].x)),
                            dot(N,float3(g[66].y,g[67].y,g[68].y)));
        // SV_POSITION already includes the projection flip. Match the
        // player's opaque copy with ScaleBiasRt and RTHandleScale only.
        uv.y=1-(uv.y*g[27].x+g[27].y);
        Nview.y*=g[27].x*g[22].x;
        // A setting of 0.01 gives one unit. Increase both limits with it so
        // close-ups and thin jets can keep bending beyond a setting of 0.1.
        float units=m[3].x/.033;
        float screenLimit=g[3].y*m[3].x/(1+.24*units);
        float localLimit=sizePx*(.8+4.2*units/(units+8));
        float2 shift=-Nview * (.45+.55*d) * min(screenLimit,localLimit)/g[3].xy;
        float2 edge=.5*abs(g[130].xy);
        float2 scale=g[28].xy;
        float3 here=max(0,background.SampleLevel(bilinear,clamp(uv*scale,edge,scale-edge),0).rgb);
        float3 there=max(0,background.SampleLevel(bilinear,clamp((uv+shift)*scale,edge,scale-edge),0).rgb);
        // Only transfer the local contrast of the bend. The actual layered
        // framebuffer remains visible even if the opaque copy lacks an object.
        // Decompose the signed change into nonnegative premultiplied colour
        // plus attenuation, so this also works with unsigned render targets.
        float3 delta=there-here;
        float darken=saturate(peak(-delta/max(here,.02)));
        // Small shifts fade continuously to the undistorted framebuffer.
        // Preserve local variation in ordinary light, limiting hot HDR samples.
        float strength=.90*units/(.18+units);
        float amount=(1-a)*strength/max(1+.12*peak(abs(delta)),peak(max(here,there)));
        result+=amount*max(0,delta+here*darken);
        a+=amount*darken;
    }
    float4 color=float4(result,a)*m[3].z;
    // Share transmittance between overlapping residual flows. All components
    // are premultiplied, including reflected and refracted light.
    float share=saturate(input.spare.x);
    if(share<1 && color.a>0){
        float alpha=color.a<.0001 ? color.a*share : 1-pow(saturate(1-color.a),share);
        color*=alpha/color.a;
    }
    return color;
}
