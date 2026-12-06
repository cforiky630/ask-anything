using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// Explicit diagnostic only: one short public fixture, actual configured account,
// no fallback, no screenshots, no saved settings or credential output.
internal static class CloudConnectionProbe
{
    const BindingFlags Any=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
    sealed class Observe:DelegatingHandler
    {
        public int Sent,HttpStatus;public string Code="",RequestId="";
        public Observe():base(new HttpClientHandler{AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate}){}
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel)
        {
            Sent++;var response=await base.SendAsync(request,cancel);HttpStatus=(int)response.StatusCode;
            try
            {
                var root=new JavaScriptSerializer().DeserializeObject(await response.Content.ReadAsStringAsync()) as Dictionary<string,object>;
                object value;if(root!=null&&root.TryGetValue("Code",out value))Code=Safe(Convert.ToString(value));
                if(root!=null&&root.TryGetValue("RequestId",out value))RequestId=Safe(Convert.ToString(value));
            }
            catch(ArgumentException){}
            return response;
        }
        static string Safe(string value){return System.Text.RegularExpressions.Regex.IsMatch(value??"","^[A-Za-z0-9_.-]{1,100}$")?value:"";}
    }
    static int Main()
    {
        var app=Assembly.LoadFrom("AskAnywhere.exe");var preferences=app.GetType("AskEverywhere.AppPreferences",true);
        preferences.GetMethod("Load").Invoke(null,null);var type=app.GetType("AskEverywhere.AliyunTranslationClient",true);
        bool configured=(bool)type.GetProperty("IsConfigured").GetValue(null,null);
        if(!configured){Console.WriteLine("configured=false actual_requests=0 settings_exists="+System.IO.File.Exists((string)preferences.GetProperty("FilePath").GetValue(null,null))+" load_notice="+(!string.IsNullOrWhiteSpace((string)preferences.GetProperty("LoadNotice").GetValue(null,null))));return 2;}
        var observe=new Observe();using(var http=new HttpMessageInvoker(observe))
        {
            var keys=new Func<string[]>(()=>(string[])preferences.GetMethod("GetAliyunKeys").Invoke(null,null));
            var client=Activator.CreateInstance(type,Any,null,new object[]{http,keys},null);
            var watch=Stopwatch.StartNew();bool success=false;string failure="";
            try
            {
                var task=(Task<string[]>)type.GetMethod("TranslateBatchAsync").Invoke(client,new object[]{new[]{"This is a connection test."},CancellationToken.None});
                var result=task.GetAwaiter().GetResult();success=result.Length==1&&!string.IsNullOrWhiteSpace(result[0]);
            }
            catch(Exception ex){failure=ex.GetType().Name;}
            Console.WriteLine(new JavaScriptSerializer().Serialize(new{configured=true,actual_requests=observe.Sent,http_status=observe.HttpStatus,
                api_code=observe.Code,request_id=observe.RequestId,success=success,elapsed_ms=watch.ElapsedMilliseconds,error_type=failure,local_fallback=false}));
            return success?0:1;
        }
    }
}
