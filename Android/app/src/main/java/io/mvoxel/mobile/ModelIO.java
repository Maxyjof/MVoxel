package io.mvoxel.mobile;

import android.util.JsonReader;
import android.util.JsonToken;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.io.StringReader;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

/** MVoxel v5 单模型交换。流的所有权属于调用者，读取失败不返回部分模型。 */
final class ModelIO {
    private ModelIO() {}

    static final int MAX_CELLS = 100_000;
    static final int MAX_COORD = 8_000_000;
    private static final int MAGIC = 0x3158564D, VERSION = 5, HEADER = 120, INDEX = 48;
    private static final int VOLUME = 32 * 32 * 32;
    private static final int MAX_METADATA = 8 * 1024 * 1024;
    private static final long MAX_BYTES = 128L * 1024 * 1024;

    record Document(List<Cell> cells, String metadata) {}
    private record Block(long x, long y, long z) {}
    private record Entry(Block block, long offset, int count) {}
    private record Paint(int color, int material, int flags) {}

    static List<Cell> read(InputStream in) throws IOException {
        Document doc = readDocument(in);
        if (!doc.metadata.isEmpty()) throw new IOException(L.t("模型含材质定义，请使用保留材质的导入方式"));
        return doc.cells;
    }

    static Document readDocument(InputStream in) throws IOException {
        try {
            return decode(new DataInputStream(new BufferedInputStream(in)));
        } catch (EOFException e) {
            throw new IOException(L.t("模型文件不完整"), e);
        } catch (ArithmeticException e) {
            throw new IOException(L.t("模型坐标超出可表示范围"), e);
        } catch (JSONException | IllegalStateException | NumberFormatException e) {
            throw new IOException(L.t("模型材质元数据损坏"), e);
        }
    }

    private static Document decode(DataInputStream in) throws IOException, JSONException {
        byte[] bytes = new byte[HEADER];
        in.readFully(bytes);
        ByteBuffer b = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN);
        require(b.getInt() == MAGIC && b.getInt() == VERSION, "请选择 MVoxel v5 原生模型 .mvmodel");
        int flags = b.getInt();
        require((flags & 2) == 0, "多对象世界请先在桌面版导出选中的单个模型");
        require((flags & ~1) == 0 && b.getInt() == HEADER, "不支持此模型头扩展");
        long count = b.getLong(), chunks = b.getLong();
        require(count <= MAX_CELLS, "移动端单模型最多支持 100000 格，建议先在桌面拆分");
        require(count >= 0 && chunks >= 0 && chunks <= count && count <= chunks * VOLUME, "模型格数与区块数不符");
        long metadataAt = b.getLong(), metadataSize = b.getLong();
        require(metadataSize >= 0 && metadataSize <= MAX_METADATA, "移动端支持最多 8 MiB 材质元数据");
        long cursor = HEADER + INDEX * chunks;
        require(flags == 0 ? metadataSize == 0 && metadataAt == 0 :
                metadataSize > 0 && metadataAt >= cursor && metadataAt <= MAX_BYTES - metadataSize,
                "模型元数据偏移无效或文件超过 128 MiB");
        long minX = b.getLong(), minY = b.getLong(), minZ = b.getLong();
        // 桌面头的三个长度按宽、深、高（X、Z、Y）排列。
        long width = b.getLong(), depth = b.getLong(), height = b.getLong();
        require(width > 0 && depth > 0 && height > 0, "模型包围盒无效");
        require(b.getLong() == 0 && b.getLong() == 0 && b.getLong() == 0, "不支持此模型头扩展");

        long end = flags == 0 ? MAX_BYTES : metadataAt;
        List<Entry> index = new ArrayList<>((int) chunks);
        Set<Block> blocks = new HashSet<>();
        long sum = 0;
        for (int i = 0; i < chunks; i++) {
            in.readFully(bytes, 0, INDEX);
            b.rewind();
            require(b.getLong() == 0, "模型包含不支持的对象索引");
            Block block = new Block(b.getLong(), b.getLong(), b.getLong());
            long offset = b.getLong(), n = b.getLong();
            require(blocks.add(block) && offset >= cursor && offset <= end - 4 && n >= 1 && n <= VOLUME,
                    "区块索引重复、超出文件范围或超过 128 MiB");
            index.add(new Entry(block, offset, (int) n));
            sum += n;
        }
        require(sum == count, "模型区块体素计数不符");
        // 桌面增量保存可能把改过的块追加到尾部。按实际偏移顺读，兼容系统文件选择器的管道流。
        index.sort(Comparator.comparingLong(Entry::offset));
        List<Cell> cells = new ArrayList<>((int) count);
        int[] seen = new int[VOLUME];
        int sequence = 0;
        Paint[] palette = new Paint[VOLUME];
        for (Entry entry : index) {
            skipFully(in, entry.offset - cursor);
            int colors = Integer.reverseBytes(in.readInt());
            require(colors > 0 && colors <= entry.count, "区块调色板大小无效");
            cursor = entry.offset + 4L + colors * 7L + entry.count * 5L;
            require(cursor <= end, "区块越过模型数据末尾");
            for (int i = 0; i < colors; i++) {
                int argb = Integer.rotateRight(in.readInt(), 8);
                int material = Short.reverseBytes(in.readShort()) & 65535;
                int renderFlags = in.readUnsignedByte();
                checkPaint(argb, material, renderFlags);
                palette[i] = new Paint(argb, material, renderFlags);
            }
            ++sequence;
            for (int i = 0; i < entry.count; i++) {
                int x = in.readUnsignedByte(), y = in.readUnsignedByte(), z = in.readUnsignedByte();
                int color = Short.reverseBytes(in.readShort()) & 65535;
                require((x | y | z) < 32 && color < colors, "区块局部坐标或颜色索引越界");
                int key = x | y << 5 | z << 10;
                require(seen[key] != sequence, "区块包含重复体素");
                seen[key] = sequence;
                Paint p = palette[color];
                cells.add(new Cell(relative(entry.block.x, x, minX, width),
                        relative(entry.block.y, y, minY, height), relative(entry.block.z, z, minZ, depth),
                        p.color, p.material, p.flags));
            }
        }
        JSONObject meta = new JSONObject();
        if (flags != 0) {
            skipFully(in, metadataAt - cursor);
            byte[] data = new byte[(int) metadataSize];
            in.readFully(data);
            require(in.read() == -1, "材质元数据后存在多余内容");
            String text = StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(data)).toString();
            meta = materialTable(text);
        }
        JSONObject origin = meta.optJSONObject("originOffset");
        long dx = origin == null ? 0 : axis(origin, "x");
        long dy = origin == null ? 0 : axis(origin, "y");
        long dz = origin == null ? 0 : axis(origin, "z");
        for (int i = 0; i < cells.size(); i++) {
            Cell c = cells.get(i);
            int x = coord(Math.addExact(dx, c.x()));
            int y = coord(Math.addExact(dy, c.y()));
            int z = coord(Math.addExact(dz, c.z()));
            if (dx != 0 || dy != 0 || dz != 0)
                cells.set(i, new Cell(x, y, z, c.color(), c.material(), c.flags()));
        }
        meta.remove("originOffset");
        return new Document(cells, meta.length() == 0 ? "" : encode(meta));
    }

    private static int relative(long block, int local, long min, long span) throws IOException {
        long absolute = Math.addExact(Math.multiplyExact(block, 32L), local);
        long value = Math.subtractExact(absolute, min);
        require(value >= 0 && value < span, "体素不在声明的包围盒中");
        require(value <= 2L * MAX_COORD, "模型跨度超出移动端坐标范围");
        return (int) value;
    }

    private static int coord(long value) throws IOException {
        require(value >= -MAX_COORD && value <= MAX_COORD, "模型坐标超出移动端 ±8000000 格范围");
        return (int) value;
    }

    private static long axis(JSONObject origin, String key) throws JSONException, IOException {
        Object v = origin.get(key);
        require(v instanceof Integer || v instanceof Long, "模型原点必须为整数");
        return ((Number) v).longValue();
    }

    private static void skipFully(DataInputStream in, long n) throws IOException {
        require(n >= 0, "区块载荷互相重叠");
        while (n > 0) {
            long skipped = in.skip(n);
            if (skipped == 0) {
                in.readByte();
                skipped = 1;
            }
            n -= skipped;
        }
    }

    private static void checkPaint(int color, int material, int flags) throws IOException {
        require((material & ~65535) == 0 && (flags & ~255) == 0, "材质槽或标志越界");
        require((color >>> 24) != 0 || material != 0 || flags != 0, "模型中含有空体素记录");
    }

    private static void require(boolean condition, String message) throws IOException {
        if (!condition) throw new IOException(L.t(message));
    }

    static void write(OutputStream out, List<Cell> cells) throws IOException {
        write(out, cells, "");
    }

    static void write(OutputStream stream, List<Cell> cells, String metadata) throws IOException {
        require(cells.size() <= MAX_CELLS, "移动端单模型最多支持 100000 格");
        List<Cell> sorted = new ArrayList<>(cells);
        sorted.sort(Comparator.comparingInt((Cell c) -> c.x() >> 5).thenComparingInt(c -> c.y() >> 5)
                .thenComparingInt(c -> c.z() >> 5).thenComparingInt(Cell::x)
                .thenComparingInt(Cell::y).thenComparingInt(Cell::z));
        int minX = 0, minY = 0, minZ = 0, maxX = 0, maxY = 0, maxZ = 0;
        List<Entry> index = new ArrayList<>();
        long payload = 0;
        Map<Paint, Integer> colors = new LinkedHashMap<>();
        for (int start = 0; start < sorted.size();) {
            Cell first = sorted.get(start);
            Block block = new Block(first.x() >> 5, first.y() >> 5, first.z() >> 5);
            int i = start;
            colors.clear();
            while (i < sorted.size()) {
                Cell c = sorted.get(i);
                if ((c.x() >> 5) != block.x || (c.y() >> 5) != block.y || (c.z() >> 5) != block.z) break;
                if (i > start) {
                    Cell last = sorted.get(i - 1);
                    require(c.x() != last.x() || c.y() != last.y() || c.z() != last.z(), "导出模型中有重叠体素");
                }
                checkPaint(c.color(), c.material(), c.flags());
                int x = coord(c.x()), y = coord(c.y()), z = coord(c.z());
                minX = i == 0 ? x : Math.min(minX, x); maxX = i == 0 ? x : Math.max(maxX, x);
                minY = i == 0 ? y : Math.min(minY, y); maxY = i == 0 ? y : Math.max(maxY, y);
                minZ = i == 0 ? z : Math.min(minZ, z); maxZ = i == 0 ? z : Math.max(maxZ, z);
                colors.putIfAbsent(paint(c), colors.size());
                i++;
            }
            index.add(new Entry(block, payload, i - start));
            payload += 4 + 7L * colors.size() + 5L * (i - start);
            start = i;
        }
        byte[] data;
        try {
            JSONObject meta = metadata == null || metadata.isEmpty() ? new JSONObject() : materialTable(metadata);
            meta.put("originOffset", new JSONObject().put("x", minX).put("y", minY).put("z", minZ));
            data = encode(meta).getBytes(StandardCharsets.UTF_8);
            require(data.length <= MAX_METADATA, "移动端支持最多 8 MiB 材质元数据");
        } catch (JSONException | IllegalStateException | NumberFormatException e) {
            throw new IOException(L.t("模型材质元数据损坏"), e);
        }
        long base = HEADER + (long) INDEX * index.size();
        DataOutputStream out = new DataOutputStream(new BufferedOutputStream(stream));
        ByteBuffer b = ByteBuffer.allocate(HEADER).order(ByteOrder.LITTLE_ENDIAN);
        b.putInt(MAGIC).putInt(VERSION).putInt(1).putInt(HEADER);
        b.putLong(sorted.size()).putLong(index.size()).putLong(base + payload).putLong(data.length);
        b.putLong(minX).putLong(minY).putLong(minZ);
        b.putLong(maxX - minX + 1L).putLong(maxZ - minZ + 1L).putLong(maxY - minY + 1L);
        out.write(b.array());
        for (Entry e : index) {
            b.rewind();
            b.putLong(0).putLong(e.block.x).putLong(e.block.y).putLong(e.block.z);
            b.putLong(base + e.offset).putLong(e.count);
            out.write(b.array(), 0, INDEX);
        }
        int start = 0;
        for (Entry e : index) {
            int end = start + e.count;
            colors.clear();
            for (int i = start; i < end; i++) colors.putIfAbsent(paint(sorted.get(i)), colors.size());
            out.writeInt(Integer.reverseBytes(colors.size()));
            for (Paint p : colors.keySet()) {
                out.writeInt(Integer.rotateLeft(p.color, 8));
                out.writeShort(Short.reverseBytes((short) p.material));
                out.writeByte(p.flags);
            }
            for (int i = start; i < end; i++) {
                Cell c = sorted.get(i);
                out.writeByte(c.x() & 31);
                out.writeByte(c.y() & 31);
                out.writeByte(c.z() & 31);
                out.writeShort(Short.reverseBytes(colors.get(paint(c)).shortValue()));
            }
            start = end;
        }
        out.write(data);
        out.flush();
    }

    private static Paint paint(Cell c) {
        return new Paint(c.color(), c.material(), c.flags());
    }

    private static String encode(JSONObject meta) throws IOException {
        String result = meta.toString();
        require(result != null, "材质元数据无法序列化");
        return result;
    }

    static JSONObject materialTable(String text) throws IOException, JSONException {
        // 先限制嵌套深度，再调用 Android 的递归 JSON 解析器。
        try (JsonReader reader = new JsonReader(new StringReader(text))) {
            int depth = 0;
            while (reader.peek() != JsonToken.END_DOCUMENT) {
                switch (reader.peek()) {
                    case BEGIN_ARRAY -> { reader.beginArray(); depth++; }
                    case BEGIN_OBJECT -> { reader.beginObject(); depth++; }
                    case END_ARRAY -> { reader.endArray(); depth--; }
                    case END_OBJECT -> { reader.endObject(); depth--; }
                    case NAME -> reader.nextName();
                    default -> reader.skipValue();
                }
                require(depth <= 32, "材质元数据嵌套过深");
            }
        }
        JSONObject meta = new JSONObject(text);
        for (String key : keys(meta)) {
            switch (key) {
                case "originOffset" -> meta.getJSONObject(key);
                case "bindings", "definitions" -> {
                    if (meta.getJSONObject(key).length() == 0) meta.remove(key);
                }
                case "objectBindings" -> {
                    require(meta.getJSONObject(key).length() == 0, "多对象材质映射请在桌面版处理");
                    meta.remove(key);
                }
                case "bakedLod" -> meta.remove(key); // 几何可能已改变，旧烘焙缓存不能复用。
                default -> throw new IOException(L.t("暂不支持此模型元数据字段：") + key);
            }
        }
        JSONObject bindings = meta.optJSONObject("bindings");
        JSONObject definitions = meta.optJSONObject("definitions");
        if (definitions != null) {
            for (String key : keys(definitions)) {
                require(!key.trim().isEmpty() && definitions.optJSONObject(key) != null, "模型材质定义无效");
            }
        }
        if (bindings != null) {
            for (String key : keys(bindings)) {
                int slot = Integer.parseInt(key);
                require(slot > 0 && slot <= 65535 && bindings.get(key) instanceof String &&
                        definitions != null && definitions.has(bindings.getString(key)), "材质槽引用无效");
            }
        }
        return meta;
    }

    private static List<String> keys(JSONObject object) {
        List<String> keys = new ArrayList<>(object.length());
        object.keys().forEachRemaining(keys::add);
        return keys;
    }
}
