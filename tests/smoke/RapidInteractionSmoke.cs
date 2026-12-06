using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Native messages on the test's invisible desktop, never global input or screenshots.
internal static class RapidInteractionSmoke
{
    const BindingFlags Any=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window,int message,IntPtr wParam,IntPtr lParam);
    static int actions,failures;
    static void Action<T>(T value){actions++;}
    static object Field(object target,string name){return target.GetType().GetField(name,Any).GetValue(target);}
    static object Call(object target,string name,params object[] args){return target.GetType().GetMethod(name,Any).Invoke(target,args);}
    static void Check(bool ok,string name){Console.WriteLine(name+"="+ok);if(!ok)failures++;}
    static byte[] Pixels(object frame)
    {
        Type type=frame.GetType();int bytes=(int)type.GetProperty("Stride").GetValue(frame,null)*(int)type.GetProperty("Height").GetValue(frame,null);
        var result=new byte[bytes];Marshal.Copy((IntPtr)type.GetProperty("Bits").GetValue(frame,null),result,0,bytes);return result;
    }
    static bool Equal(byte[] a,byte[] b){if(a.Length!=b.Length)return false;for(int i=0;i<a.Length;i++)if(a[i]!=b[i])return false;return true;}
    static void Set(object target,string name,object value){target.GetType().GetField(name,Any).SetValue(target,value);}
    static IntPtr PointParam(Point p){return new IntPtr((p.X&65535)|((p.Y&65535)<<16));}
    static void Click(Control target,Point at,bool right,bool doubleClick)
    {
        int down=right?(doubleClick?0x206:0x204):(doubleClick?0x203:0x201);
        SendMessage(target.Handle,down,new IntPtr(right?2:1),PointParam(at));
        SendMessage(target.Handle,right?0x205:0x202,IntPtr.Zero,PointParam(at));
    }
    [STAThread] static int Main()
    {
        Application.EnableVisualStyles();var app=Assembly.LoadFrom("AskAnywhere.exe");
        var preferences=app.GetType("AskEverywhere.AppPreferences",true);
        preferences.GetMethod("SetAliyunKeys").Invoke(null,new object[]{"dummy-id","dummy-secret"});
        Type toolbarType=app.GetType("AskEverywhere.CaptureToolbar",true),actionType=app.GetType("AskEverywhere.CaptureAction",true);
        var callback=Delegate.CreateDelegate(typeof(Action<>).MakeGenericType(actionType),typeof(RapidInteractionSmoke).GetMethod("Action",Any).MakeGenericMethod(actionType));
        using(var toolbar=(Form)Activator.CreateInstance(toolbarType,new object[]{callback}))
        using(var menu=new ContextMenuStrip())
        {
            toolbar.Location=new Point(50,50);toolbar.ContextMenuStrip=menu;menu.Items.Add("test");
            toolbar.Show();Application.DoEvents();
            var slot=(Rectangle)Call(toolbar,"SlotBounds",3);Point at=new Point(slot.Left+slot.Width/2,slot.Top+slot.Height/2);
            for(int i=0;i<6;i++)Click(toolbar,at,false,i%2==1);
            Console.WriteLine("toolbar_left_actions="+actions);Check(actions==6,"every_toolbar_click_received");
            int changes=0;toolbarType.GetEvent("CloudTranslationChanged").AddEventHandler(toolbar,new EventHandler((s,e)=>changes++));
            for(int i=0;i<6;i++){Click(toolbar,at,true,i%2==1);if(menu.Visible)menu.Close();}
            Console.WriteLine("toolbar_right_changes="+changes);Check(changes==6,"every_mode_click_received");
            SendMessage(toolbar.Handle,0x7B,toolbar.Handle,PointParam(toolbar.PointToScreen(at)));
            Check(!menu.Visible,"mode_click_does_not_open_preview_menu");if(menu.Visible)menu.Close();
            var copy=(Rectangle)Call(toolbar,"SlotBounds",0);
            SendMessage(toolbar.Handle,0x7B,toolbar.Handle,PointParam(toolbar.PointToScreen(new Point(copy.Left+10,copy.Top+10))));
            Check(menu.Visible,"other_toolbar_context_menu_preserved");menu.Close();
            toolbar.Close();
        }
        foreach(string name in new[]{"IconButton","PillButton","Switch"})
        using(var host=new Form {StartPosition=FormStartPosition.Manual,Location=new Point(50,50),ClientSize=new Size(160,100)})
        using(var button=(Control)Activator.CreateInstance(app.GetType("AskEverywhere."+name,true)))
        {
            button.Location=new Point(10,10);host.Controls.Add(button);int count=0;button.Click+=(s,e)=>count++;
            host.Show();Application.DoEvents();
            for(int i=0;i<6;i++)Click(button,new Point(12,12),false,i%2==1);
            Console.WriteLine(name+"_clicks="+count);Check(count==6,name+"_receives_every_click");
            Call(button,"OnKeyDown",new KeyEventArgs(Keys.Enter));Call(button,"OnKeyDown",new KeyEventArgs(Keys.Space));
            Check(count==8,name+"_keyboard_activation_preserved");host.Close();
        }
        preferences.GetMethod("SetCloseAfterExport").Invoke(null,new object[]{false});
        object[] saveError={null};Check((bool)preferences.GetMethod("Save").Invoke(null,saveError),"settings_fixture_saved");
        string settingsPath=(string)preferences.GetProperty("FilePath").GetValue(null,null),settingsBefore=File.ReadAllText(settingsPath);
        using(var settings=(Form)Activator.CreateInstance(app.GetType("AskEverywhere.SettingsForm",true)))
        {
            settings.Show();Application.DoEvents();Control toggle=null,label=null;
            foreach(Control panel in ((Control)Field(settings,"generalPage")).Controls)
                foreach(Control control in panel.Controls)
                {
                    if(control.GetType().Name=="Switch")toggle=control;
                    if(control is Label&&control.Cursor==Cursors.Hand)label=control;
                }
            bool correct=true;
            for(int i=0;i<6;i++)
            {
                Click(toggle,new Point(12,12),false,i%2==1);
                correct&=(bool)preferences.GetProperty("CloseAfterExport").GetValue(null,null)==(i%2==0);
            }
            for(int i=0;i<3;i++)
            {
                Click(label,new Point(12,12),false,i%2==1);
                correct&=(bool)preferences.GetProperty("CloseAfterExport").GetValue(null,null)==(i%2==0);
            }
            Check(correct,"settings_switch_and_label_receive_every_click");
            Check(File.ReadAllText(settingsPath)==settingsBefore&&(bool)Field(settings,"pendingSave"),"rapid_settings_clicks_defer_encryption_and_disk_writes");
            settings.Close();
        }
        preferences.GetMethod("SetCloseAfterExport").Invoke(null,new object[]{false});preferences.GetMethod("Load").Invoke(null,null);
        Check((bool)preferences.GetProperty("CloseAfterExport").GetValue(null,null),"closing_settings_flushes_latest_switch_state");
        Type cardType=app.GetType("AskEverywhere.ResultCard",true);
        using(var card=(Form)Activator.CreateInstance(cardType,new object[]{Enum.Parse(app.GetType("AskEverywhere.ResultKind",true),"Extraction"),"test",null}))
        {
            card.Show();Application.DoEvents();var button=(Control)Field(card,"translate");
            int changes=0;bool previous=false;
            for(int i=0;i<6;i++)
            {
                Click(button,new Point(12,12),true,i%2==1);
                bool current=(bool)cardType.GetProperty("CloudTranslation").GetValue(card,null);
                if(previous!=current)changes++;previous=current;
            }
            Check(changes==6,"card_mode_receives_every_native_click");card.Close();
        }
        Type previewType=app.GetType("AskEverywhere.CapturePreviewForm",true);
        using(var image=new Bitmap(2400,1600))
        using(var preview=(Form)Activator.CreateInstance(previewType,new object[]{image,new Rectangle(50,50,1200,800),new Action(()=>{})}))
        {
            preview.Show();Application.DoEvents();object toolbar=Field(preview,"toolbar");
            int before=(int)Field(preview,"composedFrames");var watch=Stopwatch.StartNew();
            for(int i=0;i<20;i++)toolbarType.GetProperty("CloudTranslation").SetValue(toolbar,i%2==0,null);
            watch.Stop();int frames=(int)Field(preview,"composedFrames")-before;
            Console.WriteLine("mode_switch_20_ms="+watch.Elapsed.TotalMilliseconds.ToString("0.00")+" full_image_compositions="+frames);
            Check(frames==0,"mode_only_switch_reuses_image_frame");preview.Close();
        }
        Type selectionType=app.GetType("AskEverywhere.SelectionForm",true);
        Rectangle screen=new Rectangle(0,0,1200,900),selected=new Rectangle(100,100,800,500);
        using(var image=new Bitmap(screen.Width,screen.Height))
        {
            using(var g=Graphics.FromImage(image))g.Clear(Color.White);
            using(var selection=(Form)Activator.CreateInstance(selectionType,new object[]{screen,(Bitmap)image.Clone(),new List<Rectangle>{selected},new Point(300,300),selected}))
            {
                selection.Show();Application.DoEvents();
                Call(selection,"OnMouseDownHandler",selection,new MouseEventArgs(MouseButtons.Left,1,300,300,0));
                Call(selection,"OnMouseUpHandler",selection,new MouseEventArgs(MouseButtons.Left,1,300,300,0));
                var annotations=(IList)Field(selection,"annotations");
                Type annotationType=selectionType.GetNestedType("Annotation",BindingFlags.NonPublic),kindType=selectionType.GetNestedType("AnnoTool",BindingFlags.NonPublic);
                string[] kinds={"Rectangle","Ellipse","Arrow","Brush","Mosaic"};
                for(int i=0;i<12;i++)
                {
                    object annotation=Activator.CreateInstance(annotationType,true);string kind=kinds[i%kinds.Length];
                    Set(annotation,"Kind",Enum.Parse(kindType,kind));Set(annotation,"Width",3);Set(annotation,"Color",i%2==0?Color.Red:Color.Blue);
                    Point start=new Point(30+i*17,50+i*9),end=new Point(start.X+90,start.Y+70);
                    if(i==11){start=new Point(-10,-10);end=new Point(80,60);}
                    if(i==9){start=new Point(-15,selected.Height-30);end=new Point(75,selected.Height+40);}
                    Set(annotation,"Start",start);Set(annotation,"End",end);Set(annotation,"Rect",new Rectangle(start,new Size(90,70)));
                    Set(annotation,"Points",new List<Point>{start,new Point(start.X+45,start.Y+5),end});annotations.Add(annotation);
                }
                Call(selection,"PresentArea",selection.ClientRectangle);
                var toolbar=(Form)Field(selection,"toolbar");var slot=(Rectangle)Call(toolbar,"SlotBounds",12);
                int fullInvalidations=0;selection.Invalidated+=(s,e)=>{if(e.InvalidRect==selection.ClientRectangle)fullInvalidations++;};
                var watch=Stopwatch.StartNew();
                double actionMs=0,maxActionMs=0;
                bool received=true,pixelsMatch=true;
                for(int i=0;i<12;i++)
                {
                    var actionWatch=Stopwatch.StartNew();
                    Click(toolbar,new Point(slot.Left+slot.Width/2,slot.Top+slot.Height/2),false,i%2==1);
                    actionWatch.Stop();actionMs+=actionWatch.Elapsed.TotalMilliseconds;maxActionMs=Math.Max(maxActionMs,actionWatch.Elapsed.TotalMilliseconds);
                    received&=annotations.Count==11-i;
                    byte[] partial=Pixels(Field(selection,"canvasSurface"));
                    Call(selection,"PresentArea",selection.ClientRectangle);
                    pixelsMatch&=Equal(partial,Pixels(Field(selection,"canvasSurface")));
                }
                watch.Stop();Console.WriteLine("undo_12_with_pixel_comparison_ms="+watch.Elapsed.TotalMilliseconds.ToString("0.00"));
                Console.WriteLine("undo_12_action_ms="+actionMs.ToString("0.00")+" maximum_single_undo_ms="+maxActionMs.ToString("0.00"));
                Check(received,"every_undo_click_removes_one_mark");Check(pixelsMatch,"partial_undo_matches_full_composition_for_all_tools");
                Check(fullInvalidations==0,"undo_does_not_invalidate_entire_screen");selection.Close();
            }
        }
        return failures==0?0:1;
    }
}
