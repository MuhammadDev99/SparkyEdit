#include <cstdio>
#include <cmath>
#include <cstdint>
#include <algorithm>
#include <vector>
using namespace std;
typedef uint32_t u32;
struct V{float x=0,y=0,z=0;};
static V operator*(V a,float s){return {a.x*s,a.y*s,a.z*s};}
static V operator+(V a,V b){return {a.x+b.x,a.y+b.y,a.z+b.z};}
static float len(V a){return sqrtf(a.x*a.x+a.y*a.y+a.z*a.z);}
static V norm(V a){float l=len(a);return {a.x/l,a.y/l,a.z/l};}
static float dot(V a,V b){return a.x*b.x+a.y*b.y+a.z*b.z;}
u32 H(u32 x){x^=x>>16;x*=0x7feb352du;x^=x>>15;x*=0x846ca68bu;x^=x>>16;return x;}
float R(int seed,int i,int ch){u32 h=H(((u32)seed*0x9E3779B1u)^H((u32)i*0x85EBCA6Bu+(u32)ch*0xC2B2AE35u));return (h>>8)*(1.f/16777216.f);}
const float TAU=6.28318530718f;
float AlongCone(float r0,float r1,float u,int p){
  float span=r1-r0; if(fabsf(span)<=1e-6f*max(r0,r1)+1e-9f) return u;
  float a=p==3?r0*r0*r0:r0*r0, b=p==3?r1*r1*r1:r1*r1, m=a+(b-a)*u;
  float rad=p==3?cbrtf(m):sqrtf(max(0.f,m));
  return min(1.f,max(0.f,(rad-r0)/span));}
void Cone(float w,float wt,float length,float dirDeg,float ra,float rb,float rc,bool shell,V&off,V&out){
  float r0=.5f*w,r1=.5f*wt,dr=dirDeg*3.14159265f/180.f;
  V axis={sinf(dr),cosf(dr),0},side={cosf(dr),-sinf(dr),0},Z={0,0,1};
  float t=AlongCone(r0,r1,ra,shell?2:3),radius=r0+(r1-r0)*t;
  float ang=(shell?rb:rc)*TAU,rad=shell?radius:sqrtf(rb)*radius;
  V radial=side*cosf(ang)+Z*sinf(ang);
  off=axis*(t*length)+radial*rad;
  float slope=min(8.f,max(-8.f,(r1-r0)/max(length,1e-3f)));
  float q=radius>1e-6f?rad/radius:0;
  out=norm(axis+radial*(q*slope));}
int main(){
  const int N=2000000; int bad=0;
  // SPHERE inside: r^3 uniform, mean direction ~0, |out|=1
  {float w=1;int bins[10]={0};V m;
   for(int i=0;i<N;i++){float ra=R(7,i,1),rb=R(7,i,2),rc=R(7,i,30);
    float cT=1-2*rb,sT=sqrtf(max(0.f,1-cT*cT)),phi=rc*TAU;V d={sT*cosf(phi),cT,sT*sinf(phi)};
    float rad=.5f*w*cbrtf(ra);bins[min(9,(int)(pow(rad/(.5f*w),3)*10))]++;m=m+d*(1.f/N);}
   printf("sphere r^3 bins (expect %d each):",N/10);for(int b:bins)printf(" %d",b);
   printf("\n sphere mean dir = %.4f %.4f %.4f (expect ~0)\n",m.x,m.y,m.z);}
  // CONE inside: compare volume fraction per t-slab, and radial uniformity; far radius bound
  for(int mode=0;mode<3;mode++){
    const float WT[3]={0.0f,0.4f,1.0f}; float w=0.4f,wt=WT[mode],L=0.8f; const char*nm[3]={"pointed","cylinder","fan"};
    float r0=w/2,r1=wt/2; int sl[8]={0}, wall[8]={0}; float maxOver=0; double slope_err=0;int cnt=0;
    auto vol=[&](float t){float r=r0+(r1-r0)*t; return (r*r*r-r0*r0*r0);}; // proportional to volume up to t
    for(int i=0;i<N;i++){V o,ou;
      Cone(w,wt,L,0,R(3,i,1),R(3,i,2),R(3,i,30),false,o,ou);
      float t=o.y/L; sl[min(7,(int)(t*8))]++;
      float rr=sqrtf(o.x*o.x+o.z*o.z), rmax=r0+(r1-r0)*t; maxOver=max(maxOver,rr-rmax-1e-5f);
      if(fabsf(len(ou)-1)>1e-3f)bad++;
      Cone(w,wt,L,0,R(3,i,1),R(3,i,2),R(3,i,30),true,o,ou);
      t=o.y/L; wall[min(7,(int)(t*8))]++;
      float rw=sqrtf(o.x*o.x+o.z*o.z); if(fabsf(rw-(r0+(r1-r0)*t))>1e-4f)bad++;
    }
    // expected fractions
    double maxdevV=0,maxdevW=0;
    for(int b=0;b<8;b++){
      double ev,ew;
      if(fabsf(r1-r0)<1e-9){ev=ew=1.0/8;}
      else{double v=(vol((b+1)/8.f)-vol(b/8.f))/vol(1.f); ev=v;
           double a=pow(r0+(r1-r0)*(b+1)/8.0,2)-pow(r0+(r1-r0)*b/8.0,2), A=r1*r1-r0*r0; ew=a/A;}
      maxdevV=max(maxdevV,fabs(sl[b]/(double)N-ev)); maxdevW=max(maxdevW,fabs(wall[b]/(double)N-ew));}
    printf("cone %-8s: max slab dev volume %.5f wall %.5f, radius overshoot %.6f\n",nm[mode],maxdevV,maxdevW,maxOver);
  }
  // cone far end radius == emitTopWidth/2 (shell, u=1) and near end == emitWidth/2 (u=0)
  {V o,ou;Cone(0.4f,0.9f,0.8f,0,0.99999f,0.3f,0.f,true,o,ou);printf("far-end radius %.4f (expect 0.45)\n",sqrtf(o.x*o.x+o.z*o.z));
   Cone(0.4f,0.9f,0.8f,0,0.f,0.3f,0.f,true,o,ou);printf("near-end radius %.4f (expect 0.20)\n",sqrtf(o.x*o.x+o.z*o.z));
   // outward on fan wall leans outward, on axis straight ahead; funnel leans inward
   Cone(0.4f,0.9f,0.8f,0,0.5f,0.f,0.f,true,o,ou);printf("fan wall outward = %.3f %.3f %.3f (angle off axis %.1f deg)\n",ou.x,ou.y,ou.z,acosf(ou.y)*57.2958f);
   Cone(0.4f,0.1f,0.8f,0,0.5f,0.f,0.f,true,o,ou);printf("funnel wall outward = %.3f %.3f %.3f (y=%.3f, radial part inward?)\n",ou.x,ou.y,ou.z,ou.y);
   // direction 90 -> axis points +X
   Cone(0.4f,0.9f,0.8f,90,0.99f,0.3f,0.f,true,o,ou);printf("dir 90 far point offset = %.3f %.3f (x should be ~0.8)\n",o.x,o.y);}
  printf("bad=%d\n",bad);
  // BOX skin face-area proportions (3D) and on-face check
  {float w=1,h=2,d=3;int f[6]={0};int off=0;
   for(int i=0;i<N;i++){float ua=R(5,i,1)-.5f,ub=R(5,i,2)-.5f,rc=R(5,i,30);
     float ax=h*d,ay=w*d,az=w*h,tot=2*(ax+ay+az),p=rc*tot;int face;
     if(p<2*ax)face=p<ax?0:1;else if(p<2*(ax+ay))face=(p-2*ax)<ay?2:3;else face=(p-2*(ax+ay))<az?4:5;
     f[face]++;}
   double t=2*(h*d+w*d+w*h);double e[3]={h*d/t,w*d/t,w*h/t};
   printf("box faces: x %.4f/%.4f  y %.4f/%.4f  z %.4f/%.4f (got/expect, each face)\n",f[0]/(double)N,e[0],f[2]/(double)N,e[1],f[4]/(double)N,e[2]);
   printf("box mirrored faces: %.4f %.4f %.4f\n",f[1]/(double)N,f[3]/(double)N,f[5]/(double)N);
  }
  return 0;}
