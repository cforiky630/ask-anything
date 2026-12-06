using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AskEverywhere
{
    internal sealed class Answer
    {
        public string Text;
        public long ElapsedMs;
        public int PayloadBytes;
        public string MediaType;
        public int Width;
        public int Height;
    }

    internal sealed class IncompleteAnswerException : Exception
    {
        public readonly string PartialText;

        public IncompleteAnswerException(string message, string text, Exception cause = null)
            : base(message, cause)
        {
            PartialText = text.Trim();
        }
    }

    internal static class DeepSeekClient
    {
        // Keep the handler's cancellation registration alive through the response body.
        // HttpClient in .NET Framework unlinks its token when it returns just the headers.
        private static readonly HttpMessageInvoker transport = new HttpMessageInvoker(
            new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            });
        private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(90);
        private const string Endpoint = "https://api.deepseek.com/chat/completions";
        private const string Model = "deepseek-flash";
        // Vision encoders gain nothing past this edge; large captures only cost upload time.
        private const int MaxEdge = 1600;
        private const int PngBudget = 5 * 1024 * 1024;
        private const int HardLimit = 20 * 1024 * 1024;
        private const int MaxTextPromptBytes = 2 * 1024 * 1024;
        private const int MaxErrorBytes = 64 * 1024;
        private const int MaxSseLineChars = 262144;
        private const int MaxAnswerChars = 2 * 1024 * 1024;

        private static JavaScriptSerializer CreateSerializer(int maxJsonLength)
        {
            return new JavaScriptSerializer { MaxJsonLength = maxJsonLength, RecursionLimit = 32 };
        }

        private const string VisionSystemPrompt =
            "你是 AskAnywhere 屏幕视觉助手。请直接、准确地基于用户截取的图片作答，使用清晰的中文与简洁的 Markdown 格式（代码块、列表或表格），不要输出客套开场白。";

        private const string TextSystemPrompt =
            "你是 AskAnywhere 文本助手。请直接、准确地针对用户提供的文本内容作答（解答问题、翻译、解释代码、总结提炼或纠错），使用清晰的中文与简洁的 Markdown 格式，不要输出客套开场白。";

        public static Task<Answer> AskAsync(Bitmap image, string question, string key, CancellationToken cancel)
        {
            return AskStreamAsync(image, question, key, null, cancel);
        }

        // Vision Q&A: encodes the captured image and pairs it with a structured vision prompt.
        public static async Task<Answer> AskStreamAsync(Bitmap image, string question, string key,
            IProgress<string> onDelta, CancellationToken cancel)
        {
            var watch = Stopwatch.StartNew();
            cancel.ThrowIfCancellationRequested();
            Encoded encoded;
            // Clone on the caller's thread before encoding off the UI thread.
            using (var copy = (Bitmap)image.Clone())
                encoded = await Task.Run(() => Encode(copy), cancel).ConfigureAwait(false);
            if (encoded.Bytes.Length > HardLimit)
                throw new InvalidOperationException("压缩后图片仍有 " +
                    (encoded.Bytes.Length / 1024) + " KB，请缩小选区后重试。");
            string imageUrl = "data:" + encoded.MediaType + ";base64," + Convert.ToBase64String(encoded.Bytes);
            string prompt = BuildImagePrompt(question);
            var body = new
            {
                model = Model,
                messages = new object[] {
                    new { role = "system", content = VisionSystemPrompt },
                    new {
                        role = "user",
                        content = new object[] {
                            new { type = "image_url", image_url = new { url = imageUrl } },
                            new { type = "text", text = prompt }
                        }
                    }
                },
                thinking = new { type = "disabled" },
                stream = true
            };
            return await SendStreamAsync(body, key, onDelta, cancel, TimeSpan.FromSeconds(150), watch,
                encoded.Bytes.Length, encoded.MediaType, encoded.Width, encoded.Height).ConfigureAwait(false);
        }

        // Pure text Q&A: used when asking from the OCR extracted-text card (or a pasted text
        // card) so no image encoding/upload is needed and the model answers directly on text.
        public static Task<Answer> AskTextStreamAsync(string contextText, string selectedText,
            string question, string key, IProgress<string> onDelta, CancellationToken cancel)
        {
            var watch = Stopwatch.StartNew();
            string prompt = BuildTextPrompt(contextText, selectedText, question);
            int payloadBytes = Encoding.UTF8.GetByteCount(prompt);
            if (payloadBytes > MaxTextPromptBytes)
                throw new InvalidOperationException("文本内容过长，请精简后再试。");
            var body = new
            {
                model = Model,
                messages = new object[] {
                    new { role = "system", content = TextSystemPrompt },
                    new { role = "user", content = prompt }
                },
                thinking = new { type = "disabled" },
                stream = true
            };
            return SendStreamAsync(body, key, onDelta, cancel, TimeSpan.FromSeconds(120), watch,
                payloadBytes, "text/plain", 0, 0);
        }

        public static string BuildImagePrompt(string question)
        {
            string trimmed = question == null ? "" : question.Trim();
            if (trimmed.Length == 0)
            {
                return "请判断截图中的内容并直接处理：\n" +
                    "1. 若是题目、报错信息或代码问题，请直接给出解答、原因分析与修复方案；\n" +
                    "2. 若是外文段落，请翻译为自然流畅的中文并提炼关键信息；\n" +
                    "3. 若是图表、界面或普通内容，请提炼核心要点并简要说明。";
            }
            return trimmed;
        }

        public static string BuildTextPrompt(string contextText, string selectedText, string question)
        {
            string context = (contextText ?? "").Trim();
            string selected = (selectedText ?? "").Trim();
            string q = (question ?? "").Trim();
            var sb = new StringBuilder();
            if (context.Length > 0)
            {
                sb.Append("【识别文本】\n").Append(context).Append("\n\n");
            }
            if (selected.Length > 0 && selected != context)
            {
                sb.Append("【重点选中片段】\n").Append(selected).Append("\n\n");
            }
            sb.Append("【问题与指令】\n");
            if (q.Length > 0)
            {
                sb.Append(q);
            }
            else if (selected.Length > 0 && selected != context)
            {
                if (context.Length > 0) sb.Append("请结合上下文，重点");
                else sb.Append("请");
                sb.Append("解释、翻译或解答上述【重点选中片段】的内容。");
            }
            else
            {
                sb.Append("请判断上述【识别文本】的类型并直接处理：若是题目、报错或代码请直接解答；若是外文请翻译为流畅中文；若是文章或零散信息请结构化提炼核心要点。");
            }
            return sb.ToString();
        }

        private static async Task<Answer> SendStreamAsync(object body, string key, IProgress<string> onDelta,
            CancellationToken cancel, TimeSpan timeout, Stopwatch watch, int payloadBytes, string mediaType, int width, int height)
        {
            cancel.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("请先在设置中填写 DeepSeek API Key。");
            if (key.IndexOf('\r') >= 0 || key.IndexOf('\n') >= 0)
                throw new InvalidOperationException("DeepSeek API Key 格式无效。");
            TimeSpan remaining = timeout - watch.Elapsed;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("DeepSeek 请求超时。");
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            using (var request = new HttpRequestMessage(HttpMethod.Post, Endpoint))
            {
                deadline.CancelAfter(remaining < HeaderTimeout ? remaining : HeaderTimeout);
                CancellationToken token = deadline.Token;
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
                request.Content = new StringContent(CreateSerializer(32 * 1024 * 1024).Serialize(body), Encoding.UTF8, "application/json");
                try
                {
                    using (HttpResponseMessage response = await transport.SendAsync(request, token).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        remaining = timeout - watch.Elapsed;
                        if (remaining <= TimeSpan.Zero) throw new TimeoutException("DeepSeek 请求超时。");
                        deadline.CancelAfter(remaining);
                        if (!response.IsSuccessStatusCode)
                        {
                            string failure = await ReadBoundedErrorAsync(response.Content, MaxErrorBytes, token).ConfigureAwait(false);
                            throw new InvalidOperationException(Describe(response.StatusCode) +
                                "  服务端返回：" + Clip(failure, 320));
                        }
                        string text = await ReadAnswerAsync(response.Content, onDelta, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        watch.Stop();
                        return new Answer
                        {
                            Text = text,
                            ElapsedMs = watch.ElapsedMilliseconds,
                            PayloadBytes = payloadBytes,
                            MediaType = mediaType,
                            Width = width,
                            Height = height
                        };
                    }
                }
                catch (Exception ex)
                {
                    // Closing a stalled response may surface as an IO or disposal error.
                    cancel.ThrowIfCancellationRequested();
                    if (token.IsCancellationRequested || ex is OperationCanceledException)
                        throw new TimeoutException("DeepSeek 请求超时。", ex);
                    throw;
                }
            }
        }

        private static async Task<string> ReadBoundedErrorAsync(HttpContent content, int maxBytes, CancellationToken token)
        {
            if (content == null) return "";
            using (Stream stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var data = new MemoryStream())
            {
                byte[] buffer = new byte[4096];
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int take = Math.Min(read, maxBytes - (int)data.Length);
                    if (take > 0) data.Write(buffer, 0, take);
                    if (data.Length >= maxBytes) break;
                }
                return Encoding.UTF8.GetString(data.ToArray());
            }
        }

        private static async Task<string> ReadAnswerAsync(HttpContent content, IProgress<string> onDelta, CancellationToken token)
        {
            var text = new StringBuilder();
            string finishReason = null;
            try
            {
                using (Stream stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    for (;;)
                    {
                        token.ThrowIfCancellationRequested();
                        string line = await reader.ReadLineAsync().ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (line == null)
                            throw new IncompleteAnswerException("连接提前结束，回答不完整。", text.ToString());
                        if (line.Length > MaxSseLineChars)
                            throw new IncompleteAnswerException("服务端单行响应过长，回答不完整。", text.ToString());
                        if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                        string payload = line.Substring(5).Trim();
                        if (payload == "[DONE]") break;
                        if (payload.Length == 0) continue;
                        string delta = ReadDelta(payload, ref finishReason);
                        if (string.IsNullOrEmpty(delta)) continue;
                        if (text.Length + delta.Length > MaxAnswerChars)
                        {
                            int remain = MaxAnswerChars - text.Length;
                            if (remain > 0) text.Append(delta, 0, remain);
                            throw new IncompleteAnswerException("回答内容过长，已截断显示。", text.ToString());
                        }
                        text.Append(delta);
                        if (onDelta != null) onDelta.Report(delta);
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                throw new IncompleteAnswerException("收到无效的回答数据，内容不完整。", text.ToString(), ex);
            }
            catch (IOException ex)
            {
                throw new IncompleteAnswerException("连接中断，回答不完整。", text.ToString(), ex);
            }
            if (finishReason == "length")
                throw new IncompleteAnswerException("回答达到长度上限，内容不完整。", text.ToString());
            if (finishReason == "content_filter")
                throw new IncompleteAnswerException("服务端过滤了回答内容。", text.ToString());
            if (!string.IsNullOrEmpty(finishReason) && finishReason != "stop")
                throw new IncompleteAnswerException("服务端提前结束，回答不完整。", text.ToString());
            return text.ToString().Trim();
        }

        private static string ReadDelta(string payload, ref string finishReason)
        {
            object parsed;
            try { parsed = CreateSerializer(512 * 1024).DeserializeObject(payload); }
            catch (ArgumentException ex) { throw new InvalidDataException("无法解析流式事件。", ex); }
            catch (InvalidOperationException ex) { throw new InvalidDataException("无法解析流式事件。", ex); }
            var root = parsed as Dictionary<string, object>;
            if (root == null) throw new InvalidDataException("流式事件必须是对象。");
            object error;
            if (root.TryGetValue("error", out error))
            {
                string detail = error as string;
                var map = error as Dictionary<string, object>;
                if (map != null && map.ContainsKey("message")) detail = Convert.ToString(map["message"]);
                throw new InvalidOperationException("接口返回错误：" + Clip(detail, 320));
            }
            object choicesValue;
            var choices = root.TryGetValue("choices", out choicesValue) ? choicesValue as object[] : null;
            if (choices == null || choices.Length == 0) return null;
            var choice = choices[0] as Dictionary<string, object>;
            if (choice == null) return null;
            object value;
            if (choice.TryGetValue("finish_reason", out value) && value is string)
                finishReason = (string)value;
            var delta = choice.TryGetValue("delta", out value) ? value as Dictionary<string, object> : null;
            return delta != null && delta.TryGetValue("content", out value) ? value as string : null;
        }

        private sealed class Encoded
        {
            public byte[] Bytes;
            public string MediaType;
            public int Width;
            public int Height;
        }

        private static Encoded Encode(Bitmap source)
        {
            double factor = Math.Min(1.0, MaxEdge / (double)Math.Max(source.Width, source.Height));
            int width = Math.Max(1, (int)Math.Round(source.Width * factor));
            int height = Math.Max(1, (int)Math.Round(source.Height * factor));
            using (var canvas = new Bitmap(width, height, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    // Screenshots are opaque; a defined white base keeps JPEG output clean.
                    g.Clear(Color.White);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.DrawImage(source, new Rectangle(0, 0, width, height));
                }
                byte[] png = Save(canvas, ImageFormat.Png, 0);
                if (png.Length <= PngBudget)
                    return new Encoded { Bytes = png, MediaType = "image/png", Width = width, Height = height };
                byte[] jpeg = Save(canvas, ImageFormat.Jpeg, 88L);
                if (jpeg.Length >= png.Length)
                    return new Encoded { Bytes = png, MediaType = "image/png", Width = width, Height = height };
                return new Encoded { Bytes = jpeg, MediaType = "image/jpeg", Width = width, Height = height };
            }
        }

        private static byte[] Save(Bitmap image, ImageFormat format, long quality)
        {
            using (var buffer = new MemoryStream())
            {
                if (quality <= 0)
                {
                    image.Save(buffer, format);
                }
                else
                {
                    ImageCodecInfo codec = null;
                    foreach (ImageCodecInfo info in ImageCodecInfo.GetImageEncoders())
                        if (info.FormatID == format.Guid) { codec = info; break; }
                    if (codec == null)
                        throw new InvalidOperationException("未找到可用的图片编码器。");
                    using (var parameters = new EncoderParameters(1))
                    {
                        // System.Drawing.Imaging.Encoder, not System.Text.Encoder.
                        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                        image.Save(buffer, codec, parameters);
                    }
                }
                return buffer.ToArray();
            }
        }

        private static string Describe(HttpStatusCode status)
        {
            switch ((int)status)
            {
                case 400: return "HTTP 400（请求被拒绝：模型名、图片格式或内容块结构不被接受）";
                case 401: return "HTTP 401（API Key 无效或已失效）";
                case 402: return "HTTP 402（账户余额不足）";
                case 422: return "HTTP 422（参数校验失败）";
                case 429: return "HTTP 429（请求过于频繁）";
                default:
                    if ((int)status >= 500) return "HTTP " + (int)status + "（服务端故障）";
                    return "HTTP " + (int)status;
            }
        }

        private static string Clip(string value, int limit)
        {
            if (string.IsNullOrEmpty(value)) return "(空响应)";
            string text = value.Replace("\r", " ").Replace("\n", " ").Trim();
            return text.Length <= limit ? text : text.Substring(0, limit) + "…";
        }
    }
}
