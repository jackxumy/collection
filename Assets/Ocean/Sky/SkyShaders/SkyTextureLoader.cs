using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace Water
{
    // Original IterationRP noise and combined atmosphere table. Texture formats
    // are explicitly linear: colour conversion would corrupt density/optical depth.
    internal sealed class SkyTextureLoader : IDisposable
    {
        const float Planet=6360f,Top=6420f,MoonStrength=.025f;
        public Texture3D Atmosphere { get; private set; }
        public Texture3D BaseNoise { get; private set; }
        public Texture3D DetailNoise { get; private set; }
        byte[] lightingPlane;

        public void Load()
        {
            LoadAtmosphere();
            BaseNoise=LoadVolume("Clouds/CloudShapeNoise",128,128,128,GraphicsFormat.R8G8B8A8_UNorm,4,TextureWrapMode.Repeat,false);
            DetailNoise=LoadVolume("Clouds/CloudErosionNoise",32,32,32,GraphicsFormat.R8G8B8A8_UNorm,4,TextureWrapMode.Repeat,false);
            Shader.SetGlobalTexture("_AtmosphereScatteringLut",Atmosphere);
            Shader.SetGlobalTexture("_CloudShapeNoise",BaseNoise);
            Shader.SetGlobalTexture("_CloudErosionNoise",DetailNoise);
        }
        internal void LoadAtmosphere()
        {
            Atmosphere = LoadVolume("Sky/AtmosphereScatteringLut", 512, 128, 33,
                GraphicsFormat.R16G16B16A16_SFloat, 8, TextureWrapMode.Clamp, true);
        }

        private static byte[] ReadVolume(string name, int size)
        {
            var asset = Resources.Load<TextAsset>(name);
            if (!asset)
                throw new InvalidOperationException("Missing sky texture volume: " + name);
            byte[] bytes = asset.bytes;
            Resources.UnloadAsset(asset);
            if (bytes.Length != size)
                throw new InvalidOperationException("Invalid sky texture volume size: " + name);
            return bytes;
        }

        private void KeepLightingPlane(byte[] bytes, int planeSize)
        {
            lightingPlane = new byte[planeSize];
            Buffer.BlockCopy(bytes, bytes.Length - planeSize, lightingPlane, 0, planeSize);
        }

        Texture3D LoadVolume(string name,int width,int height,int depth,GraphicsFormat format,int stride,TextureWrapMode wrap,bool keepLighting)
        {
            byte[] bytes = ReadVolume(name, width * height * depth * stride);
            if (keepLighting)
                KeepLightingPlane(bytes, width * height * stride);
            // Filter cloud noise to the ray/pixel footprint; the atmosphere LUT
            // retains its exact original table without mip averaging.
            bool noise=!keepLighting;
            var texture=new Texture3D(width,height,depth,format,noise ? TextureCreationFlags.MipChain : TextureCreationFlags.None)
            { name=name,wrapMode=wrap,filterMode=noise ? FilterMode.Trilinear : FilterMode.Bilinear };
            texture.SetPixelData(bytes,0); texture.Apply(noise,true);
            return texture;
        }
        static float Half(byte[] data,int offset)
        {
            int bits=data[offset]|data[offset+1]<<8,exponent=(bits>>10)&31,mantissa=bits&1023;
            float value=exponent==0 ? mantissa*5.96046448e-8f : exponent<31 ? Mathf.Pow(2,exponent-15)*(1+mantissa/1024f) : 0;
            return (bits&32768)!=0 ? -value : value;
        }
        Color Texel(int x,int y)
        {
            int p=(x+y*512)*8;
            return new Color(Half(lightingPlane,p),Half(lightingPlane,p+2),Half(lightingPlane,p+4),1);
        }
        Color Sample(float u,float v,int minX,int maxX,int minY,int maxY)
        {
            float x=Mathf.Clamp(u*512-.5f,minX,maxX),y=Mathf.Clamp(v*128-.5f,minY,maxY);
            int ix=Mathf.FloorToInt(x),iy=Mathf.FloorToInt(y);
            return Color.LerpUnclamped(Color.LerpUnclamped(Texel(ix,iy),Texel(Mathf.Min(ix+1,maxX),iy),x-ix),
                Color.LerpUnclamped(Texel(ix,Mathf.Min(iy+1,maxY)),Texel(Mathf.Min(ix+1,maxX),Mathf.Min(iy+1,maxY)),x-ix),y-iy);
        }
        static Color LMS(Color v)
        {
            return new Color(Mathf.Max(0,v.r*1.6858f-v.g*.4624f-v.b*.0069f),
                Mathf.Max(0,-v.r*.0374f+v.g*1.0598f-v.b*.0742f),Mathf.Max(0,-v.r*.0283f-v.g*.1119f+v.b*1.0491f),1);
        }
        static float Coord(float x,float original,float combined) => (.5f+Mathf.Clamp01(x)*(original-1))/combined;
        public void Lighting(float altitude,Vector3 sunDirection,out Color solar,out Color lunar,out Color skylight)
        {
            float r=Mathf.Clamp(Planet+Mathf.Max(altitude,1)*.001f,Planet+.001f,Top-.001f);
            solar=Direct(r,sunDirection.y); lunar=Direct(r,-sunDirection.y)*MoonStrength;
            skylight=(Irradiance(r,sunDirection.y)+Irradiance(r,-sunDirection.y)*MoonStrength)*3;
        }
        Color Direct(float r,float mu)
        {
            float h=Mathf.Sqrt((Top-Planet)*(Top+Planet)),rho=Mathf.Sqrt((r-Planet)*(r+Planet));
            float distance=Mathf.Max(0,-r*mu+Mathf.Sqrt(Mathf.Max(0,r*r*mu*mu+(Top-r)*(Top+r))));
            Color transmission=Sample(Coord((distance-(Top-r))/(rho+h-(Top-r)),256,512),Coord(rho/h,64,128),0,255,0,63);
            float sine=Planet/r,horizon=-Mathf.Sqrt(Mathf.Max(0,1-sine*sine));
            float visibility=Mathf.SmoothStep(0,1,Mathf.InverseLerp(-sine*.005f,sine*.005f,mu-horizon));
            return LMS(transmission*new Color(1.68194f,1.85149f,1.91198f))*visibility;
        }
        Color Irradiance(float r,float mu)
        {
            return LMS(Sample(Coord(mu*.5f+.5f,64,512),Coord((r-Planet)/60,16,128)+.5f,0,63,64,79));
        }
        public void Dispose()
        {
            Release(Atmosphere); Release(BaseNoise); Release(DetailNoise);
            Atmosphere=null; BaseNoise=null; DetailNoise=null; lightingPlane=null;
        }

        private static void Release(Texture texture)
        {
            if (!texture)
                return;
            if (Application.isPlaying)
                UnityEngine.Object.Destroy(texture);
            else
                UnityEngine.Object.DestroyImmediate(texture);
        }
    }
}


