using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class TranslationSafetySmoke
{
    const BindingFlags Any=BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    [DllImport("opustranslate.dll",CallingConvention=CallingConvention.Cdecl,CharSet=CharSet.Unicode)]
    static extern IntPtr OpusLoad(string encoder,string decoder,int threads);
    [DllImport("opustranslate.dll",CallingConvention=CallingConvention.Cdecl)] static extern void OpusFree(IntPtr handle);
    [DllImport("opustranslate.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int OpusTranslateBatchCancelable(IntPtr handle,long[] input,int[] lengths,int count,int stride,int pad,int eos,int max,int[] output,int[] outputLengths,IntPtr flag);
    static int checks;
    static void Check(bool ok,string message){checks++;if(!ok)throw new Exception(message);}
    static void Pump(Task task){var watch=Stopwatch.StartNew();while(!task.IsCompleted){Application.DoEvents();Thread.Sleep(5);if(watch.ElapsedMilliseconds>15000)throw new Exception("UI task timeout");}task.GetAwaiter().GetResult();}
    [STAThread]
    static int Main()
    {
        Console.OutputEncoding=new UTF8Encoding(false);Application.EnableVisualStyles();Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        var app=Assembly.LoadFrom("AskAnywhere.exe");var translator=app.GetType("AskEverywhere.LocalTranslator",true);
        translator.GetMethod("Prewarm").Invoke(null,null);
        object engine=translator.GetField("engine",Any).GetValue(null);
        Check(engine!=null,"model did not load");
        var handleField=engine.GetType().GetField("handle",Any);IntPtr handle=(IntPtr)handleField.GetValue(engine);
        var batch=engine.GetType().GetMethod("TranslateBatch");
        const string technicalSource = "Open foofoo.txt and keep account_id_id unchanged. The record number is 00002020.";
        object technical = translator.GetMethod("Translate").Invoke(null, new object[] { technicalSource, CancellationToken.None });
        string technicalText = (string)technical.GetType().GetProperty("Text").GetValue(technical, null);
        Check(technicalText.Contains("foofoo.txt") && technicalText.Contains("account_id_id") && technicalText.Contains("00002020"),
            "local translation changed a file name, identifier, or record number");
        var logs=new StringWriter();var listener=new TextWriterTraceListener(logs);Trace.Listeners.Add(listener);
        try
        {
            string repeated="The selected image is saved in the current folder.";
            var result=(string[])batch.Invoke(engine,new object[]{new List<string>{repeated,repeated,repeated},CancellationToken.None});
            Trace.Flush();
            Check(!string.IsNullOrWhiteSpace(result[0])&&result[0]==result[1]&&result[0]==result[2],"duplicate output mapping failed");
            Check(logs.ToString().Contains("requested=3 unique_pending=1"),"duplicates were decoded more than once");
        }
        finally{Trace.Listeners.Remove(listener);listener.Dispose();}
        object gate=translator.GetField("syncRoot",Any).GetValue(null);
        using(var held=new ManualResetEventSlim())using(var release=new ManualResetEventSlim())
        using(var cancel=new CancellationTokenSource())
        {
            var holder=Task.Run(()=>{lock(gate){held.Set();release.Wait();}});held.Wait();
            try
            {
                var clock=Stopwatch.StartNew();
                Check((bool)translator.GetProperty("IsLoaded").GetValue(null,null),"loaded snapshot wrong");
                translator.GetMethod("TrimIfIdle").Invoke(null,new object[]{Environment.TickCount,0});
                Check(clock.ElapsedMilliseconds<150,"UI state/trim waited for inference lock");
                Console.WriteLine("ui_lock_probe_ms="+clock.ElapsedMilliseconds);
                var queued=(Task)translator.GetMethod("TranslateAsync").Invoke(null,new object[]{"A fresh queued sentence should cancel before inference.",cancel.Token});
                cancel.Cancel();bool canceled=false;try{queued.GetAwaiter().GetResult();}catch(OperationCanceledException){canceled=true;}
                Check(canceled,"queued translation ignored cancellation");
            }
            finally{release.Set();holder.GetAwaiter().GetResult();}
        }
        long[] input=(long[])engine.GetType().GetMethod("Encode",Any).Invoke(engine,new object[]{string.Join(" ",new string[40]).Replace(" ","The selected image contains a long paragraph about software development. ")});
        IntPtr flag=Marshal.AllocHGlobal(4);Task<int> running=null;
        try
        {
            Marshal.WriteInt32(flag,1);
            int rc=OpusTranslateBatchCancelable(handle,input,new[]{input.Length},1,input.Length,65000,0,192,new int[192],new int[1],flag);
            Check(rc==-10,"pre-canceled native request was not rejected");
            Marshal.WriteInt32(flag,0);
            using(var entered=new ManualResetEventSlim())
            {
                running=Task.Run(()=>{entered.Set();return OpusTranslateBatchCancelable(handle,input,new[]{input.Length},1,input.Length,65000,0,192,new int[192],new int[1],flag);});
                entered.Wait();Thread.Sleep(30);var latency=Stopwatch.StartNew();Marshal.WriteInt32(flag,1);
                Check(running.Wait(10000)&&running.Result==-10,"native decoder ignored in-flight cancellation");
                Console.WriteLine("native_cancel_observed_ms="+latency.ElapsedMilliseconds);
            }
        }
        finally{if(running==null||running.IsCompleted)Marshal.FreeHGlobal(flag);}
        string encoder=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"translator","en-zh","encoder_model_quantized.onnx");
        IntPtr broken=OpusLoad(encoder,encoder,2);
        Check(broken!=IntPtr.Zero,"fault-injection session did not load");
        string failed="A failed native inference must never be stored as a partial translation.";
        try
        {
            handleField.SetValue(engine,broken);bool failedClearly=false;
            try{batch.Invoke(engine,new object[]{new List<string>{failed},CancellationToken.None});}
            catch(TargetInvocationException ex){failedClearly=ex.InnerException is InvalidOperationException;}
            Check(failedClearly,"decoder failure was silently returned as successful text");
            object[] arguments={failed,null};
            Check(!(bool)translator.GetMethod("TryRemember",Any).Invoke(null,arguments),"failed inference entered sentence cache");
        }
        finally{handleField.SetValue(engine,handle);OpusFree(broken);}
        // Exercise the actual text-paste translation path with a known cached result.
        string source="Please translate the selected paragraph.";
        string expanded=string.Join("\n",System.Linq.Enumerable.Repeat("完整译文必须保留，不能裁掉最后一行。",45));
        translator.GetMethod("Remember",Any).Invoke(null,new object[]{source,expanded});
        var previewType=app.GetType("AskEverywhere.CapturePreviewForm",true);
        using(var bitmap=new Bitmap(100,30))
        using(var preview=(Form)Activator.CreateInstance(previewType,new object[]{bitmap,new Rectangle(80,80,100,30),new Action(()=>{}),null,source}))
        {
            preview.Show();Application.DoEvents();Pump((Task)previewType.GetMethod("TranslateAsync").Invoke(preview,null));
            var translated=(Bitmap)previewType.GetField("translatedImage",Any).GetValue(preview);
            Check(translated!=null&&translated.Height>bitmap.Height,"translated text still clipped to original height");
            Size full=((Rectangle)previewType.GetProperty("ImageBounds").GetValue(preview,null)).Size;
            Check(full==translated.Size,"expanded text presentation dimensions wrong");
            Pump((Task)previewType.GetMethod("TranslateAsync").Invoke(preview,null));
            Check(((Rectangle)previewType.GetProperty("ImageBounds").GetValue(preview,null)).Size==bitmap.Size,"restored text dimensions wrong");
            preview.Close();
        }
        translator.GetMethod("Release").Invoke(null,null);
        Console.WriteLine("translation_safety_assertions="+checks);return 0;
    }
}
