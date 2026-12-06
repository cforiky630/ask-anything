using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

internal static class WindowBehaviorSmoke
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    [DllImport("user32.dll", EntryPoint="GetWindowLongPtrW")] static extern IntPtr GetStyle(IntPtr window, int index);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window,uint command);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window,int message,IntPtr parameter,IntPtr rectangle);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window,uint flags);
    static Assembly app;
    static int failed;
    static object Field(object o, string name) { return o.GetType().GetField(name, Any).GetValue(o); }
    static object Call(object o, string name, params object[] args) { return o.GetType().GetMethod(name, Any).Invoke(o,args); }
    static bool NativePinned(Form f) { return (GetStyle(f.Handle,-20).ToInt64() & 8) != 0; }
    static void Check(bool ok, string name) { Console.WriteLine((ok ? "PASS " : "FAIL ") + name); if (!ok) failed++; }
    static void Pump() { for (int i=0;i<25;i++) { Application.DoEvents(); Thread.Sleep(5); } }
    static Form Preview(int left)
    {
        var f = (Form)Activator.CreateInstance(app.GetType("AskEverywhere.CapturePreviewForm",true),new object[] {
            new Bitmap(300,120), new Rectangle(left,80,300,120), new Action(()=>{}),null,"窗口层级回归文本" });
        f.Show(); Call(f,"OpenQuestion"); Call(f,"ExtractAsync"); Pump(); return f;
    }
    [STAThread]
    static int Main()
    {
        Application.EnableVisualStyles(); app=Assembly.LoadFrom("AskAnywhere.exe");
        using (var first=Preview(100))
        using (var second=Preview(650))
        using (var settings=(Form)Activator.CreateInstance(app.GetType("AskEverywhere.SettingsForm",true)))
        {
            var card=(Form)Field(first,"attachedCard"); var card2=(Form)Field(second,"attachedCard");
            var bar=(Form)Field(first,"questionBar"); var toolbar=(Form)Field(first,"toolbar");
            Check(card.TopMost && NativePinned(card),"card managed and native pin agree on creation");
            Check(card.Owner==null && GetWindow(card.Handle,4)==IntPtr.Zero,"independent card has no native owner pin coupling");
            foreach (var f in new[]{card,bar,settings})
            {
                IntPtr handle=f.Handle;
                Check((GetStyle(handle,-16).ToInt64() & 0x40000)==0,"no native thick frame: "+f.GetType().Name);
            }
            foreach (var f in new[]{card,bar})
            {
                IntPtr rect=Marshal.AllocHGlobal(16);
                try
                {
                    Marshal.WriteInt32(rect,0,100); Marshal.WriteInt32(rect,4,100);
                    Marshal.WriteInt32(rect,8,130); Marshal.WriteInt32(rect,12,120);
                    SendMessage(f.Handle,0x0214,new IntPtr(8),rect);
                    Check(Marshal.ReadInt32(rect,8)-Marshal.ReadInt32(rect,0)>=f.MinimumSize.Width,"frameless resize retains minimum width: "+f.GetType().Name);
                    if(f==card) Check(Marshal.ReadInt32(rect,12)-Marshal.ReadInt32(rect,4)>=f.MinimumSize.Height,"frameless card retains minimum height");
                }
                finally { Marshal.FreeHGlobal(rect); }
            }
            Call(first,"TogglePinned"); Pump();
            Check(!first.TopMost && !NativePinned(first),"preview unpins");
            Check(!toolbar.TopMost && !NativePinned(toolbar),"toolbar follows preview pin");
            Check(!bar.TopMost && !NativePinned(bar),"question follows preview pin");
            Check(card.TopMost && NativePinned(card),"preview unpin preserves card pin");
            Check(card2.TopMost && NativePinned(card2),"other preview card pin preserved");
            Check(second.TopMost && NativePinned(second),"other preview pin preserved");
            Check(GetWindow(first.Handle,4)==IntPtr.Zero && GetWindow(second.Handle,4)==IntPtr.Zero,"preview HWND ownership is independent");
            foreach(var f in new[]{first,second,card,card2,settings})
                Check(!f.ShowInTaskbar && (GetStyle(f.Handle,-20).ToInt64() & 0x80)!=0,"independent float stays out of taskbar: "+f.GetType().Name);
            bar.Activate(); Pump(); var focus=GetForegroundWindow();
            Call(card,"SetPinned",false); Pump();
            Check(!card.TopMost && !NativePinned(card),"card unpin stays consistent");
            Check(GetForegroundWindow()==focus,"pin change does not steal input focus");
            var edit=(TextBox)Field(bar,"question"); edit.Focus(); Pump();
            Call(first,"ShowToolbar"); Pump();
            Check(GetForegroundWindow()==bar.Handle && edit.Focused,"showing toolbar preserves question input focus");
            Call(first,"TogglePinned"); Pump();
            Check(first.TopMost && toolbar.TopMost && bar.TopMost && NativePinned(toolbar) && NativePinned(bar),"preview utilities repin together");
            Check(!card.TopMost && !NativePinned(card),"preview repin does not repin independent card");
            Call(card,"SetPinned",true); Pump();
            typeof(Control).GetMethod("RecreateHandle",Any).Invoke(card,null); Pump();
            Check(card.TopMost && NativePinned(card),"pin survives handle recreation");
            Call(card,"SetPinned",false); typeof(Control).GetMethod("RecreateHandle",Any).Invoke(card,null); Pump();
            Check(!card.TopMost && !NativePinned(card),"unpin survives handle recreation");
            Call(card,"SetPinned",true);
            Point cardAt=card.Location, secondAt=card2.Location;
            card.Location=new Point(450,450); card2.Location=card.Location; Pump();
            Point overlap=new Point(card.Left+30,card.Top+20);
            card.Activate(); Pump();
            Check(GetAncestor(WindowFromPoint(overlap),2)==card.Handle,"activated pinned card comes forward");
            card2.Activate(); Pump();
            Check(GetAncestor(WindowFromPoint(overlap),2)==card2.Handle && NativePinned(card) && NativePinned(card2),"switching overlapping pinned cards preserves both pins");
            card.Location=cardAt; card2.Location=secondAt;
            settings.Show(); settings.Activate(); Pump();
            Check(settings.TopMost && NativePinned(settings) && GetForegroundWindow()==settings.Handle,"settings remains accessible above pinned previews");
            using (var answer=(Form)Activator.CreateInstance(app.GetType("AskEverywhere.ResultCard",true),new object[]{Enum.Parse(app.GetType("AskEverywhere.ResultKind",true),"Answer"),"回答检查",null}))
            {
                Call(answer,"FinishResult","回答窗口的边框与置顶回归。"); Call(answer,"ShowSmooth",new object[]{null}); Pump();
                Check((GetStyle(answer.Handle,-16).ToInt64() & 0x40000)==0 && GetWindow(answer.Handle,4)==IntPtr.Zero,"answer card shares frameless independent behavior");
                answer.Close();
            }
            Call(card,"Detach"); var at=card.Location; first.Location=new Point(first.Left+30,first.Top+20); Pump();
            Check(card.Owner==null && card.Location==at,"detached card stays independent when preview moves");
            first.Close(); Pump(); Check(!card.IsDisposed,"detached card survives preview close"); card.Close(); card.Dispose();
            second.Close(); settings.Close();
        }
        Console.WriteLine("window_behavior_failures="+failed); return failed==0 ? 0 : 1;
    }
}
