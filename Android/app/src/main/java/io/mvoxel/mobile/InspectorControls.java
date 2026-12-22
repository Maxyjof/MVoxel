package io.mvoxel.mobile;

import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.*;
import android.graphics.drawable.*;
import android.text.InputType;
import android.text.TextUtils;
import android.view.*;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.InputMethodManager;
import android.widget.*;
import java.util.Locale;
import java.util.Set;
import java.util.function.IntConsumer;

/** The mobile counterpart of ImGuiEditorWindow.InspectorFields. */
final class InspectorControls {
    private final Context context;
    private final EditorTheme theme;
    private final LinearLayout parent;
    private final Set<String> folded;
    private final Runnable stop;
    private final int available;
    private final float font;
    private LinearLayout group;

    InspectorControls(LinearLayout parent, EditorTheme theme, int widthDp, Set<String> folded, Runnable stop) {
        this.parent=parent;
        this.theme=theme;
        this.folded=folded;
        this.stop=stop;
        context=parent.getContext();
        font=android.util.TypedValue.applyDimension(android.util.TypedValue.COMPLEX_UNIT_SP,
            14,context.getResources().getDisplayMetrics());
        available=dp(widthDp-32);
    }

    private int dp(int n){return Math.round(n*context.getResources().getDisplayMetrics().density);}

    static GradientDrawable frame(Context context, int color, int border){
        GradientDrawable box=new GradientDrawable();
        box.setColor(color);
        box.setStroke(1,border);
        box.setCornerRadius(3*context.getResources().getDisplayMetrics().density);
        return box;
    }
    static void style(EditText box,EditorTheme theme){
        Context c=box.getContext();
        int gap=Math.round(6*c.getResources().getDisplayMetrics().density);
        StateListDrawable states=new StateListDrawable();
        states.addState(new int[]{android.R.attr.state_focused},frame(c,theme.input,theme.accent));
        states.addState(new int[0],frame(c,theme.input,theme.border));
        box.setBackground(states);
        box.setTextSize(14);
        box.setTextColor(theme.text);
        box.setHintTextColor(theme.muted);
        box.setHighlightColor(theme.selected);
        box.setPadding(gap,gap/2,gap,gap/2);
        box.setSingleLine();
        box.setImeOptions(EditorInfo.IME_ACTION_DONE|EditorInfo.IME_FLAG_NO_EXTRACT_UI);
        box.setMinHeight(gap*6);
        if(android.os.Build.VERSION.SDK_INT>=29){
            GradientDrawable cursor=new GradientDrawable();
            cursor.setColor(theme.accent);
            cursor.setSize(Math.max(1,gap/3),box.getLineHeight());
            box.setTextCursorDrawable(cursor);
        }
    }
    private LinearLayout layout(boolean stack){
        LinearLayout l=new LinearLayout(context);
        l.setOrientation(stack?LinearLayout.VERTICAL:LinearLayout.HORIZONTAL);
        l.setGravity(Gravity.CENTER_VERTICAL|Gravity.START);
        l.setBaselineAligned(false);
        return l;
    }
    private TextView caption(String title){
        TextView t=new TextView(context);
        t.setTextSize(14);t.setTextColor(theme.muted);
        t.setText(L.t(title));t.setGravity(Gravity.CENTER_VERTICAL|Gravity.START);
        return t;
    }
    private void surface(TextView b,int color){
        b.setBackground(new RippleDrawable(ColorStateList.valueOf((theme.accent&0xffffff)|0x32000000),
            frame(context,color,theme.border),null));
        b.setTextColor(theme.text);
        b.setTextSize(14);
        b.setMinHeight(dp(34));
        b.setEllipsize(TextUtils.TruncateAt.END);
    }
    void section(String title){
        LinearLayout card=layout(true);
        card.setBackground(frame(context,theme.light()?theme.input:theme.panel,theme.border));
        LinearLayout.LayoutParams params=new LinearLayout.LayoutParams(-1,-2);
        params.topMargin=dp(7);
        parent.addView(card,params);
        TextView head=caption(title);
        head.setPadding(dp(8),0,dp(8),0);
        head.setFocusable(true);
        head.setCompoundDrawablePadding(dp(8));
        card.addView(head,-1,-2);
        LinearLayout contents=group=layout(true);
        contents.setPadding(dp(8),dp(2),dp(8),dp(2));
        card.addView(contents,-1,-2);
        Runnable update=()->{
            boolean closed=folded.contains(title);
            contents.setVisibility(closed?View.GONE:View.VISIBLE);
            surface(head,closed?theme.selected:theme.header);
            head.setCompoundDrawables(new Arrow(closed,false),null,null,null);
            head.setSelected(!closed);
        };
        head.setOnClickListener(v->{
            if(!folded.remove(title))folded.add(title);
            update.run();
        });
        update.run();
    }
    private final class Arrow extends Drawable {
        private final Paint paint=new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Path triangle=new Path();
        private final boolean combo;
        Arrow(boolean right,boolean combo){
            this.combo=combo;
            int w=dp(combo?26:11);
            setBounds(0,0,w,dp(combo?26:11));
            float x=w*.5f, y=getBounds().height()*.5f, r=dp(5);
            if(right){
                triangle.moveTo(x-r*.6f,y-r);triangle.lineTo(x+r*.8f,y);triangle.lineTo(x-r*.6f,y+r);
            }else{
                triangle.moveTo(x-r,y-r*.6f);triangle.lineTo(x+r,y-r*.6f);triangle.lineTo(x,y+r*.8f);
            }
            triangle.close();
        }
        @Override public void draw(Canvas c){
            if(combo){
                paint.setColor(theme.header);c.drawRoundRect(0,0,getBounds().width(),getBounds().height(),dp(2),dp(2),paint);
            }
            paint.setColor(theme.text);c.drawPath(triangle,paint);
        }
        @Override public void setAlpha(int alpha){paint.setAlpha(alpha);}
        @Override public void setColorFilter(ColorFilter filter){paint.setColorFilter(filter);}
        @Override public int getOpacity(){return PixelFormat.TRANSLUCENT;}
    }
    private void row(TextView label,View value,int minWidth,boolean compact){
        int column=compact?dp(40):Math.round(Math.max(6.5f*font, Math.min(12*font,available*.4f)));
        int captionWidth=(int)Math.ceil(label.getPaint().measureText(label.getText().toString()))
            +label.getCompoundPaddingLeft()+label.getCompoundPaddingRight()+dp(5);
        column=Math.max(column,captionWidth);
        boolean stack=available-column<minWidth;
        LinearLayout row=layout(stack);
        label.setMinHeight(dp(stack?28:40));
        row.addView(label,stack?-1:column,-2);
        row.addView(value,new LinearLayout.LayoutParams(stack?-1:0,-2,stack?0:1));
        row.setMinimumHeight(dp(40));
        group.addView(row,-1,-2);
    }
    void combo(String label,TextView b,boolean first){
        surface(b,theme.input);b.setGravity(Gravity.START|Gravity.CENTER_VERTICAL);
        b.setPadding(dp(7),0,dp(4),0);
        b.setCompoundDrawables(null,null,new Arrow(false,true),null);
        if(first){
            group=layout(true);
            group.setBackground(frame(context,theme.header,theme.border));
            group.setPadding(dp(8),0,dp(8),0);
            parent.addView(group,-1,-2);
        }
        TextView name=caption(label);
        if(first){
            name.setCompoundDrawables(EditorIcons.icon(context,"部件",17,theme.icon),null,null,null);
            name.setCompoundDrawablePadding(dp(6));
        }
        row(name,b,Math.round(font*8),false);
    }
    void actions(TextView...buttons){
        int share=(available-dp(6)*(buttons.length-1))/buttons.length;
        boolean stack=false;
        for(TextView b:buttons){
            surface(b,theme.header);
            b.setSingleLine(false);
            b.setEllipsize(null);
            if(buttons.length>1 && b.getPaint().measureText(b.getText().toString())
                +b.getCompoundPaddingLeft()+b.getCompoundPaddingRight()>share)stack=true;
        }
        LinearLayout row=layout(stack);
        row.setMinimumHeight(dp(40));
        for(int i=0;i<buttons.length;i++){
            TextView b=buttons[i];
            LinearLayout.LayoutParams params=new LinearLayout.LayoutParams(stack?-1:0,-2,stack?0:1);
            if(i>0){
                if(stack)params.topMargin=dp(4);else params.leftMargin=dp(6);
            }
            row.addView(b,params);
        }
        group.addView(row,-1,-2);
    }
    void add(View v){group.addView(v,-1,-2);}
    void toggle(String title,boolean checked,Runnable change){
        TextView label=caption(title);
        CheckBox check=new CheckBox(context);
        check.setContentDescription(L.t(title));check.setChecked(checked);
        check.setButtonDrawable((Drawable)null);
        check.setBackground(null);check.setMinHeight(dp(40));
        GradientDrawable box=frame(context,theme.input,theme.border);
        box.setBounds(0,0,dp(23),dp(23));
        Drawable mark=EditorIcons.icon(context,"确认",20,theme.accent);
        LayerDrawable glyph=new LayerDrawable(new Drawable[]{box,mark});
        glyph.setLayerInset(1,dp(1),dp(1),dp(1),dp(1));
        glyph.setBounds(box.getBounds());
        check.setCompoundDrawables(checked?glyph:box,null,null,null);
        check.setOnClickListener(v->change.run());
        label.setOnClickListener(v->check.performClick());
        row(label,check,dp(48),false);
    }

    /** Capture the original value while typing. Never commit a stale edit after selection changes. */
    final class NumberBox extends EditText {
        private final int min,max;
        private final IntConsumer change;
        private int value,owner;
        private SeekBar track;
        private TextView label;
        private boolean discard;
        NumberBox(String name,int min,int max,IntConsumer change){
            super(InspectorControls.this.context);
            this.min=min;this.max=max;this.change=change;
            style(this,theme);
            setContentDescription(name);
            setInputType(InputType.TYPE_CLASS_NUMBER|(min<0?InputType.TYPE_NUMBER_FLAG_SIGNED:0));
            setSelectAllOnFocus(true);
            setImeOptions(EditorInfo.IME_ACTION_DONE|EditorInfo.IME_FLAG_NO_EXTRACT_UI);
            setOnEditorActionListener((v,id,event)->{
                if(event!=null){
                    if(event.getKeyCode()!=KeyEvent.KEYCODE_ENTER && event.getKeyCode()!=KeyEvent.KEYCODE_NUMPAD_ENTER)
                        return false;
                    if(event.getAction()!=KeyEvent.ACTION_UP||event.isCanceled())return true;
                }else if(id!=EditorInfo.IME_ACTION_DONE)return false;
                try{Integer.parseInt(getText().toString());}
                catch(NumberFormatException invalid){setError(L.t("请输入整数"));selectAll();return true;}
                finish();return true;
            });
            setOnFocusChangeListener((v,focused)->{
                if(focused){stop.run();return;}
                if(discard)return;
                setError(null);
                int target=value;
                try{target=Integer.parseInt(getText().toString());}
                catch(NumberFormatException invalid){Toast.makeText(getContext(),L.t("请输入整数"),Toast.LENGTH_SHORT).show();}
                apply(target);
                display();
            });
        }
        void finish(){
            clearFocus();
            if(isAttachedToWindow())
                getContext().getSystemService(InputMethodManager.class).hideSoftInputFromWindow(getWindowToken(),0);
        }
        private void apply(int target){
            int next=Math.max(min,Math.min(max,target));
            if(isEnabled()&&next!=value)change.accept(next);
        }
        private void display(){
            String text=Integer.toString(value);
            if(!text.contentEquals(getText()))setText(text);
        }
        void sync(int n,int part,boolean enabled){
            boolean stale=part!=owner || n!=value || !enabled;
            value=n;owner=part;
            if(stale && hasFocus()){
                discard=true;
                try{setError(null);finish();}
                finally{discard=false;}
            }
            if(!hasFocus())display();
            setEnabled(enabled);setAlpha(enabled?1f:.48f);
            if(track!=null){track.setEnabled(enabled);track.setProgress(n);track.setAlpha(getAlpha());}
            if(label!=null)label.setEnabled(enabled);
        }
        private void bindDrag(TextView name){
            label=name;
            name.setOnTouchListener(new View.OnTouchListener(){
                private float origin;
                private int start;
                private boolean drag;
                @Override public boolean onTouch(View v,MotionEvent e){
                    if(!isEnabled())return false;
                    switch(e.getActionMasked()){
                        case MotionEvent.ACTION_DOWN:
                            start=value;origin=e.getX();drag=false;return true;
                        case MotionEvent.ACTION_MOVE:
                            float delta=e.getX()-origin;
                            if(!drag && Math.abs(delta)>ViewConfiguration.get(context).getScaledTouchSlop()){
                                v.getParent().requestDisallowInterceptTouchEvent(true);
                                drag=true;name.setTextColor(theme.accent);
                            }
                            if(drag)apply(start+(int)(delta*(max-min)/dp(240)));
                            return true;
                        case MotionEvent.ACTION_CANCEL:
                        case MotionEvent.ACTION_UP:
                            name.setTextColor(theme.muted);return true;
                    }
                    return false;
                }
            });
        }
    }
    NumberBox number(String name,int min,int max,IntConsumer change){
        NumberBox box=new NumberBox(L.t(name),min,max,change);
        TextView caption=caption(name);
        box.bindDrag(caption);
        LinearLayout controls=layout(false);
        SeekBar track=new SeekBar(context){
            final Paint p=new Paint(Paint.ANTI_ALIAS_FLAG);
            @Override protected synchronized void onDraw(Canvas c){
                float radius=font*.42f, start=getPaddingLeft(), end=getWidth()-getPaddingRight();
                float y=(int)(getHeight()*.5f)+.5f;
                p.setColor(theme.muted);p.setAlpha(184);p.setStrokeWidth(Math.max(1,font*.13f));
                c.drawLine(start,y,end,y,p);
                p.setColor(isPressed()||isHovered()||isFocused()?theme.accent:theme.muted);
                float ratio=(getProgress()-getMin())/(float)(getMax()-getMin());
                c.drawCircle(start+ratio*(end-start),y,radius,p);
            }
        };
        box.track=track;
        track.setContentDescription(String.format(Locale.ROOT,L.t("%s滑条"),L.t(name)));
        track.setMin(min);track.setMax(max);track.setKeyProgressIncrement(1);
        track.setBackground(null);track.setThumb(null);
        int inset=Math.round(font*.42f)+dp(2);
        track.setPadding(inset,0,inset,0);
        track.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener(){
            public void onProgressChanged(SeekBar v,int n,boolean user){if(user)box.apply(n);}
            public void onStartTrackingTouch(SeekBar v){stop.run();}
            public void onStopTrackingTouch(SeekBar v){}
        });
        controls.addView(track,new LinearLayout.LayoutParams(0,dp(40),1));
        LinearLayout.LayoutParams params=new LinearLayout.LayoutParams(Math.round(font*4.8f),-2);
        params.leftMargin=dp(7);
        controls.addView(box,params);
        row(caption,controls,Math.round(font*10),false);
        return box;
    }
    NumberBox[] pivot(java.util.function.BiConsumer<Integer,Integer> change){
        NumberBox[] boxes=new NumberBox[3];
        // Keep signed coordinates legible when the inspector is docked or font scaling is high.
        int cell=(int)Math.ceil(caption("").getPaint().measureText("-"+ModelIO.MAX_COORD))+dp(16);
        int axisWidth=Math.round(font*1.5f);
        boolean stack=available<3*(cell+axisWidth);
        LinearLayout controls=layout(stack);
        for(int i=0;i<3;i++){
            int index=i;
            String axis="XYZ".substring(i,i+1);
            TextView letter=caption(axis);letter.setGravity(Gravity.CENTER);
            LinearLayout line=stack?layout(false):controls;
            if(stack){
                line.setMinimumHeight(dp(40));
                controls.addView(line,-1,-2);
            }
            line.addView(letter,axisWidth,-2);
            boxes[i]=new NumberBox(L.t("枢轴")+" "+axis,-ModelIO.MAX_COORD,ModelIO.MAX_COORD,n->change.accept(index,n));
            line.addView(boxes[i],new LinearLayout.LayoutParams(0,-2,1));
        }
        row(caption("枢轴"),controls,stack?cell+axisWidth:3*(cell+axisWidth),true);
        return boxes;
    }
}
