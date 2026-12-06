using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static class CloudTranslationSmoke
{
    const BindingFlags Any=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
    static int checks;
    static void Check(bool ok,string message){Interlocked.Increment(ref checks);if(!ok)throw new Exception(message);}
    sealed class ProgressCapture:IProgress<string>{public string Message;public void Report(string value){Message=value;}}
    sealed class FakeHandler:HttpMessageHandler
    {
        public int Calls,Active,Maximum,DelayMs=25;public string Behavior="ok";
        public readonly HashSet<string> Nonces=new HashSet<string>();
        public readonly List<Dictionary<string,string>> Bodies=new List<Dictionary<string,string>>();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Interlocked.Increment(ref Calls);int active=Interlocked.Increment(ref Active);
            lock(Bodies){Maximum=Math.Max(Maximum,active);}
            try
            {
                Check(request.Method==HttpMethod.Post&&request.RequestUri.AbsoluteUri=="https://mt.cn-hangzhou.aliyuncs.com/","unexpected endpoint, query or method");
                string body=await request.Content.ReadAsStringAsync();
                var fields=new Dictionary<string,string>();
                foreach(string part in body.Split('&')){int at=part.IndexOf('=');fields[Uri.UnescapeDataString(part.Substring(0,at).Replace('+',' '))]=Uri.UnescapeDataString(part.Substring(at+1).Replace('+',' '));}
                Check(fields["Action"]=="TranslateGeneral"&&fields["Scene"]=="general"&&fields["Version"]=="2018-10-12","wrong Aliyun product/version");
                Check(fields["FormatType"]=="text"&&fields["SourceLanguage"]=="en"&&fields["TargetLanguage"]=="zh","wrong translation parameters");
                Check(fields["SourceText"].Length<=5000&&!body.Contains("dummy-secret-cloud"),"character limit exceeded or secret sent");
                lock(Bodies){Check(Nonces.Add(fields["SignatureNonce"]),"reused signature nonce");Bodies.Add(fields);}
                await Task.Delay(DelayMs,token);
                if(Behavior=="network")throw new HttpRequestException("mock source and secret must not escape");
                if(Behavior=="timeout")throw new TaskCanceledException("mock timeout");
                if(Behavior=="wait"){await Task.Delay(10000,token);}
                if(Behavior=="auth")return new HttpResponseMessage(HttpStatusCode.Forbidden){Content=new StringContent("dummy-secret-cloud")};
                if(Behavior=="bad")return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{\"Code\":500,\"Message\":\"dummy-secret-cloud\",\"Data\":{\"Translated\":\"partial\"}}")};
                if(Behavior=="large")return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(new string('x',300000))};
                string text="云端结果："+fields["SourceText"];
                return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(new JavaScriptSerializer().Serialize(new{Code=200,Data=new{Translated=text}}),Encoding.UTF8,"application/json")};
            }
            finally{Interlocked.Decrement(ref Active);}
        }
    }
    static Task<string[]> Batch(object client,IList<string> input,CancellationToken token)
    {return (Task<string[]>)client.GetType().GetMethod("TranslateBatchAsync").Invoke(client,new object[]{input,token});}
    static object Client(Type type,FakeHandler handler)
    {return Client(type, new HttpMessageInvoker(handler));}
    static object Client(Type type, HttpMessageInvoker http)
    {return Activator.CreateInstance(type,Any,null,new object[]{http,new Func<string[]>(()=>new[]{"dummy-access-id","dummy-secret-cloud"})},null);}

    sealed class LoopbackHandler : DelegatingHandler
    {
        private readonly Uri address;
        public readonly TaskCompletionSource<bool> Headers = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public LoopbackHandler(Uri address) : base(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        })
        { this.address = address; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            request.RequestUri = address;
            request.Headers.ExpectContinue = false;
            HttpResponseMessage response = await base.SendAsync(request, cancel).ConfigureAwait(false);
            Headers.TrySetResult(true);
            return response;
        }
    }

    static void WaitFor(Task task, int milliseconds, string stage)
    {
        Check(Task.WhenAny(task, Task.Delay(milliseconds)).GetAwaiter().GetResult() == task, stage + " timed out");
    }

    static void CheckStalledBody(Type type, Type route, string source, bool deadline, bool connectionTest)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var address = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/");
            var handler = new LoopbackHandler(address);
            using (var http = new HttpMessageInvoker(handler))
            using (var canceled = new CancellationTokenSource())
            {
                object client = Client(type, http);
                object run = Activator.CreateInstance(route, new object[] { true, client });
                Task<TcpClient> accept = listener.AcceptTcpClientAsync();
                Task request = connectionTest
                    ? (Task)type.GetMethod("TestConnectionAsync").Invoke(client, new object[] { canceled.Token })
                    : (Task)route.GetMethod("TranslateAsync").Invoke(run, new object[] { source, canceled.Token });
                WaitFor(accept, 2000, "accepting the stalled HTTP connection");
                using (TcpClient peer = accept.GetAwaiter().GetResult())
                using (NetworkStream stream = peer.GetStream())
                {
                    stream.ReadTimeout = 2000;
                    using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true))
                    {
                        const string lengthHeader = "Content-Length:";
                        int length = 0;
                        string line;
                        while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                            if (line.StartsWith(lengthHeader, StringComparison.OrdinalIgnoreCase))
                                length = int.Parse(line.Substring(lengthHeader.Length));
                        Check(length > 0 && reader.ReadBlock(new char[length], 0, length) == length, "missing HTTP request body");
                    }
                    byte[] headersAndPartialBody = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n" +
                        "Content-Type: application/json\r\nContent-Length: 100\r\nConnection: close\r\n\r\n{");
                    stream.Write(headersAndPartialBody, 0, headersAndPartialBody.Length);
                    WaitFor(handler.Headers.Task, 2000, "receiving the HTTP response headers");

                    if (!deadline)
                    {
                        Check(!request.IsCompleted, "translation completed before the stalled body could be canceled");
                        canceled.Cancel();
                    }
                    WaitFor(request, deadline ? 8500 : 2000, "completing the stalled HTTP request");
                    bool fellBack = (bool)route.GetProperty("FellBack").GetValue(run, null);
                    if (deadline)
                    {
                        request.GetAwaiter().GetResult();
                        object result = request.GetType().GetProperty("Result").GetValue(request, null);
                        Check(fellBack && (string)result.GetType().GetProperty("Text").GetValue(result, null) == "本地后备译文",
                            "the HTTP body deadline did not use local translation");
                        Check((string)route.GetProperty("FallbackReason").GetValue(run, null) == "云翻译超时。",
                            "the HTTP body deadline was reported as another failure");
                    }
                    else
                        Check(request.IsCanceled && !fellBack, "canceling the HTTP body did not stop the operation without fallback");

                    bool closed;
                    try { closed = stream.ReadByte() == -1; }
                    catch (IOException ex)
                    {
                        var socket = ex.InnerException as SocketException;
                        closed = socket != null && (socket.SocketErrorCode == SocketError.ConnectionReset ||
                            socket.SocketErrorCode == SocketError.ConnectionAborted);
                    }
                    Check(closed, "the stalled HTTP connection remained open");
                    var slots = (SemaphoreSlim)type.GetField("requests", Any).GetValue(client);
                    Check(slots.CurrentCount == 2, "the stalled HTTP request did not release its concurrency slot");
                }
            }
        }
        finally { listener.Stop(); }
    }
    static string Encode(string value){return Uri.EscapeDataString(value).Replace("%7E","~");}
    static int Main()
    {
        Console.OutputEncoding=new UTF8Encoding(false);
        var app=Assembly.LoadFrom("AskAnywhere.exe");Type type=app.GetType("AskEverywhere.AliyunTranslationClient",true);
        // Official KMS RPC example's literal canonical string, independent of the
        // request builder. This also tests sorting and timestamp double-encoding.
        var parameters=new Dictionary<string,string>{{"Action","CreateKey"},{"SignatureVersion","1.0"},{"Format","json"},{"Version","2016-01-20"},
            {"AccessKeyId","testid"},{"SignatureMethod","HMAC-SHA1"},{"Timestamp","2016-03-28T03:13:08Z"}};
        string canonical="GET&%2F&AccessKeyId%3Dtestid%26Action%3DCreateKey%26Format%3Djson%26SignatureMethod%3DHMAC-SHA1%26SignatureVersion%3D1.0%26Timestamp%3D2016-03-28T03%253A13%253A08Z%26Version%3D2016-01-20";
        string expected;using(var hmac=new HMACSHA1(Encoding.UTF8.GetBytes("testsecret&")))expected=Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical)));
        string signed=(string)type.GetMethod("Sign",Any).Invoke(null,new object[]{parameters,"testsecret","GET"});
        Check(signed==expected&&signed.StartsWith("41wk2SSX1GJh7fwnc5eqOfiJPF"),"RPC published signature vector mismatch");
        foreach(string source in new[]{new string('a',4999)+char.ConvertFromUtf32(0x1F600)+new string('b',6000),new string('x',4998)+"[T12]"+new string('y',12)})
        {
            var chunks=(List<string>)type.GetMethod("SplitText",Any).Invoke(null,new object[]{source});
            Check(string.Concat(chunks)==source&&chunks.All(part=>part.Length>0&&part.Length<=5000),"long-text splitting loses content");
            Check(chunks.All(part=>!char.IsHighSurrogate(part[part.Length-1])&&!char.IsLowSurrogate(part[0])),"split surrogate pair");
            Check(chunks.All(part=>!part.EndsWith("[T")&&!part.EndsWith("[T1")),"split terminology marker");
        }
        var handler=new FakeHandler();object client=Client(type,handler);
        var result=Batch(client,new[]{"please translate this sentence.","please translate this sentence."},CancellationToken.None).GetAwaiter().GetResult();
        Check(handler.Calls==1&&result[0]==result[1]&&result[0].StartsWith("云端结果"),"cloud dedup or ordering failed");
        Batch(client,new[]{"please translate this sentence."},CancellationToken.None).GetAwaiter().GetResult();
        Check(handler.Calls==1,"cloud cache misses repeated source");
        int beforeTest=handler.Calls;
        for(int i=0;i<2;i++)((Task<long>)type.GetMethod("TestConnectionAsync").Invoke(client,new object[]{CancellationToken.None})).GetAwaiter().GetResult();
        Check(handler.Calls==beforeTest+2,"connection test used cache instead of making an actual request");
        handler.DelayMs=80;
        Batch(client,Enumerable.Range(0,8).Select(i=>"please translate the line number "+i+".").ToArray(),CancellationToken.None).GetAwaiter().GetResult();
        Check(handler.Maximum<=2&&handler.Maximum==2,"cloud concurrency was not bounded");
        string longSource=new string('a',5002);Batch(client,new[]{longSource},CancellationToken.None).GetAwaiter().GetResult();
        Check(handler.Bodies.All(body=>body["SourceText"].Length<=5000),"HTTP request exceeded source limit");
        foreach(string behavior in new[]{"network","timeout","auth","bad","large"})
        {
            var failed=new FakeHandler{Behavior=behavior};object failing=Client(type,failed);bool rejected=false;
            try{Batch(failing,new[]{"please reject this failed cloud response."},CancellationToken.None).GetAwaiter().GetResult();}
            catch(Exception ex){rejected=ex.GetType().Name=="CloudTranslationException"&&!ex.Message.Contains("dummy-secret-cloud");}
            Check(rejected&&failed.Calls==1,"cloud error leaked data, retried or returned partial text: "+behavior);
            failed.Behavior="ok";Batch(failing,new[]{"please reject this failed cloud response."},CancellationToken.None).GetAwaiter().GetResult();
            Check(failed.Calls==2,"failed cloud result entered cache");
        }
        Type local=app.GetType("AskEverywhere.LocalTranslator",true),route=app.GetType("AskEverywhere.TranslationRun",true);
        const string technicalSource = "Use foofoo.txt with account_id_id, `account编号` and record number 20202020.";
        object technicalRun = Activator.CreateInstance(route, new object[] { true, client });
        var technicalTask = (Task)route.GetMethod("TranslateAsync").Invoke(technicalRun, new object[] { technicalSource, CancellationToken.None });
        technicalTask.GetAwaiter().GetResult();
        object technicalResult = technicalTask.GetType().GetProperty("Result").GetValue(technicalTask, null);
        string technicalText = (string)technicalResult.GetType().GetProperty("Text").GetValue(technicalResult, null);
        Check(technicalText.Contains("foofoo.txt") && technicalText.Contains("account_id_id") &&
            technicalText.Contains("20202020") && technicalText.Contains("`account编号`"),
            "cloud translation changed a file name, identifier, or record number");
        using(var image=new Bitmap(300,90))
        {
            using(var g=Graphics.FromImage(image)){g.Clear(Color.White);g.FillRectangle(Brushes.Black,12,12,220,18);}
            Type readType=app.GetType("AskEverywhere.OcrRead",true),blockType=app.GetType("AskEverywhere.OcrBlock",true);
            object read=Activator.CreateInstance(readType),block=Activator.CreateInstance(blockType);
            var blocks=(System.Collections.IList)Activator.CreateInstance(readType.GetField("Blocks").FieldType);
            blockType.GetField("Text").SetValue(block,"please translate the image text.");
            blockType.GetField("Bounds").SetValue(block,new Rectangle(12,12,220,18));blocks.Add(block);readType.GetField("Blocks").SetValue(read,blocks);
            object imageRun=Activator.CreateInstance(route,new object[]{true,client});
            var imageTask=(Task<Bitmap>)route.GetMethod("TranslateImageAsync").Invoke(imageRun,new object[]{image,read,CancellationToken.None});
            using(var translated=imageTask.GetAwaiter().GetResult())
            {
                Check(translated!=null&&translated.Size==image.Size,"cloud image overlay failed");
                Check(translated.GetPixel(280,80)==image.GetPixel(280,80),"cloud overlay changed non-text pixels");
            }
            Check(!(bool)route.GetProperty("FellBack").GetValue(imageRun,null),"cloud image unexpectedly used local model");
        }
        string fallback="please provide a local fallback.";
        local.GetMethod("Remember",Any).Invoke(null,new object[]{fallback,"本地后备译文"});
        object run=Activator.CreateInstance(route,new object[]{true,Client(type,new FakeHandler{Behavior="network"})});
        var translation=(Task)route.GetMethod("TranslateAsync").Invoke(run,new object[]{fallback,CancellationToken.None});translation.GetAwaiter().GetResult();
        object value=translation.GetType().GetProperty("Result").GetValue(translation,null);
        Check((bool)route.GetProperty("FellBack").GetValue(run,null)&&(string)value.GetType().GetProperty("Text").GetValue(value,null)=="本地后备译文","cloud failure did not use local route");
        var progress=new ProgressCapture();run=Activator.CreateInstance(route,new object[]{true,Client(type,new FakeHandler{Behavior="auth"})});
        route.GetProperty("Progress").SetValue(run,progress,null);
        ((Task)route.GetMethod("TranslateAsync").Invoke(run,new object[]{fallback,CancellationToken.None})).GetAwaiter().GetResult();
        Check(progress.Message=="云端权限不足，已用本地"&&(string)route.GetProperty("Notice").GetValue(run,null)==progress.Message,"permission failure was silently hidden by local fallback");
        using(var canceled=new CancellationTokenSource())
        {
            run=Activator.CreateInstance(route,new object[]{true,Client(type,new FakeHandler{Behavior="wait"})});
            translation=(Task)route.GetMethod("TranslateAsync").Invoke(run,new object[]{"please cancel this translation.",canceled.Token});
            canceled.CancelAfter(40);bool stopped=false;try{translation.GetAwaiter().GetResult();}catch(OperationCanceledException){stopped=true;}
            Check(stopped&&!(bool)route.GetProperty("FellBack").GetValue(run,null),"user cancellation started local inference");
        }
        CheckStalledBody(type, route, fallback, true, false);
        CheckStalledBody(type, route, fallback, false, false);
        CheckStalledBody(type, route, fallback, false, true);
        Check(!(bool)local.GetProperty("IsLoaded").GetValue(null,null),"cloud operation unexpectedly loaded local model");
        Console.WriteLine("cloud_api_assertions="+checks+" real_requests=0");return 0;
    }
}
