package io.mvoxel.mobile;

import android.app.*;
import android.content.*;
import android.content.res.Configuration;
import android.graphics.*;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.os.*;
import android.util.AtomicFile;
import android.view.*;
import android.widget.*;
import org.json.*;
import java.io.*;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.concurrent.*;
import java.util.HashSet;

/** One activity and one editing session for every Android window size. */
public final class MainActivity extends Activity {
    private EditorTheme theme;
    private boolean themeOpen;
    private int BG,BAR,HEADER,BORDER,INPUT,TEXT,MUTED,ACTIVE,BLUE;
    private static final int OPEN=1, PROJECT=2, MODEL=3, PNG=4, VIDEO=5;
    private static final String[] MODES={"场景","建模","动画","出图"};
    private static final String[] FORMATS={"方形 1∶1","横版 16∶9","竖版 9∶16"};
    private static final ExecutorService IO=Executors.newSingleThreadExecutor();
    private static final ExecutorService VIDEO_IO=Executors.newSingleThreadExecutor();
    private volatile String videoStatus="idle";
    private final Studio s=new Studio();
    private final Handler ui=new Handler(Looper.getMainLooper());
    private VoxelView view;
    private LinearLayout root, inspector;
    private TextView info,play,undo,redo,frame,swatch;
    private TimelineView timeline;
    private InspectorControls.NumberBox pose, currentFrame, brush;
    private InspectorControls.NumberBox[] pivots;
    private final HashSet<String> folded=new HashSet<>();
    private LinearLayout tree;
    private EditText filter;
    private TextView partLabel;
    private int shownPart;
    private int mode, format, width,height;
    private boolean topTabs,wide,shortWindow,panel,playing,ready,reading,opening;
    private long started;
    private AtomicFile draft;
    private final Runnable autosave=this::saveDraft;
    private final Runnable tick=new Runnable(){
        @Override public void run(){
            if(!playing)return;
            s.seek((int)(((SystemClock.uptimeMillis()-started)*30/1000)%61));
            refresh();
            ui.postDelayed(this,30);
        }
    };

    @Override protected void onCreate(Bundle state){
        super.onCreate(state);
        getWindow().setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_PAN);
        applyLanguage();
        useTheme(EditorTheme.find(getSharedPreferences("editor",MODE_PRIVATE).getString("theme","")));
        root=line(false,BG);
        root.setOnApplyWindowInsetsListener((v,i)->{
            v.setPadding(i.getSystemWindowInsetLeft(),i.getSystemWindowInsetTop(),
                    i.getSystemWindowInsetRight(),i.getSystemWindowInsetBottom());
            v.post(this::resize); return i;
        });
        root.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob)->resize());
        draft=new AtomicFile(new File(getFilesDir(),"draft.mvmobile"));
        view=new VoxelView(this,s,this::edited);
        if(draft.getBaseFile().exists()||new File(draft.getBaseFile()+".bak").exists()){
            try(InputStream in=draft.openRead()){restore(read(in));}
            catch(Exception problem){
                reading=true;
                toast("草稿读取失败，已保留原件。请另存工程。");
            }
        }
        setContentView(root);
        MobileMcp.attach(this,s,view,this::edited);
        ready=true;
    }
    private void useTheme(EditorTheme next){
        theme=next;
        BG=next.window; BAR=next.panel; HEADER=next.header; BORDER=next.border;
        INPUT=next.input; TEXT=next.text; MUTED=next.muted; ACTIVE=next.selected; BLUE=next.accent;
        getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_LAYOUT_STABLE |
                View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION |
                (next.light()?View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR|View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR:0));
        if(Build.VERSION.SDK_INT<35){
            getWindow().setStatusBarColor(BG);getWindow().setNavigationBarColor(BG);
        }
        if(root!=null)root.setBackgroundColor(BG);
    }
    private void chooseTheme(EditorTheme next){
        getSharedPreferences("editor",MODE_PRIVATE).edit().putString("theme",next.title).apply();
        useTheme(next);themeOpen=false;rebuild();
    }
    private void applyLanguage(){
        String choice=getSharedPreferences("editor",MODE_PRIVATE).getString("language","system");
        L.english="en".equals(choice)||("system".equals(choice)&&
                !"zh".equals(getResources().getConfiguration().getLocales().get(0).getLanguage()));
    }
    private void languages(){
        String[] tags={"system","zh","en"};
        String chosen=getSharedPreferences("editor",MODE_PRIVATE).getString("language","system");
        dialog().setTitle("语言").setSelection(java.util.Arrays.asList(tags).indexOf(chosen))
            .setItems(new String[]{"跟随系统","简体中文","English"},(d,i)->{
                getSharedPreferences("editor",MODE_PRIVATE).edit().putString("language",tags[i]).apply();
                applyLanguage();themeOpen=false;rebuild();
            }).show();
    }
    private void themes(){
        LinearLayout options=line(true,BAR);
        options.addView(button("语言",false,this::languages));
        for(EditorTheme item:EditorTheme.values()){
            TextView b=button(item.title,item==theme,()->chooseTheme(item));
            b.setTextSize(width<490?13:14);
            int inset=dp(width<490?5:9);
            b.setPadding(inset,0,inset,0);
            GradientDrawable sample=tile(item.window);
            sample.setStroke(dp(2),item.accent);sample.setBounds(0,0,dp(17),dp(17));
            b.setCompoundDrawables(sample,null,null,null);b.setCompoundDrawablePadding(dp(5));
            options.addView(b);
        }
        HorizontalScrollView menu=new HorizontalScrollView(this);menu.addView(options);
        menu.setBackgroundColor(BAR);root.addView(menu,-1,dp(48));separator(root,false);
    }
    private EditorDialog.Builder dialog(){return new EditorDialog.Builder(this,theme);}
    private EditText input(){
        EditText e=new EditText(this);
        InspectorControls.style(e,theme);
        return e;
    }
    private int dp(int n){return Math.round(n*getResources().getDisplayMetrics().density);}
    private void resize(){
        if(!ready)return;
        float d=getResources().getDisplayMetrics().density;
        int w=(int)((root.getWidth()-root.getPaddingLeft()-root.getPaddingRight())/d);
        int h=(int)((root.getHeight()-root.getPaddingTop()-root.getPaddingBottom())/d);
        if(w<1||h<1||(width==w&&height==h))return;
        width=w;height=h;
        boolean prior=wide;
        wide=w>=760&&h>=480;
        shortWindow=h<480;topTabs=wide||shortWindow&&w>=740;
        if(prior!=wide)panel=wide;
        rebuild();
    }
    @Override public void onConfigurationChanged(Configuration c){
        super.onConfigurationChanged(c); applyLanguage();width=0;root.post(this::resize);
    }
    private LinearLayout line(boolean horizontal,int color){
        LinearLayout l=new LinearLayout(this);
        l.setOrientation(horizontal?LinearLayout.HORIZONTAL:LinearLayout.VERTICAL);
        l.setGravity(horizontal?Gravity.CENTER_VERTICAL:Gravity.CENTER_HORIZONTAL);
        l.setBackgroundColor(color); return l;
    }
    private void grow(LinearLayout l,View v){
        boolean h=l.getOrientation()==LinearLayout.HORIZONTAL;
        l.addView(v,new LinearLayout.LayoutParams(h?0:-1,h?-1:0,1));
    }
    private TextView label(String str,int sp,int color){
        TextView t=new TextView(this); t.setText(L.t(str));t.setTextSize(sp);t.setTextColor(color);
        t.setGravity(Gravity.CENTER);t.setPadding(dp(7),0,dp(7),0);t.setMinHeight(dp(40));return t;
    }
    private GradientDrawable tile(int color){
        GradientDrawable bg=new GradientDrawable();
        bg.setColor(color);bg.setCornerRadius(dp(4));return bg;
    }
    private GradientDrawable field(int color){
        GradientDrawable b=tile(color);b.setStroke(Math.max(1,dp(1)),BORDER);return b;
    }
    private void icon(TextView target,String name,int size,int tint,boolean above){
        android.graphics.drawable.Drawable glyph=EditorIcons.icon(this,name,size,tint);
        target.setCompoundDrawables(above?null:glyph,above?glyph:null,null,null);
        target.setCompoundDrawablePadding(dp(above?1:5));
    }
    private TextView button(String str,boolean active,Runnable action){
        TextView b=label(str,14,active?BLUE:TEXT);
        b.setSingleLine();b.setMinWidth(dp(48));b.setMinHeight(dp(48));
        b.setFocusable(true);b.setSelected(active);
        b.setBackground(new android.graphics.drawable.RippleDrawable(
            android.content.res.ColorStateList.valueOf((BLUE&0xffffff)|0x40000000),tile(active?ACTIVE:Color.TRANSPARENT),tile(Color.WHITE)));
        b.setOnClickListener(v->{view.cancelGesture();action.run();});
        return b;
    }
    private TextView symbol(String name,boolean active,Runnable action){
        TextView b=button("",active,action);
        b.setContentDescription(L.t(name));b.setTooltipText(L.t(name));
        b.setPadding(0,0,0,0);
        android.graphics.drawable.Drawable glyph=EditorIcons.icon(this,name,22,active?BLUE:TEXT);
        if(glyph==null){b.setText(L.t(name));return b;}
        // Center a single glyph independently of text layout and display density.
        android.graphics.drawable.LayerDrawable stack=new android.graphics.drawable.LayerDrawable(
            new android.graphics.drawable.Drawable[]{b.getBackground(),glyph});
        stack.setLayerGravity(1,Gravity.CENTER);stack.setLayerSize(1,dp(22),dp(22));b.setBackground(stack);
        return b;
    }
    private TextView tab(String title,boolean selected,Runnable action){
        TextView b=button(title,selected,action);
        b.setTextSize(L.english&&topTabs&&width<880?12:wide?14:12);
        if(!L.english||!topTabs||width>=880)icon(b,title,topTabs?18:20,selected?BLUE:MUTED,!topTabs);
        b.setPadding(dp(4),dp(4),dp(4),dp(4));
        if(selected){
            b.setTypeface(Typeface.DEFAULT_BOLD);
            android.graphics.drawable.LayerDrawable bg=new android.graphics.drawable.LayerDrawable(
                    new android.graphics.drawable.Drawable[]{b.getBackground(),new android.graphics.drawable.ColorDrawable(BLUE)});
            bg.setLayerHeight(1,dp(3));bg.setLayerGravity(1,Gravity.TOP|Gravity.FILL_HORIZONTAL);b.setBackground(bg);
        }
        return b;
    }
    private TextView command(String title,Runnable action){
        TextView b=button(title,false,action);b.setBackground(field(INPUT));
        icon(b,title,17,BLUE,false);return b;
    }
    private TextView heading(String title){
        TextView l=label(title,13,TEXT);l.setTypeface(Typeface.DEFAULT_BOLD);
        l.setGravity(Gravity.START|Gravity.CENTER_VERTICAL);l.setMinHeight(dp(34));
        l.setBackgroundColor(HEADER);return l;
    }
    private void separator(LinearLayout parent,boolean vertical){
        View line=new View(this);line.setBackgroundColor(BORDER);parent.addView(line,vertical?dp(1):-1,vertical?-1:dp(1));
    }
    private void switchMode(int m){
        themeOpen=false;
        stop();mode=m;s.tool=m==1?1:m==3?5:0;panel=wide;rebuild();schedule();
    }
    private void addTabs(LinearLayout row){
        for(int i=0;i<4;i++){
            int m=i;TextView b=tab(MODES[m],m==mode,()->switchMode(m));
            if(topTabs)row.addView(b,dp(width>=880?92:72),-1);else grow(row,b);
        }
        TextView b=button("属性",false,()->{panel=!panel;rebuild();});
        b.setTextSize(L.english&&topTabs&&width<880?12:wide?14:12);b.setTextColor(panel?BLUE:TEXT);
        b.setPadding(dp(4),dp(4),dp(4),dp(4));if(!L.english||!topTabs||width>=880)icon(b,"属性",topTabs?18:20,panel?BLUE:MUTED,!topTabs);
        if(topTabs)row.addView(b,dp(width>=880?90:72),-1);else grow(row,b);
    }
    private void rebuild(){
        view.cancelGesture();
        if(view.getParent() instanceof ViewGroup p)p.removeView(view);
        root.removeAllViews();timeline=null;pose=currentFrame=brush=null;
        frame=play=partLabel=swatch=null;pivots=null;
        inspector=tree=null;filter=null;shownPart=-2;
        LinearLayout top=line(true,HEADER);
        TextView brand=button("MVoxel",false,this::files);
        brand.setTypeface(Typeface.DEFAULT_BOLD);brand.setTextColor(BLUE);brand.setTextSize(16);
        icon(brand,"MVoxel",24,BLUE,false);brand.setContentDescription(L.t("MVoxel 文件"));top.addView(brand);
        if(width>=(L.english?375:360))top.addView(button("文件",false,this::files));
        if(width<310)brand.setText("");
        if(topTabs)addTabs(top);
        grow(top,new View(this));
        undo=symbol("撤销",false,()->{stop();s.undo();edited();});
        redo=symbol("重做",false,()->{stop();s.redo();edited();});
        top.addView(undo);top.addView(redo);
        TextView settings=symbol("设置",themeOpen,()->{themeOpen=!themeOpen;rebuild();});
        settings.setContentDescription(L.t("主题"));settings.setTooltipText(L.t("主题"));top.addView(settings);
        top.addView(symbol("保存",false,()->{stop();create(PROJECT);}));
        root.addView(top,-1,dp(48));separator(root,false);
        if(themeOpen)themes();
        LinearLayout body=line(true,BG);grow(root,body);
        boolean side=wide||shortWindow&&width>=620;
        // Preserve a usable viewport when the inspector and animation controls share a short phone.
        boolean compactTime=shortWindow||(!side&&panel&&height<650);
        boolean full=wide&&width>=1024;
        if(full){
            LinearLayout dock=line(false,BG);body.addView(dock,dp(Math.min(228,width/5)),-1);
            LinearLayout title=line(true,HEADER);
            TextView treeTitle=heading("层级");icon(treeTitle,"层级",17,BLUE,false);grow(title,treeTitle);
            title.addView(symbol("添加子件",false,this::addPart));
            dock.addView(title,-1,dp(48));separator(dock,false);
            filter=input();filter.setHint(L.t("搜索对象"));
            filter.setMinHeight(dp(36));
            filter.setPadding(dp(9),0,dp(6),0);
            icon(filter,"搜索",16,MUTED,false);
            LinearLayout.LayoutParams search=new LinearLayout.LayoutParams(-1,-2);
            search.setMargins(dp(6),dp(6),dp(6),dp(6));dock.addView(filter,search);
            filter.addTextChangedListener(new android.text.TextWatcher(){
                public void beforeTextChanged(CharSequence t,int start,int count,int after){}
                public void onTextChanged(CharSequence t,int start,int before,int count){refreshTree();}
                public void afterTextChanged(android.text.Editable t){}
            });
            ScrollView sc=new ScrollView(this);tree=line(false,BG);sc.addView(tree);grow(dock,sc);
            separator(body,true);
        }
        LinearLayout center=line(false,BAR);grow(body,center);
        if(!shortWindow){
            LinearLayout bar=line(true,BAR);
            TextView title=label(mode==3?"渲染":"场景",14,TEXT);title.setTypeface(Typeface.DEFAULT_BOLD);
            icon(title,mode==3?"相机":"场景",18,BLUE,false);bar.addView(title);
            info=label("",12,MUTED);info.setSingleLine();info.setEllipsize(android.text.TextUtils.TruncateAt.END);
            info.setGravity(Gravity.CENTER_VERTICAL|Gravity.START);grow(bar,info);
            if(width>=590&&!full)bar.addView(button("层级",false,this::parts));
            if(mode==2||mode==0)bar.addView(symbol("骨骼",s.showBones,()->{s.showBones=!s.showBones;rebuild();schedule();}));
            bar.addView(symbol("复位",false,()->{view.fit();schedule();}));
            center.addView(bar,-1,dp(48));separator(center,false);
        }else info=label("",12,MUTED);
        FrameLayout stage=new FrameLayout(this);grow(center,stage);
        stage.addView(view,-1,-1);
        LinearLayout tools=line(false,BAR);tools.setBackground(field(BAR));
        if(mode==0){
            tool(tools,"选择",0);tool(tools,"环绕",5);
            quick(tools,"部件",this::parts);quick(tools,"添加子件",this::addPart);
            quick(tools,"枢轴",this::changePivot);
        }else if(mode==1){
            String[] names={"选择","添加","擦除","上色","取色","环绕"};
            for(int i=1;i<names.length;i++)tool(tools,names[i],i);
            swatch=button("●",false,this::palette);swatch.setTextSize(26);swatch.setTextColor(s.color);
            swatch.setContentDescription(L.t("画笔颜色"));tools.addView(swatch);
        }else if(mode==2){
            tool(tools,"摆姿",0);tool(tools,"环绕",5);
            quick(tools,"部件",this::parts);
            if(compactTime){quick(tools,"打键",this::insertKey);quick(tools,"删键",this::deleteKey);}
        }else{
            quick(tools,"画幅",this::chooseFormat);quick(tools,"存图",()->create(PNG));quick(tools,"导出动画 MP4",()->create(VIDEO));
            tool(tools,"环绕",5);
        }
        if(shortWindow){
            quick(tools,"复位",()->{view.fit();schedule();});
            ScrollView scroll=new ScrollView(this);scroll.addView(tools);
            body.addView(scroll,0,new LinearLayout.LayoutParams(dp(50),-1));
        }else{
            ScrollView sc=new ScrollView(this);sc.addView(tools);
            FrameLayout.LayoutParams lp=new FrameLayout.LayoutParams(dp(50),-2,Gravity.START|Gravity.TOP);
            lp.setMargins(dp(8),dp(10),0,dp(8));stage.addView(sc,lp);
        }
        if(panel){
            LinearLayout pane=line(false,BG);
            LinearLayout head=line(true,HEADER);TextView h=heading("检查器");icon(h,"检查器",17,BLUE,false);
            grow(head,h);head.addView(symbol("收起",false,()->{panel=false;rebuild();}));
            pane.addView(head,-1,dp(40));separator(pane,false);
            inspector=line(false,BG);inspector.setPadding(dp(8),dp(6),dp(8),dp(10));
            ScrollView scroll=new ScrollView(this);scroll.addView(inspector,-1,-2);grow(pane,scroll);
            int paneWidth=side?Math.min(338,width*2/5):width;
            if(side){separator(body,true);body.addView(pane,dp(paneWidth),-1);}
            else {
                int desired=mode==2?343:height*2/5;
                int reserved=mode==2?(compactTime?345:435):330;
                int available=height-reserved-(themeOpen?49:0);
                root.addView(pane,-1,dp(Math.max(108,Math.min(desired,available))));
            }
            properties(new InspectorControls(inspector,theme,paneWidth,folded,this::stop));
        }
        if(mode==2){
            separator(root,false);
            LinearLayout time=line(true,HEADER);
            if(!compactTime){
                TextView caption=heading("动画");icon(caption,"动画",17,BLUE,false);time.addView(caption);
                play=button("播放",false,this::toggle);time.addView(play);
                time.addView(symbol("打键",false,this::insertKey));
                time.addView(symbol("删键",false,this::deleteKey));
                grow(time,label(width>=(L.english?430:360)&&!wide?"30 FPS":"",12,MUTED));frame=label("",13,BLUE);frame.setSingleLine();time.addView(frame);
                root.addView(time,-1,dp(48));
            }else{
                play=button("播放",false,this::toggle);time.addView(play);
            }
            timeline=new TimelineView(this,s,n->{stop();s.seek(n);edited();},p->{stop();s.select(p);edited();},theme);
            if(compactTime){grow(time,timeline);root.addView(time,-1,dp(54));}
            else root.addView(timeline,-1,dp(wide&&height>=620?146:72));
        }
        if(!topTabs){
            separator(root,false);
            LinearLayout nav=line(true,BG);addTabs(nav);root.addView(nav,-1,dp(56));
        }
        refresh();
    }
    private void insertKey(){
        stop();if(s.selected<0)toast("先选择一个部件");else{s.key();edited();}
    }
    private void deleteKey(){
        stop();if(s.keyed()){s.removeKey();edited();}else toast("当前帧没有关键帧");
    }
    private void quick(LinearLayout tools,String name,Runnable action){
        tools.addView(symbol(name,false,action),dp(48),dp(48));
    }
    private void tool(LinearLayout tools,String name,int value){
        tools.addView(symbol(name,s.tool==value,()->{stop();s.tool=value;rebuild();schedule();}),dp(48),dp(48));
    }
    private void refreshTree(){
        if(tree==null)return;
        tree.removeAllViews();
        String query=filter==null?"":filter.getText().toString().trim();
        String[] parts=s.parts();
        for(int i=0;i<parts.length;i++){
            if(!query.isEmpty()&&!parts[i].toLowerCase(java.util.Locale.ROOT).contains(query.toLowerCase(java.util.Locale.ROOT)))continue;
            int p=i;
            TextView b=button("",s.selected==i,()->{stop();s.select(p);edited();});b.setText(parts[i]);
            b.setMinHeight(dp(42));b.setGravity(Gravity.CENTER_VERTICAL|Gravity.START);
            int depth=0;for(int j=s.parent(i);j>=0&&depth<5;j=s.parent(j))depth++;
            icon(b,"部件",16,BLUE,false);
            b.setPadding(dp(10+depth*13),0,dp(6),0);b.setEllipsize(android.text.TextUtils.TruncateAt.END);
            b.setTextSize(13);tree.addView(b,-1,-2);
        }
    }
    private void properties(InspectorControls fields){
        partLabel=button("选择部件",false,this::parts);
        partLabel.setContentDescription(L.t("选择部件"));
        fields.combo("部件",partLabel,true);
        if(mode==1){
            fields.section("体素笔刷");
            brush=fields.number("笔刷半径",0,3,n->{s.radius=n;edited();});
            LinearLayout chips=line(true,Color.TRANSPARENT);
            for(int color:new int[]{0xffed502b,0xfff6b440,0xfff6f2de,0xff39dcca,0xff285686}){
                TextView chip=button("",false,()->{s.color=color;edited();});
                chip.setContentDescription(String.format("#%06X",color&0xffffff));
                chip.setBackground(new android.graphics.drawable.InsetDrawable(field(color),dp(3),dp(7),dp(3),dp(7)));
                LinearLayout.LayoutParams size=new LinearLayout.LayoutParams(0,dp(44),1);
                chips.addView(chip,size);
            }
            fields.add(chips);
            fields.actions(command("选择颜色",this::palette));
            fields.section("触控笔");
            fields.toggle("仅用笔绘制",view.penOnly,()->{view.penOnly=!view.penOnly;rebuild();schedule();});
            fields.toggle("压感半径",view.pressure,()->{view.pressure=!view.pressure;rebuild();schedule();});
        }else if(mode==3){
            fields.section("输出尺寸");
            fields.combo("画幅",button(FORMATS[format],false,this::chooseFormat),false);
            fields.actions(command("导出 PNG",()->create(PNG)));
            fields.actions(command("导出动画 MP4",()->create(VIDEO)));
            fields.add(label("0–60 帧 · 30 FPS · 已打键姿势",12,MUTED));
            fields.actions(command("导出当前姿势模型",()->create(MODEL)));
        }else{
            fields.section("变换");
            pivots=fields.pivot((axis,n)->{
                stop();
                int[] p=s.pivot();p[axis]=n;
                s.pivot(p[0],p[1],p[2]);edited();
            });
            if(mode==2){
                pose=fields.number("旋转 Z",-150,150,n->{stop();s.pose(n);refresh();});
                fields.section("动画片段");
                currentFrame=fields.number("当前帧",0,60,n->{stop();s.seek(n);edited();});
                fields.actions(button("上一帧",false,()->{stop();s.seek(s.frame-1);edited();}),
                    button("下一帧",false,()->{stop();s.seek(s.frame+1);edited();}));
            }
            fields.section("骨骼与枢轴");
            fields.toggle("显示骨骼",s.showBones,()->{s.showBones=!s.showBones;rebuild();schedule();});
            fields.actions(command("枢轴",this::changePivot),command("添加子件",this::addPart));
            if(tree==null&&mode==0){
                fields.section("层级");tree=line(false,Color.TRANSPARENT);fields.add(tree);
            }
        }
    }
    private void refresh(){
        view.poseMode(mode==2&&!playing);
        view.invalidate();
        if(info==null)return;
        if(swatch!=null)swatch.setTextColor(s.color);
        String selection=s.selected<0?L.t("未选择"):s.parts()[s.selected];
        info.setText(selection+"   ·   "+s.cells().size()+L.t(" 格"));
        if(shownPart!=s.selected){
            shownPart=s.selected;
            refreshTree();
            if(partLabel!=null)partLabel.setText(selection);
        }
        if(pivots!=null){
            int[] p=s.pivot();
            for(int i=0;i<3;i++)pivots[i].sync(p[i],s.selected,s.selected>=0);
        }
        if(brush!=null)brush.sync(s.radius,0,true);
        if(currentFrame!=null)currentFrame.sync(s.frame,0,true);
        if(pose!=null)pose.sync(s.angle,s.selected,s.selected>=0);
        if(timeline!=null){
            if(frame!=null)frame.setText(s.frame+" / 60");
            timeline.invalidate();
            String title=playing?"暂停":"播放";
            if(!L.t(title).contentEquals(play.getText())||play.getCompoundDrawables()[0]==null){
                play.setText(L.t(title));icon(play,title,18,BLUE,false);
            }
        }
        undo.setEnabled(s.canUndo());redo.setEnabled(s.canRedo());
        undo.setAlpha(s.canUndo()?1:.42f);redo.setAlpha(s.canRedo()?1:.42f);
    }
    private void edited(){
        refresh();schedule();
    }
    private void schedule(){ui.removeCallbacks(autosave);ui.postDelayed(autosave,950);}
    private void toggle(){
        if(playing){stop();return;}
        playing=true;started=SystemClock.uptimeMillis()-s.frame*1000L/30;tick.run();
    }
    private void stop(){if(playing){playing=false;ui.removeCallbacks(tick);refresh();schedule();}}
    private void parts(){
        stop();dialog().setTitle("选择部件").setSelection(s.selected).setItems(s.parts(),(d,i)->{s.select(i);edited();}).show();
    }
    private void chooseFormat(){
        dialog().setTitle("出图比例").setSelection(format).setItems(FORMATS,(d,i)->{format=i;rebuild();schedule();}).show();
    }
    private void palette(){
        GridLayout grid=new GridLayout(this);grid.setColumnCount(Math.max(3,Math.min(5,(width-80)/48)));
        String[] colors={"eff5ff","b6c7d7","6c8198","2a384e","101724","ff634b","ff953c","ffdb61","c2ed60","47da99",
            "39dcca","45bdf6","4278eb","987bfc","e896ed","983641","95552e","e3ad87","87a353","df4681"};
        ScrollView colorsPanel=new ScrollView(this);colorsPanel.addView(grid);
        EditorDialog dialog=dialog().setTitle("画笔颜色").setView(colorsPanel).create();
        for(String hex:colors){
            int color=Color.parseColor("#"+hex);
            TextView b=button(s.color==color?"✓":"",false,()->{s.color=color;dialog.dismiss();rebuild();schedule();});
            b.setContentDescription("#"+hex);b.setBackground(tile(color));b.setTextColor(Color.luminance(color)>.4f?Color.BLACK:Color.WHITE);
            grid.addView(b);
        }
        dialog.show();
    }
    private void addPart(){
        if(s.selected<0){toast("请先选择父部件");return;}
        EditText name=input();name.setContentDescription(L.t("部件名称"));name.setHint(L.t("例如 · 头盔"));name.setSingleLine();
        dialog().setTitle("添加子部件").setView(name)
            .setNegativeButton("取消",null).setPositiveButton("添加",(d,k)->{
                String n=name.getText().toString().trim();
                if(n.isEmpty()||n.length()>30){toast("名称长度应为 1–30 字符");return;}
                if(s.addChild(n)<0){toast("达到格数或部件上限");return;}
                edited();toast("已选中新部件，切换到建模继续绘制");
            }).show();
    }
    private void changePivot(){
        if(s.selected<0){toast("请先选择部件");return;}
        LinearLayout row=line(true,BAR);
        EditText[] boxes=new EditText[3];int[] p=s.pivot();
        for(int i=0;i<3;i++){
            EditText box=boxes[i]=input();box.setSingleLine();
            box.setInputType(android.text.InputType.TYPE_CLASS_NUMBER | android.text.InputType.TYPE_NUMBER_FLAG_SIGNED);
            box.setContentDescription("XYZ".substring(i,i+1));box.setText(String.valueOf(p[i]));
            row.addView(box,new LinearLayout.LayoutParams(0,-2,1));
        }
        dialog().setTitle("静止枢轴 · X / Y / Z").setView(row)
            .setNegativeButton("取消",null).setPositiveButton("应用",(d,k)->{
                try{
                    for(int i=0;i<3;i++)p[i]=Integer.parseInt(boxes[i].getText().toString());
                    s.pivot(p[0],p[1],p[2]);edited();
                }catch(IllegalArgumentException ex){toast("请输入范围内的整数坐标");}
            }).show();
    }
    private void library(){
        File folder=new File(getFilesDir(),"projects");
        File[] entries=folder.listFiles((dir,name)->name.endsWith(".mvmobile"));
        if(entries==null||entries.length==0){toast("暂无副本，请先在文件中保存到本机");return;}
        java.util.Arrays.sort(entries,(a,b)->Long.compare(b.lastModified(),a.lastModified()));
        String[] names=new String[entries.length];
        for(int i=0;i<names.length;i++)names[i]=entries[i].getName().replace(".mvmobile","");
        dialog().setTitle("本机工程").setItems(names,(d,i)->
            dialog().setMessage("使用此副本替换当前草稿？")
                .setNegativeButton("取消",null).setPositiveButton("打开",(dialog,k)->{
                    try(InputStream input=new FileInputStream(entries[i])){
                        restore(read(input));rebuild();schedule();
                    }catch(Exception ex){failure(ex);}
                }).show()).show();
    }
    private void copyLocal(){
        EditText name=input();name.setContentDescription(L.t("工程名称"));name.setSingleLine();
        name.setText(L.t("作品 ")+new java.text.SimpleDateFormat("MMdd-HHmmss",java.util.Locale.ROOT).format(new java.util.Date()));
        dialog().setTitle("保存到本机 · 另存副本").setView(name)
            .setNegativeButton("取消",null).setPositiveButton("保存",(d,i)->{
                String n=name.getText().toString().trim();
                if(n.isEmpty()||n.length()>60||n.contains("/")||n.contains("\\")||n.startsWith(".")){
                    toast("请使用不含路径分隔符的工程名");return;
                }
                File folder=new File(getFilesDir(),"projects");
                File path=new File(folder,n+".mvmobile");
                try{
                    JSONObject data=session();
                    IO.execute(()->{
                        if(path.exists()){ui.post(()->toast("同名副本已存在，请另取名称"));return;}
                        AtomicFile file=new AtomicFile(path);
                        FileOutputStream out=null;
                        try{
                            out=file.startWrite();out.write(data.toString().getBytes(StandardCharsets.UTF_8));
                            file.finishWrite(out);ui.post(()->toast("已保存本机副本"));
                        }catch(IOException e){file.failWrite(out);failure(e);}
                    });
                }catch(JSONException e){failure(e);}
            }).show();
    }
    private void files(){
        stop();
        String[] options={"保存移动工程","打开移动工程","导入原生模型 .mvmodel","导出原生模型 .mvmodel",
                "导出 PNG","导出动画 MP4","新建 · 领航员","新建 · 方块","新建 · 空白","本机工程","保存到本机"};
        dialog().setTitle("MVoxel 文件").setItems(options,(d,i)->{
            if(i==5)create(VIDEO);else if(i==9)library();else if(i==10)copyLocal();else if(i==0)create(PROJECT);
            else if(i==3)create(MODEL);
            else if(i==4)create(PNG);
            else dialog().setMessage("将替换当前草稿和撤销历史。要保留当前工程，请先另存。")
                    .setPositiveButton("继续",(dialog,which)->{
                        if(i<3)startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT)
                            .addCategory(Intent.CATEGORY_OPENABLE).setType("*/*"),i==1?OPEN:10);
                        else template(i-6);
                    }).setNegativeButton("返回",null).show();
        }).show();
    }
    private void create(int kind){
        stop();
        if(kind==VIDEO&&"encoding".equals(videoStatus)){toast("视频正在导出，请稍候");return;}
        String ext=kind==VIDEO?".mp4":kind==PNG?".png":kind==MODEL?".mvmodel":".mvmobile";
        startActivityForResult(new Intent(Intent.ACTION_CREATE_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
                .setType(kind==VIDEO?"video/mp4":kind==PNG?"image/png":"application/octet-stream")
                .putExtra(Intent.EXTRA_TITLE,"MVoxel"+ext),kind);
    }
    private void newScene(){
        reading=false;mode=0;s.tool=0;view.fit();panel=wide;rebuild();schedule();
    }
    void template(int index){
        stop();view.cancelGesture();s.reset(index);newScene();
    }
    void loadModel(ModelIO.Document doc){stop();s.load(doc);newScene();}
    void writeModel(OutputStream out)throws IOException{ModelIO.write(out,s.cells(),s.metadata);}
    private JSONObject session()throws JSONException{
        JSONArray camera=new JSONArray();
        for(float v:view.camera())camera.put(v);
        return new JSONObject().put("studio",s.save()).put("camera",camera).put("penOnly",view.penOnly).put("pressure",view.pressure).put("mode",mode).put("format",format);
    }
    private JSONObject read(InputStream in)throws IOException,JSONException{
        ByteArrayOutputStream bytes=new ByteArrayOutputStream();
        byte[] buf=new byte[8192];
        for(int n;(n=in.read(buf))!=-1;){
            if(bytes.size()+n>32*1024*1024)throw new IOException("工程文件超过 32 MiB");
            bytes.write(buf,0,n);
        }
        return new JSONObject(bytes.toString("UTF-8"));
    }
    private void restore(JSONObject doc)throws JSONException{
        JSONArray camera=doc.getJSONArray("camera");
        if(camera.length()!=15)throw new JSONException("相机数据无效");
        float[] values=new float[15];
        for(int i=0;i<15;i++)values[i]=(float)camera.getDouble(i);
        s.restore(doc.getJSONObject("studio"));
        format=Math.max(0,Math.min(2,doc.optInt("format")));mode=Math.max(0,Math.min(3,doc.optInt("mode")));
        view.penOnly=doc.optBoolean("penOnly");view.pressure=doc.optBoolean("pressure");view.fit();view.camera(values);reading=false;
    }
    @Override protected void onActivityResult(int request,int result,Intent intent){
        super.onActivityResult(request,result,intent);
        if(result!=RESULT_OK||intent==null||intent.getData()==null)return;
        Uri uri=intent.getData();
        if(request==VIDEO){
            try{exportVideo(uri,format==1?1920:1080,format==2?1920:1080);}
            catch(Exception error){failure(error);}
            return;
        }
        if(request==OPEN||request==10){
            opening=true;toast("正在打开副本…");
            IO.execute(()->{
                try(InputStream in=getContentResolver().openInputStream(uri)){
                    if(in==null)throw new IOException("无法读取");
                    JSONObject data=request==OPEN?read(in):null;
                    ModelIO.Document doc=request==10?ModelIO.readDocument(in):null;
                    ui.post(()->{
                        opening=false;if(isDestroyed())return;
                        try{
                            if(doc!=null)loadModel(doc);
                            else{restore(data);rebuild();schedule();}
                        }catch(Exception error){failure(error);}
                    });
                }catch(Exception error){ui.post(()->opening=false);failure(error);}
            });return;
        }
        try{
            int w=format==0?1080:format==1?1920:1080;
            int h=format==2?1920:1080;
            Bitmap image=request==PNG?view.render(w,h):null;
            JSONObject data=request==PROJECT?session():null;
            ArrayList<Cell> cells=request==MODEL?new ArrayList<>(s.cells()):null;
            String metadata=s.metadata;
            IO.execute(()->{
                try(OutputStream out=getContentResolver().openOutputStream(uri,"wt")){
                    if(out==null)throw new IOException("无法打开目标文件");
                    if(image!=null){
                        if(!image.compress(Bitmap.CompressFormat.PNG,100,out))throw new IOException("PNG 编码失败");
                    }else if(data!=null)out.write(data.toString().getBytes(StandardCharsets.UTF_8));
                    else ModelIO.write(out,cells,metadata);
                }catch(Exception error){failure(error);return;}
                finally{if(image!=null)image.recycle();}
                ui.post(()->toast("已保存"));
            });
        }catch(Exception error){failure(error);}
    }
    String videoStatus(){return videoStatus;}
    void exportVideo(Uri uri,int w,int h)throws JSONException{
        if("encoding".equals(videoStatus))throw new IllegalStateException("视频正在导出");
        JSONObject snapshot=session();
        videoStatus="encoding";
        if(uri!=null)toast("正在导出动画，请保持应用运行");
        VIDEO_IO.execute(()->{
            try{
                try(OutputStream out=uri==null?new FileOutputStream(new File(getCacheDir(),"animation.mp4")):
                        getContentResolver().openOutputStream(uri,"wt")){
                    if(out==null)throw new IOException("无法打开目标文件");
                    AnimationExporter.write(getCacheDir(),snapshot,w,h,out);
                }
                videoStatus="completed";
                if(uri!=null)ui.post(()->toast("动画已导出"));
            }catch(Exception e){
                videoStatus="failed: "+e.getMessage();
                failure(e);
            }
        });
    }
    private void saveDraft(){
        if(!ready||reading||opening)return;
        try{
            JSONObject data=session();
            IO.execute(()->{
                FileOutputStream out=null;
                try{
                    out=draft.startWrite();
                    out.write(data.toString().getBytes(StandardCharsets.UTF_8));
                    draft.finishWrite(out);
                }catch(Exception error){draft.failWrite(out);failure(error);}
            });
        }catch(Exception error){failure(error);}
    }
    private void failure(Exception error){ui.post(()->toast(L.t("操作失败 · ")+L.error(error.getMessage())));}
    private void toast(String msg){Toast.makeText(this,L.t(msg),Toast.LENGTH_LONG).show();}
    @Override public boolean dispatchTouchEvent(MotionEvent event){
        if(opening)return true;
        if(event.getActionMasked()==MotionEvent.ACTION_DOWN && getCurrentFocus() instanceof InspectorControls.NumberBox box){
            Rect bounds=new Rect();
            if(!box.getGlobalVisibleRect(bounds)||!bounds.contains((int)event.getX(),(int)event.getY()))box.finish();
        }
        return super.dispatchTouchEvent(event);
    }
    @Override protected void onPause(){
        stop();view.cancelGesture();ui.removeCallbacks(autosave);saveDraft();super.onPause();
    }
    @Override protected void onDestroy(){
        MobileMcp.detach(this);ui.removeCallbacksAndMessages(null);super.onDestroy();
    }
}
