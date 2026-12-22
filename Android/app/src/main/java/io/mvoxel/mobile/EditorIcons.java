package io.mvoxel.mobile;

import android.content.Context;
import android.graphics.drawable.Drawable;

/** Desktop Fluent UI paths and the MVoxel mark. Bounds follow display density. */
final class EditorIcons {
    private EditorIcons() {}

    private static int resource(String label) {
        if (label == null) return 0;
        return switch (label) {
            case "MVoxel" -> R.drawable.mvoxel;
            case "撤销" -> R.drawable.ic_undo;
            case "重做" -> R.drawable.ic_redo;
            case "文件", "打开", "打开移动工程", "本机工程" -> R.drawable.ic_folder_open;
            case "新建" -> R.drawable.ic_new;
            case "保存", "保存移动工程", "存图" -> R.drawable.ic_save;
            case "保存到本机" -> R.drawable.ic_folder_add;
            case "场景", "图层" -> R.drawable.ic_layers;
            case "建模", "模型", "体素模型" -> R.drawable.ic_model;
            case "动画", "导出动画 MP4" -> R.drawable.ic_animation;
            case "出图", "导出 PNG" -> R.drawable.ic_image;
            case "导出", "导出当前姿势模型" -> R.drawable.ic_export;
            case "属性", "检查器" -> R.drawable.ic_panel_right;
            case "左栏" -> R.drawable.ic_panel_left;
            case "选择" -> R.drawable.ic_cursor;
            case "环绕" -> R.drawable.ic_orbit;
            case "部件", "选择部件" -> R.drawable.ic_box;
            case "骨骼", "显示骨骼" -> R.drawable.ic_bones;
            case "添加", "添加子件", "添加子部件" -> R.drawable.ic_add;
            case "擦除" -> R.drawable.ic_eraser;
            case "上色", "选择颜色", "调色盘", "画笔颜色" -> R.drawable.ic_color;
            case "取色" -> R.drawable.ic_dropper;
            case "复位" -> R.drawable.ic_arrow_clockwise;
            case "摆姿" -> R.drawable.ic_pose;
            case "打键", "添加关键帧" -> R.drawable.ic_key_add;
            case "删键", "删除关键帧" -> R.drawable.ic_key_remove;
            case "播放" -> R.drawable.ic_play;
            case "暂停" -> R.drawable.ic_pause;
            case "画幅" -> R.drawable.ic_frame;
            case "收起" -> R.drawable.ic_collapse;
            case "层级" -> R.drawable.ic_tree;
            case "搜索", "搜索对象" -> R.drawable.ic_search;
            case "枢轴" -> R.drawable.ic_pivot;
            case "相机" -> R.drawable.ic_camera;
            case "设置" -> R.drawable.ic_settings;
            case "灯光" -> R.drawable.ic_weather_sunny;
            case "关闭" -> R.drawable.ic_dismiss;
            case "选中", "确认" -> R.drawable.ic_checkmark;
            case "历史" -> R.drawable.ic_history;
            case "绘制", "编辑", "画笔" -> R.drawable.ic_edit;
            default -> 0;
        };
    }

    static boolean has(String label) {
        return resource(label) != 0;
    }

    static Drawable icon(Context c, String label, int dp, int tint) {
        int id = resource(label);
        if (id == 0) return null;
        Drawable image = c.getDrawable(id).mutate();
        if (id != R.drawable.mvoxel) image.setTint(tint);
        int size = Math.max(1, Math.round(dp * c.getResources().getDisplayMetrics().density));
        image.setBounds(0, 0, size, size);
        return image;
    }
}
