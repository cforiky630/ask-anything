using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AskEverywhere
{
    // Request-scoped routing: opting into cloud never changes another window or
    // the next capture. The local and cloud sentence caches remain independent.
    internal sealed class TranslationRun
    {
        private readonly bool cloud;
        private readonly AliyunTranslationClient client;
        public bool FellBack { get; private set; }
        public IProgress<string> Progress { get; set; }
        public string FallbackReason { get; private set; }
        public string Notice { get { return FellBack ? (FallbackReason ?? "云翻译不可用") + "，已用本地" : ""; } }
        public TranslationRun(bool cloud, AliyunTranslationClient client = null)
        { this.cloud = cloud; this.client = client ?? AliyunTranslationClient.Default; }

        public Task<TranslationResult> TranslateAsync(string text, CancellationToken cancel)
        {
            return cloud ? LocalTranslator.TranslateWithProviderAsync(text, cancel, TranslateBatchAsync)
                : LocalTranslator.TranslateAsync(text, cancel);
        }

        public Task<Bitmap> TranslateImageAsync(Bitmap image, OcrRead read, CancellationToken cancel)
        {
            return cloud ? LocalTranslator.TranslateImageWithProviderAsync(image, read, cancel, TranslateBatchAsync)
                : LocalTranslator.TranslateImageAsync(image, read, cancel);
        }

        private async Task<string[]> TranslateBatchAsync(IList<string> text, CancellationToken cancel)
        {
            try { return await client.TranslateBatchAsync(text, cancel).ConfigureAwait(false); }
            catch (OperationCanceledException) { cancel.ThrowIfCancellationRequested(); FallbackReason = "云翻译超时"; }
            catch (CloudTranslationException ex) { FallbackReason = ex.Message; }
            cancel.ThrowIfCancellationRequested();
            FellBack = true;
            if (Progress != null) Progress.Report(Notice);
            return await Task.Run(() => LocalTranslator.TranslateBatch(text, cancel), cancel).ConfigureAwait(false);
        }
    }

    internal sealed class CloudTranslationException : Exception
    {
        public CloudTranslationException(string message) : base(message) { }
    }

    // Lightweight RPC client: only framework libraries are shipped. HTTPS, a fixed
    // endpoint and POST bodies keep signed text out of URLs and redirect targets.
    internal sealed class AliyunTranslationClient
    {
        private const string Endpoint = "https://mt.cn-hangzhou.aliyuncs.com/";
        private const int MaxCharacters = 5000, MaxResponseBytes = 262144;
        private readonly HttpMessageInvoker http;
        private readonly Func<string[]> credentials;
        private readonly SemaphoreSlim requests = new SemaphoreSlim(2);
        private readonly object gate = new object();
        private readonly Dictionary<string, string> cache = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Queue<string> order = new Queue<string>();
        private int cachedCharacters;
        private long nextRequestStart;
        public static readonly AliyunTranslationClient Default = new AliyunTranslationClient(
            new HttpMessageInvoker(new HttpClientHandler { AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate }), AppPreferences.GetAliyunKeys);

        public static bool IsConfigured
        {
            get { var keys = AppPreferences.GetAliyunKeys(); return !string.IsNullOrWhiteSpace(keys[0]) && !string.IsNullOrWhiteSpace(keys[1]); }
        }

        internal AliyunTranslationClient(HttpMessageInvoker http, Func<string[]> credentials)
        { this.http = http; this.credentials = credentials; }

        // Explicit user test bypasses translation caches and never falls back locally.
        public async Task<long> TestConnectionAsync(CancellationToken cancel)
        {
            string[] keys = credentials();
            if (keys == null || keys.Length != 2 || string.IsNullOrWhiteSpace(keys[0]) || string.IsNullOrWhiteSpace(keys[1]) || keys[0].Length > 256 || keys[1].Length > 256)
                throw new CloudTranslationException("请先填写云翻译凭证");
            var watch = Stopwatch.StartNew();
            await RequestAsync("This is a connection test.", keys, cancel).ConfigureAwait(false);
            return watch.ElapsedMilliseconds;
        }

        public async Task<string[]> TranslateBatchAsync(IList<string> sources, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (sources == null || sources.Count == 0) return new string[0];
            string[] keys = credentials();
            if (keys == null || keys.Length != 2 || string.IsNullOrWhiteSpace(keys[0]) || string.IsNullOrWhiteSpace(keys[1]) || keys[0].Length > 256 || keys[1].Length > 256)
                throw new CloudTranslationException("请在设置中配置阿里云 AccessKey。");
            using (var batchCancel = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                batchCancel.CancelAfter(TimeSpan.FromSeconds(15));
                var pending = new Dictionary<string, Task<string>>(StringComparer.Ordinal);
                var tasks = new Task<string>[sources.Count];
                CloudTranslationException failure = null;
                Func<string, Task<string>> translate = async source => {
                    try { return await TranslateOneAsync(source, keys, batchCancel.Token).ConfigureAwait(false); }
                    catch (CloudTranslationException ex) {
                        Interlocked.CompareExchange(ref failure, ex, null);
                        batchCancel.Cancel(); throw;
                    }
                };
                for (int i = 0; i < sources.Count; i++)
                {
                    string source = sources[i] ?? "";
                    Task<string> task;
                    if (!pending.TryGetValue(source, out task))
                    {
                        task = translate(source);
                        pending.Add(source, task);
                    }
                    tasks[i] = task;
                }
                try { return await Task.WhenAll(tasks).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (failure != null) throw failure;
                    throw new CloudTranslationException("云翻译超时。");
                }
            }
        }

        private async Task<string> TranslateOneAsync(string source, string[] keys, CancellationToken cancel)
        {
            if (string.IsNullOrWhiteSpace(source)) return source;
            string key = Digest(keys[0] + "\nen\nzh\nv" +
                TermMasker.GlossaryVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n" + source);
            lock (gate) { string hit; if (cache.TryGetValue(key, out hit)) return hit; }
            string[] terms;
            string masked = TermMasker.Mask(source, out terms);
            if (terms.Length > 0 && TermMasker.IsOnlyMarkers(masked)) return source;
            var translated = new StringBuilder();
            foreach (string chunk in SplitText(masked))
            {
                string next = await RequestAsync(chunk, keys, cancel).ConfigureAwait(false);
                if (translated.Length > 0 && next.Length > 0 && IsWord(translated[translated.Length - 1]) && IsWord(next[0])) translated.Append(' ');
                translated.Append(next);
            }
            cancel.ThrowIfCancellationRequested();
            string result = TermMasker.Restore(translated.ToString(), terms);
            lock (gate)
            {
                if (!cache.ContainsKey(key) && result.Length <= 32768)
                {
                    while (order.Count > 0 && (order.Count >= 512 || cachedCharacters + result.Length > 262144))
                    { string old = order.Dequeue(); cachedCharacters -= cache[old].Length; cache.Remove(old); }
                    cache[key] = result; order.Enqueue(key); cachedCharacters += result.Length;
                }
            }
            return result;
        }

        private static bool IsWord(char c) { return c < 128 && char.IsLetterOrDigit(c); }

        internal static List<string> SplitText(string text)
        {
            var chunks = new List<string>();
            for (int start = 0; start < text.Length; )
            {
                int end = Math.Min(text.Length, start + MaxCharacters);
                if (end < text.Length)
                {
                    if (char.IsHighSurrogate(text[end - 1])) end--;
                    for (int at = end - 1; at > start + MaxCharacters / 2; at--)
                        if (char.IsWhiteSpace(text[at])) { end = at + 1; break; }
                    int searchEnd = Math.Min(text.Length - 1, end);
                    int searchCount = Math.Min(12, searchEnd - start + 1);
                    if (searchCount >= 2)
                    {
                        int marker = text.LastIndexOf("[T", searchEnd, searchCount, StringComparison.Ordinal);
                        if (marker >= start && marker < end)
                        {
                            int close = marker + 2 < text.Length ? text.IndexOf(']', marker + 2) : -1;
                            if ((close < 0 || close >= end) && marker > start) end = marker;
                        }
                    }
                }
                chunks.Add(text.Substring(start, end - start)); start = end;
            }
            return chunks;
        }

        private async Task<string> RequestAsync(string text, string[] keys, CancellationToken cancel)
        {
            await requests.WaitAsync(cancel).ConfigureAwait(false);
            CancellationToken requestCancel = CancellationToken.None;
            try
            {
                long start;
                lock (gate)
                {
                    start = Math.Max(Stopwatch.GetTimestamp(), nextRequestStart);
                    nextRequestStart = start + Stopwatch.Frequency / 40;
                }
                double delay = (start - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
                if (delay > 0) await Task.Delay((int)Math.Ceiling(delay), cancel).ConfigureAwait(false);
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    var networkClock = Stopwatch.StartNew();
                    timeout.CancelAfter(TimeSpan.FromSeconds(6));
                    requestCancel = timeout.Token;
                    var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal) {
                        { "AccessKeyId", keys[0] }, { "Action", "TranslateGeneral" }, { "Version", "2018-10-12" },
                        { "Format", "JSON" }, { "FormatType", "text" }, { "Scene", "general" },
                        { "SourceLanguage", "en" }, { "TargetLanguage", "zh" }, { "SourceText", text },
                        { "RegionId", "cn-hangzhou" }, { "SignatureMethod", "HMAC-SHA1" }, { "SignatureVersion", "1.0" },
                        { "SignatureNonce", Guid.NewGuid().ToString("N") },
                        { "Timestamp", DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) }
                    };
                    parameters.Add("Signature", Sign(parameters, keys[1], "POST"));
                    using (var request = new HttpRequestMessage(HttpMethod.Post, Endpoint))
                    {
                        request.Content = new FormUrlEncodedContent(parameters);
                        // On .NET Framework, HttpClient unlinks cancellation after the headers.
                        // The invoker keeps the handler's abort registration active through the body.
                        using (HttpResponseMessage response = await http.SendAsync(request, requestCancel).ConfigureAwait(false))
                        {
                            requestCancel.ThrowIfCancellationRequested();
                            Trace.WriteLine("CloudTranslation http_status=" + (int)response.StatusCode + " response_headers_ms=" + networkClock.ElapsedMilliseconds);
                            if (!response.IsSuccessStatusCode)
                            {
                                int status = (int)response.StatusCode;
                                string errBody = await ReadBoundedUtf8Async(response.Content, 16384, requestCancel, true).ConfigureAwait(false);
                                throw new CloudTranslationException(DescribeHttpFailure(status, errBody));
                            }
                            string json = await ReadBoundedUtf8Async(response.Content, MaxResponseBytes, requestCancel, false).ConfigureAwait(false);
                            requestCancel.ThrowIfCancellationRequested();
                            string translated = ParseResponse(json);
                            requestCancel.ThrowIfCancellationRequested();
                            return translated;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Aborting a pending .NET Framework read can surface as an IO or disposal error.
                cancel.ThrowIfCancellationRequested();
                if (requestCancel.IsCancellationRequested || ex is OperationCanceledException)
                    throw new CloudTranslationException("云翻译超时。");
                if (ex is HttpRequestException) throw new CloudTranslationException("无法连接云翻译。");
                if (ex is IOException) throw new CloudTranslationException("云翻译连接中断。");
                throw;
            }
            finally { requests.Release(); }
        }

        private static async Task<string> ReadBoundedUtf8Async(HttpContent content, int maxBytes, CancellationToken cancel, bool truncateOnLimit)
        {
            if (content == null) return "";
            using (Stream stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var data = new MemoryStream())
            {
                byte[] buffer = new byte[4096];
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancel).ConfigureAwait(false)) > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (data.Length + read > maxBytes)
                    {
                        if (!truncateOnLimit) throw new CloudTranslationException("云翻译返回内容过大。");
                        int take = maxBytes - (int)data.Length;
                        if (take > 0) data.Write(buffer, 0, take);
                        break;
                    }
                    data.Write(buffer, 0, read);
                }
                return Encoding.UTF8.GetString(data.ToArray());
            }
        }

        private static string MapAliyunErrorCode(string error)
        {
            if (error == "10009" || error == "NoPermission") return "云端权限不足";
            if (error == "10010") return "云端服务未开通";
            if (error == "10013") return "云端未开通或欠费";
            if (error == "10001") return "云翻译超时";
            if (error == "InvalidAccessKeyId.NotFound" || error == "InvalidAccessKeyId" || error == "SignatureDoesNotMatch")
                return "云端凭证无效";
            return null;
        }

        private static string DescribeHttpFailure(int status, string jsonBody)
        {
            if (!string.IsNullOrWhiteSpace(jsonBody))
            {
                try
                {
                    var root = new JavaScriptSerializer { MaxJsonLength = 16384, RecursionLimit = 16 }.DeserializeObject(jsonBody) as Dictionary<string, object>;
                    object code;
                    if (root != null && root.TryGetValue("Code", out code))
                    {
                        string mapped = MapAliyunErrorCode(Convert.ToString(code));
                        if (mapped != null) return mapped;
                    }
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            if (status == 403) return "云端权限不足";
            if (status == 401) return "云端凭证无效";
            if (status == 402) return "云端未开通或欠费";
            if (status == 429) return "云端请求过多";
            return "云端请求失败（" + status + "）";
        }

        internal static string ParseResponse(string json)
        {
            try
            {
                var root = new JavaScriptSerializer { MaxJsonLength = MaxResponseBytes, RecursionLimit = 16 }.DeserializeObject(json) as Dictionary<string, object>;
                object code, data, translated;
                if (root != null && root.TryGetValue("Code", out code))
                {
                    string mapped = MapAliyunErrorCode(Convert.ToString(code));
                    if (mapped != null) throw new CloudTranslationException(mapped);
                }
                if (root != null && root.TryGetValue("Code", out code) && Convert.ToString(code) == "200" &&
                    root.TryGetValue("Data", out data) && data is Dictionary<string, object> &&
                    ((Dictionary<string, object>)data).TryGetValue("Translated", out translated) && translated is string && !string.IsNullOrWhiteSpace((string)translated))
                    return (string)translated;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (FormatException) { }
            // Never display server messages: they may echo source text or credentials.
            throw new CloudTranslationException("云翻译未返回有效译文。");
        }

        internal static string Sign(IDictionary<string, string> parameters, string secret, string method)
        {
            string query = string.Join("&", parameters.Where(pair => pair.Key != "Signature").OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => Encode(pair.Key) + "=" + Encode(pair.Value)));
            string value = method + "&%2F&" + Encode(query);
            using (var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(secret + "&")))
                return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(value)));
        }

        private static string Encode(string value)
        {
            var result = new StringBuilder();
            foreach (byte b in Encoding.UTF8.GetBytes(value ?? ""))
                if (b >= 'a' && b <= 'z' || b >= 'A' && b <= 'Z' || b >= '0' && b <= '9' || b == '-' || b == '_' || b == '.' || b == '~') result.Append((char)b);
                else result.Append('%').Append(b.ToString("X2"));
            return result.ToString();
        }

        private static string Digest(string value)
        {
            using (var hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(value)));
        }
    }
}
