#ifndef SKY_ATMOSPHERIC_SCATTERING_INCLUDED
#define SKY_ATMOSPHERIC_SCATTERING_INCLUDED
float RayleighScatteringPhase(float nu) { return .059683104*(nu*nu+1); }
float MieScatteringPhase(float g,float nu)
{
    float gg=g*g;
    return .1193662*(1-gg)/(2+gg)*(1+nu*nu)*pow(max(.001,1+gg-2*g*nu),-1.5);
}
#endif
