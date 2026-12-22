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
import java.util.function.IntConsumer;

/** One activity and one editing session for every Android window size. */
public final class MainActivity extends Activity {
    private static final int BG=0xff101a26, BAR=0xff172535, TEXT=0xffe8f1fc,
            MUTED=0xffa7bbcf, ACTIVE=0xff184748, MINT=0xff64edd3;
    private static final int OPEN=1, PROJECT=2, MODEL=3, PNG=4;
    private static final String[] MODES={"场景","建模","动画","出图"};
    private static final String[] FORMATS={"方形 1∶1","横版 16∶9","竖版 9∶16"};
    private static final ExecutorService IO=Executors.newSingleThreadExecutor();
    private final Studio s=new Studio();
    private final Handler ui=new Handler(Looper.getMainLooper());
    private VoxelView view;
    private LinearLayout root, inspector;
    private TextView info,play,undo,redo,frame,angle,swatch;
    private SeekBar timeline,pose;
    private int mode, format, width,height;
    private boolean wide,shortWindow,panel,playing,ready,reading,opening;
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
        getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_LAYOUT_STABLE |
                View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION);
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
        shortWindow=h<480;
        if(prior!=wide)panel=wide;
        rebuild();
    }
    @Override public void onConfigurationChanged(Configuration c){
        super.onConfigurationChanged(c); width=0;root.post(this::resize);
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
        TextView t=new TextView(this); t.setText(str);t.setTextSize(sp);t.setTextColor(color);
        t.setGravity(Gravity.CENTER);t.setPadding(dp(7),0,dp(7),0);t.setMinHeight(dp(40));return t;
    }
    private GradientDrawable tile(int color){
        GradientDrawable bg=new GradientDrawable();bg.setColor(color);bg.setCornerRadius(dp(10));return bg;
    }
    private TextView button(String str,boolean active,Runnable action){
        TextView b=label(str,14,active?MINT:TEXT);b.setSingleLine();b.setMinWidth(dp(48));b.setMinHeight(dp(48));
        b.setFocusable(true);b.setSelected(active);b.setBackground(tile(active?ACTIVE:Color.TRANSPARENT));
        b.setOnClickListener(v->{view.cancelGesture();action.run();});
        return b;
    }
    private void add(LinearLayout row,String str,boolean active,Runnable action){
        row.addView(button(str,active,action));
    }
    private HorizontalScrollView strip(LinearLayout row){
        HorizontalScrollView h=new HorizontalScrollView(this);h.setFillViewport(true);
        h.setHorizontalScrollBarEnabled(false);h.addView(row);row.setGravity(Gravity.CENTER);
        return h;
    }
    private void rebuild(){
        view.cancelGesture();
        if(view.getParent() instanceof ViewGroup p)p.removeView(view);
        root.removeAllViews();timeline=pose=null;frame=angle=play=null;inspector=null;swatch=null;
        LinearLayout top=line(true,BAR);
        TextView brand=button("MVoxel",false,this::files);
        brand.setTypeface(Typeface.DEFAULT_BOLD);brand.setTextColor(MINT);brand.setContentDescription("MVoxel 文件");
        top.addView(brand);grow(top,label(MODES[mode],14,MUTED));
        undo=button("撤销",false,()->{stop();s.undo();edited();});
        redo=button("重做",false,()->{stop();s.redo();edited();});
        top.addView(undo);top.addView(redo);add(top,"文件",false,this::files);
        root.addView(top,-1,-2);
        LinearLayout body=line(true,BG);grow(root,body);
        boolean side=wide||shortWindow&&width>=620;
        LinearLayout tools=line(!side,BAR);
        if(side){ScrollView sc=new ScrollView(this);sc.addView(tools);body.addView(sc,dp(70),-1);}
        FrameLayout stage=new FrameLayout(this);grow(body,stage);
        stage.addView(view,-1,-1);
        info=label("",12,TEXT);info.setBackground(tile(0xaa152333));info.setMinHeight(dp(28));
        FrameLayout.LayoutParams pos=new FrameLayout.LayoutParams(-2,-2,Gravity.TOP|Gravity.START);
        pos.setMargins(dp(8),dp(8),dp(8),0);stage.addView(info,pos);
        if(!side)root.addView(strip(tools),-1,-2);
        if(mode==0){
            tool(tools,"选择",0);tool(tools,"环绕",5);
            add(tools,"部件",false,this::parts);
            add(tools,"骨骼",s.showBones,()->{s.showBones=!s.showBones;rebuild();schedule();});
        }else if(mode==1){
            String[] names={"选择","添加","擦除","上色","取色","环绕"};
            for(int i=1;i<names.length;i++)tool(tools,names[i],i);
            swatch=button("●",false,this::palette);swatch.setTextSize(24);swatch.setTextColor(s.color);
            swatch.setContentDescription("画笔颜色");tools.addView(swatch);
        }else if(mode==2){
            tool(tools,"摆姿",0);tool(tools,"环绕",5);
            add(tools,"部件",false,this::parts);
            add(tools,"打键",false,()->{stop();if(s.selected<0)toast("先选择一个部件");else{s.key();edited();}});
            add(tools,"删键",false,()->{stop();if(s.keyed()){s.removeKey();edited();}else toast("当前帧没有关键帧");});
        }else{
            add(tools,"画幅",false,this::chooseFormat);
            add(tools,"存图",false,()->create(PNG));
        }
        add(tools,"复位",false,()->{view.fit();schedule();});
        if(panel){
            inspector=line(false,BAR);inspector.setPadding(dp(10),dp(6),dp(10),dp(10));
            ScrollView scroll=new ScrollView(this);scroll.addView(inspector,-1,-2);
            if(side)body.addView(scroll,dp(wide?Math.min(270,width/3):212),-1);
            else root.addView(scroll,-1,dp(Math.max(76,Math.min(height/3,height-(mode==2?385:315)))));
            properties();
        }
        if(mode==2){
            LinearLayout time=line(true,BAR);root.addView(time,-1,-2);
            play=button("播放",false,this::toggle);time.addView(play);
            timeline=slider(60,s.frame,n->{stop();s.seek(n);edited();});grow(time,timeline);
            frame=label("",13,MINT);frame.setMinWidth(dp(88));time.addView(frame);
        }
        LinearLayout nav=line(true,BG);
        for(int i=0;i<4;i++){
            int m=i;grow(nav,button(MODES[m],m==mode,()->{
                stop();mode=m;s.tool=m==1?1:m==3?5:0;panel=wide;rebuild();schedule();
            }));
        }
        grow(nav,button("属性",panel,()->{panel=!panel;rebuild();}));
        root.addView(nav,-1,dp(52));refresh();
    }
    private void tool(LinearLayout tools,String name,int value){
        add(tools,name,s.tool==value,()->{stop();s.tool=value;rebuild();schedule();});
    }
    private SeekBar slider(int max,int value,IntConsumer change){
        SeekBar bar=new SeekBar(this){
            final Paint marks=new Paint(Paint.ANTI_ALIAS_FLAG);
            @Override protected synchronized void onDraw(Canvas canvas){
                super.onDraw(canvas);
                if(max!=60)return;
                marks.setColor(0xffffbc59);
                for(int i=0;i<=60;i++)if(s.hasKey(i)){
                    float x=getPaddingLeft()+(getWidth()-getPaddingLeft()-getPaddingRight())*i/60f;
                    canvas.drawCircle(x,getHeight()/2f+dp(15),dp(2),marks);
                }
            }
        };bar.setMax(max);bar.setProgress(value);bar.setMinimumHeight(dp(48));
        bar.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener(){
            public void onProgressChanged(SeekBar b,int n,boolean user){if(user)change.accept(n);}
            public void onStartTrackingTouch(SeekBar b){}
            public void onStopTrackingTouch(SeekBar b){}
        });return bar;
    }
    private void properties(){
        LinearLayout head=line(true,BAR);grow(head,label(MODES[mode]+"设置",16,TEXT));
        add(head,"收起",false,()->{panel=false;rebuild();});inspector.addView(head,-1,-2);
        if(mode==1){
            TextView size=label("笔刷半径　"+s.radius+" 格",14,TEXT);inspector.addView(size);
            inspector.addView(slider(3,s.radius,n->{s.radius=n;size.setText("笔刷半径　"+n+" 格");schedule();}),-1,-2);
            inspector.addView(button("仅用笔绘制",view.penOnly,()->{view.penOnly=!view.penOnly;rebuild();schedule();}),-1,-2);
            inspector.addView(button("压感半径",view.pressure,()->{view.pressure=!view.pressure;rebuild();schedule();}),-1,-2);
            inspector.addView(button("选择颜色",false,this::palette),-1,-2);
            inspector.addView(button("选择部件",false,this::parts),-1,-2);
            inspector.addView(label("单指落笔 · 双指平移或缩放",13,MUTED));
        }else if(mode==2){
            angle=label("",15,MINT);inspector.addView(angle);
            pose=slider(300,s.angle+150,n->{stop();s.pose(n-150);refresh();});
            inspector.addView(pose,-1,-2);
            inspector.addView(label("拖动肢体预览，打键后保留姿势",13,MUTED));
            inspector.addView(button("选择部件",false,this::parts),-1,-2);
        }else if(mode==3){
            inspector.addView(button(FORMATS[format],true,this::chooseFormat),-1,-2);
            inspector.addView(label("PNG · 隐藏骨线和工具",13,MUTED));
            inspector.addView(button("导出当前姿势模型",false,()->create(MODEL)),-1,-2);
        }else{
            LinearLayout row=line(true,BAR);
            row.addView(button("添加子件",false,this::addPart));
            row.addView(button("枢轴",false,this::changePivot));inspector.addView(row,-1,-2);
            String[] parts=s.parts();
            for(int i=0;i<parts.length;i++){
                int p=i;
                TextView b=button(parts[i],s.selected==i,()->{s.select(p);edited();});
                b.setGravity(Gravity.CENTER_VERTICAL|Gravity.START);
                int depth=0;for(int j=s.parent(i);j>=0&&depth<5;j=s.parent(j))depth++;
                b.setPadding(dp(12+depth*15),0,dp(6),0);b.setEllipsize(android.text.TextUtils.TruncateAt.END);
                inspector.addView(b,-1,-2);
            }
        }
    }
    private void refresh(){
        view.poseMode(mode==2&&!playing);
        view.invalidate();
        if(info==null)return;
        if(swatch!=null)swatch.setTextColor(s.color);
        String selection=s.selected<0?"未选择":s.parts()[s.selected];
        info.setText(selection+"   ·   "+s.cells().size()+" 格");
        if(frame!=null){
            frame.setText((s.keyed()?"◆ ":"")+s.frame+" / 60");timeline.setProgress(s.frame);timeline.invalidate();
            play.setText(playing?"暂停":"播放");
        }
        if(angle!=null){
            angle.setText(selection+"　"+s.angle+"°");pose.setEnabled(s.selected>=0);
            pose.setProgress(s.angle+150);
        }
        undo.setEnabled(s.canUndo());redo.setEnabled(s.canRedo());
        undo.setAlpha(s.canUndo()?1:.42f);redo.setAlpha(s.canRedo()?1:.42f);
    }
    private void edited(){
        refresh();
        if(mode==0&&inspector!=null){
            ScrollView container=(ScrollView)inspector.getParent();
            int y=container.getScrollY();
            inspector.removeAllViews();properties();container.post(()->container.scrollTo(0,y));
        }
        schedule();
    }
    private void schedule(){ui.removeCallbacks(autosave);ui.postDelayed(autosave,950);}
    private void toggle(){
        if(playing){stop();return;}
        playing=true;started=SystemClock.uptimeMillis()-s.frame*1000L/30;tick.run();
    }
    private void stop(){if(playing){playing=false;ui.removeCallbacks(tick);refresh();schedule();}}
    private void parts(){
        stop();new AlertDialog.Builder(this).setTitle("选择部件").setItems(s.parts(),(d,i)->{s.select(i);edited();}).show();
    }
    private void chooseFormat(){
        new AlertDialog.Builder(this).setTitle("出图比例").setItems(FORMATS,(d,i)->{format=i;rebuild();schedule();}).show();
    }
    private void palette(){
        GridLayout grid=new GridLayout(this);grid.setColumnCount(Math.max(3,Math.min(5,(width-80)/48)));
        String[] colors={"eff5ff","b6c7d7","6c8198","2a384e","101724","ff634b","ff953c","ffdb61","c2ed60","47da99",
            "39dcca","45bdf6","4278eb","987bfc","e896ed","983641","95552e","e3ad87","87a353","df4681"};
        ScrollView colorsPanel=new ScrollView(this);colorsPanel.addView(grid);
        AlertDialog dialog=new AlertDialog.Builder(this).setTitle("画笔颜色").setView(colorsPanel).create();
        for(String hex:colors){
            int color=Color.parseColor("#"+hex);
            TextView b=button(s.color==color?"✓":"",false,()->{s.color=color;dialog.dismiss();rebuild();schedule();});
            b.setContentDescription("#"+hex);b.setBackground(tile(color));b.setTextColor(Color.BLACK);
            grid.addView(b);
        }
        dialog.show();
    }
    private void addPart(){
        if(s.selected<0){toast("请先选择父部件");return;}
        EditText name=new EditText(this);name.setHint("例如 · 头盔");name.setSingleLine();
        new AlertDialog.Builder(this).setTitle("添加子部件").setView(name)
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
            EditText box=boxes[i]=new EditText(this);box.setSingleLine();
            box.setInputType(android.text.InputType.TYPE_CLASS_NUMBER | android.text.InputType.TYPE_NUMBER_FLAG_SIGNED);
            box.setContentDescription("XYZ".substring(i,i+1));box.setText(String.valueOf(p[i]));
            row.addView(box,new LinearLayout.LayoutParams(0,-2,1));
        }
        new AlertDialog.Builder(this).setTitle("静止枢轴 · X / Y / Z").setView(row)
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
        new AlertDialog.Builder(this).setTitle("本机工程").setItems(names,(d,i)->
            new AlertDialog.Builder(this).setMessage("使用此副本替换当前草稿？")
                .setNegativeButton("取消",null).setPositiveButton("打开",(dialog,k)->{
                    try(InputStream input=new FileInputStream(entries[i])){
                        restore(read(input));rebuild();schedule();
                    }catch(Exception ex){failure(ex);}
                }).show()).show();
    }
    private void copyLocal(){
        EditText name=new EditText(this);name.setSingleLine();
        name.setText("作品 "+new java.text.SimpleDateFormat("MMdd-HHmmss",java.util.Locale.ROOT).format(new java.util.Date()));
        new AlertDialog.Builder(this).setTitle("保存到本机 · 另存副本").setView(name)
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
                "导出 PNG","新建 · 领航员","新建 · 方块","新建 · 空白","本机工程","保存到本机"};
        new AlertDialog.Builder(this).setTitle("MVoxel 文件").setItems(options,(d,i)->{
            if(i==8)library();else if(i==9)copyLocal();else if(i==0)create(PROJECT);
            else if(i==3)create(MODEL);
            else if(i==4)create(PNG);
            else new AlertDialog.Builder(this).setMessage("将替换当前草稿和撤销历史。要保留当前工程，请先另存。")
                    .setPositiveButton("继续",(dialog,which)->{
                        if(i<3)startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT)
                            .addCategory(Intent.CATEGORY_OPENABLE).setType("*/*"),i==1?OPEN:10);
                        else template(i-5);
                    }).setNegativeButton("返回",null).show();
        }).show();
    }
    private void create(int kind){
        String ext=kind==PNG?".png":kind==MODEL?".mvmodel":".mvmobile";
        startActivityForResult(new Intent(Intent.ACTION_CREATE_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
                .setType(kind==PNG?"image/png":"application/octet-stream")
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
    private void failure(Exception error){ui.post(()->toast("操作失败 · "+error.getMessage()));}
    private void toast(String msg){Toast.makeText(this,msg,Toast.LENGTH_LONG).show();}
    @Override public boolean dispatchTouchEvent(MotionEvent event){
        if(opening)return true;
        return super.dispatchTouchEvent(event);
    }
    @Override protected void onPause(){
        stop();view.cancelGesture();ui.removeCallbacks(autosave);saveDraft();super.onPause();
    }
    @Override protected void onDestroy(){
        MobileMcp.detach(this);ui.removeCallbacksAndMessages(null);super.onDestroy();
    }
}
