package io.mvoxel.mobile;

import android.graphics.Color;

/** MVoxel/Editor/EditorPalette.cs, in desktop CurrentColors order. */
enum EditorTheme {
    SOFT("柔和浅色",
        0xFFE9EDF2, 0xFFF7F9FC, 0xFFDCE3EC, 0xFFFFFFFF, 0xFFA5B2C3, 0xFF245EB8,
        0xFFD4E3FA, 0xFF202C3C, 0xFF596A80, 0xFF426389, 0xFF23804F, 0xFFB83B4A),
    DARK("暗色",
        0xFF181D26, 0xFF222A36, 0xFF2C3746, 0xFF141B25, 0xFF516179, 0xFF7CAFFF,
        0xFF30496B, 0xFFE8EEF7, 0xFFA9B8CD, 0xFFA6C5EF, 0xFF75D6A5, 0xFFFF939C),
    GRAPHITE("石墨灰",
        0xFF202122, 0xFF2B2D30, 0xFF373A3E, 0xFF191B1E, 0xFF62666F, 0xFFBAA7F5,
        0xFF49405E, 0xFFF0EFF4, 0xFFB7B4C0, 0xFFC6BEDA, 0xFF8AD2AF, 0xFFF599A5),
    CONTRAST("高对比度",
        0xFF080B10, 0xFF10151C, 0xFF202B39, 0xFF000000, 0xFFBAC9DA, 0xFFFFD65A,
        0xFF3D3540, 0xFFFFFFFF, 0xFFD3DDE9, 0xFFFFE39A, 0xFF89F5B4, 0xFFFFABB3),
    OCEAN("海蓝清新",
        0xFFE5F0F2, 0xFFF6FBFC, 0xFFD2E5E9, 0xFFFFFFFF, 0xFF8FAFB7, 0xFF066B85,
        0xFFC5E6EC, 0xFF17373F, 0xFF4D6C75, 0xFF286C7D, 0xFF187E60, 0xFFB34251);

    final String title;
    final int window, panel, header, input, border, accent, selected, text, muted, icon, success, error;
    EditorTheme(String title,int window,int panel,int header,int input,int border,int accent,
                int selected,int text,int muted,int icon,int success,int error) {
        this.title=title; this.window=window; this.panel=panel; this.header=header; this.input=input;
        this.border=border; this.accent=accent; this.selected=selected; this.text=text;
        this.muted=muted; this.icon=icon; this.success=success; this.error=error;
    }
    boolean light(){ return Color.luminance(window)>.5f; }
    static EditorTheme find(String title){
        for(EditorTheme t:values())if(t.title.equals(title))return t;
        return SOFT;
    }
}
