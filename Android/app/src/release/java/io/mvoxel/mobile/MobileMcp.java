package io.mvoxel.mobile;

import android.app.Activity;

/** 正式版不注册调试广播，也不提供编辑器远程控制入口。 */
final class MobileMcp {
    static void attach(Activity a, Studio studio, VoxelView view) {}
    static void attach(Activity a, Studio studio, VoxelView view, Runnable changed) {}
    static void detach(Activity a) {}
}
