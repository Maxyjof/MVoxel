using MVoxel.Voxels;
using MVoxel.Rendering;
using MVoxel.Core;

namespace MVoxel.Editor.Templates;

internal static class SnowInn
{
    public static void Light(RenderSettings r)
    {
        r.PathTracingEnabled = true;
        r.PathSamplesPerFrame = 3;
        r.PathMaxAccumulatedSamples = 256;
        r.MaxBounces = 4;
        r.PathDenoising = true;
        r.PathDenoiseStrength = .73F;
        r.DepthOfField = true;
        r.ApertureRadius = 1;
        r.FocusDistance = 206;
        r.ShowGround = false;
        r.SkyTop = new(.13F,.24F,.43F);
        r.SkyHorizon = new(.42F,.56F,.74F);
        r.SkyAmbient = .44F;
        r.SunColor = new(.68F,.82F,1);
        r.SunAzimuthDegrees = 87;
        r.SunElevationDegrees = 48;
        r.SunIntensity = 1.55F;
        r.ShadowSoftness = .09F;
        r.EmissiveIntensity = 2.4F;
        r.RadianceClamp = 22;
        r.FogColor = new(.45F,.62F,.74F);
        r.FogDensity = .021F;
        r.FogStart = 213;
        r.FogSkyBlend = .62F;
        r.FogNoiseStrength = .55F;
        r.FogNoiseScale = .032F;
        r.FogSunScatterStrength = .16F;
        r.WeatherSnowIntensity = .011F;
        r.SnowShapes = 2 | 4 | 8;
        r.SnowSize = 1.28F;
        r.WeatherWindStrength = .72F;
        r.WeatherSeed = 41;
        r.WeatherViewDistance = 222;
        r.BloomEnabled = true;
        r.BloomThreshold = .95F;
        r.BloomIntensity = .62F;
        r.BloomRadius = 37;
        r.Vignette = .58F;
        r.Tone = ToneCurve.AcesNarkowicz;
        r.Exposure = -.74F;
    }

    public static VoxelWorld Preview()
    {
        var world = new VoxelWorld();
        foreach (var (_, part) in Build())
            foreach (var (p,v) in part.EnumerateOccupied()) world.Set(p,v);
        return world;
    }

    public static List<(string Name, VoxelWorld World)> Build()
    {
        List<(string, VoxelWorld)> parts = [];
        VoxelWorld Part(string name)
        {
            var part = new VoxelWorld();
            parts.Add((name,part));
            return part;
        }

        var w = Part("雪原与驿道");
        const int snow = 0xe4f3ff, ice = 0xa1bad2, log = 0x603630, oak = 0x99543a,
            trim = 0xc58b53, dark = 0x321f26, tile = 0x973e31, brick = 0xb6553a, stone = 0x655966,
            fire = 0xff922e, gold = 0xffbb52;
        void Box(int x,int y,int z,int a,int b,int c,int rgb,bool glow=false)
        {
            var color = new Rgba32((byte)(rgb>>16),(byte)(rgb>>8),(byte)rgb);
            TemplateKit.Box(w,x,y,z,a,b,c,glow ? TemplateScenes.Glow(color) : new VoxelValue(color));
        }
        void Dot(int x,int y,int z,int color) => Box(x,y,z,x,y,z,color);
        int H(int x,int y,int z) => TemplateKit.Hash(x,y,z,719);
        int Terrain(int x,int z) => (int)(Math.Max(0,-z-24)*.51 + Math.Max(0,Math.Abs(x)-51)*.42
            + Math.Max(0,TemplateKit.Fbm(x,z,31,3,.035F)-.42F)*Math.Clamp(Math.Max(Math.Abs(x),Math.Abs(z))-24,0,13));
        int[] road = [0x846c62,0x9f8573,0x75616a,0x8c7370];
        int[] roof = [brick,log,tile,0x713832];
        for(int x=-142;x<=120;x++)
        for(int z=-151;z<=116;z++)
        {
            int y=Terrain(x,z);
            double lane=Math.Abs(x-10*Math.Sin(z*.11)-3);
            bool path=(z>20 && (lane<7+H(x,0,z)%3 || (z<40 && Math.Abs(x)<31) || z is >50 and <60)) || x is >26 and <47 && z<51;
            int color=path ? road[H(x/2,1,z/2)%4] : snow;
            Box(x,y-1,z,x,y,z,color);
            if(path && H(x,2,z)%12==0) Dot(x,y,z,ice);
        }

        // 以主脊为基准。屋面覆盖到一层檐口，窗洞随屋面生成，避免瓦片穿进阁楼。
        const int plaster=0xe1c29a, coal=0x312834;
        int Slope(int z) => 54-(Math.Abs(z)*8+2)/5;
        w=Part("石基与木屋");
        Box(-26,1,-21,26,3,21,stone);
        for(int y=4;y<=19;y++)
        {
            int c=y%6==0 ? dark : y<12 ? oak : plaster;
            Box(-26,y,-21,26,y,-21,c);
            Box(-26,y,21,26,y,21,c);
        }
        foreach(int x in new[]{-26,26})
        for(int z=-21;z<=21;z++)
        {
            int top=Slope(z)-1;
            Box(x,4,z,x,top,z,plaster);
            for(int y=6;y<=top;y+=3) Dot(x,y,z,oak);
            if(z%7==0) Box(x,3,z,x,top,z,log);
        }
        foreach(int x in new[]{-26,-18,-10,2,11,19,26})
            Box(x,1,22,x+1,17,22,dark);
        foreach(int y in new[]{4,11,12,18,27,28,38,39})
        {
            if(y<20) Box(-27,y,22,27,y,22,log);
            int r=Math.Min(22,(54-y)*5/8);
            Box(27,y,-r,27,y,r,dark);
        }

        w=Part("鱼鳞瓦与残雪");
        for(int z=-25;z<=25;z++)
        {
            int y=Slope(z);
            for(int x=-29;x<=29;x++)
            {
                if(z>=17 && Math.Abs(x+4)<=9 || z>=13 && z<=21 && (Math.Abs(x+21)<=4 || Math.Abs(x-15)<=4)) continue;
                int shade=H((x+32+(z&1))/3,0,z)%4;
                Box(x,y-2,z,x,y,z,roof[shade]);
                float drift=TemplateKit.Fbm(x,z,24,4,.14F)+H(x,y,z)%6*.008F;
                if(drift>.50F-Math.Abs(z)*.001F || Math.Abs(z)==25 || Math.Abs(x)==29)
                    Box(x,y+1,z,x,y+(drift>.69F?2:1),z,snow);
                if(Math.Abs(x)>=28) Box(x,y-3,z,x,y-1,z,z%4==0?oak:dark);
            }
        }
        Box(-30,54,-1,30,55,1,log);
        Box(-30,56,0,30,56,0,trim);
        for(int x=-30;x<=30;x+=5)
        {
            Box(x,55,-1,x+1,57,1,dark);
            Box(x,58,-1,x+1,58,1,snow);
            if(H(x,0,7)%2==0) Box(x+2,57,0,x+3,57,0,snow);
        }

        // 窗台和窗楣向外挑出，灯面退入深色窗套。
        w=Part("暖窗与壁灯");
        void Window(int x,int y,int z,int r,int h,bool side=false)
        {
            void Panel(int u,int v,int d,int a,int b,int color,bool lit=false)
            {
                if(side) Box(x+d,y+v,z+u,x+d,y+b,z+a,color,lit);
                else Box(x+u,y+v,z+d,x+a,y+b,z+d,color,lit);
            }
            Panel(-r-1,-1,0,r+1,h,dark);
            Panel(-r,0,1,r,h-1,fire,true);
            Panel(-r,h-2,1,r,h-1,gold,true);
            foreach(int i in new[]{-r-1,r+1})
            {
                Panel(i,0,1,i,h,log);
                Panel(i,0,2,i,h,dark);
            }
            Panel(-r-1,-1,2,r+1,-1,trim);
            Panel(-r-1,h,2,r+1,h,dark);
            if(r>=5) foreach(int i in new[]{-2,2}) Panel(i,0,2,i,h-1,oak);
        }
        foreach(int x in new[]{-22,-14,7,15,23}) Window(x,5,22,2,4);
        Window(27,32,0,5,5,true);
        Window(27,6,-13,5,4,true);
        Window(27,6,1,5,4,true);
        Window(27,6,15,5,4,true);
        void Lamp(int x,int y,int z)
        {
            Box(x-1,y,z-1,x+1,y,z+1,dark);
            Box(x,y+1,z,x,y+2,z,gold,true);
            Box(x-1,y+3,z-1,x+1,y+3,z+1,dark);
            Dot(x,y+4,z,snow);
        }

        w=Part("平顶老虎窗");
        foreach(int x in new[]{-21,15})
        {
            for(int z=12;z<=22;z++)
            {
                int bottom=Math.Min(Slope(z)-1,33);
                Box(x-4,bottom,z,x+4,34,z,z%3==0?log:oak);
            }
            Box(x-5,35,11,x+5,35,25,dark);
            Box(x-5,36,12,x+5,36,25,snow);
            Window(x,26,23,3,7);
            Box(x-5,23,20,x+5,23,26,log);
            Box(x-4,24,26,x+4,24,26,dark);
            for(int i=-4;i<=4;i+=2) Box(x+i,24,26,x+i,26,26,oak);
            Box(x-4,27,26,x+4,27,26,log);
        }

        w=Part("二层入口与挑檐");
        Box(-12,12,17,4,24,29,oak);
        for(int i=-11;i<=11;i++)
        {
            int top=33-Math.Abs(i);
            int x=i-4;
            if(Math.Abs(i)<=8) Box(x,23,29,x,top-2,29,i%3==0?log:plaster);
            int join=(54-top)*5/8;
            Box(x,top-2,join,x,top,33,dark);
            Box(x,top+1,join,x,top+2,33,snow);
            if(i%3==0) Box(x,top-1,33,x,top-1,34,oak);
        }
        Box(-12,13,30,4,14,30,coal);
        foreach(int x in new[]{-12,-8,0,4}) Box(x,14,30,x,23,31,dark);
        Box(-7,14,30,-1,23,30,0x812f25);
        for(int x=-7;x<=-1;x+=2) Box(x,14,31,x,22,31,0xb34728);
        Box(-6,21,32,-2,21,32,trim);
        Dot(-2,17,32,trim);
        Lamp(-10,17,32); Lamp(2,17,32);
        Window(-4,25,30,1,3);

        w=Part("外楼梯与悬台");
        for(int z=22;z<=39;z++)
            Box(-16,13,z,7,13,z,z%3==0?log:oak);
        foreach(int x in new[]{-16,7})
        {
            foreach(int z in new[]{26,38})
            {
                Box(x,1,z,x+1,13,z+1,dark);
                Box(x,1,z,x+1,3,z+1,stone);
                for(int b=1;b<=4;b++) Box(x,8+b,z-b,x+1,8+b,z-b,log);
            }
            Box(x,14,30,x,16,39,log);
            Box(x,17,30,x,17,39,trim);
        }
        Box(-16,14,39,-11,16,39,log);
        Box(0,14,39,7,16,39,log);
        for(int i=0;i<13;i++)
        {
            int z=40+i;
            Box(-10,12-i,z,-1,13-i,z,i%3==0?log:oak);
            foreach(int x in new[]{-11,0})
            {
                Box(x,12-i,z,x,16-i,z,dark);
                Dot(x,17-i,z,trim);
                if(i%4==0) Box(x,1,z,x,16-i,z,log);
            }
        }
        Lamp(-15,17,39); Lamp(6,17,39);

        w=Part("侧翼与山墙阳台");
        Box(27,28,-9,34,29,9,log);
        Box(34,32,-9,34,32,9,trim);
        for(int z=-9;z<=9;z+=3) Box(34,30,z,34,32,z,log);
        foreach(int z in new[]{-9,9})
        {
            Box(27,30,z,34,32,z,dark);
            for(int i=0;i<6;i++) Box(28+i,23+i,z,28+i,28,z,oak);
        }
        Box(27,1,-3,37,19,11,oak);
        Box(28,20,-4,38,21,12,dark);
        Box(28,22,-4,38,22,12,snow);
        Window(38,13,4,4,6,true);
        Window(38,5,4,5,4,true);
        Window(32,5,12,3,4);
        Window(32,14,12,2,4);
        Box(27,10,12,39,11,15,log);
        Box(27,12,12,39,12,15,snow);
        foreach(int a in new[]{28,37})
        {
            Box(a,1,14,a+1,10,15,dark);
            Box(a,13,12,a,20,12,log);
            Box(a,1,14,a+1,3,15,stone);
        }
        for(int i=0;i<6;i++)
        {
            Box(29,20-i,12+i,39,20-i,12+i,log);
            Box(29,21-i,12+i,39,21-i,12+i,snow);
        }
        Box(37,10,-3,41,11,11,dark);
        Box(37,12,-3,41,12,11,snow);
        foreach(int z in new[]{-3,11}) Box(40,1,z,41,9,z+1,log);
        for(int i=0;i<7;i++)
        {
            int y=15-i;
            Box(8,y,21+i,30,y,21+i,tile);
            Box(8,y+1,21+i,30,y+1,21+i,snow);
        }
        foreach(int x in new[]{9,18,27})
        {
            Box(x,1,27,x+1,9,28,dark);
            for(int i=0;i<4;i++) Box(x,6+i,27-i,x+1,6+i,27-i,oak);
        }
        for(int x=11;x<=24;x+=4)
        {
            Box(x,1,24,x+2,3,26,coal);
            Box(x,4,24,x+2,5,26,brick);
            Box(x,6,24,x+2,6,26,trim);
        }

        w=Part("砖砌烟囱");
        for(int y=0;y<=56;y++)
        for(int x=-34;x<=-28;x++)
        for(int z=5;z<=11;z++)
            Dot(x,y,z,H((x+36+y%2)/2,y,(z+y%2)/2)%3==0?brick:log);
        foreach(int y in new[]{12,36,49,55}) Box(-35,y,4,-27,y,12,stone);
        Box(-35,57,4,-27,57,12,snow);
        Box(-33,57,6,-29,57,10,dark);
        for(int x=-33;x<=-29;x++)
        for(int z=6;z<=10;z++)
            if(H(x,1,z)%3!=0) Box(x,58,z,x,58+H(x,2,z)%2,z,fire,true);

        w=Part("货箱与木围栏");
        foreach(int x in new[]{-36,18})
        {
            for(int i=0;i<4;i++)
            {
                int a=x+i*6;
                Box(a,1,45,a,5,45,log);
                Box(a,4,45,a+5,4,45,oak);
                Box(a,5,45,a+5,5,45,snow);
            }
            Lamp(x,5,45);
        }
        for(int i=0;i<9;i++)
        {
            int x=i<6?9+i%3*4:-27+(i-6)*4,z=i<6?30+i/3*4:33,h=2+H(i,1,1)%4;
            Box(x,1,z,x+3,h,z+3,i%3==0?tile:i%3==1?0x386662:oak);
            Box(x+1,1,z,x+1,h+1,z+3,trim);
            Box(x,h+1,z+1,x+3,h+1,z+1,trim);
        }

        void Fir(int x,int z,int h)
        {
            int bottom=Terrain(x,z);
            Box(x-1,bottom,z,x,bottom+h*3/4,z+1,dark);
            Box(x,bottom+h*3/4,z,x,bottom+h,z,0x164044);
            for(int level=0;level<8;level++)
            {
                int y=bottom+h*(3+level)/11;
                int radius=Math.Max(3,h*(11-level)/45);
                for(int i=-radius;i<=radius;i++)
                for(int j=-radius;j<=radius;j++)
                {
                    double d=Math.Sqrt(i*i+j*j);
                    double branch=Math.Sin(7*Math.Atan2(j,i)+level*4+x);
                    if(d>radius*(.83+.17*branch)-H(x+i,y,z+j)%3*.3) continue;
                    int top=y+(int)((radius-d)*.87+branch*.6);
                    Box(x+i,top-1,z+j,x+i,top,z+j,level%2==0?0x104344:0x11615a);
                    if(TemplateKit.Fbm(i+x,j+z,level+41,2,.24F)>.48F) Dot(x+i,top+1,z+j,snow);
                }
            }
            Box(x,bottom+h-4,z,x,bottom+h+1,z,0x17534f);
            Dot(x,bottom+h+2,z,snow);
        }
        w=Part("山谷松林");
        for(int row=0;row<6;row++)
        for(int k=-7;k<=4;k++)
            Fir(k*18+H(k,row,0)%11,-32-row*20-H(row,1,k)%9,24+H(k,9,row)%31);
        Fir(-44,0,54); Fir(-38,28,24); Fir(46,-22,46); Fir(60,1,37);
        Fir(-61,-8,57); Fir(-77,2,68); Fir(-90,22,53); Fir(-51,24,38);
        Fir(-108,-7,79); Fir(-88,-38,69); Fir(18,-70,65);
        w=Part("前景雪松");
        Fir(-16,55,19); Fir(65,21,32); Fir(3,73,31); Fir(76,56,31);
        Fir(16,81,24); Fir(84,73,43); Fir(74,38,26);
        return parts;
    }
}
