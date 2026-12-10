#version 330 core
in vec2 vWorld;
out vec4 oColor;
uniform sampler2D uWaterMask; // R8, raw byte mask: 16=water, 1/2/4/8=N/S/W/E
uniform sampler2D uReflection; // premultiplied atlas reflection, world anchored
uniform int uHasReflection;
uniform vec2 uMaskSize;
uniform float uTileSize;
uniform float uTime; // seconds, wrap at 200*pi
uniform int uQuality; // 0=off, 1=medium, 2=high
uniform vec4 uSun; // cast direction xy, night, dusk
uniform float uLight; // 0..1
uniform float uRain; // 0..1
uniform vec4 uActors; // hero.xy, pet.zw; absent actors far outside map
uniform float uStorm; // 0..1
// Approximate shore distance in tile units, including adjacent water cells.
float waterAt(ivec2 t) {
    if(any(lessThan(t,ivec2(0))) || any(greaterThanEqual(t,ivec2(uMaskSize)))) return 0.0;
    return (int(floor(texelFetch(uWaterMask,t,0).r*255.0+0.5)) & 16)!=0 ? 1.0 : 0.0;
}
// Local proximity waves: visual only, never modify collision or actor state.
float actorWave(vec2 p, vec2 actor, float strength, float footprint) {
    float d=length(p-actor);
    if(d>=6.0) return 0.0;
    float envelope=smoothstep(0.25,1.0,d)*(1.0-smoothstep(2.0,6.0,d));
    float phase=d*4.0-uTime*4.0;
    return strength*envelope*pow(0.5+0.5*cos(phase),8.0)*(1.0-smoothstep(0.35,1.3,footprint));
}
void main() {
    vec2 cell=vWorld/uTileSize;
    ivec2 tile=ivec2(floor(cell));
    vec2 dx=dFdx(vWorld), dy=dFdy(vWorld);
    float footprint=max(length(dx),length(dy));
    if(uQuality==0 || waterAt(tile)<0.5) discard;
    vec2 f=fract(cell);
    float edge=2.0;
    // Distance to nearby dry tile rectangles, continuous across water tile boundaries.
    for(int y=-1;y<=1;y++) for(int x=-1;x<=1;x++) {
        if(x==0 && y==0) continue;
        ivec2 d=ivec2(x,y);
        if(waterAt(tile+d)>0.5) continue;
        vec2 delta=max(abs(f-vec2(d)-0.5)-0.5,vec2(0.0));
        edge=min(edge,length(delta));
    }
    float shore=1.0-smoothstep(0.0,1.15,edge);
    float weather=max(clamp(uRain,0.0,1.0),clamp(uStorm,0.0,1.0));
    float light=clamp(uLight,0.0,1.0);
    float night=clamp(uSun.z,0.0,1.0), dusk=clamp(uSun.w,0.0,1.0)*(1.0-night);
    vec3 sunTint=mix(mix(vec3(1.0),vec3(1.0,0.78,0.55),dusk),vec3(0.55,0.68,0.92),night);
    vec2 p=vWorld;
    // Slow, world-anchored phase modulation breaks straight repeating bands.
    float drift=sin(dot(p,vec2(0.12,-0.09))+uTime*0.2);
    float q1=dot(p,vec2(0.85,1.35))+uTime*1.2+0.65*drift;
    float q2=dot(p,vec2(-1.7,0.65))-uTime*0.8+0.4*drift;
    float q3=dot(p,vec2(2.6,2.1))+uTime*1.6-0.5*drift;
    q1+=0.22*sin(dot(p,vec2(0.31,0.17))-uTime*0.4);
    q2+=0.28*sin(dot(p,vec2(-0.23,0.38))+uTime*0.6);
    float w1=sin(q1), w2=sin(q2), w3=sin(q3);
    vec2 slope=(1.0+weather*0.8)*(0.08*cos(q1)*vec2(0.85,1.35)+0.045*cos(q2)*vec2(-1.7,0.65));
    if(uQuality>=2) slope+=0.018*cos(q3)*vec2(2.6,2.1);
    vec3 n=normalize(vec3(-slope,1.0));
    float glint=pow(max(0.0,dot(n,normalize(vec3(-0.32*uSun.xy,1.0)))),mix(64.0,20.0,weather));
    float ripple=pow(clamp(0.5+0.22*w1+0.18*w2,0.0,1.0),5.0);
    // Suppress subpixel shimmer at distant zoom levels.
    float detail=1.0-smoothstep(0.8,3.0,footprint*2.0);
    ripple*=detail;
    // Broken foam bands move along the shore without crossing dry tiles.
    float foam=(1.0-smoothstep(0.025,0.15,max(0.0,edge+0.025*w2)))*smoothstep(-0.3,0.8,w1);
    if(uQuality>=2) {
        float band=1.0-smoothstep(0.018,0.065,abs(edge-(0.19+0.045*w2)));
        foam=max(foam,band*smoothstep(0.15,0.85,0.5+0.3*w1+0.2*w3)*0.55);
    }
    vec3 deep=vec3(0.045,0.24,0.32), shallow=vec3(0.22,0.52,0.48);
    vec3 surface=mix(deep,shallow,pow(shore,1.4));
    float bankWave=pow(0.5+0.5*cos(edge*18.0-uTime*2.0+0.6*w2),6.0)*shore*detail;
    float actorRipple=0.0;
    if(uQuality>=2) actorRipple=actorWave(p,uActors.xy,0.22,footprint)+actorWave(p,uActors.zw,0.12,footprint);
    surface=mix(surface,vec3(0.28,0.40,0.44),weather*0.55);
    float caustic=0.0;
    if(uQuality>=2) {
        // Intersecting refracted-light ridges, distorted by the existing waves.
        float ridgeA=1.0-smoothstep(0.04,0.28,abs(sin(q2+0.35*w1)));
        float ridgeB=1.0-smoothstep(0.04,0.28,abs(sin(q3+0.30*w2)));
        caustic=shore*(0.65*max(ridgeA,ridgeB)+0.35*ridgeA*ridgeB)*(1.0-weather*0.8);
    }
    // Analytic sky reflection, not a scene reflection texture.
    float fresnel=0.04+0.96*pow(1.0-clamp(dot(n,normalize(vec3(0.0,-0.72,0.69))),0.0,1.0),5.0);
    vec3 sky=mix(vec3(0.12,0.21,0.31),vec3(0.56,0.76,0.88),light);
    sky=mix(sky,vec3(0.37,0.43,0.48),weather*0.65);
    sky*=sunTint;
    surface=mix(surface,sky,clamp(fresnel*(1.0-0.65*shore),0.0,0.35));
    float reflected=0.0;
    if(uHasReflection!=0 && uQuality>=2) {
        vec2 worldSize=uMaskSize*uTileSize;
        vec2 rp=p+vec2(0.34*w1+0.16*w3,0.18*w2)*(1.0+weather);
        vec2 uv=rp/worldSize;
        if(all(greaterThanEqual(uv,vec2(0.0))) && all(lessThan(uv,vec2(1.0)))) {
            vec4 r=texture(uReflection,uv);
            reflected=clamp(r.a*0.72*(1.0-0.45*weather)*(0.65+0.35*detail),0.0,0.72);
            surface=mix(surface,r.rgb/max(r.a,0.001)*vec3(0.65,0.82,0.88)*sunTint,reflected);
        }
    }
    // Dark contact band suggests submerged stone at the water boundary.
    float contact=1.0-smoothstep(0.02,0.24,edge);
    surface*=1.0-0.30*contact;
    caustic*=detail;
    surface*=mix(0.62,1.0,light);
    float highlight=clamp((0.24*glint+0.45*ripple+0.30*caustic+0.38*foam+0.12*bankWave+actorRipple)*light,0.0,0.75);
    vec3 c=mix(surface,vec3(0.83,0.96,0.94)*sunTint,highlight);
    float a=clamp(0.19+0.14*shore+0.35*reflected+light*(0.07*ripple+0.05*glint+0.10*foam+0.04*caustic+0.05*bankWave+0.12*actorRipple),0.0,0.72);
    oColor=vec4(c*a,a);
}
