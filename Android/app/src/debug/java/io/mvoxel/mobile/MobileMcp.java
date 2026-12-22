package io.mvoxel.mobile;

import android.Manifest;
import android.app.Activity;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Rect;
import android.os.Build;
import android.os.Bundle;
import android.os.SystemClock;
import android.util.Base64;
import android.view.InputDevice;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewGroup;
import android.widget.TextView;
import android.widget.EditText;
import android.view.inputmethod.EditorInfo;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.IdentityHashMap;
import java.util.Map;

/** Debug 独有。与桌面版共用 editor.exec 调用形状，广播只接受有 DUMP 权限的发送者。 */
final class MobileMcp extends BroadcastReceiver {
    private static final Map<Activity, MobileMcp> ACTIVE = new IdentityHashMap<>();
    private final Activity activity;
    private final Studio studio;
    private final VoxelView view;
    private final Runnable changed;

    static void attach(Activity a, Studio studio, VoxelView view) {
        attach(a, studio, view, view::invalidate);
    }

    static void attach(Activity a, Studio studio, VoxelView view, Runnable changed) {
        detach(a);
        MobileMcp bridge = new MobileMcp(a, studio, view, changed);
        IntentFilter filter = new IntentFilter(a.getPackageName() + ".MCP");
        if (Build.VERSION.SDK_INT >= 33) {
            a.registerReceiver(bridge, filter, Manifest.permission.DUMP, null, Context.RECEIVER_EXPORTED);
        } else {
            a.registerReceiver(bridge, filter, Manifest.permission.DUMP, null);
        }
        ACTIVE.put(a, bridge);
    }

    static void detach(Activity a) {
        MobileMcp bridge = ACTIVE.remove(a);
        if (bridge != null) a.unregisterReceiver(bridge);
    }

    private MobileMcp(Activity activity, Studio studio, VoxelView view, Runnable changed) {
        this.activity = activity;
        this.studio = studio;
        this.view = view;
        this.changed = changed;
    }

    @Override public void onReceive(Context context, Intent intent) {
        if (!isOrderedBroadcast() || !activity.getPackageName().equals(intent.getPackage()) ||
                !(activity.getPackageName() + ".MCP").equals(intent.getAction())) return;
        JSONObject reply = new JSONObject();
        String rpc = intent.getStringExtra("rpc");
        try {
            if (rpc != null) {
                if (rpc.length() > 32768) throw new IllegalArgumentException("Request too large");
                JSONObject request = new JSONObject(new String(Base64.decode(rpc, Base64.DEFAULT), StandardCharsets.UTF_8));
                reply.put("jsonrpc", "2.0").put("id", request.opt("id"));
                if (!"2.0".equals(request.optString("jsonrpc"))) throw new IllegalArgumentException("jsonrpc");
                if ("notifications/initialized".equals(request.optString("method"))) {
                    setResult(0, null, null);
                    return;
                }
                reply.put("result", call(request));
            } else {
                Bundle extras = intent.getExtras();
                JSONObject args = new JSONObject();
                if (extras != null) {
                    for (String key : extras.keySet()) args.put(key, extras.get(key));
                }
                reply = execute(args.getString("command"), args);
            }
            setResult(0, reply.toString(), null);
        } catch (Exception error) {
            try {
                String reason = error.getMessage() == null ? error.getClass().getSimpleName() : error.getMessage();
                if (rpc == null) reply.put("error", reason);
                else reply.put("jsonrpc", "2.0").put("error", new JSONObject()
                    .put("code", error instanceof UnsupportedOperationException ? -32601 : -32602)
                    .put("message", reason));
            } catch (Exception ignored) { }
            setResult(1, reply.toString(), null);
        }
    }

    private JSONObject call(JSONObject request) throws Exception {
        String method = request.getString("method");
        switch (method) {
            case "initialize":
                return new JSONObject().put("protocolVersion", "2025-06-18")
                    .put("serverInfo", new JSONObject().put("name", "MVoxel Android")
                        .put("version", activity.getPackageManager().getPackageInfo(activity.getPackageName(), 0).versionName))
                    .put("capabilities", new JSONObject().put("tools", new JSONObject()));
            case "ping": return new JSONObject();
            case "tools/list":
                JSONObject schema = new JSONObject().put("type", "object").put("required", new JSONArray().put("commandId"))
                    .put("properties", new JSONObject().put("commandId", new JSONObject().put("type", "string"))
                        .put("arguments", new JSONObject().put("type", "object")));
                JSONObject tool = new JSONObject().put("name", "editor.exec")
                    .put("description", "status, studio, capture, render, video, videoStatus, click, input, tap, swipe, pinch, child, template, export, import (replaces current scene)")
                    .put("inputSchema", schema);
                return new JSONObject().put("tools", new JSONArray().put(tool));
            case "tools/call":
                JSONObject params = request.getJSONObject("params");
                if (!"editor.exec".equals(params.getString("name"))) throw new IllegalArgumentException("name");
                JSONObject args = params.getJSONObject("arguments");
                JSONObject inputs = args.optJSONObject("arguments");
                JSONObject data = execute(args.getString("commandId"), inputs == null ? new JSONObject() : inputs);
                return new JSONObject().put("structuredContent", data).put("content",
                    new JSONArray().put(new JSONObject().put("type", "text").put("text", data.toString())));
            default: throw new UnsupportedOperationException(method);
        }
    }

    private JSONObject execute(String command, JSONObject args) throws Exception {
        if (activity.isFinishing() || activity.isDestroyed() || !view.isAttachedToWindow())
            throw new IllegalStateException("Editor unavailable");
        View root = EditorDialog.activeRoot(activity);
        JSONObject result = new JSONObject();
        switch (command) {
            case "status":
            case "studio":
                int[] xy = new int[2];
                view.getLocationInWindow(xy);
                JSONArray labels = new JSONArray();
                find(root, null, labels);
                return result.put("width", root.getWidth()).put("height", root.getHeight())
                    .put("density", view.getResources().getDisplayMetrics().density)
                    .put("viewport", new JSONObject().put("x", xy[0]).put("y", xy[1])
                        .put("width", view.getWidth()).put("height", view.getHeight()))
                    .put("cells", studio.cells().size()).put("parts", new JSONArray(studio.parts()))
                    .put("bones", studio.bones().size()).put("selected", studio.selected)
                    .put("showBones", studio.showBones).put("tool", studio.tool).put("radius", studio.radius)
                    .put("color", Integer.toHexString(studio.color)).put("frame", studio.frame)
                    .put("angle", studio.angle).put("revision", studio.revision)
                    .put("camera", new JSONArray(view.camera())).put("controls", labels);
            case "video":
                ((MainActivity)activity).exportVideo(null,args.optInt("width",1920),args.optInt("height",1080));
                return result.put("status","encoding");
            case "videoStatus":
                return result.put("status",((MainActivity)activity).videoStatus()).put("path","cache/animation.mp4");
            case "capture":
            case "render":
                boolean render = "render".equals(command);
                String file = render ? "render.png" : "mcp.png";
                int width = render ? args.optInt("width", 1280) : root.getWidth();
                int height = render ? args.optInt("height", 720) : root.getHeight();
                if (width < 1 || height < 1 || width > 8192 || height > 8192 ||
                        (long) width * height > (render ? 4_194_304L : 12_000_000L))
                    throw new IOException("Unsupported image size");
                Bitmap image = render ? view.render(width, height) :
                    Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888);
                try (FileOutputStream out = new FileOutputStream(new File(activity.getCacheDir(), file))) {
                    if (!render) root.draw(new Canvas(image));
                    if (!image.compress(Bitmap.CompressFormat.PNG, 100, out)) throw new IOException("PNG");
                } finally {
                    image.recycle();
                }
                return result.put("path", "cache/" + file).put("width", width).put("height", height);
            case "pinch":
                return pinch(args.optDouble("scale", 1.5));
            case "input":
                View field = find(root, args.getString("text"), null);
                if (!(field instanceof EditText input) || !input.isEnabled() || !input.requestFocus())
                    throw new IllegalArgumentException("Field unavailable");
                String value = args.getString("value");
                if (value.length() > 512) throw new IllegalArgumentException("Input too long");
                input.selectAll();
                input.getText().replace(0, input.length(), value);
                input.onEditorAction(EditorInfo.IME_ACTION_DONE);
                input.clearFocus();
                return result.put("value", input.getText().toString());
            case "click":
                View button = find(root, args.getString("text"), null);
                if (button == null || !button.isEnabled()) throw new IllegalArgumentException("Control unavailable");
                Rect r = new Rect();
                if (!button.getLocalVisibleRect(r)) throw new IllegalArgumentException("Control outside window");
                return result.put("handled", button.performClick());
            case "tap":
            case "swipe":
                View target = args.optBoolean("window", false) ? root : view;
                float x = position(args, "x", target.getWidth());
                float y = position(args, "y", target.getHeight());
                if ("tap".equals(command)) return dispatch(target, x, y, x, y, 0);
                return dispatch(target, x, y, position(args, "toX", target.getWidth()),
                    position(args, "toY", target.getHeight()), 16);
            case "template":
                if(!args.optBoolean("confirm",false)) throw new IllegalArgumentException("confirm=true required");
                int index=args.getInt("index");
                if(index<0 || index>2)throw new IllegalArgumentException("index");
                ((MainActivity)activity).template(index);
                return result.put("cells",studio.cells().size());
            case "child":
                view.cancelGesture();
                int id=studio.addChild(args.getString("name"));
                if(id<0)throw new IllegalArgumentException("Cannot add part");
                changed.run();
                return result.put("index",id);
            case "export":
                try (FileOutputStream out = new FileOutputStream(new File(activity.getCacheDir(), "export.mvmodel"))) {
                    ((MainActivity) activity).writeModel(out);
                }
                return result.put("path", "cache/export.mvmodel").put("cells", studio.cells().size());
            case "import":
                if (!args.optBoolean("confirm", false))
                    throw new IllegalArgumentException("confirm=true required to replace current model");
                try (FileInputStream in = new FileInputStream(new File(activity.getCacheDir(), "import.mvmodel"))) {
                    ModelIO.Document doc = ModelIO.readDocument(in);
                    view.cancelGesture();
                    ((MainActivity) activity).loadModel(doc);
                    changed.run();
                }
                return result.put("cells", studio.cells().size());
            default: throw new IllegalArgumentException("Unknown command: " + command);
        }
    }

    private static View find(View v, String label, JSONArray labels) {
        if (!v.isShown() || !v.getGlobalVisibleRect(new Rect())) return null;
        if (v.isClickable()) {
            CharSequence text = v instanceof TextView ? ((TextView) v).getText() : null;
            CharSequence desc = v.getContentDescription();
            if (text == null || text.length() == 0 || (v instanceof EditText && desc != null)) text = desc;
            if (text != null && label != null && (label.contentEquals(text) || label.equals(String.valueOf(desc)))) return v;
            if (text != null && labels != null && labels.length() < 64) labels.put(text.toString());
        }
        if (v instanceof ViewGroup) {
            ViewGroup group = (ViewGroup) v;
            for (int i = 0; i < group.getChildCount(); i++) {
                View hit = find(group.getChildAt(i), label, labels);
                if (hit != null) return hit;
            }
        }
        return null;
    }

    private static float position(JSONObject args, String key, int extent) throws Exception {
        double fraction = args.getDouble(key);
        if (!(fraction >= 0 && fraction <= 1) || extent <= 0) throw new IllegalArgumentException(key);
        return (float) (fraction * (extent - 1));
    }

    private JSONObject pinch(double scale) throws Exception {
        if (!activity.hasWindowFocus() || !(scale >= .25 && scale <= 4) || view.getWidth() < 1)
            throw new IllegalArgumentException("Check focus and pinch scale (0.25 to 4)");
        int[] xy = new int[2];
        view.getLocationInWindow(xy);
        MotionEvent.PointerProperties[] fingers = new MotionEvent.PointerProperties[2];
        MotionEvent.PointerCoords[] positions = new MotionEvent.PointerCoords[2];
        for (int i = 0; i < 2; ++i) {
            fingers[i] = new MotionEvent.PointerProperties();
            fingers[i].id = i;
            fingers[i].toolType = MotionEvent.TOOL_TYPE_FINGER;
            positions[i] = new MotionEvent.PointerCoords();
            positions[i].y = xy[1] + view.getHeight() * .5f;
            positions[i].pressure = 1;
        }
        long start = SystemClock.uptimeMillis() - 152;
        boolean handled = false;
        for (int i = 0; i <= 19; ++i) {
            int action = switch (i) {
                case 0 -> MotionEvent.ACTION_DOWN;
                case 1 -> MotionEvent.ACTION_POINTER_DOWN | (1 << MotionEvent.ACTION_POINTER_INDEX_SHIFT);
                case 18 -> MotionEvent.ACTION_POINTER_UP | (1 << MotionEvent.ACTION_POINTER_INDEX_SHIFT);
                case 19 -> MotionEvent.ACTION_UP;
                default -> MotionEvent.ACTION_MOVE;
            };
            double t = Math.min(1, Math.max(0, (i - 1) / 16.0));
            float offset = (float) (view.getWidth() * .1 * (1 + t * (scale - 1)));
            positions[0].x = xy[0] + view.getWidth() * .5f - offset;
            positions[1].x = xy[0] + view.getWidth() * .5f + offset;
            MotionEvent event = MotionEvent.obtain(start, start + i * 8L, action,
                i == 0 || i == 19 ? 1 : 2, fingers, positions, 0, 0, 1, 1, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
            try { handled |= activity.dispatchTouchEvent(event); }
            finally { event.recycle(); }
        }
        return new JSONObject().put("handled", handled);
    }

    private JSONObject dispatch(View target, float x, float y, float endX, float endY, int moves) throws Exception {
        if (!target.hasWindowFocus()) throw new IllegalStateException("Editor window does not have focus");
        int[] xy = new int[2];
        target.getLocationInWindow(xy);
        View root = target.getRootView();
        long now = SystemClock.uptimeMillis();
        long start = now - 8L * (moves + 1);
        boolean handled = false;
        for (int i = 0; i <= moves + 1; i++) {
            int action = i == 0 ? MotionEvent.ACTION_DOWN :
                (i == moves + 1 ? MotionEvent.ACTION_UP : MotionEvent.ACTION_MOVE);
            float t = i / (moves + 1f);
            MotionEvent event = MotionEvent.obtain(start, start + 8L * i, action,
                xy[0] + x + (endX - x) * t, xy[1] + y + (endY - y) * t, 0);
            event.setSource(InputDevice.SOURCE_TOUCHSCREEN);
            try { handled |= root.dispatchTouchEvent(event); }
            finally { event.recycle(); }
        }
        return new JSONObject().put("handled", handled);
    }
}
