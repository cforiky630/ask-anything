using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class CloudModeUiSmoke
{
    const BindingFlags Any=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    static int checks;
    static int actions;
    static void CaptureAction<T>(T action){actions++;}
    static void Check(bool ok,string message){checks++;if(!ok)throw new Exception(message);}
    static object Field(object target,string name){return target.GetType().GetField(name,Any).GetValue(target);}
    static bool Mode(object target){return (bool)target.GetType().GetProperty("CloudTranslation").GetValue(target,null);}
    static void SetMode(object target,bool value){target.GetType().GetProperty("CloudTranslation").SetValue(target,value,null);}
    [STAThread]
    static int Main()
    {
        Console.OutputEncoding=new UTF8Encoding(false);Application.EnableVisualStyles();
        var app=Assembly.LoadFrom("AskAnywhere.exe");Type preferences=app.GetType("AskEverywhere.AppPreferences",true);
        var setKeys=preferences.GetMethod("SetAliyunKeys");preferences.GetMethod("Load").Invoke(null,null);
        setKeys.Invoke(null,new object[]{"dummy-cloud-id","dummy-cloud-secret"});
        object[] error={null};Check((bool)preferences.GetMethod("Save").Invoke(null,error),"cloud settings save failed");
        string path=(string)preferences.GetProperty("FilePath").GetValue(null,null),json=File.ReadAllText(path);
        Check(!json.Contains("dummy-cloud-id")&&!json.Contains("dummy-cloud-secret")&&json.Contains("dpapi:"),"cloud credentials stored as plaintext");
        setKeys.Invoke(null,new object[]{"",""});preferences.GetMethod("Load").Invoke(null,null);
        Check((string)preferences.GetProperty("AliyunAccessKeyId").GetValue(null,null)=="dummy-cloud-id"&&
            (string)preferences.GetProperty("AliyunAccessKeySecret").GetValue(null,null)=="dummy-cloud-secret","cloud credentials failed to round trip");
        string visuals=Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"..","visuals"));Directory.CreateDirectory(visuals);
        Type settingsType=app.GetType("AskEverywhere.SettingsForm",true);
        using(var settings=(Form)Activator.CreateInstance(settingsType))
        {
            settings.Show();Application.DoEvents();Size initial=settings.Size;
            settingsType.GetMethod("ShowCloudPage",Any).Invoke(settings,null);
            Check(((Control)Field(settings,"cloudPage")).Visible&&!((Control)Field(settings,"generalPage")).Visible,"cloud tab not selected");
            var id=(TextBox)Field(settings,"aliyunIdInput");var secret=(TextBox)Field(settings,"aliyunSecretInput");
            Check(id.UseSystemPasswordChar&&secret.UseSystemPasswordChar,"credentials visible by default");
            id.Text="dummy-cloud-id-edited";secret.Text="dummy-cloud-secret-edited";
            settingsType.GetMethod("PersistSettings",Any).Invoke(settings,null);
            json=File.ReadAllText(path);Check(!json.Contains(id.Text)&&!json.Contains(secret.Text),"edited credentials not encrypted");
            Check(settings.Size==initial,"cloud settings page resized the window");
            using(var shot=new Bitmap(settings.Width,settings.Height)){settings.DrawToBitmap(shot,settings.ClientRectangle);shot.Save(Path.Combine(visuals,"cloud-settings.png"),ImageFormat.Png);}
            settingsType.GetMethod("SelectPage",Any).Invoke(settings,new object[]{true});
            Check(!((Control)Field(settings,"cloudPage")).Visible&&((Control)Field(settings,"shortcutPage")).Visible,"tabs overlap");
            settings.Close();
        }
        Type toolbarType=app.GetType("AskEverywhere.CaptureToolbar",true);
        Type callbackType=typeof(Action<>).MakeGenericType(app.GetType("AskEverywhere.CaptureAction",true));
        var callback=Delegate.CreateDelegate(callbackType,typeof(CloudModeUiSmoke).GetMethod("CaptureAction",Any).MakeGenericMethod(app.GetType("AskEverywhere.CaptureAction",true)));
        using(var toolbar=(Form)Activator.CreateInstance(toolbarType,new object[]{callback}))
        using(var other=(Form)Activator.CreateInstance(toolbarType,new object[]{null}))
        using(var art=new Bitmap(650,145))
        using(var g=Graphics.FromImage(art))
        {
            toolbarType.GetMethod("SetZoom").Invoke(toolbar,new object[]{1.0});
            Check(!Mode(toolbar)&&!Mode(other),"new toolbar does not default to local");
            var translate=(Rectangle)toolbarType.GetMethod("SlotBounds",Any).Invoke(toolbar,new object[]{3});
            var ask=(Rectangle)toolbarType.GetMethod("SlotBounds",Any).Invoke(toolbar,new object[]{4});
            Check(translate.Right==ask.Left&&toolbar.Width==326,"cloud mode still occupies an extra toolbar slot");
            Size initial=toolbar.Size;
            g.Clear(Color.FromArgb(244,245,247));
            using(var font=new Font("Microsoft YaHei UI",9f))g.DrawString("本地",font,Brushes.DimGray,18,32);
            var state=g.Save();g.TranslateTransform(95,20);toolbarType.GetMethod("DrawBar",Any).Invoke(toolbar,new object[]{g,true});g.Restore(state);
            toolbarType.GetMethod("OnMouseMove",Any).Invoke(toolbar,new object[]{new MouseEventArgs(MouseButtons.None,0,translate.Left+translate.Width/2,translate.Top+translate.Height/2,0)});
            toolbarType.GetMethod("OnMouseClick",Any).Invoke(toolbar,new object[]{new MouseEventArgs(MouseButtons.Right,1,translate.Left+translate.Width/2,translate.Top+translate.Height/2,0)});
            Check(Mode(toolbar)&&!Mode(other)&&actions==0,"right click performed an action or shared the route across windows");
            Check(toolbar.Size==initial,"mode change resized the toolbar");
            string tip=(string)toolbarType.GetMethod("TipFor",Any).Invoke(toolbar,new object[]{3});
            Check(tip=="云翻译 · Ctrl+T · 右键切换本地","translation hint does not reflect route");
            Check(((ToolTip)Field(toolbar,"hints")).GetToolTip(toolbar)==tip,"hover hint stayed stale after cloud toggle");
            toolbarType.GetMethod("OnMouseClick",Any).Invoke(toolbar,new object[]{new MouseEventArgs(MouseButtons.Left,1,translate.Left+5,translate.Top+5,0)});
            Check(actions==1&&Mode(toolbar),"left click failed to execute translation with the selected route");
            toolbarType.GetMethod("OnMouseClick",Any).Invoke(toolbar,new object[]{new MouseEventArgs(MouseButtons.Right,1,ask.Left+5,ask.Top+5,0)});
            Check(actions==1&&Mode(toolbar),"right click on another action changed the route");
            using(var font=new Font("Microsoft YaHei UI",9f))g.DrawString("云端",font,Brushes.DimGray,18,97);
            state=g.Save();g.TranslateTransform(95,85);toolbarType.GetMethod("DrawBar",Any).Invoke(toolbar,new object[]{g,true});g.Restore(state);
            art.Save(Path.Combine(visuals,"cloud-controls.png"),ImageFormat.Png);
            toolbarType.GetProperty("CloudToggleEnabled").SetValue(toolbar,false,null);
            toolbarType.GetMethod("OnMouseClick",Any).Invoke(toolbar,new object[]{new MouseEventArgs(MouseButtons.Right,1,translate.Left+5,translate.Top+5,0)});
            Check(Mode(toolbar),"cloud toggle changed during translation");
        }
        Type previewType=app.GetType("AskEverywhere.CapturePreviewForm",true);int opened=0;
        using(var image=new Bitmap(120,80))
        using(var preview=(Form)Activator.CreateInstance(previewType,new object[]{image,new Rectangle(50,50,120,80),new Action(()=>opened++)}))
        {
            preview.Show();Application.DoEvents();object toolbar=Field(preview,"toolbar");
            Check(!Mode(toolbar),"new preview remembered cloud mode");
            previewType.GetMethod("ApplyTranslatedBitmap",Any).Invoke(preview,new object[]{new Bitmap(180,160)});
            object translated=Field(preview,"translatedCapture");Rectangle translatedBounds=(Rectangle)previewType.GetProperty("ImageBounds").GetValue(preview,null);
            int beforeMode=(int)Field(preview,"composedFrames");
            SetMode(toolbar,true);
            Check(Field(preview,"translatedCapture")==translated&&(bool)Field(preview,"showingTranslatedImage"),"mode switch discarded visible translation");
            Check((Rectangle)previewType.GetProperty("ImageBounds").GetValue(preview,null)==translatedBounds,"mode switch changed translated dimensions");
            Check((int)Field(preview,"composedFrames")==beforeMode,"mode switch repainted the translated image");
            SetMode(toolbar,false);SetMode(toolbar,true);
            Check(Field(preview,"translatedCapture")==translated&&(bool)Field(preview,"showingTranslatedImage"),"repeated mode switches changed visible translation");
            ((Task)previewType.GetMethod("TranslateAsync").Invoke(preview,null)).GetAwaiter().GetResult();
            Check(Field(preview,"translatedCapture")==null&&!(bool)Field(preview,"showingTranslatedImage"),"explicit restore retained a translation from the previous provider");
            Check(((Rectangle)previewType.GetProperty("ImageBounds").GetValue(preview,null)).Size==image.Size,"explicit restore failed to recover original dimensions");
            var kind=Enum.Parse(app.GetType("AskEverywhere.ResultKind",true),"Extraction");
            var card=(Form)previewType.GetMethod("CreateCard",Any).Invoke(preview,new object[]{kind,"文字"});
            Check(Mode(card),"OCR card did not inherit explicitly selected route");
            SetMode(card,false);Check(Mode(toolbar),"card changed another window's route");
            var translateButton=(Control)Field(card,"translate");
            Check(translateButton.Right<=((Control)Field(card,"pin")).Left,"card header buttons overlap");
            Check(card.GetType().GetField("cloud",Any)==null,"card still has a standalone lightning button");
            translateButton.GetType().GetMethod("OnMouseUp",Any).Invoke(translateButton,new object[]{new MouseEventArgs(MouseButtons.Right,1,14,14,0)});
            Check(Mode(card)&&Mode(toolbar),"card right click failed to select cloud independently");
            translateButton.GetType().GetMethod("OnMouseUp",Any).Invoke(translateButton,new object[]{new MouseEventArgs(MouseButtons.Right,1,14,14,0)});
            Check(!Mode(card)&&Mode(toolbar),"card right click failed to return to local independently");
            card.GetType().GetMethod("SetTranslatedResult").Invoke(card,new object[]{"original English sentence.","保留当前译文。","本地翻译"});
            SetMode(card,true);
            Check((string)card.GetType().GetProperty("ResultText").GetValue(card,null)=="保留当前译文。"&&(bool)Field(card,"showingTranslation"),"card mode switch restored original text");
            Check(((Control)Field(card,"title")).Text=="本地翻译","mode switch changed the current result's provider heading");
            ((Task)card.GetType().GetMethod("ToggleTranslateAsync").Invoke(card,null)).GetAwaiter().GetResult();
            Check((string)card.GetType().GetProperty("ResultText").GetValue(card,null)=="original English sentence."&&(string)Field(card,"cachedTranslation")=="","card restore retained wrong-provider cache");
            card.GetType().GetMethod("SetExtractedText").Invoke(card,new object[]{"用于检查云翻译模式与结果卡片。"});
            SetMode(card,true);card.Show();Application.DoEvents();
            using(var shot=new Bitmap(card.Width,card.Height)){card.DrawToBitmap(shot,card.ClientRectangle);shot.Save(Path.Combine(visuals,"cloud-card.png"),ImageFormat.Png);}
            setKeys.Invoke(null,new object[]{"",""});
            var task=(Task)previewType.GetMethod("TranslateAsync").Invoke(preview,null);task.GetAwaiter().GetResult();
            Check(opened>0&&Field(preview,"pendingOcr")==null,"missing credentials caused OCR/cloud work instead of opening settings");
            preview.Close();
        }
        Check(!(bool)app.GetType("AskEverywhere.LocalTranslator",true).GetProperty("IsLoaded").GetValue(null,null),"opening/configuring cloud mode loaded local weights");
        Console.WriteLine("cloud_ui_assertions="+checks+" real_requests=0");return 0;
    }
}
