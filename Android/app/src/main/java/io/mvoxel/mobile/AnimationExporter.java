package io.mvoxel.mobile;

import android.media.Image;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.media.MediaFormat;
import android.media.MediaMuxer;
import android.os.SystemClock;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.io.File;
import java.io.IOException;
import java.io.InterruptedIOException;
import java.io.OutputStream;
import java.nio.ByteBuffer;
import java.nio.file.Files;

/** Offline animation export. Call on the I/O worker with a detached session snapshot. */
final class AnimationExporter {
    private static final int FRAMES = 61, FPS = 30;
    private static final String AVC = MediaFormat.MIMETYPE_VIDEO_AVC;
    private static final int BACKDROP = 0xff2b333e;

    private AnimationExporter() {}

    static void write(File cache, JSONObject session, int width, int height, OutputStream out)
            throws IOException, JSONException {
        if (width < 2 || height < 2 || ((width | height) & 1) != 0 || (long)width * height > 4_194_304)
            throw new IOException(L.t("视频需要偶数宽高，且不超过 4194304 像素"));
        Studio scene = new Studio();
        scene.restore(session.getJSONObject("studio"));
        JSONArray camera = session.getJSONArray("camera");
        if (camera.length() != 15) throw new IOException(L.t("相机数据无效"));
        double scale = .92 * Math.min(width / camera.getDouble(5), height / camera.getDouble(6))
                * camera.getDouble(2);
        VoxelSurface.Projection projection = new VoxelSurface.Projection(width, height,
                camera.getDouble(0), camera.getDouble(1), scale,
                camera.getDouble(7) + camera.getDouble(10),
                camera.getDouble(8) + camera.getDouble(11),
                camera.getDouble(9) + camera.getDouble(12),
                camera.getDouble(3), camera.getDouble(4));

        // SAF streams can be pipes. Mux locally so seeking and finalizing the MP4 always work.
        File file = File.createTempFile("animation-", ".mp4", cache);
        try {
            encode(file, scene, projection);
            Files.copy(file.toPath(), out);
        } finally {
            if (!file.delete()) android.util.Log.w("MVoxel", L.t("无法删除临时视频") + " " + file.getName());
        }
    }

    private static void encode(File file, Studio scene, VoxelSurface.Projection p) throws IOException {
        MediaFormat format = MediaFormat.createVideoFormat(AVC, p.w, p.h);
        format.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Flexible);
        format.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT601_NTSC);
        format.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED);
        format.setInteger(MediaFormat.KEY_FRAME_RATE, FPS);
        format.setInteger(MediaFormat.KEY_BIT_RATE, Math.max(1_000_000, p.w * p.h * 5));
        format.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1);
        String name = new MediaCodecList(MediaCodecList.REGULAR_CODECS).findEncoderForFormat(format);
        if (name == null) throw new IOException(L.t("设备不支持当前尺寸的 H.264 编码，请换一个画幅"));
        MediaCodec codec = MediaCodec.createByCodecName(name);
        try {
            codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            codec.start();
            MediaMuxer muxer = new MediaMuxer(file.getAbsolutePath(), MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4);
            try {
                process(codec, muxer, scene, p);
                muxer.stop();
            } finally {
                muxer.release();
            }
        } finally {
            codec.release();
        }
    }

    private static void process(MediaCodec codec, MediaMuxer muxer, Studio scene,
                                VoxelSurface.Projection p) throws IOException {
        int[] pixels = new int[p.w * p.h];
        byte[] luma = new byte[p.w * 2];
        int input = 0, written = 0, track = -1;
        MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
        long progress = SystemClock.elapsedRealtime();
        // Alternate feeding and draining. Blocking on a full input queue can deadlock
        // when the codec needs us to return an output buffer before continuing.
        while (true) {
            if (Thread.currentThread().isInterrupted()) throw new InterruptedIOException(L.t("已取消导出"));
            if (SystemClock.elapsedRealtime() - progress > 30000) throw new IOException(L.t("视频编码器响应超时"));
            int slot = input <= FRAMES ? codec.dequeueInputBuffer(5000) : -1;
            if (slot >= 0) {
                long pts = input * 1_000_000L / FPS;
                if (input == FRAMES) {
                    codec.queueInputBuffer(slot, 0, 0, pts, MediaCodec.BUFFER_FLAG_END_OF_STREAM);
                } else {
                    int before = scene.revision;
                    scene.seek(input);
                    if (input == 0 || before != scene.revision)
                        new VoxelSurface(scene.cells()).raster(p, pixels, null, null);
                    // The encoder owns the image until queueInputBuffer. Respect the
                    // plane layout it supplies, including interleaved U/V and row padding.
                    Image image = codec.getInputImage(slot);
                    if (image == null) throw new IOException(L.t("编码器没有提供可写入的视频帧"));
                    fillImage(image, pixels, p.w, p.h, luma);
                    codec.queueInputBuffer(slot, 0, pixels.length * 3 / 2, pts, 0);
                }
                input++;
                progress = SystemClock.elapsedRealtime();
            }
            int index = codec.dequeueOutputBuffer(info, slot < 0 ? 10000 : 0);
            if (index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                if (track >= 0) throw new IOException(L.t("编码过程中视频格式发生了变化"));
                track = muxer.addTrack(codec.getOutputFormat());
                muxer.start();
            } else if (index >= 0) {
                try {
                    if (info.size > 0 && (info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) == 0) {
                        ByteBuffer bytes = codec.getOutputBuffer(index);
                        if (track < 0 || bytes == null) throw new IOException(L.t("视频编码器输出无效"));
                        muxer.writeSampleData(track, bytes, info);
                        written++;
                    }
                } finally {
                    codec.releaseOutputBuffer(index, false);
                }
                if ((info.flags & MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                    if (written != FRAMES) throw new IOException(L.t("视频帧数不完整"));
                    return;
                }
                progress = SystemClock.elapsedRealtime();
            }
        }
    }

    // Limited-range BT.601. Average all four colours for each chroma sample so
    // thin voxel edges don't take on the colour of a single corner.
    private static void fillImage(Image image, int[] pixels, int width, int height, byte[] rows)
            throws IOException {
        Image.Plane[] planes = image.getPlanes();
        if (planes.length != 3 || planes[0].getPixelStride() != 1)
            throw new IOException(L.t("编码器不支持 YUV 4:2:0 输入"));
        ByteBuffer y = planes[0].getBuffer().slice();
        ByteBuffer u = planes[1].getBuffer().slice();
        ByteBuffer v = planes[2].getBuffer().slice();
        int ys = planes[0].getRowStride(), us = planes[1].getRowStride(), vs = planes[2].getRowStride();
        int du = planes[1].getPixelStride(), dv = planes[2].getPixelStride();
        for (int j = 0; j < height; j += 2) {
            int a = (j / 2) * us, b = (j / 2) * vs;
            for (int i = 0; i < width; i += 2) {
                int r = 0, g = 0, blue = 0;
                for (int k = 0; k < 4; k++) {
                    int offset = i + (k & 1) + (k >> 1) * width;
                    int c = pixels[j * width + offset];
                    if (c == 0) c = BACKDROP;
                    int red = (c >> 16) & 255, green = (c >> 8) & 255, z = c & 255;
                    rows[offset] = (byte)(16 + ((66 * red + 129 * green + 25 * z + 128) >> 8));
                    r += red;
                    g += green;
                    blue += z;
                }
                u.put(a, (byte)(128 + ((-38 * r - 74 * g + 112 * blue + 512) >> 10)));
                v.put(b, (byte)(128 + ((112 * r - 94 * g - 18 * blue + 512) >> 10)));
                a += du;
                b += dv;
            }
            y.position(j * ys);
            y.put(rows, 0, width);
            y.position((j + 1) * ys);
            y.put(rows, width, width);
        }
    }
}
