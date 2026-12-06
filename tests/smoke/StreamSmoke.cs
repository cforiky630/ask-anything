using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static class StreamSmoke
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
    private const string Delta = "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"}}]}\r\n\r\n";
    private const string Done = "data: [DONE]\r\n\r\n";
    private static Type deepSeek;
    private enum SelectionTiming { None, BeforeOpening, AfterOpening, SourceClosed }

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        deepSeek = app.GetType("AskEverywhere.DeepSeekClient", true);
        try
        {
            CheckResponses();
            Console.WriteLine("stream completion and partial answers ok");
            CheckStalledResponse(HttpStatusCode.OK, false);
            CheckStalledResponse(HttpStatusCode.OK, true);
            CheckStalledResponse(HttpStatusCode.BadGateway, true);
            CheckQuestionCard(app);
            Console.WriteLine("question card state ok");
            CheckOcrQuestionScope(app, SelectionTiming.BeforeOpening);
            CheckOcrQuestionScope(app, SelectionTiming.BeforeOpening, includeFullText: true);
            CheckOcrQuestionScope(app, SelectionTiming.None);
            CheckOcrQuestionScope(app, SelectionTiming.SourceClosed);
            CheckOcrQuestionScope(app, SelectionTiming.AfterOpening);
            Console.WriteLine("OCR question scope ok");
            CheckTranslatedQuestion(app, openBeforeTranslation: false);
            CheckTranslatedQuestion(app, openBeforeTranslation: true);
            Console.WriteLine("translated question preserved the original source");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetType().FullName + ": " + ex.Message);
            Console.Error.WriteLine(ex.StackTrace);
            return 1;
        }
    }

    private static void CheckOcrQuestionScope(Assembly app, SelectionTiming timing, bool includeFullText = false)
    {
        const string first = "HELLO WORLD";
        const string second = "SECOND LINE";
        var bounds = new Rectangle(20, 30, 440, 160);
        var image = new Bitmap(bounds.Width, bounds.Height);
        using (Graphics graphics = Graphics.FromImage(image))
        using (var font = new Font("Arial", 29, FontStyle.Bold))
        {
            graphics.Clear(Color.White);
            graphics.DrawString(first, font, Brushes.Black, 10, 10);
            graphics.DrawString(second, font, Brushes.Black, 10, 82);
        }
        using (Form preview = CreatePreview(app, image, bounds, null))
        {
            Form card = ExtractCard(preview);
            var view = (RichTextBox)ReadField(card, "view");
            string firstLine = view.Text.Split('\n')[0].Trim();
            Check(firstLine.Contains("HELLO") && view.Text.Contains("SECOND"), "OCR fixture did not recognize both lines: " + view.Text);
            int start = view.Text.IndexOf(firstLine, StringComparison.Ordinal);
            if (timing == SelectionTiming.BeforeOpening || timing == SelectionTiming.SourceClosed)
                view.Select(start, firstLine.Length);

            Form bar = OpenCardQuestion(preview, card);
            if (timing == SelectionTiming.AfterOpening)
            {
                card.Activate();
                view.Focus();
                view.Select(start, firstLine.Length);
                ((TextBox)ReadField(bar, "question")).Focus();
                Application.DoEvents();
            }
            FieldInfo checkboxField = bar.GetType().GetField("includeFullText", PrivateInstance);
            var checkbox = checkboxField == null ? null : (CheckBox)checkboxField.GetValue(bar);
            bool select = timing != SelectionTiming.None;
            bool expectedCheckbox = checkbox != null && checkbox.Visible == select && !checkbox.Checked;
            if (includeFullText)
            {
                Check(expectedCheckbox, "full-text opt-in did not start unchecked");
                checkbox.Checked = true;
            }
            // Once the bar has the selection, loss of the original card must not widen the request.
            if (timing == SelectionTiming.SourceClosed) card.Close();

            string prompt = SubmitTextQuestion(bar);
            Check(prompt.Contains(firstLine) && prompt.Contains("SECOND") == (!select || includeFullText),
                select && !includeFullText ? "selected OCR question sent more than the selected line: " + timing :
                "full-text OCR question did not include both lines");
            Check(expectedCheckbox, "full-text opt-in did not reflect the question scope");
        }
    }

    private static void CheckTranslatedQuestion(Assembly app, bool openBeforeTranslation)
    {
        const string first = "First original line";
        const string second = "Second original line";
        const string original = first + "\n" + second;
        const string translation = "第一行的译文";
        var bounds = new Rectangle(20, 30, 440, 160);
        using (Form preview = CreatePreview(app, new Bitmap(bounds.Width, bounds.Height), bounds, original))
        {
            Form card = ExtractCard(preview);
            Form bar = openBeforeTranslation ? OpenCardQuestion(preview, card) : null;
            // Set the state produced when only the first line is translated, without loading a model.
            card.GetType().GetMethod("SetTranslatedResult").Invoke(card, new object[] { original, translation, "选段 · 本地翻译" });
            if (bar == null) bar = OpenCardQuestion(preview, card);
            string prompt = SubmitTextQuestion(bar);
            Check(prompt.Contains(translation) && !prompt.Contains(first) && !prompt.Contains(second),
                "translated question did not use the displayed text");
            Check((string)preview.GetType().GetProperty("SourceText").GetValue(preview, null) == original,
                "asking from a partial translation replaced the preview's original text");
            var extracted = (RichTextBox)ReadField(ExtractCard(preview), "view");
            Check(extracted.Text.Replace("\r\n", "\n") == original, "extracting again did not restore both original lines");
        }
    }

    private static Form CreatePreview(Assembly app, Bitmap image, Rectangle bounds, string source)
    {
        Type type = app.GetType("AskEverywhere.CapturePreviewForm", true);
        var preview = (Form)(source == null
            ? Activator.CreateInstance(type, new object[] { image, bounds, new Action(() => {}) })
            : Activator.CreateInstance(type, new object[] { image, bounds, new Action(() => {}), null, source }));
        preview.Show();
        Application.DoEvents();
        return preview;
    }

    private static Form ExtractCard(Form preview)
    {
        var task = (Task)preview.GetType().GetMethod("ExtractAsync").Invoke(preview, null);
        PumpUntil(() => task.IsCompleted, "extraction card");
        task.GetAwaiter().GetResult();
        return (Form)ReadField(preview, "attachedCard");
    }

    private static Form OpenCardQuestion(Form preview, Form card)
    {
        Click((Control)ReadField(card, "ask"));
        var bar = (Form)ReadField(preview, "questionBar");
        Check(bar != null && bar.Visible, "card's question button did not open the bar");
        return bar;
    }

    private static string SubmitTextQuestion(Form bar)
    {
        const string question = "Explain the text.";
        var response = new ResponseHandler(Delta + Finish("stop") + Done);
        using (var http = new HttpMessageInvoker(response))
        {
            deepSeek.GetField("transport", PrivateStatic).SetValue(null, http);
            ((TextBox)ReadField(bar, "question")).Text = question;
            Click((Control)ReadField(bar, "send"));
            PumpUntil(() => response.RequestBody != null && !(bool)bar.GetType().GetProperty("Busy").GetValue(bar, null),
                "submitted text question");
            var json = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(response.RequestBody);
            var messages = (object[])json["messages"];
            var user = (Dictionary<string, object>)messages[messages.Length - 1];
            string prompt = user["content"] as string;
            Check((string)user["role"] == "user" && prompt != null && prompt.Contains(question),
                "submission did not send the user's text question");
            return prompt;
        }
    }

    private static object ReadField(object target, string name)
    {
        return target.GetType().GetField(name, PrivateInstance).GetValue(target);
    }

    private static void Click(Control control)
    {
        Check(control.Enabled && control.Visible, "cannot click " + control.AccessibleName);
        typeof(Control).GetMethod("OnClick", PrivateInstance).Invoke(control, new object[] { EventArgs.Empty });
        Application.DoEvents();
    }

    private static void PumpUntil(Func<bool> completed, string action)
    {
        var watch = Stopwatch.StartNew();
        while (!completed() && watch.ElapsedMilliseconds < 8000) { Application.DoEvents(); Thread.Sleep(5); }
        Check(completed(), "timed out waiting for " + action);
    }

    private static void CheckResponses()
    {
        var progress = new Deltas();
        string role = "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}\r\n\r\n";
        string empty = "data: {\"choices\":[{\"delta\":{\"content\":\"\"}}]}\r\n\r\n";
        using (var http = Stub(": keep-alive\r\n" + role + empty + Delta + Finish("stop") + Done))
        {
            Task task = Send(http, progress, CancellationToken.None, TimeSpan.FromSeconds(5));
            Wait(task);
            task.GetAwaiter().GetResult();
            object result = task.GetType().GetProperty("Result").GetValue(task, null);
            Check((string)result.GetType().GetField("Text").GetValue(result) == "你好" && progress.Text.ToString() == "你好",
                "normal stream did not concatenate deltas correctly");
        }
        CheckIncomplete(Delta + Finish("stop"), "连接提前结束");
        CheckIncomplete(Delta + Finish("length") + Done, "长度上限");
        CheckIncomplete(Delta + Finish("aborted") + Done, "服务端提前结束");
        CheckIncomplete(Delta + "data: {invalid}\r\n\r\n" + Done, "无效");
        using (var http = Stub("data: {\"error\":{\"message\":\"Model Not Exist\"}}\r\n\r\n"))
            Check(Failure(Send(http, null, CancellationToken.None, TimeSpan.FromSeconds(5))).Message.Contains("Model Not Exist"),
                "stream error details were lost");
    }

    private static void CheckIncomplete(string body, string message)
    {
        using (var http = Stub(body))
        {
            Exception error = Failure(Send(http, null, CancellationToken.None, TimeSpan.FromSeconds(5)));
            Check(error.GetType().Name == "IncompleteAnswerException" && error.Message.Contains(message),
                "incomplete stream was not reported: " + error);
            Check((string)error.GetType().GetField("PartialText").GetValue(error) == "你好",
                "incomplete stream lost the partial answer");
        }
    }

    private static string Finish(string reason)
    {
        return "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"" + reason + "\"}],\"usage\":{\"total_tokens\":9}}\r\n\r\n";
    }

    // Use the real HTTP handler so cancellation is checked on the .NET Framework socket.
    private static void CheckStalledResponse(HttpStatusCode status, bool deadline)
    {
        Console.WriteLine("checking stalled response " + (int)status + ", deadline=" + deadline);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var address = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/");
            var handler = new LoopbackHandler(address);
            using (var http = new HttpMessageInvoker(handler))
            using (var cancel = new CancellationTokenSource())
            {
                Task<TcpClient> accept = listener.AcceptTcpClientAsync();
                Task request = Send(http, null, cancel.Token, TimeSpan.FromMilliseconds(deadline ? 1200 : 6000));
                Wait(accept, "accepting the loopback connection");
                using (TcpClient peer = accept.GetAwaiter().GetResult())
                using (NetworkStream stream = peer.GetStream())
                {
                    stream.ReadTimeout = 2000;
                    ReadRequest(stream);
                    const string partial = "data: {\"choices\":";
                    string body = deadline ? "" : partial.Length.ToString("X") + "\r\n" + partial + "\r\n";
                    byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 " + (int)status + " Test\r\n" +
                        "Content-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" + body);
                    stream.Write(response, 0, response.Length);
                    Task headersOrFailure = Task.WhenAny(handler.Headers.Task, request);
                    Wait(headersOrFailure, "receiving the response headers");
                    Check(handler.Headers.Task.IsCompleted, "request failed before receiving headers: " + request.Status);
                    if (!deadline)
                    {
                        Thread.Sleep(50);
                        cancel.Cancel();
                    }
                    Exception error = Failure(request);
                    Check(deadline ? error is TimeoutException : request.IsCanceled && error is OperationCanceledException,
                        "stalled response did not honor " + (deadline ? "the deadline: " : "cancellation: ") + error.GetType().Name);

                    // The server leaves the response open. The client must close the connection.
                    bool closed;
                    try { closed = stream.ReadByte() == -1; }
                    catch (IOException ex)
                    {
                        var socket = ex.InnerException as SocketException;
                        closed = socket != null && (socket.SocketErrorCode == SocketError.ConnectionReset ||
                            socket.SocketErrorCode == SocketError.ConnectionAborted);
                    }
                    Check(closed, "request ended while leaving the stalled connection open");
                }
            }
        }
        finally { listener.Stop(); }
    }

    private static void ReadRequest(Stream stream)
    {
        using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true))
        {
            const string lengthHeader = "Content-Length:";
            int length = 0;
            string line;
            while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                if (line.StartsWith(lengthHeader, StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(line.Substring(lengthHeader.Length));
            Check(length > 0 && reader.ReadBlock(new char[length], 0, length) == length, "missing test request body");
        }
    }

    private static void CheckQuestionCard(Assembly app)
    {
        Application.EnableVisualStyles();
        app.GetType("AskEverywhere.AppPreferences", true).GetMethod("SetApiKey").Invoke(null, new object[] { "test-key" });
        Type previewType = app.GetType("AskEverywhere.CapturePreviewForm", true);
        var bounds = new Rectangle(20, 30, 300, 120);
        using (var preview = (Form)Activator.CreateInstance(previewType,
            new object[] { new Bitmap(bounds.Width, bounds.Height), bounds, new Action(() => {}), null, "Sample text." }))
        using (var http = Stub(Delta))
        {
            deepSeek.GetField("transport", PrivateStatic).SetValue(null, http);
            preview.Show();
            Task ask = (Task)previewType.GetMethod("AskAsync").Invoke(preview, null);
            var watch = Stopwatch.StartNew();
            while (!ask.IsCompleted && watch.ElapsedMilliseconds < 3000) { Application.DoEvents(); Thread.Sleep(5); }
            Check(ask.IsCompleted, "question card did not finish");
            ask.GetAwaiter().GetResult();
            Application.DoEvents();
            object card = previewType.GetField("attachedCard", PrivateInstance).GetValue(preview);
            object bar = previewType.GetField("questionBar", PrivateInstance).GetValue(preview);
            Check((string)card.GetType().GetProperty("ResultText").GetValue(card, null) == "你好" &&
                ((string)card.GetType().GetProperty("Status").GetValue(card, null)).Contains("回答不完整") &&
                !(bool)bar.GetType().GetProperty("Busy").GetValue(bar, null), "card lost its partial text, status, or busy state");
        }
    }

    private static HttpMessageInvoker Stub(string body) { return new HttpMessageInvoker(new ResponseHandler(body)); }

    private static Task Send(HttpMessageInvoker http, IProgress<string> progress, CancellationToken cancel, TimeSpan timeout)
    {
        deepSeek.GetField("transport", PrivateStatic).SetValue(null, http);
        return (Task)deepSeek.GetMethod("SendStreamAsync", PrivateStatic).Invoke(null,
            new object[] { new { stream = true }, "test-key", progress, cancel, timeout, Stopwatch.StartNew(), 0, "text/plain", 0, 0 });
    }

    private static Exception Failure(Task task)
    {
        Wait(task);
        try { task.GetAwaiter().GetResult(); }
        catch (Exception ex) { return ex; }
        throw new InvalidOperationException("request unexpectedly succeeded");
    }

    private static void Wait(Task task, string action = "waiting for the request to exit")
    {
        Check(Task.WhenAny(task, Task.Delay(3500)).GetAwaiter().GetResult() == task, "timed out while " + action);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ResponseHandler : HttpMessageHandler
    {
        private readonly string body;
        public string RequestBody { get; private set; }
        public ResponseHandler(string body) { this.body = body; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            RequestBody = await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
        }
    }

    private sealed class LoopbackHandler : DelegatingHandler
    {
        private readonly Uri address;
        public readonly TaskCompletionSource<bool> Headers = new TaskCompletionSource<bool>();
        public LoopbackHandler(Uri address) : base(new HttpClientHandler { UseProxy = false }) { this.address = address; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            request.RequestUri = address;
            request.Headers.ExpectContinue = false;
            HttpResponseMessage response = await base.SendAsync(request, cancel).ConfigureAwait(false);
            Headers.TrySetResult(true);
            return response;
        }
    }

    private sealed class Deltas : IProgress<string>
    {
        public readonly StringBuilder Text = new StringBuilder();
        public void Report(string value) { Text.Append(value); }
    }
}
