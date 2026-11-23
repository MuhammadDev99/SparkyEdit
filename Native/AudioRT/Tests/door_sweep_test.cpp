// door sweep: direct sound level (dB) while the listener walks past a doorway, offline path (k_direct)
#include "../AudioRT.cu"   // g++ -O1 -std=c++17 -DART_CPU_TEST door_sweep_test.cpp -o door_sweep && ./door_sweep
#include <cstdio>
static void box(std::vector<float>& pos, std::vector<uint32_t>& idx, float x0,float x1,float y0,float y1,float z0,float z1){
    uint32_t base=(uint32_t)pos.size()/3;
    float v[8][3]={{x0,y0,z0},{x1,y0,z0},{x1,y1,z0},{x0,y1,z0},{x0,y0,z1},{x1,y0,z1},{x1,y1,z1},{x0,y1,z1}};
    for(auto&p:v)for(float c:p)pos.push_back(c);
    uint32_t f[12][3]={{0,1,2},{0,2,3},{4,6,5},{4,7,6},{0,4,5},{0,5,1},{3,2,6},{3,6,7},{0,3,7},{0,7,4},{1,5,6},{1,6,2}};
    for(auto&t:f)for(uint32_t i:t)idx.push_back(base+i);
}
int main(){
    char name[64]; art_init(0,name,64);
    ArtMaterial m; for(int b=0;b<ART_BANDS;b++){m.absorb[b]=0.1f;m.transmit[b]=0.001f;} m.scatter=0.2f;
    art_set_materials(&m,1);
    std::vector<float> pos; std::vector<uint32_t> idx;
    box(pos,idx,-0.05f,0.05f,-10,-0.5f,0,3);
    box(pos,idx,-0.05f,0.05f,0.5f,10,0,3);
    std::vector<uint8_t> tm(idx.size()/3,0);
    int mesh=art_mesh_create(pos.data(),(int)pos.size()/3,idx.data(),(int)idx.size(),tm.data());
    ArtInstance inst; inst.mesh=mesh; float I[16]={1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1}; memcpy(inst.world,I,sizeof(I));
    ArtEpoch ep; ep.instances=&inst; ep.count=1;
    const int sr=48000,in=512,ir=2400;
    std::vector<float> mono(in,0.f); mono[100]=1.f;
    ArtJob job={}; job.sampleRate=sr;job.inFrames=in;job.keyCount=1;job.blockFrames=512;job.irFrames=ir;job.raysPerKey=256;job.maxBounces=1;job.raytrace=0;job.alignDirect=1;
    job.absorptionScale=1;job.scatterScale=1;job.transmissionScale=1;job.airScale=1;job.speedOfSound=343;job.earSpacing=0.18f;job.earlySeconds=0.08f;job.seed=1;
    std::vector<float> L(in+ir),R(in+ir);
    double prev=0,maxStep=0; 
    for(float y=2.0f;y>=-4.0f;y-=0.05f){
        ArtKeyframe k={}; k.emitterPos[0]=3;k.emitterPos[1]=2;k.emitterPos[2]=1.5f;k.emitterFwd[0]=-1;
        k.headPos[0]=-2;k.headPos[1]=y;k.headPos[2]=1.5f;k.headRight[1]=1;
        // distance-normalise so only the occlusion shows
        float d=std::sqrt(25.f+(y-2)*(y-2));
        art_render(&job,&k,&ep,1,mono.data(),L.data(),R.data(),nullptr);
        double e=0; for(int i=60;i<200;i++) e+=(double)L[i]*L[i]+(double)R[i]*R[i];
        double db=10*std::log10(std::max(e*d*d,1e-20));
        if(y<2.0f){ double s=std::fabs(db-prev); if(s>maxStep)maxStep=s; }
        printf("y=%5.2f  %7.2f dB\n",y,db); prev=db;
    }
    printf("MAX STEP between neighbouring positions (5 cm): %.2f dB\n",maxStep);
}
