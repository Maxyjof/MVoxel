package io.mvoxel.mobile;

import android.content.Context;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.Path;
import android.os.Bundle;
import android.text.TextPaint;
import android.text.TextUtils;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewConfiguration;
import android.view.accessibility.AccessibilityNodeInfo;
import android.widget.SeekBar;

import java.util.function.IntConsumer;

/** Touch ruler and part tracks, styled with the active editor palette. */
final class TimelineView extends View {
    private static final int LAST = 60;
    private final int HEADER, BORDER, ACCENT, TEXT, MUTED, SELECT, INPUT, CURSOR, ROW;
    private final int[] COLORS;
    private static final String[] NUMBERS = new String[LAST + 1];
    static { for (int n = 0; n <= LAST; n++) NUMBERS[n] = Integer.toString(n); }

    private final Studio studio;
    private final IntConsumer seek, selectPart;
    private final TextPaint paint = new TextPaint(Paint.ANTI_ALIAS_FLAG);
    private final Path path = new Path();
    private final int[] tracks = new int[Studio.MAX_PARTS];
    private int count, offset, rows;
    private int lastSelection = -2;
    private float d, font, ruler, labelWidth, rowHeight, start, step;
    private int pointer = -1, downTrack, downOffset;
    private float downY, lastX, scrub;
    private boolean labels, scrolled;

    TimelineView(Context c, Studio studio, IntConsumer seek, IntConsumer selectPart, EditorTheme theme) {
        super(c);
        HEADER=theme.header; BORDER=theme.border; ACCENT=theme.accent; TEXT=theme.text;
        MUTED=theme.muted; SELECT=theme.selected; INPUT=theme.input;
        CURSOR=theme.light()?Color.WHITE:Color.BLACK;
        ROW=theme.light()?theme.panel:theme.header;
        COLORS=new int[]{theme.error,theme.accent,theme.success,theme.light()?0xff986123:0xffffbf68};
        this.studio = studio;
        this.seek = seek;
        this.selectPart = selectPart;
        setClickable(true);
        setFocusable(true);
        setContentDescription(L.t("动画时间轴，拖动定位帧，点轨道名称切换部件"));
    }

    private void layoutTracks(String[] names) {
        d = getResources().getDisplayMetrics().density;
        float w = getWidth(), h = getHeight();
        font = Math.min(12 * d * getResources().getConfiguration().fontScale, Math.min(16 * d, h * .26f));
        ruler = Math.min(h * .46f, Math.max(26 * d, 1.9f * font));
        labelWidth = Math.min(w * .27f, w >= 600 * d ? 176 * d : 88 * d);
        float pad = Math.min(w * .08f, Math.max(14 * d, font * 1.2f));
        start = labelWidth + pad;
        step = Math.max(.01f, (w - pad - start) / LAST);
        int capacity = w < 540 * d ? 1 : Math.max(1, (int) ((h - ruler) / Math.max(34*d, 2.2f*font)));

        count = 0;
        int selectedRow = -1;
        for (int i = 0; i < names.length; i++) {
            boolean selected = i == studio.selected;
            if (selected) selectedRow = count;
            if (!selected) {
                int n = 0;
                while (n <= LAST && !studio.hasKey(i,n)) n++;
                if (n > LAST) continue;
            }
            tracks[count++] = i;
        }
        rows = Math.min(capacity, count);
        offset = Math.max(0, Math.min(offset, count - rows));
        if (selectedRow >= 0 && (studio.selected != lastSelection || capacity == 1)) {
            if (selectedRow < offset) offset = selectedRow;
            if (selectedRow >= offset + rows) offset = selectedRow - rows + 1;
        }
        lastSelection = studio.selected;
        rowHeight = (h - ruler) / capacity;
    }

    private void text(Canvas c, String value, float x, float y, int color, Paint.Align align) {
        paint.setTextAlign(align);
        paint.setColor(color);
        c.drawText(value, x, y - (paint.ascent() + paint.descent()) * .5f, paint);
    }

    private void box(Canvas c, float x, float y, float right, float bottom, int color) {
        paint.setColor(color);
        c.drawRect(x,y,right,bottom,paint);
    }

    @Override protected void onDraw(Canvas c) {
        String[] names = studio.parts();
        layoutTracks(names);
        float w = getWidth(), h = getHeight(), line = Math.max(1f, .6f*d);
        c.drawColor(INPUT);
        box(c,0,0,w,ruler,HEADER);
        paint.setTextSize(font*.92f);
        String heading = L.t("轨道");
        float headingWidth = paint.measureText(heading);
        if (labelWidth >= headingWidth + 16*d) {
            text(c,heading,8*d,ruler*.48f,TEXT,Paint.Align.LEFT);
            if (labelWidth >= headingWidth + paint.measureText("30 FPS") + 30*d)
                text(c,"30 FPS",labelWidth-9*d,ruler*.48f,MUTED,Paint.Align.RIGHT);
        }

        String prefix = L.t("旋转") + " · ";
        float available = Math.max(0,labelWidth-18*d);
        paint.setTextSize(font);
        float prefixWidth = paint.measureText(prefix);
        for (int i = 0; i < rows; i++) {
            int part = tracks[offset+i];
            float y = ruler + i*rowHeight;
            if (part == studio.selected) {
                box(c,0,y,labelWidth,y+rowHeight,SELECT);
                box(c,labelWidth,y,w,y+rowHeight,ROW);
            }
            box(c,2*d,y+3*d,5*d,y+rowHeight-3*d,COLORS[part%COLORS.length]);
            // Prefer the full part name to a repeated channel prefix in narrow layouts.
            String name = names[part];
            if (labelWidth > 138*d && prefixWidth + paint.measureText(name) <= available)
                name = prefix + name;
            else
                name = TextUtils.ellipsize(name,paint,available,TextUtils.TruncateAt.END).toString();
            text(c,name,10*d,y+rowHeight/2,TEXT,Paint.Align.LEFT);
            box(c,0,y+rowHeight-line,w,y+rowHeight,HEADER);
        }
        if (rows == 0) text(c,TextUtils.ellipsize(L.t("未选择"),paint,available,
            TextUtils.TruncateAt.END).toString(),8*d,(ruler+h)/2,MUTED,Paint.Align.LEFT);
        box(c,0,ruler-line,w,ruler,BORDER);
        box(c,labelWidth-line,0,labelWidth,h,BORDER);
        if (rows < count && rows > 1) {
            float unit = (h-ruler) / count;
            box(c,labelWidth-3*d,ruler+offset*unit,labelWidth,ruler+(offset+rows)*unit,BORDER);
        }

        paint.setTextSize(font*.92f);
        int major = step*5 >= font*2.8f ? 5 : step*10 >= font*2.8f ? 10 : 15;
        float cursor = start+step*studio.frame;
        for (int n=0; n<=LAST; n++) {
            float x = start+step*n;
            boolean large = n%major == 0;
            if (large || step >= d*3 || n%5 == 0) {
                box(c,x,ruler-(large?5:2.5f)*d,x+line,ruler,MUTED);
                box(c,x,ruler,x+line,h,large ? HEADER : (MUTED & 0xffffff) | 0x20000000);
            }
            if (large && Math.abs(x-cursor)>font*1.95f)
                text(c,NUMBERS[n],x,ruler*.43f,TEXT,Paint.Align.CENTER);
        }

        float size = Math.min(5*d,Math.max(2*d,step*.44f));
        for (int i=0; i<rows; i++) {
            int part = tracks[offset+i];
            float cy = ruler+(i+.5f)*rowHeight;
            int first = -1, last = -1;
            path.rewind();
            for (int n=0; n<=LAST; n++) {
                if (!studio.hasKey(part,n)) continue;
                if (first < 0) first = n;
                last = n;
                float x = start+n*step;
                path.moveTo(x-size,cy);
                path.lineTo(x,cy-size);
                path.lineTo(x+size,cy);
                path.lineTo(x,cy+size);
                path.close();
            }
            if (first < 0) continue;
            box(c,start+first*step,cy-line,start+last*step,cy+line,COLORS[part%COLORS.length]);
            paint.setColor(TEXT);
            c.drawPath(path,paint);
        }

        paint.setColor(ACCENT);
        float half = Math.max(font,11*d);
        c.drawRoundRect(cursor-half,1*d,cursor+half,ruler-4*d,3*d,3*d,paint);
        path.rewind();
        path.moveTo(cursor-5*d,ruler-5*d);
        path.lineTo(cursor+5*d,ruler-5*d);
        path.lineTo(cursor,ruler+4*d);
        path.close();
        c.drawPath(path,paint);
        box(c,cursor-line,ruler,cursor+line,h,ACCENT);
        text(c,NUMBERS[studio.frame],cursor,ruler*.43f,CURSOR,Paint.Align.CENTER);
        box(c,0,0,w,line,BORDER);
        box(c,0,h-line,w,h,BORDER);
    }

    private void position(float value) {
        int frame = Math.min(LAST,Math.max(0,Math.round(value)));
        seek.accept(frame);
        invalidate();
    }

    @Override public boolean onTouchEvent(MotionEvent e) {
        int action = e.getActionMasked();
        if (action == MotionEvent.ACTION_DOWN) {
            if (step <= 0) return false;
            pointer = e.getPointerId(0);
            getParent().requestDisallowInterceptTouchEvent(true);
            downY = e.getY();
            lastX = e.getX();
            labels = lastX < labelWidth;
            scrolled = false;
            downOffset = offset;
            downTrack = downY < ruler ? -1 : (int)((downY-ruler)/rowHeight);
            if (!labels) {
                scrub = Math.max(0,Math.min(LAST,(lastX-start)/step));
                position(scrub);
            }
            return true;
        }
        int index = e.findPointerIndex(pointer);
        if (index < 0 || action == MotionEvent.ACTION_CANCEL ||
                (action == MotionEvent.ACTION_POINTER_UP && index == e.getActionIndex())) {
            pointer = -1;
            return true;
        }
        if (action != MotionEvent.ACTION_MOVE && action != MotionEvent.ACTION_UP) return true;
        float x = e.getX(index), dy = e.getY(index)-downY;
        if (labels) {
            if (Math.abs(dy)>ViewConfiguration.get(getContext()).getScaledTouchSlop()) {
                scrolled = true;
                offset = Math.max(0,Math.min(count-rows,downOffset-Math.round(dy/rowHeight)));
                invalidate();
            }
            if (action == MotionEvent.ACTION_UP && !scrolled && downTrack >= 0 && downTrack < rows) {
                selectPart.accept(tracks[offset+downTrack]);
                invalidate();
            }
        } else {
            // Pull above the ruler for finer control on narrow screens.
            float factor = dy < -40*d ? .2f : 1;
            scrub = Math.max(0,Math.min(LAST,scrub+(x-lastX)*factor/step));
            lastX = x;
            if (Math.round(scrub) != studio.frame) position(scrub);
        }
        if (action == MotionEvent.ACTION_UP) {
            pointer = -1;
            performClick();
        }
        return true;
    }

    @Override public boolean performClick() { super.performClick(); return true; }

    @Override public boolean onKeyDown(int code, KeyEvent event) {
        if (code == KeyEvent.KEYCODE_DPAD_LEFT || code == KeyEvent.KEYCODE_DPAD_RIGHT) {
            position(studio.frame + (code == KeyEvent.KEYCODE_DPAD_LEFT ? -1 : 1));
            return true;
        }
        return super.onKeyDown(code,event);
    }

    @Override public void onInitializeAccessibilityNodeInfo(AccessibilityNodeInfo node) {
        super.onInitializeAccessibilityNodeInfo(node);
        node.setClassName(SeekBar.class.getName());
        node.setRangeInfo(AccessibilityNodeInfo.RangeInfo.obtain(
                AccessibilityNodeInfo.RangeInfo.RANGE_TYPE_INT,0,LAST,studio.frame));
        node.addAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_SET_PROGRESS);
        node.addAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_FORWARD);
        node.addAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_BACKWARD);
    }

    @Override public boolean performAccessibilityAction(int action, Bundle args) {
        if (action == AccessibilityNodeInfo.ACTION_SCROLL_FORWARD ||
                action == AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD) {
            position(studio.frame+(action == AccessibilityNodeInfo.ACTION_SCROLL_FORWARD ? 1 : -1));
            return true;
        }
        if (action == AccessibilityNodeInfo.AccessibilityAction.ACTION_SET_PROGRESS.getId() &&
                args != null && args.containsKey(AccessibilityNodeInfo.ACTION_ARGUMENT_PROGRESS_VALUE)) {
            position(args.getFloat(AccessibilityNodeInfo.ACTION_ARGUMENT_PROGRESS_VALUE));
            return true;
        }
        return super.performAccessibilityAction(action,args);
    }
}
