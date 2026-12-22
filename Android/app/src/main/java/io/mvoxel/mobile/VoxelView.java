package io.mvoxel.mobile;

import android.content.Context;
import android.content.res.Configuration;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Path;
import android.graphics.LinearGradient;
import android.graphics.Paint;
import android.graphics.Shader;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewConfiguration;
import java.util.List;

import io.mvoxel.mobile.VoxelSurface.Projection;

/** A single touch target for phones and tablets. Coordinates here are physical pixels. */
final class VoxelView extends View {
    // Desktop scene clear colour, orientation axes and rig overlay.
    private static final int BACKDROP = 0xff2b333e, EDGE = 0xff05101f, BONE = 0xee29e3ff, TIP = 0xffffbf33;
    private static final int[] AXIS = {0xfff85a70, 0xff74da6b, 0xff579fff};
    private static final String[] AXIS_NAME = {"X","Y","Z"};
    private final Path segment = new Path();
    private int direction = -1;
    private final Studio studio;
    private final Runnable changed;
    private final Paint ink = new Paint(Paint.ANTI_ALIAS_FLAG);
    private float density;
    private int slop;
    boolean penOnly, pressure;
    private int primaryId = -1, secondaryId = -1, strokeTool, brushRadius;
    private boolean penActive, navigationOnly;
    private double initialYaw, initialPitch, initialPanX, initialPanY, initialZoom;
    private VoxelSurface mesh;
    private Projection drawn;
    private Bitmap layer;
    private int[] pixels, hits;
    private int revision;
    private boolean dirty = true;
    private double yaw, pitch, centerX, centerY, centerZ, panX, panY, zoom;
    private double spanX, spanY;
    private int floor;

    private boolean stroke, multi, drag;
    private boolean poseMode, posing, angleSlider;
    private int posePart = -1, originalPart, originalAngle;
    private double pivotX, pivotY, lastBearing, dragDegrees;
    private float downX, downY, prevX, prevY;
    private double distance;
    private Projection strokeView;
    private List<Cell> strokeCells;
    private int previousHit;
    private final int[] cursor = new int[3];
    private boolean showCursor;

    VoxelView(Context context, Studio studio, Runnable changed) {
        super(context);
        this.studio = studio;
        this.changed = changed;
        updateMetrics();
        setClickable(true);
        setFocusable(true);
        fit();
    }

    @Override protected void onAttachedToWindow() {
        super.onAttachedToWindow();
        // Rebuilding the editor after a language change keeps this viewport instance.
        setContentDescription(L.t("三维体素视口，单指操作，双指平移和缩放"));
    }

    private void updateMetrics() {
        density = getResources().getDisplayMetrics().density;
        slop = ViewConfiguration.get(getContext()).getScaledTouchSlop();
    }

    @Override protected void onConfigurationChanged(Configuration configuration) {
        super.onConfigurationChanged(configuration);
        cancelGesture();
        updateMetrics();
        refresh();
    }

    void fit() {
        cancelGesture();
        yaw = .28;
        pitch = .21;
        zoom = 1;
        panX = panY = 0;
        List<Cell> cells = studio.cells();
        if (cells.isEmpty()) {
            centerX = centerZ = 0;
            centerY = 1;
            spanX = spanY = 15;
            floor = 0;
        } else {
            int minX = Integer.MAX_VALUE, minY = Integer.MAX_VALUE, minZ = Integer.MAX_VALUE;
            int maxX = Integer.MIN_VALUE, maxY = Integer.MIN_VALUE, maxZ = Integer.MIN_VALUE;
            for (Cell c : cells) {
                minX = Math.min(minX, c.x()); maxX = Math.max(maxX, c.x());
                minY = Math.min(minY, c.y()); maxY = Math.max(maxY, c.y());
                minZ = Math.min(minZ, c.z()); maxZ = Math.max(maxZ, c.z());
            }
            centerX = (minX + (double)maxX)*.5;
            centerY = (minY + (double)maxY)*.5;
            centerZ = (minZ + (double)maxZ)*.5;
            floor = minY;
            // A fixed frame of reference keeps the camera still during poses and edits.
            double x = (double)maxX-minX+1, y = (double)maxY-minY+1, z = (double)maxZ-minZ+1;
            spanX = Math.max(8, Math.hypot(x,z));
            spanY = Math.max(8, y * Math.cos(pitch) + spanX * Math.sin(pitch));
            if (!studio.bones().isEmpty()) spanX = Math.max(spanX, y*.95);
        }
        mesh = null;
        refresh();
    }

    // Retain the residuals of large integer centres across Android state restoration.
    float[] camera() {
        return new float[]{(float)yaw,(float)pitch,(float)zoom,(float)panX,(float)panY,
            (float)spanX,(float)spanY,(float)centerX,(float)centerY,(float)centerZ,
            (float)(centerX-(float)centerX),(float)(centerY-(float)centerY),(float)(centerZ-(float)centerZ),
            floor >> 16, floor & 65535};
    }

    void camera(float[] values) {
        if (values == null || values.length != 15) return;
        for (float f : values) if (!Float.isFinite(f)) return;
        if (values[2] <= 0 || values[5] < 1 || values[6] < 1) return;
        cancelGesture();
        yaw = values[0]; pitch = values[1]; zoom = values[2];
        panX = values[3]; panY = values[4];
        spanX = values[5]; spanY = values[6];
        centerX = (double)values[7] + values[10];
        centerY = (double)values[8] + values[11];
        centerZ = (double)values[9] + values[12];
        floor = ((int)values[13] << 16) | (int)values[14];
        refresh();
    }

    private Projection projection(int w, int h) {
        double scale = .92 * Math.min(w/spanX, h/spanY) * zoom;
        return new Projection(w,h,yaw,pitch,scale,centerX,centerY,centerZ,panX,panY);
    }

    private void refresh() {
        dirty = true;
        invalidate();
    }

    private void updateMesh() {
        if (mesh == null || revision != studio.revision) {
            mesh = new VoxelSurface(studio.cells());
            revision = studio.revision;
            dirty = true;
        }
    }

    private void prepare() {
        updateMesh();
        int w = getWidth(), h = getHeight();
        if (layer == null || layer.getWidth() != w || layer.getHeight() != h) {
            layer = Bitmap.createBitmap(w,h,Bitmap.Config.ARGB_8888);
            pixels = new int[w*h];
            hits = new int[w*h];
            dirty = true;
        }
        if (!dirty) return;
        drawn = projection(w,h);
        mesh.raster(drawn, pixels, stroke ? null : hits, floor);
        layer.setPixels(pixels,0,w,0,0,w,h);
        dirty = false;
    }

    @Override protected void onSizeChanged(int w, int h, int oldW, int oldH) {
        cancelGesture();
        updateMetrics();
        dirty = true;
    }

    @Override protected void onDetachedFromWindow() {
        cancelGesture();
        drawn = null;
        mesh = null;
        layer = null;
        pixels = hits = null;
        super.onDetachedFromWindow();
    }

    @Override public void onWindowFocusChanged(boolean focused) {
        super.onWindowFocusChanged(focused);
        // A floating window or popup may steal the stream without a final UP.
        if (!focused) cancelGesture();
    }

    /** Clean off-screen rendering at the requested aspect ratio, independent of display density. */
    Bitmap render(int width, int height) {
        if (width <= 0 || height <= 0) throw new IllegalArgumentException(L.t("无效的输出尺寸"));
        updateMesh();
        Projection p = projection(width,height);
        int[] data = new int[width*height];
        mesh.raster(p, data, null, null);
        for (int i = 0; i < data.length; i++) if (data[i] == 0) data[i] = BACKDROP;
        return Bitmap.createBitmap(data,width,height,Bitmap.Config.ARGB_8888);
    }

    @Override protected void onDraw(Canvas canvas) {
        if (getWidth() < 1 || getHeight() < 1) return;
        prepare();
        canvas.drawColor(BACKDROP);
        grid(canvas,drawn);
        canvas.drawBitmap(layer,0,0,null);
        if (studio.showBones && studio.selected >= 0 && studio.tool == 0) bones(canvas,drawn);
        if (showCursor && stroke) cursor(canvas,drawn);
        compass(canvas,drawn);
        if (posing) {
            float x = getWidth()*.5f;
            ink.setColor(0xe2172330);
            canvas.drawRoundRect(x-42*density,8*density,x+42*density,40*density,14*density,14*density,ink);
            ink.setTextSize(15*density);
            ink.setTextAlign(Paint.Align.CENTER);
            ink.setColor(0xffffc43b);
            canvas.drawText(studio.angle+"°",x,29*density,ink);
        }
    }

    private void grid(Canvas canvas, Projection p) {
        if (p.eye[1] < .03) return;
        double base = floor - .5;
        double mx = p.floorX(p.w*.5,p.h*.5,base), mz = p.floorZ(p.w*.5,p.h*.5,base);
        double stride = 1;
        while (stride*p.scale < Math.max(14*density, Math.max(p.w,p.h)/64d)) stride *= 2;
        double startX = Math.rint(mx/stride)*stride - .5, startZ = Math.rint(mz/stride)*stride - .5;
        int n = Math.min(160, 2 + (int)Math.ceil(Math.hypot(p.w,p.h)/p.eye[1]/p.scale/stride*.55));
        double radius = n*stride;
        // Cell boundaries use the same half-grid as stamp(). Only the grid
        // fades in the distance; keep the background a solid neutral slate.
        float floorY = (float)p.y(p.ox,base,p.oz);
        float depth = (float)Math.max(4*density, Math.min(p.h*.58, p.eye[1]*p.scale*stride*40));
        ink.setShader(new LinearGradient(0,floorY-depth,0,floorY,0x00779bc3,0xff779bc3,Shader.TileMode.CLAMP));
        ink.setStrokeWidth(Math.max(1, .75f*density));
        for (int i = -n; i <= n; i++) {
            double x = startX + i*stride, z = startZ + i*stride;
            ink.setAlpha((x+.5) % (stride*5) == 0 ? 118 : 64);
            line(canvas,p,x,base,startZ-radius,x,base,startZ+radius);
            ink.setAlpha((z+.5) % (stride*5) == 0 ? 118 : 64);
            line(canvas,p,startX-radius,base,z,startX+radius,base,z);
        }
        ink.setShader(null);
        ink.setStrokeWidth(1.2f*density);
        if (Math.abs(startZ) <= radius) {
            ink.setColor(0xc8e8545c);
            line(canvas,p,startX-radius,base,0,startX+radius,base,0);
        }
        if (Math.abs(startX) <= radius) {
            ink.setColor(0xc8569ce8);
            line(canvas,p,0,base,startZ-radius,0,base,startZ+radius);
        }
        if (Math.abs(startX) <= radius && Math.abs(startZ) <= radius) {
            ink.setColor(0xa06cd684);
            line(canvas,p,0,base,0,0,base+p.h/p.scale*2,0);
        }
    }

    private void line(Canvas c, Projection p, double x, double y, double z, double a, double b, double d) {
        c.drawLine((float)p.x(x,y,z),(float)p.y(x,y,z),(float)p.x(a,b,d),(float)p.y(a,b,d),ink);
    }

    // Tapered, outlined segments as in ImGuiEditorWindow.RigOverlay.
    private void bones(Canvas canvas, Projection p) {
        List<Bone> skeleton = studio.bones();
        if (skeleton.isEmpty()) return;
        ink.setStrokeJoin(Paint.Join.ROUND);
        for (Bone b : skeleton) {
            float x = (float)p.x(b.x(),b.y(),b.z()), y = (float)p.y(b.x(),b.y(),b.z());
            float ex = (float)p.x(b.ex(),b.ey(),b.ez()), ey = (float)p.y(b.ex(),b.ey(),b.ez());
            float dx = ex-x, dy = ey-y, length = (float)Math.hypot(dx,dy);
            if (length < 1) continue;
            float ratio = Math.min(5.4f*density/length,.14f);
            float bx = x+dx*.25f, by = y+dy*.25f;
            segment.rewind();
            segment.moveTo(x,y);
            segment.lineTo(bx+dy*ratio,by-dx*ratio);
            segment.lineTo(ex,ey);
            segment.lineTo(bx-dy*ratio,by+dx*ratio);
            segment.close();
            ink.setStyle(Paint.Style.FILL);
            ink.setColor(BONE);
            canvas.drawPath(segment,ink);
            ink.setStyle(Paint.Style.STROKE);
            ink.setColor(EDGE);
            ink.setStrokeWidth(1.25f*density);
            canvas.drawPath(segment,ink);
            ink.setStrokeWidth(Math.max(1,.88f*density));
            ink.setColor(0xffffffff);
            canvas.drawLine(x,y,ex,ey,ink);
        }
        ink.setStyle(Paint.Style.FILL);
        Bone root = skeleton.get(0);
        joint(canvas,p,root.x(),root.y(),root.z(),true);
        for (Bone b : skeleton)
            joint(canvas,p,b.ex(),b.ey(),b.ez(),studio.selected == b.part());
    }

    private void joint(Canvas c, Projection p, float x, float y, float z, boolean selected) {
        float u = (float)p.x(x,y,z), v = (float)p.y(x,y,z);
        float unit = density*(selected ? 12f : 10f);
        ink.setColor(EDGE);
        c.drawCircle(u,v,unit*.47f,ink);
        ink.setColor(selected ? TIP : BONE);
        c.drawCircle(u,v,unit*.35f,ink);
        ink.setColor(EDGE);
        c.drawCircle(u,v,unit*.16f,ink);
    }

    // As in the desktop orientation widget, hide nodes nearly parallel
    // to the camera to avoid obscuring the hub.
    private float compassRadius(Projection p) {
        return Math.min(p.w,p.h) < 130*density ? 0 : 38*density;
    }

    private void compass(Canvas c, Projection p) {
        float r = compassRadius(p);
        if (r == 0) return;
        float x = p.w-r-7*density, y = r+7*density;
        ink.setTextAlign(Paint.Align.CENTER);
        ink.setTextSize(.31f*r);
        ink.setStyle(Paint.Style.FILL);
        if (direction >= 0) {
            ink.setColor(0x95252b35);
            c.drawCircle(x,y,r,ink);
        }
        for (int pass=0; pass<2; pass++) {
            for (int a=0;a<3;a++) {
                if (Math.abs(p.eye[a]) > .77) continue;
                int sign = (pass==0) == (p.eye[a]>0) ? -1 : 1;
                float u = x+(float)(p.u[a]/p.scale*r*.72*sign);
                float v = y+(float)(p.v[a]/p.scale*r*.72*sign);
                boolean positive = sign>0;
                if (positive) {
                    ink.setColor(AXIS[a]);
                    ink.setStrokeWidth(.06f*r);
                    c.drawLine(x,y,u,v,ink);
                }
                float radius = (positive ? .23f : .145f)*r;
                ink.setColor(positive ? AXIS[a] : EDGE);
                c.drawCircle(u,v,radius,ink);
                ink.setStyle(Paint.Style.STROKE);
                ink.setStrokeWidth(.04f*r);
                ink.setColor(positive ? EDGE : AXIS[a]);
                c.drawCircle(u,v,radius,ink);
                ink.setStyle(Paint.Style.FILL);
                if (positive) c.drawText(AXIS_NAME[a],u,v-(ink.ascent()+ink.descent())*.5f,ink);
            }
        }
        float hub = .26f*r;
        ink.setColor(0xff73d4ff);
        c.drawCircle(x,y,hub,ink);
        ink.setStyle(Paint.Style.STROKE);
        ink.setStrokeWidth(.15f*hub);
        ink.setColor(EDGE);
        c.drawCircle(x,y,hub,ink);
        c.drawRect(x-hub*.51f,y-hub*.40f,x+hub*.51f,y+hub*.40f,ink);
        ink.setStyle(Paint.Style.FILL);
    }

    private int compassHit(float x,float y) {
        Projection p = drawn;
        if (p == null) return -1;
        float r = compassRadius(p);
        if (r == 0) return -1;
        double dx = (x-(p.w-r-7*density))/r, dy = (y-r-7*density)/r;
        if (Math.hypot(dx,dy)<.32) return 6;
        double best=.35;
        int picked=-1;
        for (int a=0; a<3; a++) {
            if (Math.abs(p.eye[a]) > .77) continue;
            for (int sign=-1; sign<=1; sign+=2) {
                double error=Math.hypot(dx-p.u[a]/p.scale*.72*sign,dy-p.v[a]/p.scale*.72*sign);
                if (error < best) {
                    best=error;
                    picked=2*a+(sign>0 ? 1 : 0);
                }
            }
        }
        return picked;
    }

    private void snapDirection(int node) {
        int sign = (node & 1) == 0 ? -1 : 1;
        switch (node/2) {
            case 0: yaw=sign*Math.PI/2; pitch=0; break;
            case 1: yaw=0; pitch=sign*Math.PI/2; break;
            case 2: yaw=sign>0 ? 0 : Math.PI; pitch=0; break;
            default: yaw=.28; pitch=.21; break;
        }
        refresh();
    }

    private void cursor(Canvas canvas, Projection p) {
        double r = brushRadius+.5;
        ink.setColor(strokeTool == 2 ? 0xffff806f : 0xffb4fff4);
        ink.setStrokeWidth(1.2f*density);
        for (int i=0; i<8; i++) {
            double x = cursor[0] + ((i&1)==0 ? -r:r);
            double y = cursor[1] + ((i&2)==0 ? -r:r);
            double z = cursor[2] + ((i&4)==0 ? -r:r);
            if ((i&1)==0) line(canvas,p,x,y,z,x+2*r,y,z);
            if ((i&2)==0) line(canvas,p,x,y,z,x,y+2*r,z);
            if ((i&4)==0) line(canvas,p,x,y,z,x,y,z+2*r);
        }
    }

    void cancelGesture() {
        if (posing) {
            studio.select(originalPart);
            if (studio.angle != originalAngle) studio.pose(originalAngle);
            posing = false;
            invalidate();
        }
        posePart = -1;
        if (direction >= 0) { direction = -1; invalidate(); }
        if (stroke) {
            studio.endStroke(false);
            stroke = false;
            refresh();
        }
        strokeView = null;
        strokeCells = null;
        primaryId = secondaryId = -1;
        penActive = multi = drag = showCursor = false;
    }

    // Palm rejection can arrive after the first contact already moved the
    // camera. Roll back that gesture before resolving the pen's first hit.
    private void rejectContact() {
        if (primaryId >= 0 && (multi || drag && !posing)) {
            yaw = initialYaw;
            pitch = initialPitch;
            panX = initialPanX;
            panY = initialPanY;
            zoom = initialZoom;
            refresh();
        }
        cancelGesture();
    }

    void poseMode(boolean enabled) {
        if (poseMode == enabled) return;
        cancelGesture();
        poseMode = enabled;
    }

    private int pick(float x, float y) {
        prepare();
        if (x >= 0 && x < drawn.w && y >= 0 && y < drawn.h) {
            int id = hits[(int)y*drawn.w+(int)x];
            if (id != 0) {
                Cell c = mesh.cells.get((id >>> 3)-1);
                return studio.partAt(c.x(),c.y(),c.z());
            }
        }
        return -1;
    }

    private void select(float x, float y) {
        studio.select(pick(x,y));
        invalidate();
        changed.run();
    }

    private void startPose() {
        originalPart = studio.selected;
        originalAngle = studio.angle;
        studio.select(posePart);
        posing = true;
        dragDegrees = studio.angle;
        List<Bone> bones = studio.bones();
        Bone pivot = bones.get(0);
        for (Bone b : bones) if (b.part() == posePart) { pivot = b; break; }
        double x = posePart == 0 ? pivot.x() : pivot.ex();
        double y = posePart == 0 ? pivot.y() : pivot.ey();
        double z = posePart == 0 ? pivot.z() : pivot.ez();
        pivotX = drawn.x(x,y,z);
        pivotY = drawn.y(x,y,z);
        // A side view collapses the XY movement plane. Near its pivot, use
        // horizontal displacement as well to avoid unstable angular jumps.
        angleSlider = Math.abs(drawn.eye[2]) < .18
                || Math.hypot(downX-pivotX,downY-pivotY) < 12*density;
        if (!angleSlider) lastBearing = bearing(downX,downY);
    }

    private double bearing(float x, float y) {
        double dx = (x-pivotX)/drawn.u[0];
        double dy = (y-pivotY - dx*drawn.v[0])/drawn.v[1];
        return Math.atan2(dy,dx);
    }

    private void movePose(float x, float y) {
        if (!posing) startPose();
        if (angleSlider) {
            dragDegrees += (x-prevX)/density;
        } else {
            if (Math.hypot(x-pivotX,y-pivotY) < 5*density) return;
            double next = bearing(x,y);
            dragDegrees += Math.toDegrees(Math.IEEEremainder(next-lastBearing, 2*Math.PI));
            lastBearing = next;
        }
        dragDegrees = Math.max(-150,Math.min(150,dragDegrees));
        int degrees = (int)Math.round(dragDegrees);
        if (degrees != studio.angle) studio.pose(degrees);
        invalidate();
    }

    private void stamp(float x, float y) {
        Projection p = strokeView;
        if (x < 0 || x >= p.w || y < 0 || y >= p.h) return;
        int id = hits[(int)y*p.w+(int)x];
        if (id == 0) {
            if (strokeTool != 1 || p.eye[1] < .03) return;
            double gx = Math.floor(p.floorX(x,y,floor-.5)+.5);
            double gz = Math.floor(p.floorZ(x,y,floor-.5)+.5);
            if (gx < Integer.MIN_VALUE || gx > Integer.MAX_VALUE ||
                gz < Integer.MIN_VALUE || gz > Integer.MAX_VALUE) return;
            if (showCursor && previousHit == 0 && gx == cursor[0] && gz == cursor[2]) return;
            cursor[0] = (int)gx; cursor[1] = floor; cursor[2] = (int)gz;
        } else {
            if (previousHit == id) return;
            Cell c = strokeCells.get((id >>> 3)-1);
            cursor[0] = c.x(); cursor[1] = c.y(); cursor[2] = c.z();
            if (strokeTool == 1) {
                int axis = (id & 7) >>> 1;
                int step = (id & 1) == 0 ? -1 : 1;
                if ((step > 0 && cursor[axis] == Integer.MAX_VALUE) ||
                    (step < 0 && cursor[axis] == Integer.MIN_VALUE)) return;
                cursor[axis] += step;
            }
        }
        previousHit = id;
        showCursor = true;
        // Pen properties are transient: neither autosave nor the UI should see
        // the temporary eraser or a pressure-adjusted radius as a tool change.
        int savedTool = studio.tool, savedRadius = studio.radius;
        try {
            studio.tool = strokeTool;
            studio.radius = brushRadius;
            studio.paint(cursor[0],cursor[1],cursor[2]);
        } finally {
            studio.tool = savedTool;
            studio.radius = savedRadius;
        }
    }

    private void setPressure(float force) {
        int next = strokeTool == 4 ? 0 : studio.radius;
        if (penActive && pressure && Float.isFinite(force) && strokeTool != 4)
            next = Math.round(Math.max(0, Math.min(1,force))*next);
        if (next != brushRadius) previousHit = -1;
        brushRadius = next;
    }

    private void brush(float x, float y, float force) {
        if (Float.isFinite(force)) setPressure(force);
        double spacing = Math.max(1, Math.min(8*density,strokeView.scale*.33));
        int steps = Math.max(1,(int)Math.ceil(Math.hypot(x-prevX,y-prevY)/spacing));
        for (int n=1; n<=steps; n++) {
            float t = (float)n/steps;
            stamp(prevX+(x-prevX)*t,prevY+(y-prevY)*t);
        }
        prevX = x; prevY = y;
        invalidate();
    }

    private void navigate(MotionEvent e, boolean start) {
        int a = e.findPointerIndex(primaryId), b = e.findPointerIndex(secondaryId);
        if (a < 0 || b < 0) { rejectContact(); return; }
        float x = (e.getX(a)+e.getX(b))*.5f, y = (e.getY(a)+e.getY(b))*.5f;
        double span = Math.max(density,Math.hypot(e.getX(a)-e.getX(b),e.getY(a)-e.getY(b)));
        if (!start) {
            int w = getWidth(), h = getHeight();
            Projection p = projection(w,h);
            double maximum = zoom * Math.min(w,h) * .65 / p.scale;
            zoom = Math.max(.04,Math.min(maximum, zoom * span/distance));
            double scale = projection(w,h).scale;
            panX += (x - w*.5)/scale - (prevX - w*.5)/p.scale;
            panY += (y - h*.5)/scale - (prevY - h*.5)/p.scale;
            refresh();
        }
        distance = span;
        prevX = x; prevY = y;
    }

    private static boolean touchTool(int type) {
        return type == MotionEvent.TOOL_TYPE_FINGER || type == MotionEvent.TOOL_TYPE_UNKNOWN;
    }

    // Keep the original pair until one of them leaves. A replacement finger
    // needs a new distance and midpoint, never the previous pair's baseline.
    private void releaseFinger(MotionEvent e, int liftedId) {
        if (liftedId == primaryId) primaryId = secondaryId;
        secondaryId = -1;
        if (primaryId < 0) { cancelGesture(); return; }
        for (int i=0; i<e.getPointerCount(); i++) {
            int id = e.getPointerId(i);
            if (id == liftedId || id == primaryId || !touchTool(e.getToolType(i))) continue;
            secondaryId = id;
            navigate(e,true);
            break;
        }
    }

    @Override public boolean onTouchEvent(MotionEvent e) {
        int action = e.getActionMasked();
        int index = e.getActionIndex();
        if (action == MotionEvent.ACTION_CANCEL) {
            rejectContact();
            return true;
        }
        int type = e.getToolType(index);
        boolean pen = type == MotionEvent.TOOL_TYPE_STYLUS || type == MotionEvent.TOOL_TYPE_ERASER;
        int id = e.getPointerId(index);
        if (action == MotionEvent.ACTION_DOWN) {
            cancelGesture();
            if (!pen && !touchTool(type) && type != MotionEvent.TOOL_TYPE_MOUSE) return true;
        } else if (action == MotionEvent.ACTION_POINTER_DOWN) {
            if (penActive) return true;
            if (pen) {
                rejectContact();
                action = MotionEvent.ACTION_DOWN;
            } else if (primaryId < 0 || secondaryId >= 0 || !touchTool(type)) return true;
        } else {
            if (primaryId < 0) return true;
            if (action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_POINTER_UP) {
                // FLAG_CANCELED applies to the lifted pointer only. A rejected
                // palm alongside an active pen must not roll back the pen.
                if (id != primaryId && id != secondaryId) return true;
                if ((e.getFlags() & MotionEvent.FLAG_CANCELED) != 0) {
                    rejectContact();
                    return true;
                }
                if (!multi) action = MotionEvent.ACTION_UP;
            }
            index = e.findPointerIndex(primaryId);
            if (index < 0) { rejectContact(); return true; }
        }
        float x = e.getX(index), y = e.getY(index);
        switch (action) {
            case MotionEvent.ACTION_DOWN:
                if (getWidth() <= 0 || getHeight() <= 0) return false;
                getParent().requestDisallowInterceptTouchEvent(true);
                primaryId = id;
                penActive = pen;
                initialYaw = yaw; initialPitch = pitch;
                initialPanX = panX; initialPanY = panY; initialZoom = zoom;
                navigationOnly = penOnly && !pen && studio.tool != 0;
                downX = prevX = x;
                downY = prevY = y;
                direction=compassHit(x,y);
                if (direction >= 0) {
                    invalidate();
                    return true;
                }
                if (navigationOnly) return true;
                if (poseMode && studio.tool == 0 && !studio.bones().isEmpty()) posePart = pick(x,y);
                if (studio.tool >= 1 && studio.tool <= 4) {
                    prepare();
                    strokeTool = type == MotionEvent.TOOL_TYPE_ERASER ? 2 : studio.tool;
                    setPressure(e.getPressure(index));
                    previousHit = -1;
                    strokeCells = mesh.cells;
                    strokeView = drawn;
                    studio.beginStroke();
                    stroke = true;
                    stamp(x,y);
                    invalidate();
                }
                return true;
            case MotionEvent.ACTION_POINTER_DOWN:
                int first = primaryId;
                cancelGesture();
                primaryId = first;
                secondaryId = id;
                multi = true;
                navigate(e,true);
                return true;
            case MotionEvent.ACTION_MOVE:
                if (multi) {
                    if (secondaryId >= 0) navigate(e,false);
                } else if (stroke) {
                    for (int k=0; k<e.getHistorySize(); k++)
                        brush(e.getHistoricalX(index,k),e.getHistoricalY(index,k),e.getHistoricalPressure(index,k));
                    brush(x,y,e.getPressure(index));
                } else if (drag || Math.hypot(x-downX,y-downY) > slop) {
                    drag = true;
                    if (posePart >= 0) {
                        movePose(x,y);
                    } else {
                        yaw = Math.IEEEremainder(yaw - (x-prevX)*.009/density,2*Math.PI);
                        pitch = Math.max(-1.56,Math.min(1.56,pitch+(y-prevY)*.009/density));
                        refresh();
                    }
                    prevX = x; prevY = y;
                }
                return true;
            case MotionEvent.ACTION_POINTER_UP:
                releaseFinger(e,id);
                return true;
            case MotionEvent.ACTION_UP:
                primaryId = secondaryId = -1;
                if (direction >= 0) {
                    if (!drag && direction == compassHit(x,y)) snapDirection(direction);
                    direction=-1;
                    invalidate();
                } else if (stroke) {
                    // ACTION_UP commonly reports zero pressure. Retain the final
                    // contact radius rather than painting another full-size mark.
                    brush(x,y,Float.NaN);
                    stroke = false;
                    strokeCells = null; strokeView = null;
                    studio.endStroke(true);
                    refresh();
                    changed.run();
                } else if (posing) {
                    movePose(x,y);
                    posing = false;
                    posePart = -1;
                    changed.run();
                } else if (!navigationOnly && !multi && !drag && studio.tool == 0) {
                    performClick();
                    select(x,y);
                }
                penActive = multi = false;
                return true;
            default:
                return true;
        }
    }

    @Override public boolean performClick() {
        super.performClick();
        return true;
    }
}
