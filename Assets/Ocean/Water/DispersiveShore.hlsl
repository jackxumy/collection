// Jeschke & Wojtan (2023), Algorithms 1–4. The state stores free surface,
// water column, and discharge at the east and north faces, respectively.
static const int2 X=int2(1,0), Z=int2(0,1);
Texture2D<float4> _Bulk, _Alpha, _Velocity, _OldVelocity, _History;
Texture2D<float4> _Spectrum, _DepthPairA, _DepthPairB, _Transported, _Faces;
RWTexture2D<float4> _Aux;
int2 Grid(int2 p) { return clamp(p,0,255); }
float4 CellState(int2 p) { return _State[Grid(p)]; }
float2 FaceVelocity(int2 p,float2 q)
{
    float2 donor=float2(q.x>=0 ? CellState(p).y : CellState(p+X).y,
                        q.y>=0 ? CellState(p).y : CellState(p+Z).y);
    return q/max(.001,donor);
}

[numthreads(8,8,1)]
void Initialize(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;
    float bed=_Coast[p].z;
    float4 target=_Forcing[p];
    float h=_Coast[p].x>=0 ? max(0,target.x-bed) : 0;
    _Next[p]=float4(bed+h,h,h>0 ? target.zw : float2(0,0));
    _Aux[p]=float4(0,h,0,0); // previous surface residual and previous bulk depth
}

// Equation 13 and Appendix C. Store alpha at each field's own location.
// The diffusion pseudo-timestep is .25; limit the face weights for FTCS.
float CenterAlpha(int2 p)
{
    float h=CellState(p).y;
    float2 grad=.5*float2(CellState(p+X).y-CellState(p-X).y,
                          CellState(p+Z).y-CellState(p-Z).y)/_Cell;
    return min(h*h*exp(-.01*dot(grad,grad))/64,1.98/dot(rcp(_Cell),rcp(_Cell)));
}

[numthreads(8,8,1)]
void Diffusivity(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;
    float a=CenterAlpha(p);
    _Next[p]=float4(a,0,.5*(a+CenterAlpha(p+X)),.5*(a+CenterAlpha(p+Z)));
}

float4 DiffusionFace(int2 p,int2 q,float4 value,float spacing)
{
    q=Grid(q);
    float4 a=_Alpha[p], b=_Alpha[q];
    // Conductance through two half cells in series. A nearly dry half
    // cannot inherit the deep neighbour's diffusivity across a beach step.
    float4 weight=(2*a*b/max(a+b,1e-12))*.25/(spacing*spacing);
    return weight*(_Bulk[q]-value);
}

[numthreads(8,8,1)]
void Diffuse(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;
    float4 v=_Bulk[p];
    _Next[p]=v+DiffusionFace(p,p-X,v,_Cell.x)+DiffusionFace(p,p+X,v,_Cell.x)
              +DiffusionFace(p,p-Z,v,_Cell.y)+DiffusionFace(p,p+Z,v,_Cell.y);
}

float BulkDepth(int2 p) { p=Grid(p); return max(0,_Bulk[p].x-_Coast[p].z); }
float2 DonorDepth(int2 p,float2 u)
{
    float h=BulkDepth(p);
    return float2(u.x>=0 ? h : BulkDepth(p+X),u.y>=0 ? h : BulkDepth(p+Z));
}

[numthreads(8,8,1)]
void BulkVelocity(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;
    float2 q=_Bulk[p].zw;
    float oldH=_History[p].y;
    float2 h=float2(q.x>=0 ? oldH : _History[Grid(p+X)].y,
                    q.y>=0 ? oldH : _History[Grid(p+Z)].y);
    float2 limit=_Cell/(4*_Dt);
    _Next[p]=float4(clamp(q/max(.001,h),-limit,limit),0,0);
}

float2 OldU(int2 p) { return _OldVelocity[Grid(p)].xy; }
float2 BulkQ(int2 p) { return _Bulk[Grid(p)].zw; }

[numthreads(8,8,1)]
void BulkStep(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;
    float2 u=OldU(p), q=BulkQ(p);
    float2 h=max(.001,DonorDepth(p,u));
    // Appendix A, equations 19-20, written as incoming fluxes on all
    // four faces of each staggered velocity control volume.
    float2 west=.5*(BulkQ(p-X).x+float2(q.x,BulkQ(p+Z-X).x));
    float2 east=.5*(q.x+float2(BulkQ(p+X).x,BulkQ(p+Z).x));
    float2 south=.5*(BulkQ(p-Z).y+float2(BulkQ(p+X-Z).y,q.y));
    float2 north=.5*(q.y+float2(BulkQ(p+X).y,BulkQ(p+Z).y));
    float2 fromWest=max(west,0)/_Cell.x, fromEast=max(-east,0)/_Cell.x;
    float2 fromSouth=max(south,0)/_Cell.y, fromNorth=max(-north,0)/_Cell.y;
    // Near a bank an adjacent deep face can transport more than this shallow
    // velocity control volume contains. Keep the explicit upwind update a
    // convex combination, rather than extrapolating beyond all upstream speeds.
    float2 incoming=fromWest+fromEast+fromSouth+fromNorth;
    float2 du=(fromWest*(OldU(p-X)-u)+fromEast*(OldU(p+X)-u)
              +fromSouth*(OldU(p-Z)-u)+fromNorth*(OldU(p+Z)-u))
              *(_Dt/max(h,_Dt*incoming));
    float eta=_Bulk[p].x;
    float2 sill=_Coast[p].yw;
    float2 neighbourEta=float2(_Bulk[Grid(p+X)].x,_Bulk[Grid(p+Z)].x);
    // Once the upstream surface clears the sill, gravity acts along the
    // entire free-surface slope, including a thin sheet draining downhill.
    float2 pressure=(eta-neighbourEta)*step(sill+.00001,max(eta,neighbourEta));
    float2 limit=_Cell/(4*_Dt);
    float2 un=clamp(u+du+_Dt*9.81*pressure/_Cell,-limit,limit);
    float2 donorEta=float2(un.x>=0 ? eta : _Bulk[Grid(p+X)].x,
                           un.y>=0 ? eta : _Bulk[Grid(p+Z)].x);
    un*=step(.00001,donorEta-sill)*float2(p.x<255,p.y<255);
    _Next[p]=float4(u,un);
}

[numthreads(8,8,1)]
void SpectrumInput(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;
    float4 residual=_State[p]-_Bulk[p];
    float previous=_History[p].x;
    _Next[p]=float4(.5*(previous+residual.x),residual.z,residual.w,0);
    _Aux[p]=float4(residual.x,BulkDepth(p),0,0);
}

float2 Conj(float2 a){ return float2(a.x,-a.y); }
float2 TimesI(float2 a){ return float2(-a.y,a.x); }
float2 Product(float2 a,float2 b){ return a.x*b+a.y*TimesI(b); }

// OceanFFT's transform uses exp(+ikx). This derivative translates from cell
// centres to positive faces and remains real for self-conjugate Nyquist bins.
float2 FaceGradient(float k,float dx,float2 eta)
{
    float angle=.5*k*dx;
    return Product(float2(-k*sin(angle),-k*cos(angle)),eta);
}

float2 AiryPair(float depth,float k,float beta,float2 qx,float2 qz,float2 gx,float2 gz)
{
    if(k>0)
    {
        float omega=sqrt(9.81*k*tanh(min(k*depth,12.0)))/beta;
        float sine,cosine;
        sincos(omega*_Dt,sine,cosine);
        float factor=sine*omega/(k*k);
        qx=cosine*qx-factor*gx;
        qz=cosine*qz-factor*gz;
    }
    // One complex inverse transform returns qx and -qz.
    return Conj(qx+TimesI(qz))/65536;
}

[numthreads(8,8,1)]
void Airy(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;
    float4 a=_Spectrum[p], b=_Spectrum[(-p)&255];
    float2 eta=.5*(a.xy+Conj(b.xy));
    float2 qx=-.5*TimesI(a.xy-Conj(b.xy));
    float2 qz=a.zw;
    int2 bin=((p+128)&255)-128;
    float2 k=2*PI*bin/(256*_Cell);
    float lengthK=length(k);
    float2 discreteK=2*sin(.5*k*_Cell)/_Cell;
    float beta=lengthK>0 ? sqrt(dot(k,discreteK))/lengthK : 1;
    float2 gx=FaceGradient(k.x,_Cell.x,eta), gz=FaceGradient(k.y,_Cell.y,eta);
    _Next[p]=float4(AiryPair(1,lengthK,beta,qx,qz,gx,gz),AiryPair(4,lengthK,beta,qx,qz,gx,gz));
    _Aux[p]=float4(AiryPair(16,lengthK,beta,qx,qz,gx,gz),AiryPair(64,lengthK,beta,qx,qz,gx,gz));
}

float4 Vel(int2 p){return _Velocity[Grid(p)];}
float2 Divergence(int2 p)
{
    float4 v=Vel(p);
    float2 d=float2(v.x-Vel(p-X).x,v.z-Vel(p-X).z)/_Cell.x
            +float2(v.y-Vel(p-Z).y,v.w-Vel(p-Z).w)/_Cell.y;
    return float2(.5*(d.x+d.y),d.y);
}
float Gain(float div){return exp(_Dt*min(-div,-.25*div));}

[numthreads(8,8,1)]
void Amplify(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;
    float4 a=_DepthPairA[p],b=_DepthPairB[p];
    float2 h=.5*(BulkDepth(p)+float2(BulkDepth(p+X),BulkDepth(p+Z)));
    float2 q=lerp(a.xy,a.zw,saturate((h-1)/3));
    q=lerp(q,b.xy,saturate((h-4)/12));
    q=lerp(q,b.zw,saturate((h-16)/48))*float2(1,-1);
    float2 d=Divergence(p);
    q*=float2(Gain(.5*(d.x+Divergence(p+X).x)),Gain(.5*(d.x+Divergence(p+Z).x)));
    float residual=_State[p].x-_Bulk[p].x;
    _Next[p]=float4(residual*Gain(d.y),0,q);
}

float4 CubicWeights(float t)
{
    float t2=t*t,t3=t2*t;
    return .5*float4(-t+2*t2-t3,2-5*t2+3*t3,t+4*t2-3*t3,-t2+t3);
}

float4 Cubic(int2 origin,float2 offset)
{
    // Split before adding the grid index so sub-ULP motions keep floor and frac consistent.
    int2 p=origin+(int2)floor(offset);
    float2 t=frac(offset);
    float4 wx=CubicWeights(t.x),wy=CubicWeights(t.y);
    float4 sum=0;
    [unroll] for(int j=0;j<4;j++)
    {
        float4 row=0;
        [unroll] for(int i=0;i<4;i++)
            row+=wx[i]*_Transported[Grid(p+int2(i-1,j-1))];
        sum+=wy[j]*row;
    }
    float4 a=_Transported[Grid(p)],b=_Transported[Grid(p+X)];
    float4 c=_Transported[Grid(p+Z)],d=_Transported[Grid(p+X+Z)];
    return clamp(sum,min(min(a,b),min(c,d)),max(max(a,b),max(c,d)));
}

float2 Mid(int2 p){float4 v=Vel(p);return .5*(v.xy+v.zw);}
float2 MidFaceX(int2 p){return float2(Mid(p).x,.25*(Mid(p).y+Mid(p+X).y+Mid(p-Z).y+Mid(p+X-Z).y));}
float2 MidFaceZ(int2 p){return float2(.25*(Mid(p).x+Mid(p+Z).x+Mid(p-X).x+Mid(p+Z-X).x),Mid(p).y);}

[numthreads(8,8,1)]
void Transport(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;
    float2 center=.5*(Vel(p).zw+float2(Vel(p-X).z,Vel(p-Z).w));
    float h=Cubic(p,-_Dt*center/_Cell).x;
    float2 q=float2(Cubic(p,-_Dt*MidFaceX(p)/_Cell).z,Cubic(p,-_Dt*MidFaceZ(p)/_Cell).w);
    _Next[p]=float4(h,0,q);
}

float2 LimitFlux(int2 p,float2 q)
{
    float2 sill=_Coast[p].yw;
    float2 donor=float2(q.x>=0 ? CellState(p).x : CellState(p+X).x,
                        q.y>=0 ? CellState(p).x : CellState(p+Z).x);
    float2 limit=max(0,donor-sill)*_Cell/(4*_Dt);
    return clamp(q,-limit,limit)*float2(p.x<255,p.y<255);
}

[numthreads(8,8,1)]
void Merge(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;
    float2 u=Vel(p).zw, bulk=DonorDepth(p,u)*u;
    float2 bothWet=min(CellState(p).y,float2(CellState(p+X).y,CellState(p+Z).y));
    float2 surface=LimitFlux(p,_Transported[p].zw)*step(.001,bothWet);
    float2 q=bulk+surface;
    float2 atX=float2(u.x,.25*(u.y+Vel(p+X).w+Vel(p-Z).w+Vel(p+X-Z).w));
    float2 atZ=float2(.25*(u.x+Vel(p-X).z+Vel(p+Z).z+Vel(p+Z-X).z),u.y);
    float hx=Cubic(p,.5*X+.5*_Dt*atX/_Cell).x;
    float hz=Cubic(p,.5*Z+.5*_Dt*atZ/_Cell).x;
    float2 massFlux=q+u*float2(hx,hz);

    // Hydrostatic reconstruction at the bank. The active water column starts
    // at the higher face sill, even when the upstream basin is much deeper.
    float2 sill=_Coast[p].yw;
    float2 left=max(0,CellState(p).x-sill);
    float2 right=max(0,float2(CellState(p+X).x,CellState(p+Z).x)-sill);
    float2 donor=float2(u.x>=0 ? left.x : right.x,u.y>=0 ? left.y : right.y);
    const float roughness=.025; // Manning coefficient for the shallow sand sheet.
    float2 sheetVelocity=u/(1+9.81*_Dt*roughness*roughness*abs(u)/pow(max(.001,donor),4.0/3.0));
    float2 sheetQ=donor*sheetVelocity;
    // The gravity-wave part of a Rusanov mass flux relaxes a surface step
    // downhill. Keep this dissipative flux out of the carried momentum.
    float2 sheetMass=sheetQ+.5*sqrt(9.81*max(left,right))*(left-right);
    float2 bedStep=sill-min(_Coast[p].z,float2(_Coast[Grid(p+X)].z,_Coast[Grid(p+Z)].z));
    float2 waveWeight=smoothstep(.2*_Cell,_Cell+bedStep,min(left,right));
    // A steep or breaking front also needs dissipative transport, including
    // where a narrow deep channel meets a steep reef.
    waveWeight*=1-smoothstep(.20,.50,abs(left-right)/_Cell);
    q=lerp(sheetQ,q,waveWeight);
    massFlux=lerp(sheetMass,massFlux,waveWeight);

    float4 target=_Forcing[p];
    float relaxation=1-exp(-4*_Dt*target.y);
    _Next[p]=float4(LimitFlux(p,lerp(massFlux,target.zw,relaxation)),
                    LimitFlux(p,lerp(q,target.zw,relaxation)));
}

[numthreads(8,8,1)]
void Advance(uint3 id:SV_DispatchThreadID)
{
    int2 p=id.xy;
    float4 f=_Faces[p];
    float2 inward=float2(p.x>0 ? _Faces[Grid(p-X)].x : 0,p.y>0 ? _Faces[Grid(p-Z)].y : 0);
    float h=max(0,_State[p].y-_Dt*dot(f.xy-inward,rcp(_Cell)));
    float bed=_Coast[p].z;
    float4 target=_Forcing[p];
    if(bed<0) h=lerp(h,max(0,target.x-bed),1-exp(-4*_Dt*target.y));
    _Next[p]=float4(bed+h,h,f.zw);
}
