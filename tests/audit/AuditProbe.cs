using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class AuditProbe
{
    static readonly BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static Assembly app;
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    static Type T(string name) { return app.GetType("AskEverywhere." + name, true); }
    static object Field(object target, string name) { return target.GetType().GetField(name, Any).GetValue(target); }
    static object Call(object target, string name, params object[] args) { return target.GetType().GetMethod(name, Any).Invoke(target, args); }
    static object Static(string type, string name, params object[] args) { return T(type).GetMethod(name, Any).Invoke(null, args); }
    static void Pump(int ms) { var w = Stopwatch.StartNew(); do { Application.DoEvents(); Thread.Sleep(5); } while (w.ElapsedMilliseconds < ms); }
    static void Finish(Task task) { var w = Stopwatch.StartNew(); while (!task.IsCompleted && w.ElapsedMilliseconds < 15000) Pump(10); if (!task.IsCompleted) throw new Exception("probe timed out"); if (task.IsFaulted) throw task.Exception; }
    static Form Preview(string source) { return (Form)Activator.CreateInstance(T("CapturePreviewForm"), new object[] { new Bitmap(400, 160), new Rectangle(30, 30, 400, 160), new Action(() => {}), null, source }); }

    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Application.EnableVisualStyles();
        app = Assembly.LoadFrom("AskAnywhere.exe");
        using (var context = new ApplicationContext())
        {
            EventHandler run = null;
            run = (s, e) => {
                Application.Idle -= run;
                foreach (Action check in new Action[] { AnnotationMove, DetachedAsk, OriginalContext, SelectionGeneration, PortableSecret, StreamCancellation, LoopbackCancellation, StreamTruncation, TranslationUiLock, CodeWidth, ProtectedTermCorruption, GhostArtifacts, FallbackEngineIdle })
                {
                    try { check(); }
                    catch (Exception ex) { Console.WriteLine("PROBE_ERROR " + check.Method.Name + " " + ex.GetBaseException()); }
                }
                context.ExitThread();
            };
            Application.Idle += run;
            Application.Run(context);
        }
        return 0;
    }

    static void AnnotationMove()
    {
        var rect = new Rectangle(100, 100, 400, 250);
        using (var form = (Form)Activator.CreateInstance(T("SelectionForm"), new object[] {
            new Rectangle(0, 0, 800, 600), new Bitmap(800, 600), new List<Rectangle> { rect }, new Point(150, 150), rect }))
        {
            form.Show(); Pump(25);
            Call(form, "ApplySelection", rect);
            var tool = T("SelectionForm").GetNestedType("AnnoTool", Any);
            Call(form, "SelectTool", Enum.Parse(tool, "Mosaic"));
            Call(form, "OnMouseDownHandler", form, new MouseEventArgs(MouseButtons.Left, 1, 180, 170, 0));
            Call(form, "OnMouseMoveHandler", form, new MouseEventArgs(MouseButtons.Left, 0, 260, 230, 0));
            Call(form, "OnMouseUpHandler", form, new MouseEventArgs(MouseButtons.Left, 1, 260, 230, 0));
            int before = ((IList)Field(form, "annotations")).Count;
            Call(form, "OnKeyDownHandler", form, new KeyEventArgs(Keys.Right));
            int after = ((IList)Field(form, "annotations")).Count;
            Console.WriteLine("ANNOTATION_MOVE before=" + before + " after=" + after + " selection=" + Field(form, "selection"));
            form.Close();
        }
    }

    static void DetachedAsk()
    {
        var preview = Preview("The original text is here.");
        preview.Show(); Finish((Task)Call(preview, "ExtractAsync")); Pump(30);
        var card = (Form)Field(preview, "attachedCard");
        Call(card, "Detach");
        preview.Close(); preview.Dispose(); Pump(20);
        var button = (Control)Field(card, "ask");
        try { typeof(Control).GetMethod("OnClick", Any).Invoke(button, new object[] { EventArgs.Empty }); Console.WriteLine("DETACHED_ASK no error"); }
        catch (Exception ex) { Console.WriteLine("DETACHED_ASK preview_disposed=" + preview.IsDisposed + " card_alive=" + !card.IsDisposed + " exception=" + ex.GetBaseException().GetType().Name + " message=" + ex.GetBaseException().Message); }
        card.Close(); card.Dispose();
    }

    static void OriginalContext()
    {
        const string source = "The original English text.";
        using (var preview = Preview(source))
        {
            preview.Show(); Finish((Task)Call(preview, "ExtractAsync")); Pump(20);
            object card = Field(preview, "attachedCard");
            Call(card, "SetTranslatedResult", source, "原始英文的译文", "translation");
            Call(preview, "OpenTextQuestion", card);
            string changed = (string)preview.GetType().GetProperty("SourceText", Any).GetValue(preview, null);
            Finish((Task)Call(preview, "ExtractAsync"));
            object next = Field(preview, "attachedCard");
            string reextract = (string)next.GetType().GetProperty("ResultText", Any).GetValue(next, null);
            Console.WriteLine("ORIGINAL_CONTEXT original=" + source + " SourceText=" + changed + " reextract=" + reextract);
            preview.Close();
        }
    }

    static void SelectionGeneration()
    {
        var tray = (ApplicationContext)Activator.CreateInstance(T("TrayContext"));
        try
        {
            Call(tray, "StartSelection");
            Call(tray, "EndSelection", null, Rectangle.Empty, Enum.Parse(T("CaptureAction"), "Preview"));
            Call(tray, "StartSelection");
            int before = ((IList)Field(tray, "selections")).Count;
            Pump(220);
            int after = ((IList)Field(tray, "selections")).Count;
            Console.WriteLine("SELECTION_GENERATION new_overlays_before=" + before + " after_old_fade=" + after + " selecting=" + Field(tray, "selecting"));
        }
        finally { Call(tray, "ExitThreadCore"); tray.Dispose(); Pump(150); }
    }

    static void PortableSecret()
    {
        const string dummy = "sk-audit-synthetic-key-no-real-secret";
        string sealedText = (string)Static("AppPreferences", "Seal", dummy);
        byte[] combined = Convert.FromBase64String(sealedText.Substring(3));
        byte[] literal = { 0x4A,0x91,0x2F,0xE8,0x63,0xBD,0x05,0x7C,0x1E,0xA4,0x58,0xD2,0x39,0x8F,0xC6,0x11,0x77,0x30,0xB5,0xE1,0x92,0x4D,0x08,0xFA,0x6E,0x23,0xC9,0x54,0x87,0xDF,0x16,0xAC };
        using (var aes = Aes.Create())
        {
            aes.Key = literal;
            var iv = new byte[16]; Buffer.BlockCopy(combined, 0, iv, 0, 16); aes.IV = iv;
            using (var decrypt = aes.CreateDecryptor())
            {
                string recovered = Encoding.UTF8.GetString(decrypt.TransformFinalBlock(combined, 16, combined.Length - 16));
                Console.WriteLine("PORTABLE_SECRET recovered_from_public_literal=" + (recovered == dummy));
            }
        }
    }

    sealed class FakeHandler : HttpMessageHandler
    {
        readonly Stream stream;
        public FakeHandler(Stream stream) { this.stream = stream; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) }); }
    }

    sealed class StalledStream : Stream
    {
        public readonly TaskCompletionSource<int> Pending = new TaskCompletionSource<int>();
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken token) { return Pending.Task; }
        public override int Read(byte[] b, int o, int c) { return Pending.Task.Result; }
        public override void Flush() {}
        public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }

    static Task Send(Stream stream, CancellationToken token)
    {
        T("DeepSeekClient").GetField("client", Any).SetValue(null, new HttpClient(new FakeHandler(stream)) { Timeout = TimeSpan.FromMilliseconds(100) });
        return (Task)Static("DeepSeekClient", "SendStreamAsync", new { stream = true }, "dummy", null, token, Stopwatch.StartNew(), 0, "text/plain", 0, 0);
    }

    static void StreamCancellation()
    {
        using (var cancel = new CancellationTokenSource())
        {
            var stream = new StalledStream();
            var task = Send(stream, cancel.Token);
            Pump(50); cancel.Cancel(); Pump(500);
            Console.WriteLine("STREAM_CANCEL canceled=" + cancel.IsCancellationRequested + " task_completed_500ms_later=" + task.IsCompleted);
            stream.Pending.TrySetResult(0); Finish(task);
            Console.WriteLine("STREAM_CANCEL after_release_task_status=" + task.Status);
        }
    }

    static void StreamTruncation()
    {
        const string partial = "data: {\"choices\":[{\"delta\":{\"content\":\"Only half an answer\"}}]}\n\n";
        Task task = Send(new MemoryStream(Encoding.UTF8.GetBytes(partial)), CancellationToken.None);
        Finish(task);
        object answer = task.GetType().GetProperty("Result").GetValue(task, null);
        Console.WriteLine("STREAM_TRUNCATION status=" + task.Status + " accepted_text=" + Field(answer, "Text"));
    }

    sealed class LoopbackRedirect : DelegatingHandler
    {
        readonly Uri uri;
        public LoopbackRedirect(Uri uri) : base(new HttpClientHandler { UseProxy = false }) { this.uri = uri; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { request.RequestUri = uri; return base.SendAsync(request, token); }
    }

    static void LoopbackCancellation()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var release = new TaskCompletionSource<bool>();
        var ready = new ManualResetEventSlim(false);
        Task server = Task.Run(async () => {
            using (TcpClient tcp = await listener.AcceptTcpClientAsync())
            using (NetworkStream stream = tcp.GetStream())
            {
                byte[] headers = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, 0, headers.Length); await stream.FlushAsync(); ready.Set();
                await release.Task;
            }
        });
        using (var cancel = new CancellationTokenSource())
        using (var client = new HttpClient(new LoopbackRedirect(new Uri("http://127.0.0.1:" + port + "/"))) { Timeout = TimeSpan.FromMilliseconds(300) })
        {
            T("DeepSeekClient").GetField("client", Any).SetValue(null, client);
            var task = (Task)Static("DeepSeekClient", "SendStreamAsync", new { stream = true }, "dummy", null, cancel.Token, Stopwatch.StartNew(), 0, "text/plain", 0, 0);
            var watch = Stopwatch.StartNew(); while (!ready.IsSet && watch.ElapsedMilliseconds < 3000) Pump(10);
            Pump(30); cancel.Cancel(); Pump(700);
            Console.WriteLine("LOOPBACK_CANCEL headers_sent=" + ready.IsSet + " task_completed_700ms_after_cancel=" + task.IsCompleted + " client_timeout_ms=300");
            release.TrySetResult(true);
            try { Finish(task); } catch (Exception ex) { Console.WriteLine("LOOPBACK_CANCEL cleanup=" + ex.GetBaseException().GetType().Name); }
        }
        listener.Stop(); Finish(server); ready.Dispose();
    }

    static void TranslationUiLock()
    {
        Static("LocalTranslator", "Prewarm");
        var text = new StringBuilder();
        for (int i = 0; i < 32; i++) text.AppendLine("The interface must remain responsive while the background worker translates this detailed message number " + i + " about the current performance measurement.");
        object gate = T("LocalTranslator").GetField("syncRoot", Any).GetValue(null);
        Task worker = Task.Run(() => Static("LocalTranslator", "Translate", text.ToString(), CancellationToken.None));
        var wait = Stopwatch.StartNew(); bool locked = false;
        while (!worker.IsCompleted && wait.ElapsedMilliseconds < 2000)
        {
            if (Monitor.TryEnter(gate)) { Monitor.Exit(gate); Thread.Sleep(2); }
            else { locked = true; break; }
        }
        var watch = Stopwatch.StartNew();
        Static("LocalTranslator", "TrimIfIdle", Environment.TickCount, 90000);
        Console.WriteLine("TRANSLATOR_UI_LOCK worker_holds_lock=" + locked + " synchronous_idle_sweep_block_ms=" + watch.ElapsedMilliseconds);
        Finish(worker); Static("LocalTranslator", "Release");
    }

    static void CodeWidth()
    {
        string line = "const payload = \"" + new string('W', 200) + "\"; // END_MARKER";
        using (var bitmap = (Bitmap)Static("MarkdownView", "RenderToBitmap", "```javascript\n" + line + "\n```"))
        using (var font = new Font("Consolas", 9f))
        {
            int required = (int)Static("TextCard", "MeasureWidth", line, font);
            bitmap.Save("audit-long-code.png");
            Console.WriteLine("CODE_WIDTH bitmap_width=" + bitmap.Width + " required_line_width=" + required + " line_wrap=false");
        }
    }

    static void ProtectedTermCorruption()
    {
        const string source = "Open foofoo.txt and keep account_id_id unchanged.";
        object result = Static("LocalTranslator", "Translate", source, CancellationToken.None);
        string translated = (string)result.GetType().GetProperty("Text", Any).GetValue(result, null);
        Console.WriteLine("PROTECTED_TERMS source=" + source + " translated=" + translated);
        Console.WriteLine("POSTPROCESS_NUMBER input=20202020 output=" + Static("LocalTranslator", "CleanChineseOutput", "20202020"));
        Static("LocalTranslator", "Release");
    }

    static Bitmap ReadScreen(Form form)
    {
        form.Update(); DwmFlush();
        var shot = new Bitmap(form.ClientSize.Width, form.ClientSize.Height);
        using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(form.PointToScreen(Point.Empty), Point.Empty, shot.Size);
        return shot;
    }

    static void GhostArtifacts()
    {
        var area = new Rectangle(120, 120, 640, 420);
        var left = new Rectangle(160, 180, 160, 120);
        var right = new Rectangle(440, 240, 200, 140);
        var image = new Bitmap(640, 420);
        using (var g = Graphics.FromImage(image)) g.Clear(Color.Gray);
        using (var form = (Form)Activator.CreateInstance(T("SelectionForm"), new object[] { area, image, new List<Rectangle> { left, right }, new Point(200, 220), left }))
        {
            form.Show(); Pump(20);
            typeof(Control).GetMethod("OnMouseMove", Any).Invoke(form, new object[] { new MouseEventArgs(MouseButtons.None, 0, 80, 100, 0) });
            form.Update();
            typeof(Control).GetMethod("OnMouseMove", Any).Invoke(form, new object[] { new MouseEventArgs(MouseButtons.None, 0, 360, 160, 0) });
            form.Update();
            typeof(Control).GetMethod("OnMouseLeave", Any).Invoke(form, new object[] { EventArgs.Empty });
            using (var before = ReadScreen(form))
            {
                form.Invalidate();
                using (var after = ReadScreen(form))
                {
                    int count = 0, leftX = 640, rightX = -1, top = 420, bottom = -1;
                    using (var diff = new Bitmap(640, 420))
                    {
                        for (int y = 0; y < 420; y++) for (int x = 0; x < 640; x++) if (before.GetPixel(x,y) != after.GetPixel(x,y))
                        { count++; leftX = Math.Min(leftX,x); rightX = Math.Max(rightX,x); top = Math.Min(top,y); bottom = Math.Max(bottom,y); diff.SetPixel(x,y,Color.Red); }
                        diff.Save("audit-ghost-diff.png");
                    }
                    before.Save("audit-ghost-before.png"); after.Save("audit-ghost-after.png");
                    Console.WriteLine("GHOST differing_pixels=" + count + " bbox=" + Rectangle.FromLTRB(leftX, top, rightX + 1, bottom + 1));
                }
            }
            form.Close();
        }
    }

    static void FallbackEngineIdle()
    {
        var image = new Bitmap(500, 180);
        using (var g = Graphics.FromImage(image))
        using (var font = new Font("Arial", 20f)) { g.Clear(Color.White); g.DrawString("Fallback engine lifetime", font, Brushes.Black, 15, 30); }
        Static("VisualBlockDetector", "Capture", image, Point.Empty);
        object before = T("OcrEngine").GetField("engine", Any).GetValue(null);
        int future = unchecked(Environment.TickCount + 180000);
        Static("LocalTranslator", "TrimIfIdle", future, 90000);
        Static("PaddleOcr", "TrimIfIdle", future, 90000);
        object after = T("OcrEngine").GetField("engine", Any).GetValue(null);
        Console.WriteLine("FALLBACK_IDLE loaded=" + (before != null) + " same_engine_after_180s_idle_sweep=" + ReferenceEquals(before, after));
        ((IDisposable)after).Dispose();
    }
}
