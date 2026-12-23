namespace MVoxel.Editor.Rendering.Vulkan;

internal sealed unsafe partial class VulkanVoxelRenderPipeline
{
    // 海面由世界 XZ 网格上的实心列构成。只追踪最低面与最高浪尖之间的薄层，
    // 无需为无限海面分配体素区块。主射线、路径反弹与太阳重建共享同一交点。
    private const string BlockSeaShader = """
        const float seaMiss = 3.402823e+38;

        bool InsideArea(int slot, vec2 point)
        {
            float shape = values[slot];
            if (shape < 0.5) return true;
            vec2 p = abs(point - vec2(values[slot+2],values[slot+3]));
            float r = values[slot+1];
            return shape < 1.5 ? max(p.x,p.y) <= r : dot(p,p) <= r*r;
        }

        // 在世界 XZ 平面裁剪整段射线，保留相机在区域外、射线中途进入的部分。
        bool ClipArea(int slot, vec3 ro, vec3 rd, inout float first, inout float last)
        {
            float shape = values[slot];
            if (shape < 0.5) return true;
            vec2 p = ro.xz - vec2(values[slot+2],values[slot+3]);
            vec2 d = rd.xz;
            float r = values[slot+1];
            if (shape < 1.5)
            {
                for (int j=0;j<2;++j)
                {
                    if (abs(d[j]) < 1e-9)
                    {
                        if (abs(p[j]) > r) return false;
                        continue;
                    }
                    vec2 span = (vec2(-r,r)-p[j])/d[j];
                    first = max(first,min(span.x,span.y));
                    last = min(last,max(span.x,span.y));
                }
            }
            else
            {
                float a = dot(d,d);
                if (a < 1e-18) return dot(p,p) <= r*r;
                float center = -dot(p,d)/a;
                vec2 nearPoint = p + center*d;
                float h = r*r - dot(nearPoint,nearPoint);
                if (h < 0.0) return false;
                float halfSpan = sqrt(h/a);
                first = max(first,center-halfSpan);
                last = min(last,center+halfSpan);
            }
            return first <= last;
        }

        bool InsideShelter(int index, vec3 p, out vec3 lo, out vec3 hi)
        {
            int slot = P_EXCLUSION_START + index * 6;
            lo = vec3(values[slot], values[slot+1], values[slot+2]);
            hi = vec3(values[slot+3], values[slot+4], values[slot+5]);
            return all(greaterThanEqual(p,lo)) && all(lessThanEqual(p,hi));
        }

        bool PrecipitationAllowed(vec3 p)
        {
            if (!InsideArea(P_PRECIPITATION_AREA, p.xz)) return false;
            vec3 lo, hi;
            for (int i = 0; i < int(values[P_EXCLUSION_COUNT]); ++i)
                if (InsideShelter(i, p, lo, hi)) return false;
            return true;
        }

        // 从窗外开始走格。后续重叠或分离的排除盒仍在粒子命中时逐一判断。
        float PrecipitationStart(vec3 camera, vec3 ray, float first)
        {
            for (int i = 0; i < int(values[P_EXCLUSION_COUNT]); ++i)
            {
                vec3 lo, hi;
                if (!InsideShelter(i, camera + ray * first, lo, hi)) continue;
                float leave = seaMiss;
                for (int j = 0; j < 3; ++j)
                    if (abs(ray[j]) > 1e-7)
                        leave = min(leave, ((ray[j] > 0.0 ? hi[j] : lo[j]) - camera[j]) / ray[j]);
                first = max(first, leave);
            }
            return first;
        }

        vec2 SeaOffset()
        {
            uint seed = uint(values[P_WATER_SEED]);
            return vec2((seed*uvec2(2654435761u,2246822519u)) >> 16u)/64.0;
        }

        // 世界空间的平滑随机场。四个角同时散列，避免给无限海面分配噪声纹理。
        float SeaNoise(vec2 p)
        {
            uvec2 k = uvec2(ivec2(floor(p)));
            uvec4 h = (k.x + uvec4(0,1,0,1))*0x9e3779b9u
                    + (k.y + uvec4(0,0,1,1))*0x85ebca6bu;
            h = (h ^ (h >> 16u))*0x7feb352du;
            h = (h ^ (h >> 15u))*0x846ca68bu;
            vec4 v = vec4(h >> 8u)*(2.0/16777216.0)-1.0;
            vec2 f = fract(p);
            f = f*f*(3.0-2.0*f);
            vec2 rows = mix(v.xz,v.yw,f.x);
            return mix(rows.x,rows.y,f.y);
        }

        // 时间只以整数倍相位参与，保证正放、倒放和跳帧可循环。
        vec2 SeaColumn(vec2 cell, vec2 flow, float frequency, float phase, float layers)
        {
            vec2 p = (cell + vec2(0.5)) * frequency;
            vec2 uv = vec2(dot(p,flow), dot(p,vec2(-flow.y,flow.x)));
            float detail = values[P_WATER_DETAIL_STRENGTH];
            vec2 drift = vec2(cos(phase),sin(phase));
            vec2 field = uv/values[P_WATER_PATCH_SCALE] + SeaOffset();
            float bank = SeaNoise(field*0.115 + 0.22*drift);
            float bend = SeaNoise(field*vec2(0.19,0.32) + 0.18*drift.yx + 31.7);
            float spread = values[P_WATER_SPREAD];
            float warp = values[P_WATER_WARP];
            float swell = sin(dot(uv,vec2(0.43,-0.16*spread)) + 2.7*bank*warp - phase);
            float ridge = uv.x + warp*(3.9*bank + 1.8*bend + 0.48*swell) - phase;
            if (values[P_OCEAN_SWELL] > 0.0)
            {
                float swellPhase = dot(cell+.5,flow)*values[P_WATER_BLOCK_SIZE]*6.2831853/values[P_OCEAN_LENGTH];
                swell += .57*values[P_OCEAN_SWELL]*sin(swellPhase-phase+bank);
            }
            ridge += .75*values[P_OCEAN_CURL]*sin(ridge);
            float crest = cos(ridge);
            float ripples = sin(dot(uv,vec2(1.83,0.71*spread)) + 3.1*bend*warp - 2.0*phase);
            float chop = sin(dot(uv,vec2(3.29,-1.54*spread)) + 2.2*bank*warp + ripples - 3.0*phase);
            float breakup = (0.09 + 0.16*detail)*ripples + 0.09*detail*chop;
            float wave = 0.31*swell + 0.19*bank + (0.48+0.19*bend)*crest + breakup;
            wave *= 1.0 + values[P_WATER_VARIATION]*(0.62*bank - 0.34*bend);
            float level = floor(clamp(0.45 + 0.61*wave,0.0,1.0)*layers + 0.5);
            // 白沫仅沿迎浪面断续出现，不给整块最高台阶铺白。
            float lip = cos(ridge-0.36+0.20*breakup);
            float foam = smoothstep(0.87,0.99,lip)*smoothstep(0.40,0.79,wave+breakup+0.16*bend);
            if (values[P_OCEAN_RETURN] > 0.0)
                foam = max(foam,values[P_OCEAN_RETURN]*smoothstep(.86,1.0,cos(uv.x*1.7+phase+3.0*bend))*max(0.0,-wave));
            return vec2(level, foam);
        }

        float SeaIntersection(vec3 origin, vec3 dir, float limit, out vec3 normal, out vec2 column)
        {
            normal = vec3(0,1,0);
            column = vec2(0);
            if (values[144] < 0.5 || limit <= 0.001) return seaMiss;
            float base = values[145];
            float size = values[P_WATER_BLOCK_SIZE];
            float layers = values[P_WATER_BLOCK_LAYERS];
            if (size < 0.5 || layers < 0.5)
            {
                if (abs(dir.y) <= 0.00001) return seaMiss;
                float plane = (base-origin.y)/dir.y;
                if (size > 0.5 && dir.y > 0.0) normal.y = -1.0;
                return plane > 0.001 && plane <= limit &&
                    InsideArea(P_WATER_AREA,origin.xz + dir.xz*plane) ? plane : seaMiss;
            }

            float ceiling = base + layers*size;
            float start = 0.001;
            float finish = limit;
            if (abs(dir.y) > 1e-8)
            {
                vec2 slab = (vec2(base,ceiling)-origin.y)/dir.y;
                start = max(start,min(slab.x,slab.y));
                finish = min(finish,max(slab.x,slab.y));
            }
            else if (origin.y < base || origin.y > ceiling) return seaMiss;
            if (start > finish || !ClipArea(P_WATER_AREA,origin,dir,start,finish)) return seaMiss;

            vec2 flow = vec2(values[P_WATER_FLOW_X],values[P_WATER_FLOW_Z]);
            flow = dot(flow,flow)>0.0001 ? normalize(flow) : vec2(1,0);
            float frequency = 6.28318530718*size/max(values[P_WATER_WAVE_LENGTH],2.0*size);
            float phase = values[P_WATER_BLOCK_PHASE];
            // 在薄层入口重新设定距离原点，避免远处跨格时累加大数吞掉小步长。
            vec3 entry = origin + start*dir;
            vec2 grid = entry.xz/size;
            vec2 stepDir = sign(dir.xz);
            vec2 cell = floor(grid);
            if (dir.x < 0.0 && grid.x == cell.x) cell.x -= 1.0;
            if (dir.z < 0.0 && grid.y == cell.y) cell.y -= 1.0;
            vec2 stride = size/max(abs(dir.xz),vec2(1e-20));
            vec2 edge = (cell + max(stepDir,vec2(0)) - grid)*stepDir*stride;
            if (dir.x == 0.0) edge.x = seaMiss;
            if (dir.z == 0.0) edge.y = seaMiss;

            float at = 0.0;
            vec2 previous = vec2(0);
            vec3 wall = vec3(0);
            // 只在接近水平且一直没有撞到浪峰的极端方向上触及遍历上限。
            for (int i=0; i<2048; ++i)
            {
                column = SeaColumn(cell,flow,frequency,phase,layers);
                float top = base + column.x*size;
                float y = entry.y + dir.y*at;
                if (i>0)
                {
                    float oldTop = base + previous.x*size;
                    if (y >= min(oldTop,top) && y < max(oldTop,top))
                    {
                        normal = wall;
                        if (oldTop > top) column = previous;
                        return start + at;
                    }
                }
                float next = min(edge.x,edge.y);
                if (abs(dir.y) > 1e-8)
                {
                    float surface = (top-origin.y)/dir.y;
                    if (surface >= start + at && surface <= min(finish,start + next))
                    {
                        normal = vec3(0,-sign(dir.y),0);
                        return surface;
                    }
                }
                if (next >= finish-start) break;
                previous = column;
                at = next;
                bvec2 crossAxis = lessThanEqual(edge,edge.yx);
                wall = crossAxis.x ? vec3(-stepDir.x,0,0) : vec3(0,0,-stepDir.y);
                if (crossAxis.x) { cell.x += stepDir.x; edge.x += stride.x; }
                if (crossAxis.y) { cell.y += stepDir.y; edge.y += stride.y; }
            }
            return seaMiss;
        }

        // 仅在着色时查找穿过当地水位的实体盒。复用追踪栈，离岸节点整棵剔除。
        float ShoreDistance2(vec3 p, vec3 lo, vec3 hi)
        {
            if (p.y < lo.y || p.y >= hi.y) return seaMiss;
            vec2 delta = max(max(lo.xz-p.xz,p.xz-hi.xz),vec2(0));
            return dot(delta,delta);
        }

        float ShoreFoam(vec3 point, vec3 normal, float crest, inout vec3 color)
        {
            float size = values[P_WATER_BLOCK_SIZE];
            float width = values[P_WATER_SHORE_WIDTH];
            vec3 p = point - normal*0.001;
            if (size > 0.5) p.xz = (floor(p.xz/size)+0.5)*size;
            p.y = point.y + 0.001;
            vec3 local = p - vec3(values[16],values[17],values[18]);
            float best = width*width;
            int top = 1;
            stack[0].x = 0;
            while (top > 0)
            {
                int i = stack[--top].x;
                if (i < 0 || i >= int(values[95])) continue;
                BvhNode node = nodes[i];
                if (ShoreDistance2(local,vec3(node.minimum.xyz),vec3(node.maximum.xyz)) >= best) continue;
                if (node.links.x >= 0)
                {
                    if (top+2 <= P_SOFT_BVH_STACK)
                    {
                        stack[top++].x = node.links.x;
                        stack[top++].x = node.links.y;
                    }
                    continue;
                }
                int end = min(node.links.z+node.links.w,int(values[94]));
                for (int j=node.links.z; j<end; ++j)
                {
                    VoxelCell c = cells[j];
                    if (c.color.a <= 0.0 || (c.metadata.x & 65536u) != 0u) continue;
                    vec3 lo = vec3(c.position.xyz);
                    vec3 span = vec3(max((ivec3(c.position.w) >> ivec3(0,8,16)) & 255,ivec3(1)));
                    best = min(best,ShoreDistance2(local,lo,lo+span));
                }
            }
            if (best >= width*width) return 0.0;
            float d = sqrt(best)/width;
            float phase = size > 0.5 ? values[P_WATER_BLOCK_PHASE] :
                (values[P_WATER_ANIMATION_ENABLED] > 0.5 ? values[P_WATER_TIME]*values[P_WATER_ANIMATION_SPEED] : 0.0);
            vec2 drift = vec2(cos(phase),sin(phase));
            vec2 uv = p.xz + SeaOffset();
            float swell = SeaNoise(uv*0.13+0.34*drift);
            float fleck = SeaNoise(uv*0.73+0.52*drift.yx);
            float front = 0.49+0.23*swell+0.11*fleck+0.12*crest;
            float wash = 1.0-smoothstep(front-0.14,front+0.34,d);
            float rim = 1.0-smoothstep(0.035,0.15,abs(front-d));
            float lace = smoothstep(-0.34,0.37,fleck+0.38*swell+0.3*crest);
            float foam = max(1.0-smoothstep(0.08,0.32,d),max(wash*lace,rim*(0.58+0.42*lace)));
            float strength = values[P_WATER_SHORE_FOAM]*(1.0-smoothstep(0.78,1.0,d));
            color = mix(color,vec3(0.16,0.83,0.78),strength*wash*0.74);
            color = mix(color,vec3(0.91,0.99,1.0),strength*foam);
            return strength*foam;
        }

        vec3 BlockSeaColor(vec3 baseColor, vec3 normal, vec2 column)
        {
            float layers = values[P_WATER_BLOCK_LAYERS];
            float height = layers > 0.0 ? column.x/layers : 0.5;
            vec3 tint = mix(vec3(0.38,0.44,0.64),vec3(1.0),min(height*2.0,1.0));
            tint *= mix(vec3(1.0),vec3(2.1,2.35,1.78),max(2.0*height-1.0,0.0));
            float foam = normal.y > 0.5 ? column.y*values[P_WATER_BLOCK_FOAM] : 0.0;
            return mix(baseColor*tint*(normal.y > 0.5 ? 1.0 : 0.72),vec3(0.76,0.96,1.0),foam);
        }
        """;
}
