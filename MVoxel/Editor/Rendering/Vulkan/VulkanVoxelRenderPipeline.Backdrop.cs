namespace MVoxel.Editor.Rendering.Vulkan;

internal sealed unsafe partial class VulkanVoxelRenderPipeline
{
    // 天幕只替换主射线背景。画幅原点在左下角，圆盘、星点与云的尺度统一按画面高度计算。
    private const string BackdropShader = """
        vec3 ArtColor(int slot)
        {
            return vec3(values[slot], values[slot+1], values[slot+2]);
        }

        float ArtHash(ivec2 cell, uint seed)
        {
            return float(Hash(uint(cell.x)*1597334677u ^ uint(cell.y)*3812015801u ^ seed) >> 8) / 16777216.0;
        }

        float ArtNoise(vec2 p, uint seed)
        {
            ivec2 c = ivec2(floor(p));
            vec2 f = smoothstep(vec2(0), vec2(1), fract(p));
            return mix(mix(ArtHash(c,seed),ArtHash(c+ivec2(1,0),seed),f.x),
                       mix(ArtHash(c+ivec2(0,1),seed),ArtHash(c+ivec2(1),seed),f.x),f.y);
        }

        vec3 PaintedSky(vec2 screen)
        {
            float aspect = values[11] / values[15];
            vec2 p = vec2(screen.x * aspect, 1.0-screen.y);
            float rows = values[P_SKY_ART_PIXEL_ROWS];
            if (rows > 0.0) p = (floor(p * rows) + 0.5) / rows;
            float h = values[P_SKY_ART_SKYLINE];
            float above = (p.y-h) / max(1.0-h, .001);
            float t = p.y > h ? above : (h-p.y)/max(h,.001);
            vec3 sky = mix(ArtColor(P_SKY_ART_HORIZON),
                p.y > h ? ArtColor(P_SKY_ART_ZENITH) : ArtColor(P_SKY_ART_LOWER),
                pow(clamp(t,0.0,1.0),values[P_SKY_ART_GRADIENT]));

            if (values[P_SKY_ART_STAR_DENSITY] > 0.0 && above > 0.0)
            {
                vec2 q = p * 42.0;
                ivec2 cell = ivec2(floor(q));
                uint seed = uint(values[P_SKY_ART_STAR_SEED]);
                float rank = ArtHash(cell, seed);
                if (rank < values[P_SKY_ART_STAR_DENSITY]*.38)
                {
                    vec2 center = .17 + .66*vec2(ArtHash(cell,seed+1u),ArtHash(cell,seed+2u));
                    float power = ArtHash(cell,seed+3u);
                    float star = 1.0-smoothstep(.01,.045+.095*power,length(fract(q)-center));
                    sky += mix(vec3(.6,.8,1),vec3(1,.86,.68),rank*2.5)*star*
                        (.15+power*power)*values[P_SKY_ART_STAR_BRIGHTNESS]*smoothstep(0.0,.35,above);
                }
            }

            float r = values[P_SKY_ART_RADIUS];
            vec2 disk = p-vec2(values[P_SKY_ART_DISC_X]*aspect,values[P_SKY_ART_DISC_Y]);
            float phase = values[P_SKY_ART_PHASE];
            if (r > 0.0 && abs(phase) > 0.0)
            {
                vec2 d = disk/r;
                float aa = min(.3,.7/(r*values[15]));
                float chord = sqrt(max(0.0,1.0-d.y*d.y));
                float light = smoothstep(-aa,aa,sign(phase)*d.x-(1.0-2.0*abs(phase))*chord);
                float mask = 1.0-smoothstep(1.0-aa,1.0+aa,length(d));
                vec3 sun = ArtColor(P_SKY_ART_DISC_COLOR);
                sky += sun*values[P_SKY_ART_GLOW]*sqrt(abs(phase))*exp(-1.2*max(0.0,length(d)-1.0));
                sky = mix(sky, sun*(1.25+.25*d.y), mask*light);
            }

            if (above > 0.0 && values[P_SKY_ART_CLOUD_COVER] > 0.0 && values[P_SKY_ART_CLOUD_OPACITY] > 0.0)
            {
                float angle = radians(values[P_SKY_ART_CLOUD_ANGLE]);
                vec2 drift = vec2(cos(angle),sin(angle))*values[P_WEATHER_TIME]*values[P_SKY_ART_CLOUD_SPEED];
                for (int i=0; i<3; ++i)
                {
                    if (i >= int(values[P_SKY_ART_LAYERS])) break;
                    uint seed = uint(values[P_SKY_ART_CLOUD_SEED])+uint(i)*379u;
                    vec2 q = (p-drift*(.45+.34*float(i)))*values[P_SKY_ART_CLOUD_SCALE]*(1.45-.35*float(i));
                    q.y *= values[P_SKY_ART_CLOUD_STRETCH];
                    q.y += .4*ArtNoise(q*.53,seed+8u);
                    float body = ArtNoise(q,seed);
                    vec2 detail = mat2(1.71,1.2,-1.2,1.71)*q;
                    float curl = ArtNoise(detail,seed+1u);
                    float n = .62*body+.25*curl+.13*ArtNoise(detail*2.24,seed+5u);
                    float edge = 1.0-values[P_SKY_ART_CLOUD_COVER]+.045*float(i);
                    float soft = values[P_SKY_ART_CLOUD_SOFTNESS];
                    float opacity = smoothstep(edge-soft,edge+soft,n)*values[P_SKY_ART_CLOUD_OPACITY];
                    float rim = 1.0-smoothstep(edge,edge+.18,n);
                    vec3 cloud = mix(ArtColor(P_SKY_ART_CLOUD_SHADE),ArtColor(P_SKY_ART_CLOUD_LIGHT),
                        clamp(.15+.52*curl+.32*rim+.22*exp(-5.0*length(disk))*abs(phase)*step(.0001,r),0.0,1.0));
                    sky = mix(sky,cloud,opacity*smoothstep(0.0,.12,above)*(.68+.15*float(i)));
                }
            }
            return sky*exp2(values[P_SKY_ART_EXPOSURE]);
        }
        """;
}
