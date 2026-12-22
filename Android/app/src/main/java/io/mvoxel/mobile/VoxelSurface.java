package io.mvoxel.mobile;

import java.util.Arrays;
import java.util.List;

/**
 * Orthographic solid preview. Only air-facing sides are submitted. The cell/face ID
 * buffer is written by exactly the same spans as the colour buffer. It can be held
 * constant through a stroke so brushing over a pixel twice never extrudes it twice.
 */
final class VoxelSurface {
    final List<Cell> cells;
    private final byte[] exposed;
    private final int[] shade;
    private final long[] order;
    private static final int CELL_BITS = 30;
    private static final int CELL_MASK = (1 << CELL_BITS) - 1;
    private int octant = -1;

    VoxelSurface(List<Cell> source) {
        cells = source;
        int n = cells.size();
        exposed = new byte[n];
        shade = new int[n];
        int capacity = 16;
        while (capacity < n * 1.6) capacity *= 2;
        int[] table = new int[capacity];
        int mask = capacity - 1;
        for (int i = 0; i < n; i++) {
            Cell c = cells.get(i);
            int slot = hash(c.x(), c.y(), c.z()) & mask;
            while (table[slot] != 0) slot = (slot + 1) & mask;
            table[slot] = i + 1;
        }
        int count = 0;
        for (int i = 0; i < n; i++) {
            Cell c = cells.get(i);
            int x = c.x(), y = c.y(), z = c.z();
            int faces = 0;
            if (x == Integer.MIN_VALUE || !has(table, x-1,y,z)) faces |= 1;
            if (x == Integer.MAX_VALUE || !has(table, x+1,y,z)) faces |= 2;
            if (y == Integer.MIN_VALUE || !has(table, x,y-1,z)) faces |= 4;
            if (y == Integer.MAX_VALUE || !has(table, x,y+1,z)) faces |= 8;
            if (z == Integer.MIN_VALUE || !has(table, x,y,z-1)) faces |= 16;
            if (z == Integer.MAX_VALUE || !has(table, x,y,z+1)) faces |= 32;
            if (faces != 0) count++;
            exposed[i] = (byte) faces;
            // A wall immediately beyond a face's edge blocks some diffuse light.
            // Cache the four-neighbour count; camera changes only need the masks.
            for (int bits = faces; bits != 0; bits &= bits-1) {
                int side = Integer.numberOfTrailingZeros(bits);
                int axis = side/2, sign = (side&1)==0 ? -1 : 1;
                int a = x + (axis == 0 ? sign : 0);
                int b = y + (axis == 1 ? sign : 0);
                int d = z + (axis == 2 ? sign : 0);
                int walls = 0;
                if (axis != 0) {
                    if (has(table,a-1,b,d)) walls++;
                    if (has(table,a+1,b,d)) walls++;
                }
                if (axis != 1) {
                    if (has(table,a,b-1,d)) walls++;
                    if (has(table,a,b+1,d)) walls++;
                }
                if (axis != 2) {
                    if (has(table,a,b,d-1)) walls++;
                    if (has(table,a,b,d+1)) walls++;
                }
                // Sample the local overhang in the direction of the key
                // light (-1, 2, 1). Store a four-bit ambient + key mask per
                // face. Hidden faces and faces facing away need no samples.
                boolean lit = side == 0 || side == 3 || side == 5;
                boolean shadow = lit && (has(table,a,b+1,d) || has(table,a-1,b+2,d+1)
                        || has(table,a-2,b+4,d+2));
                shade[i] |= (walls | (shadow ? 8 : 0)) << (side*4);
            }
        }
        order = new long[count];
    }

    private static int hash(int x, int y, int z) {
        int h = x * 73856093 ^ y * 19349663 ^ z * 83492791;
        return h ^ (h >>> 16);
    }

    private boolean has(int[] table, int x, int y, int z) {
        int mask = table.length - 1;
        int slot = hash(x,y,z) & mask;
        while (table[slot] != 0) {
            Cell c = cells.get(table[slot] - 1);
            if (x == c.x() && y == c.y() && z == c.z()) return true;
            slot = (slot + 1) & mask;
        }
        return false;
    }

    // Along any parallel view ray each signed grid coordinate is monotonic.
    // Their sum strictly increases when the ray crosses a voxel boundary.
    private void sort(int sx, int sy, int sz) {
        int direction = (sx > 0 ? 1 : 0) | (sy > 0 ? 2 : 0) | (sz > 0 ? 4 : 0);
        if (direction == octant) return;
        octant = direction;
        int n = 0;
        for (int i = 0; i < exposed.length; i++) {
            if (exposed[i] == 0) continue;
            Cell c = cells.get(i);
            long depth = (long)c.x()*sx + (long)c.y()*sy + (long)c.z()*sz;
            order[n++] = (depth << CELL_BITS) | i;
        }
        Arrays.sort(order);
    }

    static final class Projection {
        final double ox, oy, oz, cx, cy, scale;
        final double[] u, v, eye;
        final int w, h;

        Projection(int w, int h, double yaw, double pitch, double scale,
                   double x, double y, double z, double panX, double panY) {
            this.w = w;
            this.h = h;
            this.ox = x;
            this.oy = y;
            this.oz = z;
            this.cx = w * .5 + panX * scale;
            this.cy = h * .5 + panY * scale;
            this.scale = scale;
            double c = Math.cos(yaw), s = Math.sin(yaw), r = Math.cos(pitch), t = Math.sin(pitch);
            u = new double[] { c*scale, 0, -s*scale };
            v = new double[] { s*t*scale, -r*scale, c*t*scale };
            eye = new double[] { s*r,t,c*r };
        }

        double x(double x, double y, double z) { return cx + (x-ox)*u[0] + (z-oz)*u[2]; }
        double y(double x, double y, double z) { return cy + (x-ox)*v[0] + (y-oy)*v[1] + (z-oz)*v[2]; }

        // Invert screen position on the exact plane used by the floor grid.
        double floorX(double px, double py, double floor) {
            double y = py - cy - (floor-oy)*v[1];
            return ox + ((px-cx)*v[2] - y*u[2]) / (scale*scale*eye[1]);
        }
        double floorZ(double px, double py, double floor) {
            double y = py - cy - (floor-oy)*v[1];
            return oz + (y*u[0] - (px-cx)*v[0]) / (scale*scale*eye[1]);
        }
    }

    // Each projected face is a parallelogram. Cache the two rising edges
    // and one mirrored pair of edges per camera, rather than per voxel.
    private static final class Face {
        final int axis, bit, tone;
        final double ox, oy, ax, ay, bx, by, aSlope, bSlope;

        Face(Projection p, int axis, int tone) {
            this.axis = axis;
            this.tone = tone;
            bit = axis*2 + (p.eye[axis] > 0 ? 1 : 0);
            int a = (axis+1)%3, b = (axis+2)%3;
            ax = p.v[a] < 0 ? -p.u[a] : p.u[a];
            ay = Math.abs(p.v[a]);
            bx = p.v[b] < 0 ? -p.u[b] : p.u[b];
            by = Math.abs(p.v[b]);
            aSlope = ay == 0 ? 0 : ax/ay;
            bSlope = by == 0 ? 0 : bx/by;
            int sign = p.eye[axis] > 0 ? 1 : -1;
            ox = (p.u[axis]*sign - ax - bx)*.5;
            oy = (p.v[axis]*sign - ay - by)*.5;
        }

        void draw(Projection p, double x, double y, int rgb, int cellIndex, int occlusion, int[] pixels, int[] hit) {
            x += ox;
            y += oy;
            int start = Math.max(0, (int)Math.ceil(y - .5));
            int end = Math.min(p.h, (int)Math.ceil(y + ay + by - .5));
            if (start >= end) return;
            int id = ((cellIndex + 1) << 3) | bit;
            int local = (occlusion >>> (4*bit)) & 15;
            int intensity = tone - 14*(local & 7) - ((local & 8) != 0 ? 28 : 0);
            // Ground contacts only darken the workspace grid, never the pick buffer.
            int color = cellIndex < 0 ? 0x66050a10 :
                    0xff000000 | (((rgb & 0xff00ff)*intensity >>> 8) & 0xff00ff)
                    | (((rgb & 0x00ff00)*intensity >>> 8) & 0x00ff00);
            for (int row = start; row < end; row++) {
                double h = row + .5 - y;
                double left = h < ay ? aSlope*h : ax + (h-ay)*bSlope;
                double right = h < by ? bSlope*h : bx + (h-by)*aSlope;
                int first = Math.max(0, (int)Math.ceil(x + Math.min(left, right) - .500001));
                int last = Math.min(p.w, (int)Math.ceil(x + Math.max(left, right) - .499999));
                if (first >= last) continue;
                first += row*p.w;
                last += row*p.w;
                Arrays.fill(pixels, first, last, color);
                if (hit != null) Arrays.fill(hit, first, last, id);
            }
        }
    }

    void raster(Projection p, int[] pixels, int[] hit, Integer ground) {
        Arrays.fill(pixels, 0);
        if (hit != null) Arrays.fill(hit, 0);
        int sx = p.eye[0]>0 ? 1 : -1, sy = p.eye[1]>0 ? 1 : -1, sz = p.eye[2]>0 ? 1 : -1;
        sort(sx,sy,sz);
        Face[] faces = { new Face(p,0,sx > 0 ? 164 : 207), new Face(p,1,sy > 0 ? 256 : 124),
                         new Face(p,2,sz > 0 ? 205 : 175) };
        if (ground != null && p.eye[1] > .03) {
            // Project the underside of each occupied column in the lowest
            // two layers onto the floor. Use the same scan converter as the
            // scene so adjacent contacts join without seams or extra bitmaps.
            for (long key : order) {
                int i = (int)key & CELL_MASK;
                if ((exposed[i] & 4) == 0) continue;
                Cell cell = cells.get(i);
                int lift = cell.y()-ground;
                if (lift < 0 || lift > 1) continue;
                double x=cell.x()+.5*(lift+1), y=ground-1d, z=cell.z()-.5*(lift+1);
                faces[1].draw(p,p.x(x,y,z),p.y(x,y,z),0,-1,0,pixels,null);
            }
        }
        for (long key : order) {
            int i = ((int)key) & CELL_MASK;
            Cell cell = cells.get(i);
            double x = p.x(cell.x(),cell.y(),cell.z());
            double y = p.y(cell.x(),cell.y(),cell.z());
            if (x < -p.scale || x > p.w + p.scale || y < -p.scale || y > p.h + p.scale) continue;
            for (Face f : faces) {
                if ((exposed[i] & (1 << f.bit)) != 0 && Math.abs(p.eye[f.axis]) > 1e-9)
                    f.draw(p,x,y,cell.color(),i,shade[i],pixels,hit);
            }
        }
    }
}
