package io.mvoxel.mobile;

import android.app.Activity;
import android.app.Dialog;
import android.content.DialogInterface;
import android.graphics.Color;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.StateListDrawable;
import android.view.Gravity;
import android.view.KeyEvent;
import android.view.View;
import android.view.Window;
import android.view.WindowInsets;
import android.view.WindowManager;
import android.view.inputmethod.EditorInfo;
import android.widget.EditText;
import android.widget.ImageButton;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import java.lang.ref.WeakReference;
import java.util.Locale;

/** Floating editor panel. Keep the platform dialog's Back, focus and input-method handling. */
final class EditorDialog extends Dialog {
    static final class Builder {
        private final Activity owner;
        private final EditorTheme theme;
        private String title = "MVoxel", message, positive, negative;
        private String[] items;
        private int selection = -1;
        private View view;
        private DialogInterface.OnClickListener choose, accept, decline;

        Builder(Activity owner, EditorTheme theme) { this.owner = owner; this.theme = theme; }
        Builder setTitle(String text) { title = text; return this; }
        Builder setMessage(String text) { message = text; return this; }
        Builder setView(View v) { view = v; return this; }
        Builder setSelection(int index) { selection = index; return this; }
        Builder setItems(String[] labels, DialogInterface.OnClickListener click) {
            items = labels; choose = click; return this;
        }
        Builder setPositiveButton(String text, DialogInterface.OnClickListener click) {
            positive = text; accept = click; return this;
        }
        Builder setNegativeButton(String text, DialogInterface.OnClickListener click) {
            negative = text; decline = click; return this;
        }
        EditorDialog create() { return new EditorDialog(this); }
        EditorDialog show() { EditorDialog d = create(); d.show(); return d; }
    }

    private static WeakReference<EditorDialog> active = new WeakReference<>(null);
    private final EditorTheme theme;
    private final View host;
    private EditText[] fields = new EditText[0];
    private LinearLayout axes;
    private final View.OnLayoutChangeListener resize = (v,l,t,r,b,oldL,oldT,oldR,oldB) -> fit();

    static View activeRoot(Activity owner) {
        EditorDialog d = active.get();
        return d != null && d.isShowing() && d.getOwnerActivity() == owner
                ? d.getWindow().getDecorView() : owner.getWindow().getDecorView();
    }

    private EditorDialog(Builder b) {
        super(b.owner, b.theme.light() ? android.R.style.Theme_Material_Light_Dialog
                                         : android.R.style.Theme_Material_Dialog);
        theme = b.theme;
        host = b.owner.getWindow().getDecorView();
        setOwnerActivity(b.owner);
        requestWindowFeature(Window.FEATURE_NO_TITLE);
        setTitle(L.t(b.title));
        setCanceledOnTouchOutside(true);
        Window window = getWindow();
        window.setBackgroundDrawable(box(theme.panel, 0, 8));
        window.setDimAmount(.34f);
        if (b.view instanceof EditText single) fields = new EditText[]{single};
        else if (b.view instanceof LinearLayout row && row.getChildCount() == 3
                && row.getChildAt(0) instanceof EditText x && row.getChildAt(1) instanceof EditText y
                && row.getChildAt(2) instanceof EditText z && "X".equals(x.getContentDescription())
                && "Y".equals(y.getContentDescription()) && "Z".equals(z.getContentDescription())) {
            fields = new EditText[]{x, y, z};
            axes = row;
            axes.removeAllViews();
            for (EditText input : fields) {
                LinearLayout axis = new LinearLayout(getContext());
                axis.setGravity(Gravity.CENTER_VERTICAL);
                TextView letter = label(input.getContentDescription().toString());
                letter.setTextColor(theme.muted);
                letter.setPadding(dp(5), 0, dp(5), 0);
                letter.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
                axis.addView(letter, -2, -2);
                axis.addView(input, new LinearLayout.LayoutParams(0, -2, 1));
                axes.addView(axis, new LinearLayout.LayoutParams(0, -2, 1));
            }
        }
        window.setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE |
                (fields.length == 0 ? 0 : WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_VISIBLE));

        LinearLayout panel = new LinearLayout(getContext());
        panel.setOrientation(LinearLayout.VERTICAL);
        panel.setPadding(dp(1), dp(1), dp(1), dp(1));
        panel.setBackground(box(theme.panel, theme.border, 8));
        panel.setClipToOutline(true);
        LinearLayout header = new LinearLayout(getContext());
        header.setBackgroundColor(theme.header);
        TextView caption = label(L.t(b.title));
        String icon = switch (b.title) {
            case "MVoxel 文件" -> "MVoxel";
            case "出图比例" -> "画幅";
            default -> b.title;
        };
        caption.setCompoundDrawables(EditorIcons.icon(getContext(), icon, 18, theme.icon), null, null, null);
        header.addView(caption, new LinearLayout.LayoutParams(0, -2, 1));
        ImageButton close = new ImageButton(getContext());
        close.setContentDescription(L.t("关闭"));
        close.setTooltipText(L.t("关闭"));
        close.setImageDrawable(EditorIcons.icon(getContext(), "关闭", 18, theme.text));
        close.setBackground(control(theme.header, 0));
        close.setOnClickListener(v -> cancel());
        header.addView(close, dp(44), -1);
        panel.addView(header, -1, -2);
        divider(panel);

        // In landscape the IME can leave less space than the title and footer combined.
        // Short input forms scroll as one unit. Long menus keep a fixed header.
        View body;
        if (fields.length != 0) {
            body = b.view;
        } else if (b.view instanceof ScrollView supplied) {
            body = supplied;
        } else {
            ScrollView scroll = new ScrollView(getContext());
            scroll.addView(b.items != null ? menu(b) : b.view != null ? b.view :
                    label(b.message == null ? "" : L.t(b.message)));
            body = scroll;
        }
        int inset = dp(b.items == null ? 9 : 4);
        LinearLayout.LayoutParams content = new LinearLayout.LayoutParams(-1, -2, fields.length == 0 ? 1 : 0);
        if (fields.length != 0) content.setMargins(inset, inset, inset, inset);
        else body.setPadding(inset, inset, inset, inset);
        panel.addView(body, content);

        if (b.positive != null || b.negative != null) {
            LinearLayout footer = new LinearLayout(getContext());
            footer.setPadding(dp(6), 0, dp(6), dp(7));
            if (b.negative != null) action(footer, b.negative, BUTTON_NEGATIVE, b.decline);
            if (b.positive != null) action(footer, b.positive, BUTTON_POSITIVE, b.accept);
            panel.addView(footer, -1, -2);
            for (int i = 0; i < fields.length; i++) {
                EditText input = fields[i];
                EditText next = i + 1 < fields.length ? fields[i+1] : null;
                input.setSelectAllOnFocus(true);
                input.setImeOptions(EditorInfo.IME_FLAG_NO_EXTRACT_UI |
                        (next == null ? EditorInfo.IME_ACTION_DONE : EditorInfo.IME_ACTION_NEXT));
                input.setOnEditorActionListener((v, id, key) -> {
                    if (key != null) {
                        if (key.getKeyCode() != KeyEvent.KEYCODE_ENTER &&
                                key.getKeyCode() != KeyEvent.KEYCODE_NUMPAD_ENTER) return false;
                        if (key.getAction() != KeyEvent.ACTION_UP || key.isCanceled()) return true;
                    } else if (id != EditorInfo.IME_ACTION_DONE && id != EditorInfo.IME_ACTION_NEXT)
                        return false;
                    if (next != null) next.requestFocus();
                    else if (b.positive != null) select(BUTTON_POSITIVE, b.accept);
                    return true;
                });
            }
        }
        if (fields.length == 0) setContentView(panel);
        else {
            ScrollView form = new ScrollView(getContext());
            form.addView(panel);
            setContentView(form);
            fields[0].requestFocus();
        }
    }

    private LinearLayout menu(Builder b) {
        LinearLayout list = new LinearLayout(getContext());
        list.setOrientation(LinearLayout.VERTICAL);
        boolean files = "MVoxel 文件".equals(b.title);
        // Object names and project filenames belong to the user, even if they match a menu label.
        boolean userNames = "选择部件".equals(b.title) || "本机工程".equals(b.title);
        for (int i = 0; i < b.items.length; i++) {
            int index = i;
            String name = b.items[i];
            String icon = switch (b.title) {
                case "选择部件" -> "部件";
                case "出图比例" -> "画幅";
                case "本机工程" -> "体素模型";
                default -> name;
            };
            if (files) {
                if (name.startsWith("导入")) icon = "打开";
                if (name.startsWith("导出原生")) icon = "导出";
                if (name.startsWith("新建")) icon = "新建";
                if (i == 2 || i == 6 || i == 9) divider(list);
            }
            boolean selected = i == b.selection;
            TextView row = label(userNames ? name : L.t(name));
            row.setSelected(selected);
            row.setTextColor(selected ? theme.accent : theme.text);
            row.setCompoundDrawables(EditorIcons.icon(getContext(), icon, 18, selected ? theme.accent : theme.icon),
                    null, selected ? EditorIcons.icon(getContext(), "选中", 18, theme.accent) : null, null);
            row.setBackground(control(selected ? theme.selected : theme.panel, 0));
            row.setFocusable(true);
            row.setOnClickListener(v -> select(index, b.choose));
            list.addView(row, -1, -2);
            if (selected) row.post(() -> row.requestRectangleOnScreen(
                    new android.graphics.Rect(0, 0, row.getWidth(), row.getHeight()), true));
        }
        return list;
    }

    private void action(LinearLayout footer, String title, int which, OnClickListener click) {
        TextView button = label(L.t(title));
        boolean primary = which == BUTTON_POSITIVE;
        button.setGravity(Gravity.CENTER);
        button.setBackground(control(primary ? theme.selected : theme.header, primary ? theme.accent : theme.border));
        button.setFocusable(true);
        button.setOnClickListener(v -> select(which, click));
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, -2, 1);
        lp.setMargins(dp(3), 0, dp(3), 0);
        footer.addView(button, lp);
    }

    private void select(int which, OnClickListener callback) {
        if (!isShowing()) return;
        if (which == BUTTON_POSITIVE) {
            for (EditText input : fields) {
                String text = input.getText().toString().trim();
                String error = null;
                if (fields.length == 3) {
                    try {
                        int n = Integer.parseInt(text);
                        if (n < -ModelIO.MAX_COORD || n > ModelIO.MAX_COORD)
                            error = String.format(Locale.ROOT, L.t("枢轴坐标须在 ±%d 格以内"), ModelIO.MAX_COORD);
                    } catch (NumberFormatException bad) { error = L.t("请输入整数坐标"); }
                } else if (text.isEmpty()) error = L.t("请输入名称");
                if (error != null) {
                    input.requestFocus();
                    input.setError(error);
                    return;
                }
            }
        }
        dismiss();
        if (callback != null) callback.onClick(this, which);
    }

    private int dp(int value) {
        return Math.round(value * getContext().getResources().getDisplayMetrics().density);
    }

    private void divider(LinearLayout parent) {
        View rule = new View(getContext());
        rule.setBackgroundColor(theme.border);
        parent.addView(rule, -1, Math.max(1, dp(1)));
    }

    private TextView label(String title) {
        TextView text = new TextView(getContext());
        text.setText(title);
        text.setTextColor(theme.text);
        text.setTextSize(14);
        text.setGravity(Gravity.START | Gravity.CENTER_VERTICAL);
        text.setPadding(dp(9), dp(5), dp(9), dp(5));
        text.setCompoundDrawablePadding(dp(8));
        text.setMinHeight(dp(44));
        return text;
    }

    private GradientDrawable box(int fill, int border, int radius) {
        GradientDrawable shape = new GradientDrawable();
        shape.setColor(fill);
        shape.setCornerRadius(dp(radius));
        if (border != Color.TRANSPARENT) shape.setStroke(Math.max(1, dp(1)), border);
        return shape;
    }

    private StateListDrawable control(int fill, int border) {
        StateListDrawable states = new StateListDrawable();
        for (int state : new int[]{android.R.attr.state_pressed, android.R.attr.state_focused,
                                   android.R.attr.state_hovered})
            states.addState(new int[]{state}, box(theme.selected, theme.accent, 3));
        states.addState(new int[0], box(fill, border, 3));
        return states;
    }

    private void fit() {
        if (host.getWidth() <= 0) return;
        int safe = host.getWidth();
        WindowInsets bars = host.getRootWindowInsets();
        if (bars != null) safe -= bars.getSystemWindowInsetLeft() + bars.getSystemWindowInsetRight();
        int width = Math.min(dp(376), Math.max(1, safe - dp(24)));
        if (axes != null) {
            float cell = fields[0].getPaint().measureText("X-" + ModelIO.MAX_COORD) + dp(26);
            boolean stack = width - dp(20) < 3 * cell;
            axes.setOrientation(stack ? LinearLayout.VERTICAL : LinearLayout.HORIZONTAL);
            for (int i = 0; i < fields.length; i++) {
                axes.getChildAt(i).setLayoutParams(new LinearLayout.LayoutParams(stack ? -1 : 0, -2, stack ? 0 : 1));
            }
        }
        getWindow().setLayout(width, -2);
    }

    @Override protected void onStart() {
        super.onStart();
        active = new WeakReference<>(this);
        host.addOnLayoutChangeListener(resize);
        fit();
    }

    @Override protected void onStop() {
        host.removeOnLayoutChangeListener(resize);
        if (active.get() == this) active.clear();
        super.onStop();
    }
}
