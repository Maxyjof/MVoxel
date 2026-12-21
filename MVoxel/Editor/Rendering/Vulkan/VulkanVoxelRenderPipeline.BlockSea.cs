namespace MVoxel.Editor.Rendering.Vulkan;

internal sealed unsafe partial class VulkanVoxelRenderPipeline
{
    // 海面由世界 XZ 网格上的实心列构成。只追踪最低面与最高浪尖之间的薄层，
    // 无需为无限海面分配体素区块。主射线、路径反弹与太阳重建共享同一交点。
    private const string BlockSeaShader = """
        const float seaMiss = 3.402823e+38;

        // 每个方向使用整数倍相位，保证正放、倒放、跳帧时同一时刻的列高完全确定。
        vec2 SeaColumn(vec2 cell, vec2 flow, float frequency, float phase, float layers)
        {
            vec2 p = (cell + vec2(0.5)) * frequency;
            vec2 uv = vec2(dot(p,flow), dot(p,vec2(-flow.y,flow.x)));
            float detail = values[P_WATER_DETAIL_STRENGTH];
            float swell = sin(uv.x + 0.31*uv.y - phase + 0.45*sin(uv.y*0.57 - phase));
            float crossWave = sin(0.73*uv.x - 0.62*uv.y - phase + 1.7);
            float chop = sin(1.71*uv.x + 1.12*uv.y - 2.0*phase + 0.4);
            float wave = (0.67*swell + 0.33*crossWave + 0.23*detail*chop) / (1.0 + 0.23*detail);
            float level = floor(clamp(0.5 + 0.61*wave,0.0,1.0)*layers + 0.5);
            return vec2(level, wave);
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
                return plane > 0.001 && plane <= limit ? plane : seaMiss;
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
            if (start > finish) return seaMiss;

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

        vec3 BlockSeaColor(vec3 baseColor, vec3 normal, vec2 column)
        {
            float layers = values[P_WATER_BLOCK_LAYERS];
            float height = layers > 0.0 ? column.x/layers : 0.5;
            float light = (0.76 + 0.44*height) * (normal.y > 0.5 ? 1.0 : 0.69);
            float foam = normal.y > 0.5 && height >= 0.99
                ? smoothstep(0.62,0.91,column.y)*values[P_WATER_BLOCK_FOAM] : 0.0;
            return mix(baseColor*light,vec3(0.84,0.96,1.0),foam);
        }
        """;
}
