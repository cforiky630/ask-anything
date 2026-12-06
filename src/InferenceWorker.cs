using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AskEverywhere
{
    internal sealed class WorkerUnavailableException : Exception
    {
        public WorkerUnavailableException(string message) : base(message) { }
        public WorkerUnavailableException(string message, Exception inner) : base(message, inner) { }
    }

    internal static class WorkerProtocol
    {
        public const byte CmdPing = 1;
        public const byte CmdOcr = 2;
        public const byte CmdTranslate = 3;
        public const byte CmdCancel = 4;
        public const byte CmdShutdown = 5;

        public const byte RespOk = 1;
        public const byte RespCanceled = 2;
        public const byte RespError = 3;

        public const int MaxFrameBytes = 64 * 1024 * 1024;
        public const int MaxOcrPixelBytes = 60 * 1024 * 1024;

        public static byte[] FrameCommand(byte command, int requestId, Action<BinaryWriter> writeBody)
        {
            using (var ms = new MemoryStream(256))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                bw.Write(0); // length placeholder
                bw.Write(command);
                bw.Write(requestId);
                if (writeBody != null) writeBody(bw);
                bw.Flush();
                byte[] buf = ms.ToArray();
                int payloadLen = buf.Length - 4;
                buf[0] = (byte)(payloadLen & 0xFF);
                buf[1] = (byte)((payloadLen >> 8) & 0xFF);
                buf[2] = (byte)((payloadLen >> 16) & 0xFF);
                buf[3] = (byte)((payloadLen >> 24) & 0xFF);
                return buf;
            }
        }

        public static byte[] FrameResponse(int requestId, byte status, Action<BinaryWriter> writeBody)
        {
            using (var ms = new MemoryStream(256))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                bw.Write(0); // length placeholder
                bw.Write(requestId);
                bw.Write(status);
                if (writeBody != null) writeBody(bw);
                bw.Flush();
                byte[] buf = ms.ToArray();
                int payloadLen = buf.Length - 4;
                buf[0] = (byte)(payloadLen & 0xFF);
                buf[1] = (byte)((payloadLen >> 8) & 0xFF);
                buf[2] = (byte)((payloadLen >> 16) & 0xFF);
                buf[3] = (byte)((payloadLen >> 24) & 0xFF);
                return buf;
            }
        }

        public static byte[] ReadFrame(Stream stream)
        {
            var lenBuf = new byte[4];
            if (!ReadExact(stream, lenBuf, 4)) return null;
            int len = BitConverter.ToInt32(lenBuf, 0);
            if (len < 5 || len > MaxFrameBytes)
                throw new InvalidDataException("Invalid worker frame length: " + len);
            var payload = new byte[len];
            if (!ReadExact(stream, payload, len)) return null;
            return payload;
        }

        public static bool ReadExact(Stream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0) return false;
                offset += read;
            }
            return true;
        }

        public static void WriteString(BinaryWriter bw, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                bw.Write(0);
                return;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            bw.Write(bytes.Length);
            bw.Write(bytes);
        }

        public static string ReadString(BinaryReader br)
        {
            int len = br.ReadInt32();
            if (len == 0) return "";
            if (len < 0 || len > MaxFrameBytes) throw new InvalidDataException("Invalid string length.");
            byte[] bytes = br.ReadBytes(len);
            if (bytes.Length != len) throw new EndOfStreamException();
            return Encoding.UTF8.GetString(bytes);
        }
    }

    internal static class InferenceWorkerClient
    {
        public static volatile bool Enabled;

        private sealed class WorkerReply
        {
            public byte Status;
            public byte[] Payload;
        }

        private sealed class WorkerSession : IDisposable
        {
            public readonly Process Process;
            public readonly NamedPipeClientStream Pipe;
            public readonly object WriteLock = new object();
            public readonly ConcurrentDictionary<int, TaskCompletionSource<WorkerReply>> Pending =
                new ConcurrentDictionary<int, TaskCompletionSource<WorkerReply>>();
            private int nextId;
            private volatile bool closed;

            public WorkerSession(Process process, NamedPipeClientStream pipe)
            {
                Process = process;
                Pipe = pipe;
                var reader = new Thread(ReadLoop) { IsBackground = true, Name = "AskAnywhere.WorkerReader" };
                reader.Start();
            }

            public bool IsAlive
            {
                get
                {
                    if (closed || !Pipe.IsConnected) return false;
                    try { return !Process.HasExited; }
                    catch (Exception) { return false; }
                }
            }

            public Task<WorkerReply> SendAsync(byte command, Action<BinaryWriter> writeBody, out int requestId)
            {
                requestId = Interlocked.Increment(ref nextId);
                var tcs = new TaskCompletionSource<WorkerReply>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (closed)
                {
                    tcs.TrySetException(new IOException("Worker pipe closed."));
                    return tcs.Task;
                }
                Pending[requestId] = tcs;
                byte[] frame = WorkerProtocol.FrameCommand(command, requestId, writeBody);
                try
                {
                    lock (WriteLock)
                    {
                        if (closed) throw new IOException("Worker pipe closed.");
                        Pipe.Write(frame, 0, frame.Length);
                        Pipe.Flush();
                    }
                }
                catch (Exception ex)
                {
                    TaskCompletionSource<WorkerReply> removed;
                    Pending.TryRemove(requestId, out removed);
                    tcs.TrySetException(ex is IOException ? ex : new IOException("Worker write failed.", ex));
                }
                return tcs.Task;
            }

            private static void WriteInt32LE(byte[] buf, int offset, int value)
            {
                buf[offset] = (byte)(value & 0xFF);
                buf[offset + 1] = (byte)((value >> 8) & 0xFF);
                buf[offset + 2] = (byte)((value >> 16) & 0xFF);
                buf[offset + 3] = (byte)((value >> 24) & 0xFF);
            }

            public Task<WorkerReply> SendOcrAsync(Bitmap image, int width, int height, out int requestId)
            {
                requestId = Interlocked.Increment(ref nextId);
                var tcs = new TaskCompletionSource<WorkerReply>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (closed)
                {
                    tcs.TrySetException(new IOException("Worker pipe closed."));
                    return tcs.Task;
                }
                int rowBytes = width * 4;
                int byteCount = rowBytes * height;
                int payloadLen = 17 + byteCount;
                var header = new byte[21];
                WriteInt32LE(header, 0, payloadLen);
                header[4] = WorkerProtocol.CmdOcr;
                WriteInt32LE(header, 5, requestId);
                WriteInt32LE(header, 9, width);
                WriteInt32LE(header, 13, height);
                WriteInt32LE(header, 17, byteCount);

                int rowsPerChunk = rowBytes <= 65536 ? Math.Max(1, 65536 / rowBytes) : 1;
                var chunk = new byte[rowsPerChunk * rowBytes];

                Pending[requestId] = tcs;
                bool partialWrite = false;
                try
                {
                    BitmapData data = image.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        lock (WriteLock)
                        {
                            if (closed) throw new IOException("Worker pipe closed.");
                            Pipe.Write(header, 0, header.Length);
                            partialWrite = true;
                            for (int y = 0; y < height; y += rowsPerChunk)
                            {
                                int take = Math.Min(rowsPerChunk, height - y);
                                for (int r = 0; r < take; r++)
                                    System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(data.Scan0, (y + r) * data.Stride), chunk, r * rowBytes, rowBytes);
                                Pipe.Write(chunk, 0, take * rowBytes);
                            }
                            Pipe.Flush();
                        }
                    }
                    finally { image.UnlockBits(data); }
                }
                catch (Exception ex)
                {
                    if (partialWrite)
                    {
                        closed = true;
                        try { Pipe.Dispose(); } catch (Exception) { }
                    }
                    TaskCompletionSource<WorkerReply> removed;
                    Pending.TryRemove(requestId, out removed);
                    tcs.TrySetException(ex is IOException ? ex : new IOException("Worker OCR write failed.", ex));
                }
                return tcs.Task;
            }

            public void SendFireAndForget(byte command, int requestId)
            {
                if (closed) return;
                byte[] frame = WorkerProtocol.FrameCommand(command, requestId, null);
                try
                {
                    lock (WriteLock)
                    {
                        if (closed || !Pipe.IsConnected) return;
                        Pipe.Write(frame, 0, frame.Length);
                        Pipe.Flush();
                    }
                }
                catch (Exception) { }
            }

            private void ReadLoop()
            {
                Exception failure = null;
                try
                {
                    while (!closed)
                    {
                        byte[] payload = WorkerProtocol.ReadFrame(Pipe);
                        if (payload == null) break;
                        int reqId = BitConverter.ToInt32(payload, 0);
                        byte status = payload[4];
                        TaskCompletionSource<WorkerReply> tcs;
                        if (Pending.TryRemove(reqId, out tcs))
                            tcs.TrySetResult(new WorkerReply { Status = status, Payload = payload });
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    closed = true;
                    var io = failure is IOException ? failure : new IOException("Worker disconnected.", failure);
                    foreach (KeyValuePair<int, TaskCompletionSource<WorkerReply>> entry in Pending)
                    {
                        TaskCompletionSource<WorkerReply> removed;
                        if (Pending.TryRemove(entry.Key, out removed))
                            removed.TrySetException(io);
                    }
                }
            }

            public void Dispose()
            {
                if (!closed) SendFireAndForget(WorkerProtocol.CmdShutdown, 0);
                closed = true;
                try { Pipe.Dispose(); }
                catch (Exception) { }
                try
                {
                    if (!Process.HasExited && !Process.WaitForExit(1500))
                        Process.Kill();
                }
                catch (Exception) { }
                try { Process.Dispose(); }
                catch (Exception) { }
            }
        }

        private static readonly object lifecycleLock = new object();
        private static WorkerSession activeSession;
        private static int activeRequests;
        private static int translatorLoaded;
        private static int lastUsedAt;
        private static bool hasLastUsed;

        public static bool IsRunning
        {
            get
            {
                lock (lifecycleLock)
                {
                    return activeSession != null && activeSession.IsAlive;
                }
            }
        }

        public static bool IsTranslatorLoaded
        {
            get { return Volatile.Read(ref translatorLoaded) != 0 && IsRunning; }
        }

        private delegate Task<WorkerReply> SessionSender(WorkerSession session, out int reqId);

        public static OcrRead ReadOcr(Bitmap image)
        {
            if (image == null) throw new ArgumentNullException("image");
            int width = image.Width;
            int height = image.Height;
            long byteCount = (long)width * (long)height * 4L;
            if (width <= 0 || height <= 0)
                return new OcrRead { Text = "", Blocks = new List<OcrBlock>(), ElapsedMs = 0 };
            if (byteCount > WorkerProtocol.MaxOcrPixelBytes)
                throw new WorkerUnavailableException("Image exceeds worker IPC limit.");

            WorkerReply reply = ExecuteSession((WorkerSession s, out int reqId) =>
                s.SendOcrAsync(image, width, height, out reqId), CancellationToken.None);

            return ParseOcrReply(reply);
        }

        public static string[] TranslateBatch(IList<string> segments, CancellationToken cancel)
        {
            if (segments == null || segments.Count == 0) return new string[0];
            cancel.ThrowIfCancellationRequested();

            WorkerReply reply = ExecuteRequest(WorkerProtocol.CmdTranslate, bw =>
            {
                bw.Write(segments.Count);
                for (int i = 0; i < segments.Count; i++)
                    WorkerProtocol.WriteString(bw, segments[i] ?? "");
            }, cancel);

            Interlocked.Exchange(ref translatorLoaded, 1);
            return ParseTranslateReply(reply, segments.Count);
        }

        public static bool TrimIfIdle(int now, int idleMs)
        {
            WorkerSession dead = null;
            if (!Monitor.TryEnter(lifecycleLock)) return false;
            try
            {
                if (activeSession == null) return false;
                if (Volatile.Read(ref activeRequests) > 0) return false;
                if (idleMs > 0 && hasLastUsed && unchecked(now - lastUsedAt) < idleMs) return false;
                dead = activeSession;
                activeSession = null;
                Interlocked.Exchange(ref translatorLoaded, 0);
                hasLastUsed = false;
                lastUsedAt = 0;
            }
            finally { Monitor.Exit(lifecycleLock); }

            if (dead != null)
            {
                dead.Dispose();
                return true;
            }
            return false;
        }

        public static void Shutdown()
        {
            WorkerSession dead;
            lock (lifecycleLock)
            {
                dead = activeSession;
                activeSession = null;
                Interlocked.Exchange(ref translatorLoaded, 0);
                hasLastUsed = false;
                lastUsedAt = 0;
            }
            if (dead != null) dead.Dispose();
        }

        private static WorkerSession EnsureSession()
        {
            lock (lifecycleLock)
            {
                if (activeSession != null)
                {
                    if (activeSession.IsAlive) return activeSession;
                    activeSession.Dispose();
                    activeSession = null;
                    Interlocked.Exchange(ref translatorLoaded, 0);
                }

                string exePath = typeof(InferenceWorkerClient).Assembly.Location;
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                    throw new WorkerUnavailableException("Worker executable not found.");

                int pid;
                using (Process self = Process.GetCurrentProcess()) pid = self.Id;
                string pipeName = "AskAnywhere.Worker." + pid + "." + Guid.NewGuid().ToString("N");
                Process proc = null;
                NamedPipeClientStream pipe = null;
                WorkerSession session = null;
                try
                {
                    var psi = new ProcessStartInfo(exePath, "--worker " + pid + " " + pipeName)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                    };
                    proc = Process.Start(psi);
                    if (proc == null) throw new WorkerUnavailableException("Failed to start worker process.");
                    pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                    pipe.Connect(5000);
                    session = new WorkerSession(proc, pipe);
                    proc = null;
                    pipe = null;

                    int reqId;
                    Task<WorkerReply> ping = session.SendAsync(WorkerProtocol.CmdPing, null, out reqId);
                    if (!ping.Wait(3000) || ping.Result.Status != WorkerProtocol.RespOk)
                        throw new WorkerUnavailableException("Worker ping handshake failed.");

                    lastUsedAt = Environment.TickCount;
                    hasLastUsed = true;
                    activeSession = session;
                    return session;
                }
                catch (Exception ex)
                {
                    if (session != null) session.Dispose();
                    if (pipe != null) { try { pipe.Dispose(); } catch (Exception) { } }
                    if (proc != null)
                    {
                        try { if (!proc.HasExited) proc.Kill(); } catch (Exception) { }
                        try { proc.Dispose(); } catch (Exception) { }
                    }
                    if (ex is WorkerUnavailableException) throw;
                    throw new WorkerUnavailableException("Worker initialization failed.", ex);
                }
            }
        }

        private static void DropSessionIfSame(WorkerSession target)
        {
            WorkerSession dead = null;
            lock (lifecycleLock)
            {
                if (activeSession == target)
                {
                    dead = activeSession;
                    activeSession = null;
                    Interlocked.Exchange(ref translatorLoaded, 0);
                }
            }
            if (dead != null) dead.Dispose();
        }

        private static WorkerReply ExecuteRequest(byte command, Action<BinaryWriter> writeBody, CancellationToken cancel)
        {
            return ExecuteSession((WorkerSession s, out int reqId) =>
                s.SendAsync(command, writeBody, out reqId), cancel);
        }

        private static WorkerReply ExecuteSession(SessionSender send, CancellationToken cancel)
        {
            Interlocked.Increment(ref activeRequests);
            try
            {
                lastUsedAt = Environment.TickCount;
                hasLastUsed = true;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    cancel.ThrowIfCancellationRequested();
                    WorkerSession session = EnsureSession();
                    int reqId;
                    Task<WorkerReply> task = send(session, out reqId);
                    try
                    {
                        using (cancel.Register(() => session.SendFireAndForget(WorkerProtocol.CmdCancel, reqId)))
                        {
                            task.Wait(cancel);
                        }
                        WorkerReply reply = task.Result;
                        if (reply.Status == WorkerProtocol.RespCanceled)
                            throw new OperationCanceledException(cancel);
                        if (reply.Status == WorkerProtocol.RespError)
                            throw new InvalidOperationException(ReadErrorMessage(reply.Payload));
                        if (reply.Status != WorkerProtocol.RespOk)
                            throw new InvalidOperationException("Unexpected worker status: " + reply.Status);
                        return reply;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (AggregateException ex)
                    {
                        Exception inner = ex.InnerException ?? ex;
                        if (inner is IOException)
                        {
                            DropSessionIfSame(session);
                            if (attempt == 0 && !cancel.IsCancellationRequested) continue;
                            throw new WorkerUnavailableException("Worker connection lost.", inner);
                        }
                        throw inner;
                    }
                    catch (IOException ex)
                    {
                        DropSessionIfSame(session);
                        if (attempt == 0 && !cancel.IsCancellationRequested) continue;
                        throw new WorkerUnavailableException("Worker connection lost.", ex);
                    }
                }
                throw new WorkerUnavailableException("Worker retries exhausted.");
            }
            finally
            {
                lastUsedAt = Environment.TickCount;
                hasLastUsed = true;
                Interlocked.Decrement(ref activeRequests);
            }
        }

        private static string ReadErrorMessage(byte[] payload)
        {
            if (payload == null || payload.Length <= 5) return "Worker error.";
            using (var ms = new MemoryStream(payload, 5, payload.Length - 5))
            using (var br = new BinaryReader(ms, Encoding.UTF8))
                return WorkerProtocol.ReadString(br);
        }

        private static OcrRead ParseOcrReply(WorkerReply reply)
        {
            using (var ms = new MemoryStream(reply.Payload, 5, reply.Payload.Length - 5))
            using (var br = new BinaryReader(ms, Encoding.UTF8))
            {
                long elapsed = br.ReadInt64();
                string text = WorkerProtocol.ReadString(br);
                int count = br.ReadInt32();
                var blocks = new List<OcrBlock>(Math.Max(0, Math.Min(count, 4096)));
                for (int i = 0; i < count; i++)
                {
                    int x = br.ReadInt32();
                    int y = br.ReadInt32();
                    int w = br.ReadInt32();
                    int h = br.ReadInt32();
                    string blockText = WorkerProtocol.ReadString(br);
                    blocks.Add(new OcrBlock { Bounds = new Rectangle(x, y, w, h), Text = blockText });
                }
                return new OcrRead { Text = text, Blocks = blocks, ElapsedMs = elapsed };
            }
        }

        private static string[] ParseTranslateReply(WorkerReply reply, int expectedCount)
        {
            using (var ms = new MemoryStream(reply.Payload, 5, reply.Payload.Length - 5))
            using (var br = new BinaryReader(ms, Encoding.UTF8))
            {
                int count = br.ReadInt32();
                if (count != expectedCount)
                    throw new InvalidOperationException("Worker translation count mismatch.");
                var output = new string[count];
                for (int i = 0; i < count; i++)
                    output[i] = WorkerProtocol.ReadString(br);
                return output;
            }
        }
    }

    internal static class InferenceWorkerServer
    {
        private const int ConnectTimeoutMs = 10000;
        private const int SelfIdleExitMs = 120 * 1000;

        public static void Run(string parentPidText, string pipeName)
        {
            int parentPid;
            if (!int.TryParse(parentPidText, out parentPid) || parentPid <= 0 || string.IsNullOrEmpty(pipeName))
                return;

            var parentWatch = new Thread(() => WatchParent(parentPid)) { IsBackground = true, Name = "AskAnywhere.ParentWatch" };
            parentWatch.Start();

            var security = new PipeSecurity();
            using (WindowsIdentity current = WindowsIdentity.GetCurrent())
            {
                if (current != null && current.User != null)
                    security.AddAccessRule(new PipeAccessRule(current.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            }

            NamedPipeServerStream pipe = null;
            var writeLock = new object();
            var activeCancels = new ConcurrentDictionary<int, CancellationTokenSource>();
            int activeTasks = 0;
            int lastActivity = Environment.TickCount;
            int stopping = 0;
            Timer idleTimer = null;

            try
            {
                pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 65536, 65536, security);
                IAsyncResult wait = pipe.BeginWaitForConnection(null, null);
                if (!wait.AsyncWaitHandle.WaitOne(ConnectTimeoutMs)) return;
                pipe.EndWaitForConnection(wait);

                Volatile.Write(ref lastActivity, Environment.TickCount);
                idleTimer = new Timer(_ =>
                {
                    if (Volatile.Read(ref stopping) != 0 || Volatile.Read(ref activeTasks) > 0) return;
                    int now = Environment.TickCount;
                    LocalTranslator.TrimIfIdle(now, 90 * 1000);
                    if (unchecked(now - Volatile.Read(ref lastActivity)) >= SelfIdleExitMs)
                    {
                        Interlocked.Exchange(ref stopping, 1);
                        try { if (pipe != null) pipe.Close(); } catch (Exception) { }
                    }
                }, null, 15000, 15000);

                while (Volatile.Read(ref stopping) == 0 && pipe.IsConnected)
                {
                    byte[] payload = WorkerProtocol.ReadFrame(pipe);
                    if (payload == null) break;
                    Volatile.Write(ref lastActivity, Environment.TickCount);

                    byte cmd = payload[0];
                    int reqId = BitConverter.ToInt32(payload, 1);

                    if (cmd == WorkerProtocol.CmdShutdown)
                    {
                        Interlocked.Exchange(ref stopping, 1);
                        break;
                    }
                    if (cmd == WorkerProtocol.CmdPing)
                    {
                        SendResponse(pipe, writeLock, WorkerProtocol.FrameResponse(reqId, WorkerProtocol.RespOk, null));
                        continue;
                    }
                    if (cmd == WorkerProtocol.CmdCancel)
                    {
                        CancellationTokenSource target;
                        if (activeCancels.TryGetValue(reqId, out target))
                        {
                            try { target.Cancel(); } catch (Exception) { }
                        }
                        continue;
                    }

                    if (cmd == WorkerProtocol.CmdOcr || cmd == WorkerProtocol.CmdTranslate)
                    {
                        byte[] capturedPayload = payload;
                        Interlocked.Increment(ref activeTasks);
                        Task.Run(() =>
                        {
                            var cts = new CancellationTokenSource();
                            activeCancels[reqId] = cts;
                            try
                            {
                                if (cmd == WorkerProtocol.CmdOcr)
                                    HandleOcr(pipe, writeLock, reqId, capturedPayload);
                                else
                                    HandleTranslate(pipe, writeLock, reqId, capturedPayload, cts.Token);
                            }
                            finally
                            {
                                CancellationTokenSource removed;
                                activeCancels.TryRemove(reqId, out removed);
                                cts.Dispose();
                                Volatile.Write(ref lastActivity, Environment.TickCount);
                                Interlocked.Decrement(ref activeTasks);
                            }
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine("Worker exit: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref stopping, 1);
                if (idleTimer != null) idleTimer.Dispose();
                foreach (KeyValuePair<int, CancellationTokenSource> pair in activeCancels)
                {
                    try { pair.Value.Cancel(); } catch (Exception) { }
                }
                if (pipe != null) { try { pipe.Dispose(); } catch (Exception) { } }
                LocalTranslator.Release();
                PaddleOcr.Release();
                OcrEngine.Release();
            }
        }

        private static void WatchParent(int parentPid)
        {
            try
            {
                using (Process parent = Process.GetProcessById(parentPid))
                {
                    parent.WaitForExit();
                }
            }
            catch (Exception) { }
            Environment.Exit(0);
        }

        private static void HandleOcr(NamedPipeServerStream pipe, object writeLock, int reqId, byte[] payload)
        {
            try
            {
                Bitmap bmp;
                using (var ms = new MemoryStream(payload, 5, payload.Length - 5))
                using (var br = new BinaryReader(ms, Encoding.UTF8))
                {
                    int w = br.ReadInt32();
                    int h = br.ReadInt32();
                    int byteCount = br.ReadInt32();
                    long expectedBytes = (long)w * (long)h * 4L;
                    if (w <= 0 || h <= 0 || expectedBytes > WorkerProtocol.MaxOcrPixelBytes || byteCount != (int)expectedBytes)
                        throw new InvalidDataException("Invalid OCR dimensions.");
                    byte[] pixels = br.ReadBytes(byteCount);
                    if (pixels.Length != byteCount) throw new EndOfStreamException();

                    bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                    try
                    {
                        BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                        try
                        {
                            int rowBytes = w * 4;
                            for (int y = 0; y < h; y++)
                                System.Runtime.InteropServices.Marshal.Copy(pixels, y * rowBytes, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
                        }
                        finally { bmp.UnlockBits(data); }
                    }
                    catch { bmp.Dispose(); throw; }
                }

                OcrRead read;
                using (bmp)
                {
                    read = LocalOcr.ReadAsync(bmp).GetAwaiter().GetResult();
                }

                byte[] frame = WorkerProtocol.FrameResponse(reqId, WorkerProtocol.RespOk, bw =>
                {
                    bw.Write(read.ElapsedMs);
                    WorkerProtocol.WriteString(bw, read.Text ?? "");
                    List<OcrBlock> blocks = read.Blocks ?? new List<OcrBlock>();
                    bw.Write(blocks.Count);
                    for (int i = 0; i < blocks.Count; i++)
                    {
                        OcrBlock b = blocks[i];
                        bw.Write(b.Bounds.X);
                        bw.Write(b.Bounds.Y);
                        bw.Write(b.Bounds.Width);
                        bw.Write(b.Bounds.Height);
                        WorkerProtocol.WriteString(bw, b.Text ?? "");
                    }
                });
                SendResponse(pipe, writeLock, frame);
            }
            catch (Exception ex)
            {
                SendResponse(pipe, writeLock, WorkerProtocol.FrameResponse(reqId, WorkerProtocol.RespError,
                    bw => WorkerProtocol.WriteString(bw, ex.Message)));
            }
        }

        private static void HandleTranslate(NamedPipeServerStream pipe, object writeLock, int reqId, byte[] payload, CancellationToken cancel)
        {
            try
            {
                List<string> segments;
                using (var ms = new MemoryStream(payload, 5, payload.Length - 5))
                using (var br = new BinaryReader(ms, Encoding.UTF8))
                {
                    int count = br.ReadInt32();
                    if (count < 0 || count > 4096) throw new InvalidDataException("Invalid translation batch size.");
                    segments = new List<string>(count);
                    for (int i = 0; i < count; i++)
                        segments.Add(WorkerProtocol.ReadString(br));
                }

                string[] translated = LocalTranslator.TranslateBatch(segments, cancel);
                byte[] frame = WorkerProtocol.FrameResponse(reqId, WorkerProtocol.RespOk, bw =>
                {
                    bw.Write(translated.Length);
                    for (int i = 0; i < translated.Length; i++)
                        WorkerProtocol.WriteString(bw, translated[i] ?? "");
                });
                SendResponse(pipe, writeLock, frame);
            }
            catch (OperationCanceledException)
            {
                SendResponse(pipe, writeLock, WorkerProtocol.FrameResponse(reqId, WorkerProtocol.RespCanceled, null));
            }
            catch (Exception ex)
            {
                SendResponse(pipe, writeLock, WorkerProtocol.FrameResponse(reqId, WorkerProtocol.RespError,
                    bw => WorkerProtocol.WriteString(bw, ex.Message)));
            }
        }

        private static void SendResponse(NamedPipeServerStream pipe, object writeLock, byte[] frame)
        {
            try
            {
                lock (writeLock)
                {
                    if (!pipe.IsConnected) return;
                    pipe.Write(frame, 0, frame.Length);
                    pipe.Flush();
                }
            }
            catch (Exception) { }
        }
    }
}
