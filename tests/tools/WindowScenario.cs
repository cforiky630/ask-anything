using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class WindowScenario
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static Assembly app;
    [DllImport("user32.dll",EntryPoint="GetWindowLongPtrW")] static extern IntPtr GetStyle(IntPtr window,int index);
    [DllImport("user32.dll",EntryPoint="SetWindowLongPtrW")] static extern IntPtr SetStyle(IntPtr window,int index,IntPtr style);
    static void ExposeForInspection(Form form)
    {
        // The desktop inspection provider excludes tool windows. Expose this test
        // process's surfaces in its inventory; production tool-window behavior is
        // checked separately by WindowBehaviorSmoke.
        long style=GetStyle(form.Handle,-20).ToInt64();
        SetStyle(form.Handle,-20,new IntPtr((style & ~0x80L) | 0x40000L));
    }
    static void Trace(string value) { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"scenario-trace.txt"),value+Environment.NewLine); }
    static object Call(object target, string name, params object[] args) { return target.GetType().GetMethod(name, Any).Invoke(target, args); }
    static Form Preview(int x, int y, string caption)
    {
        Trace("preview "+caption+" bitmap");
        var bitmap = new Bitmap(460, 180);
        using (var g = Graphics.FromImage(bitmap))
        using (var font = new Font("Microsoft YaHei UI", 17f))
        {
            g.Clear(Color.FromArgb(236, 241, 247));
            g.DrawString(caption + " · 窗口交互检查", font, Brushes.SlateGray, 25, 45);
        }
        Trace("preview "+caption+" constructor");
        var form = (Form)Activator.CreateInstance(app.GetType("AskEverywhere.CapturePreviewForm", true), new object[] {
            bitmap, new Rectangle(x, y, 460, 180), new Action(() => {}), null,
            "用于检查浮窗拖动与置顶的示例文字。\n拖动标题移动卡片，边缘仍可缩放。\n两个窗口的置顶状态应互不干扰。" });
        form.Text = "Window Lab · Preview " + caption;
        Trace("preview "+caption+" show"); form.Show(); Application.DoEvents(); Trace("preview "+caption+" extract"); Call(form, "ExtractAsync"); Application.DoEvents(); Trace("preview "+caption+" extracted");
        var card = (Form)form.GetType().GetField("attachedCard", Any).GetValue(form);
        card.Text = "Window Lab · OCR " + caption;
        Call(card, "SetHeading", "识别文字 " + caption);
        ((Form)form.GetType().GetField("toolbar",Any).GetValue(form)).Text="Window Lab · Toolbar "+caption;
        return form;
    }
    [STAThread]
    static int Main()
    {
        try { return Run(); }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"scenario-error.txt"),ex.ToString());
            Console.Error.WriteLine(ex); return 1;
        }
    }
    static int Run()
    {
        Trace("startup");
        Environment.SetEnvironmentVariable("ASK_EVERYWHERE_DATA_DIR",Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"..","settings","WindowScenario")));
        Application.EnableVisualStyles();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        app = Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"AskAnywhere.exe"));
        Trace("assembly loaded");
        using (var settings = (Form)Activator.CreateInstance(app.GetType("AskEverywhere.SettingsForm", true)))
        using (var timeout = new Timer { Interval = 600000 })
        using (var inspection = new Timer { Interval = 500 })
        {
            inspection.Tick += (s,e) => { inspection.Stop(); foreach(Form form in OpenForms()) ExposeForInspection(form); };
            settings.Text = "Window Lab · Settings";
            settings.StartPosition = FormStartPosition.Manual;
            settings.Location = new Point(1250, 120);
            settings.Shown += (s,e) => settings.BeginInvoke(new Action(() => {
                try
                {
                    var first=Preview(120,100,"A"); Preview(700,100,"B");
                    Call(first,"OpenQuestion");
                    ((Form)first.GetType().GetField("questionBar",Any).GetValue(first)).Text="Window Lab · Question A";
                    Type kind=app.GetType("AskEverywhere.ResultKind",true);
                    var answer=(Form)Activator.CreateInstance(app.GetType("AskEverywhere.ResultCard",true),new object[] { Enum.Parse(kind,"Answer"),"回答示例",null });
                    answer.Text="Window Lab · Answer"; answer.Location=new Point(700,540);
                    Call(answer,"FinishResult","这是一张回答卡片。\n\n拖动和缩放应与识别卡片一致，置顶状态独立。");
                    Call(answer,"ShowSmooth",new object[]{null});
                    var tools=(Form)Activator.CreateInstance(app.GetType("AskEverywhere.CaptureToolbar",true),new object[]{null});
                    tools.Text="Window Lab · Tools";
                    tools.GetType().GetProperty("ShowTools").SetValue(tools,true,null);
                    tools.Location=new Point(120,760);tools.Show();
                    foreach(Form form in OpenForms()) ExposeForInspection(form);
                    inspection.Start();
                    settings.Activate(); Trace("scenario ready");
                }
                catch (Exception ex) { Trace(ex.ToString()); settings.Close(); }
            }));
            timeout.Tick += (s,e) => settings.Close(); timeout.Start();
            Application.Run(settings);
            foreach (Form form in new System.Collections.Generic.List<Form>(OpenForms())) form.Close();
        }
        return 0;
    }
    static System.Collections.Generic.IEnumerable<Form> OpenForms()
    { foreach (Form form in Application.OpenForms) yield return form; }
}
