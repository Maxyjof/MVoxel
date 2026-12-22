package io.mvoxel.mobile;

import android.util.Base64;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.TreeMap;

/** UI-thread editing session. The bind geometry never accumulates rounded pose transforms. */
final class Studio {
    private static final int MAX_CELLS = ModelIO.MAX_CELLS, MAX_COORD = ModelIO.MAX_COORD;
    private static final int MAX_CHANGES = 120_000, MAX_COMMANDS = 96;
    static final int MAX_PARTS = 64;
    private static final int LAST = 60;

    int color = 0xff39dcca, radius, selected, frame, angle, tool, revision;
    String metadata = "";
    boolean showBones = true;

    private record Pos(int x, int y, int z) {
        @Override public int hashCode() {
            return x * 73856093 ^ y * 19349663 ^ z * 83492791;
        }
        boolean valid() {
            return x >= -MAX_COORD && x <= MAX_COORD && y >= -MAX_COORD && y <= MAX_COORD
                && z >= -MAX_COORD && z <= MAX_COORD;
        }
    }
    private static Pos pos(Cell c) { return new Pos(c.x(), c.y(), c.z()); }

    private static final class Part {
        final String name;
        final boolean builtIn;
        final int parent;
        Pos pivot;
        final Map<Pos, Cell> rest = new LinkedHashMap<>();
        final TreeMap<Integer, Integer> keys = new TreeMap<>();
        double x, y, cos, sin;

        Part(String name, int parent, Pos pivot, boolean builtIn) {
            this.builtIn = builtIn;
            this.name = name;
            this.parent = parent;
            this.pivot = pivot;
        }

        int sample(int frame) {
            if (keys.isEmpty()) return 0;
            Map.Entry<Integer, Integer> a = keys.floorEntry(frame), b = keys.ceilingEntry(frame);
            if (a == null) return b.getValue();
            if (b == null || a.getKey().equals(b.getKey())) return a.getValue();
            double t = (frame - a.getKey()) / (double) (b.getKey() - a.getKey());
            double smooth = t * t * (3 - 2 * t);
            return (int) Math.round(a.getValue() + (b.getValue() - a.getValue()) * smooth);
        }

        void transform(Part ancestor, int angle) {
            double r = Math.toRadians(angle);
            double c = Math.cos(r), s = Math.sin(r);
            if (ancestor == null) {
                x = pivot.x; y = pivot.y;
                cos = c; sin = s;
            } else {
                x = ancestor.xAt(pivot); y = ancestor.yAt(pivot);
                cos = ancestor.cos * c - ancestor.sin * s;
                sin = ancestor.sin * c + ancestor.cos * s;
            }
        }

        double xAt(Pos p) { return x + cos * (p.x - pivot.x) - sin * (p.y - pivot.y); }
        double yAt(Pos p) { return y + sin * (p.x - pivot.x) + cos * (p.y - pivot.y); }
        Pos inverse(Pos p) {
            return new Pos((int) Math.round(pivot.x + (p.x - x) * cos + (p.y - y) * sin),
                (int) Math.round(pivot.y - (p.x - x) * sin + (p.y - y) * cos), p.z);
        }
    }

    private record Hit(int part, Pos source, Cell cell, double distance) {
        boolean wins(double otherDistance, int otherPart, Pos other) {
            if (distance != otherDistance) return distance < otherDistance;
            if (part != otherPart) return part < otherPart;
            if (source.x != other.x) return source.x < other.x;
            return source.y <= other.y;
        }
    }
    private final List<Part> rig = new ArrayList<>();
    private int count;
    private Map<Pos, Hit> hits;
    private List<Cell> visible;
    private List<Bone> skeleton;

    private void changed() {
        visible = null;
        hits = null;
        skeleton = null;
        revision++;
    }

    private void rebuild() {
        if (visible != null) return;
        List<Bone> bones = new ArrayList<>();
        hits = new HashMap<>(count * 4 / 3 + 1);
        for (int i = 0; i < rig.size(); i++) {
            Part p = rig.get(i);
            Part parent = p.parent < 0 ? null : rig.get(p.parent);
            p.transform(parent, i == selected ? angle : p.sample(frame));
            if (parent != null) {
                bones.add(new Bone((float) parent.x, (float) parent.y, parent.pivot.z,
                    (float) p.x, (float) p.y, p.pivot.z, i));
            }
            for (Map.Entry<Pos, Cell> entry : p.rest.entrySet()) {
                Pos source = entry.getKey();
                Cell c = entry.getValue();
                double x = p.xAt(source), y = p.yAt(source);
                int u = (int) Math.round(x), v = (int) Math.round(y);
                Pos dest = u == source.x && v == source.y ? source : new Pos(u, v, c.z());
                Hit old = hits.get(dest);
                double distance = (u - x) * (u - x) + (v - y) * (v - y);
                // Ties must not depend on insertion order after undo or restore.
                if (old != null && old.wins(distance, i, source)) continue;
                Cell cell = dest == source ? c : new Cell(u, v, c.z(), c.color(), c.material(), c.flags());
                hits.put(dest, new Hit(i, source, cell, distance));
            }
        }
        List<Cell> result = new ArrayList<>(hits.size());
        for (Hit h : hits.values()) result.add(h.cell);
        visible = Collections.unmodifiableList(result);
        skeleton = Collections.unmodifiableList(bones);
    }

    List<Cell> cells() { rebuild(); return visible; }
    List<Bone> bones() { rebuild(); return skeleton; }

    int partAt(int x, int y, int z) {
        rebuild();
        Hit h = hits.get(new Pos(x, y, z));
        return h == null ? -1 : h.part;
    }

    String[] parts() {
        String[] names = new String[rig.size()];
        for (int i = 0; i < names.length; i++) {
            Part part = rig.get(i);
            names[i] = part.builtIn ? L.t(part.name) : part.name;
        }
        return names;
    }

    int parent(int index) {
        return index >= 0 && index < rig.size() ? rig.get(index).parent : -1;
    }

    int[] pivot() {
        if (selected < 0) return new int[3];
        Pos at = rig.get(selected).pivot;
        return new int[]{at.x, at.y, at.z};
    }

    void pivot(int x, int y, int z) {
        endStroke(false);
        if (selected < 0) return;
        Pos target = new Pos(x, y, z);
        if (!target.valid()) throw new IllegalArgumentException(L.t("枢轴坐标须在 ±8000000 格以内"));
        Pos prior = rig.get(selected).pivot;
        if (prior.equals(target)) return;
        Command c = new Command(selected, frame, new PivotEdit(prior, target));
        apply(c, true);
        remember(c);
    }

    private static final int[][] FACES = {
        {0,1,0}, {1,0,0}, {-1,0,0}, {0,-1,0}, {0,0,1}, {0,0,-1}
    };

    private boolean occupied(Pos at) {
        for (Part part : rig) if (part.rest.containsKey(at)) return true;
        return false;
    }

    // Find an unoccupied attachment on a bounding face, preferring its center.
    // Coordinates are from the bind pose, so new geometry inherits the current animation.
    private Pos attachment(Part p) {
        if (p.rest.isEmpty() && !occupied(p.pivot)) return p.pivot;
        Iterable<Pos> points = p.rest.isEmpty() ? Collections.singleton(p.pivot) : p.rest.keySet();
        for (int[] dir : FACES) {
            int edge = Integer.MIN_VALUE;
            Pos best = null;
            double nearest = Double.POSITIVE_INFINITY;
            for (Pos point : points) {
                int dot = point.x * dir[0] + point.y * dir[1] + point.z * dir[2];
                if (dot < edge) continue;
                if (dot > edge) {
                    best = null;
                    nearest = Double.POSITIVE_INFINITY;
                    edge = dot;
                }
                double dx = point.x - p.pivot.x, dy = point.y - p.pivot.y, dz = point.z - p.pivot.z;
                double d = dx * dx + dy * dy + dz * dz;
                if (d >= nearest) continue;
                Pos candidate = new Pos(point.x + dir[0], point.y + dir[1], point.z + dir[2]);
                if (candidate.valid() && !occupied(candidate)) {
                    nearest = d;
                    best = candidate;
                }
            }
            if (best != null) return best;
        }
        return null;
    }

    int addChild(String name) {
        endStroke(false);
        if (selected < 0 || rig.size() >= MAX_PARTS || count >= MAX_CELLS) return -1;
        Pos at = attachment(rig.get(selected));
        if (at == null) return -1;
        String label = name == null ? "" : name.trim();
        if (label.isEmpty()) label = L.t("部件") + " " + (rig.size() + 1);
        if (label.codePointCount(0, label.length()) > 64)
            label = label.substring(0, label.offsetByCodePoints(0, 64));
        Part child = new Part(label, selected, at, false);
        int rgba = (color >>> 24) != 0 ? color : 0xff39dcca;
        child.rest.put(at, new Cell(at.x, at.y, at.z, rgba, 0, 0));
        Command c = new Command(rig.size(), frame, new ChildEdit(child));
        apply(c, true);
        remember(c);
        return selected;
    }

    private void sample() {
        angle = selected < 0 ? 0 : rig.get(selected).sample(frame);
        changed();
    }

    void select(int part) {
        if (part < -1 || part >= rig.size()) part = -1;
        if (part == selected) return;
        endStroke(false);
        boolean preview = selected >= 0 && rig.get(selected).sample(frame) != angle;
        selected = part;
        angle = selected < 0 ? 0 : rig.get(selected).sample(frame);
        if (preview) changed();
    }

    void seek(int at) {
        endStroke(false);
        int next = Math.max(0, Math.min(LAST, at));
        // Static models and held poses need no mesh rebuild for timeline scrubbing.
        for (int i = 0; i < rig.size(); i++) {
            Part p = rig.get(i);
            if ((i == selected ? angle : p.sample(frame)) != p.sample(next)) {
                changed();
                break;
            }
        }
        frame = next;
        angle = selected < 0 ? 0 : rig.get(selected).sample(frame);
    }

    void pose(int degrees) {
        if (selected < 0) return;
        endStroke(false);
        angle = Math.max(-150, Math.min(150, degrees));
        changed();
    }

    private record Change(Cell before, Cell after) {}
    // Part IDs are append-only. Undo removes the last child after undoing all of its edits.
    private interface Edit {}
    private record StrokeEdit(Map<Pos, Change> changes) implements Edit {}
    private record KeyEdit(Integer before, Integer after) implements Edit {}
    private record PivotEdit(Pos before, Pos after) implements Edit {}
    private record ChildEdit(Part child) implements Edit {}
    private record Command(int part, int frame, Edit edit) {
        int cost() { return edit instanceof StrokeEdit s ? s.changes.size() : 1; }
    }

    private final ArrayDeque<Command> undo = new ArrayDeque<>(), redo = new ArrayDeque<>();
    private int historySize;

    private void remember(Command c) {
        redo.clear();
        undo.addLast(c);
        historySize += c.cost();
        while (undo.size() > MAX_COMMANDS || (historySize > MAX_CHANGES && undo.size() > 1))
            historySize -= undo.removeFirst().cost();
    }

    private void apply(Command c, boolean forward) {
        selected = c.part;
        if (c.edit instanceof ChildEdit d) {
            if (forward) {
                rig.add(d.child);
                count += d.child.rest.size();
            } else {
                count -= rig.remove(c.part).rest.size();
                selected = d.child.parent;
            }
        } else if (c.edit instanceof PivotEdit d) {
            rig.get(c.part).pivot = forward ? d.after : d.before;
        } else if (c.edit instanceof StrokeEdit s) {
            Part p = rig.get(c.part);
            for (Map.Entry<Pos, Change> entry : s.changes.entrySet()) {
                Change d = entry.getValue();
                set(p, entry.getKey(), forward ? d.after : d.before);
            }
        } else if (c.edit instanceof KeyEdit d) {
            Part p = rig.get(c.part);
            Integer value = forward ? d.after : d.before;
            if (value == null) p.keys.remove(c.frame);
            else p.keys.put(c.frame, value);
        }
        frame = c.frame;
        sample();
    }

    boolean canUndo() { return !undo.isEmpty(); }
    boolean canRedo() { return !redo.isEmpty(); }

    boolean undo() {
        endStroke(false);
        if (!canUndo()) return false;
        Command c = undo.removeLast();
        historySize -= c.cost();
        apply(c, false);
        redo.addLast(c);
        return true;
    }

    boolean redo() {
        endStroke(false);
        if (!canRedo()) return false;
        Command c = redo.removeLast();
        historySize += c.cost();
        apply(c, true);
        undo.addLast(c);
        return true;
    }

    boolean hasKey(int at) { return selected >= 0 && rig.get(selected).keys.containsKey(at); }
    boolean hasKey(int part, int at) {
        return part >= 0 && part < rig.size() && rig.get(part).keys.containsKey(at);
    }
    boolean keyed() { return hasKey(frame); }
    void key() { changeKey(angle); }
    void removeKey() { changeKey(null); }

    private void changeKey(Integer value) {
        endStroke(false);
        if (selected < 0) return;
        Integer prior = rig.get(selected).keys.get(frame);
        if (Objects.equals(value, prior)) return;
        Command c = new Command(selected, frame, new KeyEdit(prior, value));
        apply(c, true);
        remember(c);
    }
    private Map<Pos, Change> stroke;
    private Map<Pos, Hit> startHits;
    private int oldColor, oldSelection;

    void beginStroke() {
        endStroke(false);
        rebuild();
        stroke = new HashMap<>();
        startHits = hits;
        oldColor = color;
        oldSelection = selected;
    }

    private void set(Part p, Pos at, Cell replacement) {
        if (replacement == null) {
            if (p.rest.remove(at) != null) count--;
        } else if (p.rest.put(at, replacement) == null) count++;
    }

    void paint(int x, int y, int z) {
        if (tool < 1 || tool > 4) return;
        Pos center = new Pos(x, y, z);
        if (!center.valid()) return;
        if (tool == 4) {
            rebuild();
            Hit sampled = hits.get(center);
            if (sampled != null) color = sampled.cell.color();
            return;
        }
        if (stroke == null) beginStroke();
        if (selected == -1) {
            Hit h = startHits.get(center);
            if (h == null && tool == 1) {
                for (int step : new int[]{-1, 1}) {
                    h = startHits.get(new Pos(x + step, y, z));
                    if (h == null) h = startHits.get(new Pos(x, y + step, z));
                    if (h == null) h = startHits.get(new Pos(x, y, z + step));
                    if (h != null) break;
                }
            }
            if (h == null && tool != 1) return;
            selected = h == null ? 0 : h.part;
            angle = rig.get(selected).sample(frame);
        }
        Part part = rig.get(selected);
        boolean dirty = false;
        int r = Math.max(0, Math.min(3, radius));
        for (int i = -r; i <= r; i++)
            for (int j = -r; j <= r; j++)
                for (int k = -r; k <= r; k++) {
                    if (i * i + j * j + k * k > r * r) continue;
                    Pos world = new Pos(x + i, y + j, z + k);
                    if (!world.valid()) continue;
                    Hit hit = startHits.get(world);
                    Pos local;
                    Cell cell;
                    if (tool == 1) {
                        if (hit != null || count >= MAX_CELLS || (color >>> 24) == 0) continue;
                        local = part.inverse(world);
                        if (!local.valid() || part.rest.containsKey(local)) continue;
                        cell = new Cell(local.x, local.y, local.z, color, 0, 0);
                    } else {
                        if (hit == null || hit.part != selected) continue;
                        local = hit.source;
                        Cell old = part.rest.get(local);
                        if (old == null || (tool == 3 && old.color() == color)) continue;
                        if (tool == 3 && (color >>> 24) == 0 && old.flags() == 0 && old.material() == 0) continue;
                        cell = tool == 2 ? null : new Cell(local.x, local.y, local.z, color, old.material(), old.flags());
                    }
                    Change prior = stroke.get(local);
                    Cell before = prior == null ? part.rest.get(local) : prior.before;
                    if (Objects.equals(cell, before)) stroke.remove(local);
                    else stroke.put(local, new Change(before, cell));
                    set(part, local, cell);
                    dirty = true;
                }
        if (dirty) changed();
    }

    void endStroke(boolean commit) {
        if (stroke == null) return;
        if (commit) {
            if (!stroke.isEmpty()) remember(new Command(selected, frame, new StrokeEdit(stroke)));
        } else {
            if (!stroke.isEmpty()) {
                Part p = rig.get(selected);
                for (Map.Entry<Pos, Change> entry : stroke.entrySet())
                    set(p, entry.getKey(), entry.getValue().before);
                changed();
            }
            color = oldColor;
            if (selected != oldSelection) {
                selected = oldSelection;
                sample();
            }
        }
        stroke = null;
        startHits = null;
    }

    Studio() { reset(0); }

    private void clear() {
        stroke = null;
        startHits = null;
        rig.clear();
        undo.clear();
        redo.clear();
        count = historySize = angle = selected = frame = tool = 0;
        metadata = "";
        changed();
    }

    int addTemplatePart(String name, int parent, int x, int y, int z) {
        rig.add(new Part(name, parent, new Pos(x, y, z), true));
        return rig.size() - 1;
    }

    void seed(int part, Cell cell) { set(rig.get(part), pos(cell), cell); }

    void seedKeys(int part, int... angles) {
        for (int i = 0; i < angles.length; i++) rig.get(part).keys.put(i * 15, angles[i]);
    }

    void reset(int template) {
        clear();
        if (template == 0) {
            Pilot.build(this, true);
            selected = 3;
        } else {
            addTemplatePart("模型", -1, 0, template == 1 ? 4 : 0, 0);
            if (template == 1) {
                for (int x = -4; x <= 4; x++)
                    for (int y = 0; y <= 8; y++)
                        for (int z = -4; z <= 4; z++)
                            seed(0, new Cell(x, y, z, 0xff37b7ba, 0, 0));
            }
        }
        sample();
    }

    private static boolean valid(Cell c) {
        return pos(c).valid() && c.material() >= 0 && c.material() <= 65535 &&
            c.flags() >= 0 && c.flags() <= 255 &&
            ((c.color() >>> 24) != 0 || c.material() != 0 || c.flags() != 0);
    }

    void load(ModelIO.Document document) {
        try {
            checkMetadata(document.metadata());
        } catch (JSONException ex) {
            throw new IllegalArgumentException(ex.getMessage(), ex);
        }
        load(document.cells());
        metadata = document.metadata();
    }

    private static void checkMetadata(String text) throws JSONException {
        if (text == null) throw new JSONException(L.t("缺少材质表"));
        if (text.isEmpty()) return;
        if (text.getBytes(StandardCharsets.UTF_8).length > 8 * 1024 * 1024)
            throw new JSONException(L.t("材质表过大"));
        try {
            ModelIO.materialTable(text);
        } catch (IOException | NumberFormatException | IllegalStateException ex) {
            throw new JSONException(L.t("材质表损坏"));
        }
    }

    void load(List<Cell> cells) {
        if (cells.size() > MAX_CELLS) throw new IllegalArgumentException(L.t("移动端最多可编辑 100000 格"));
        int x0 = MAX_COORD, x1 = -MAX_COORD, y0 = x0, y1 = x1, z0 = x0, z1 = x1;
        for (Cell c : cells) {
            if (!valid(c)) throw new IllegalArgumentException(L.t("模型中有不支持的格子"));
            x0 = Math.min(x0, c.x()); x1 = Math.max(x1, c.x());
            y0 = Math.min(y0, c.y()); y1 = Math.max(y1, c.y());
            z0 = Math.min(z0, c.z()); z1 = Math.max(z1, c.z());
        }
        Part flat = new Part("模型", -1, new Pos((x0 + x1) / 2, (y0 + y1) / 2, (z0 + z1) / 2), true);
        for (Cell c : cells)
            if (flat.rest.put(pos(c), c) != null) throw new IllegalArgumentException(L.t("模型中有重复格子"));
        clear();
        rig.add(flat);
        count = cells.size();
        sample();
    }
    // Native .mvmodel exports are flattened snapshots. This private session additionally stores
    // the bind pose, rig identity, tracks and tools. Each cell is 20 bytes in network order.
    private static final int BYTES = 20;

    private static void writeCell(ByteBuffer bytes, int part, Cell c) {
        bytes.put((byte) part).putInt(c.x()).putInt(c.y()).putInt(c.z()).putInt(c.color())
            .putShort((short) c.material()).put((byte) c.flags());
    }

    JSONObject save() throws JSONException {
        int committed = count;
        if (stroke != null) {
            for (Change d : stroke.values()) {
                if (d.before == null) committed--;
                if (d.after == null) committed++;
            }
        }
        ByteBuffer bytes = ByteBuffer.allocate(BYTES * committed);
        JSONArray keys = new JSONArray();
        JSONArray parts = new JSONArray();
        for (int i = 0; i < rig.size(); i++) {
            Part p = rig.get(i);
            parts.put(new JSONObject().put("name", p.name).put("parent", p.parent)
                .put("pivot", new JSONArray().put(p.pivot.x).put(p.pivot.y).put(p.pivot.z)));
            for (Map.Entry<Integer, Integer> key : p.keys.entrySet())
                keys.put(new JSONArray().put(i).put(key.getKey()).put(key.getValue()));
            boolean pending = stroke != null && i == selected;
            for (Map.Entry<Pos, Cell> entry : p.rest.entrySet()) {
                if (!pending || !stroke.containsKey(entry.getKey())) writeCell(bytes, i, entry.getValue());
            }
            if (pending) {
                for (Change d : stroke.values())
                    if (d.before != null) writeCell(bytes, i, d.before);
            }
        }
        return new JSONObject().put("sessionVersion", 2).put("parts", parts)
            .put("metadata", metadata)
            .put("keys", keys).put("bindCells", Base64.encodeToString(bytes.array(), Base64.NO_WRAP))
            .put("color", stroke == null ? color : oldColor).put("radius", radius)
            .put("selected", stroke == null ? selected : oldSelection).put("frame", frame)
            .put("tool", tool).put("showBones", showBones);
    }

    private Studio(boolean empty) {}

    private static int range(int n, int low, int high) throws JSONException {
        if (n < low || n > high) throw new JSONException(L.t("移动工程参数超出范围"));
        return n;
    }

    void restore(JSONObject data) throws JSONException {
        int version = data.getInt("sessionVersion");
        Studio next = new Studio(true);
        if (version == 2) {
            JSONArray parts = data.getJSONArray("parts");
            range(parts.length(), 1, MAX_PARTS);
            // The existing project format stores names verbatim. Only the original, fixed
            // pilot hierarchy and single-model root are UI labels. Never translate names
            // of appended user parts, even if they match a joint or menu label.
            Studio pilot = new Studio(true);
            Pilot.build(pilot, false);
            boolean template = parts.length() >= pilot.rig.size();
            for (int i = 0; template && i < pilot.rig.size(); i++) {
                JSONObject saved = parts.getJSONObject(i);
                Part expected = pilot.rig.get(i);
                template = expected.name.equals(saved.getString("name")) && expected.parent == saved.getInt("parent");
            }
            for (int i = 0; i < parts.length(); i++) {
                JSONObject part = parts.getJSONObject(i);
                String name = part.getString("name");
                if (name.trim().isEmpty() || name.codePointCount(0, name.length()) > 64)
                    throw new JSONException(L.t("部件名称无效"));
                // A parent must be earlier than its children. This also rules out cycles.
                int parent = range(part.getInt("parent"), i == 0 ? -1 : 0, i - 1);
                JSONArray p = part.getJSONArray("pivot");
                Pos pivot = new Pos(range(p.getInt(0), -MAX_COORD, MAX_COORD),
                    range(p.getInt(1), -MAX_COORD, MAX_COORD), range(p.getInt(2), -MAX_COORD, MAX_COORD));
                boolean builtIn = (template && i < pilot.rig.size()) || (i == 0 && "模型".equals(name));
                next.rig.add(new Part(name, parent, pivot, builtIn));
            }
        } else if (version != 1) throw new JSONException(L.t("移动工程版本不支持"));
        else if (data.getBoolean("pilot")) Pilot.build(next, false);
        else {
            JSONArray p = data.getJSONArray("pivot");
            next.addTemplatePart("模型", -1, range(p.getInt(0), -MAX_COORD, MAX_COORD),
                range(p.getInt(1), -MAX_COORD, MAX_COORD), range(p.getInt(2), -MAX_COORD, MAX_COORD));
        }
        int lastPart = next.rig.size() - 1;
        String raw = data.getString("bindCells");
        if (raw.length() > 4 * ((MAX_CELLS * BYTES + 2) / 3)) throw new JSONException(L.t("移动工程过大"));
        ByteBuffer bytes;
        try {
            bytes = ByteBuffer.wrap(Base64.decode(raw, Base64.NO_WRAP));
        } catch (IllegalArgumentException ex) {
            throw new JSONException(L.t("体素编码损坏"));
        }
        if (bytes.remaining() % BYTES != 0 || bytes.remaining() / BYTES > MAX_CELLS)
            throw new JSONException(L.t("体素数据长度不正确"));
        while (bytes.hasRemaining()) {
            int i = range(bytes.get() & 255, 0, lastPart);
            Cell c = new Cell(bytes.getInt(), bytes.getInt(), bytes.getInt(), bytes.getInt(),
                bytes.getShort() & 65535, bytes.get() & 255);
            if (!valid(c) || next.rig.get(i).rest.containsKey(pos(c))) throw new JSONException(L.t("体素重叠或无效"));
            next.seed(i, c);
        }
        JSONArray keys = data.getJSONArray("keys");
        for (int i = 0; i < keys.length(); i++) {
            JSONArray k = keys.getJSONArray(i);
            Part part = next.rig.get(range(k.getInt(0), 0, lastPart));
            if (part.keys.put(range(k.getInt(1), 0, LAST), range(k.getInt(2), -150, 150)) != null)
                throw new JSONException(L.t("关键帧重复"));
        }
        int selection = range(data.getInt("selected"), -1, lastPart);
        int playhead = range(data.getInt("frame"), 0, LAST);
        int brush = range(data.getInt("radius"), 0, 3);
        int action = range(data.getInt("tool"), 0, 5);
        int paint = data.getInt("color");
        String materialTable = version == 1 ? data.optString("metadata", "") : data.getString("metadata");
        checkMetadata(materialTable);
        boolean overlay = data.getBoolean("showBones");
        // Validation completes before touching the open document.
        clear();
        rig.addAll(next.rig);
        count = next.count;
        selected = selection;
        frame = playhead;
        color = paint;
        metadata = materialTable;
        radius = brush;
        tool = action;
        showBones = overlay;
        sample();
    }
}
