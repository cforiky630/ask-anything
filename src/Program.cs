using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AskEverywhere
{
    internal static class Program
    {
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool SetProcessDPIAware();
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetDllDirectory(string pathName);

        private static Mutex instanceGuard;

        [STAThread]
        private static void Main(string[] args)
        {
            SetDllDirectory("");
            if (args != null && args.Length >= 3 && args[0] == "--worker")
            {
                InferenceWorkerServer.Run(args[1], args[2]);
                return;
            }
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Trace.WriteLine(e.ExceptionObject);
            // Keep Screen.Bounds, mouse coordinates and captured pixels in the same
            // physical coordinate space on monitors with different scaling.
            try { if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetProcessDPIAware(); }
            catch (EntryPointNotFoundException) { SetProcessDPIAware(); }
            Application.EnableVisualStyles();
            // A second copy would install a second global keyboard hook and both
            // would fight over plain F1, so only one instance is allowed per session.
            bool createdNew;
            instanceGuard = new Mutex(true, @"Local\AskEverywhere.SingleInstance", out createdNew);
            if (!createdNew)
            {
                instanceGuard.Dispose();
                instanceGuard = null;
                MessageBox.Show("应用已在运行。", "AskAnywhere");
                return;
            }
            InferenceWorkerClient.Enabled = !string.Equals(
                Environment.GetEnvironmentVariable("ASK_EVERYWHERE_IN_PROCESS"), "1", StringComparison.Ordinal);
            AppPreferences.Load();
            Application.SetCompatibleTextRenderingDefault(false);
            try { Application.Run(new TrayContext()); }
            finally { ReleaseInstance(); }
        }

        private static void ReleaseInstance()
        {
            if (instanceGuard == null) return;
            try { instanceGuard.ReleaseMutex(); }
            catch (ApplicationException) { }
            instanceGuard.Dispose();
            instanceGuard = null;
        }
    }

    internal sealed class TrayContext : ApplicationContext
    {
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint RegisterClipboardFormat(string format);
        [DllImport("user32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);
        [DllImport("user32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetClipboardData(uint uFormat);
        [DllImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GlobalLock(IntPtr hMem);
        [DllImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GlobalUnlock(IntPtr hMem);
        [DllImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern UIntPtr GlobalSize(IntPtr hMem);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("kernel32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool BringWindowToTop(IntPtr window);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr SetActiveWindow(IntPtr window);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr SetFocus(IntPtr window);
        private const int SwShow = 5;

        internal static int ModalDialogDepth;
        internal static int ShortcutCaptureDepth;

        private readonly Icon appIcon;
        private readonly NotifyIcon tray;
        private readonly HotkeyWindow hotkey;
        private readonly List<SelectionForm> selections = new List<SelectionForm>();
        private readonly List<SelectionForm> fadingSelections = new List<SelectionForm>();
        private readonly List<CapturePreviewForm> previews = new List<CapturePreviewForm>();
        private readonly List<ResultCard> pastedCards = new List<ResultCard>();
        private CapturePreviewForm preview;
        private SettingsForm settings;
        private readonly ToolStripItem captureMenuItem;
        private readonly ToolStripItem pasteMenuItem;
        private readonly ToolStripItem copyMenuItem;
        private readonly ToolStripItem saveMenuItem;
        private readonly ToolStripItem resetMenuItem;
        private readonly ToolStripItem askMenuItem;
        private readonly ToolStripItem[] previewActions;
        private readonly Action shortcutsChangedHandler;
        // How long the optional UI Automation pass may take before it is abandoned.
        private const int UiaBudgetMs = 1500;
        // How long the OCR and translation models may stay resident after their last use.
        private const int ModelIdleMs = 90 * 1000;
        private const int ModelIdleSweepMs = 30 * 1000;
        private readonly System.Windows.Forms.Timer idleTrim;
        private CancellationTokenSource uiaCancel;
        private int selectionSession;
        private int trimmingModels;
        private bool selecting;
        private bool closingSelections;
        private bool exited;

        public TrayContext()
        {
            appIcon = VisualTheme.CreateAppIcon();
            var menu = VisualTheme.CreateMenu();
            captureMenuItem = menu.Items.Add("划取屏幕  F1", null, (s, e) => StartSelection());
            pasteMenuItem = menu.Items.Add("贴出剪贴板  F3", null, (s, e) => PasteClipboard());
            var previewSeparator = new ToolStripSeparator();
            menu.Items.Add(previewSeparator);
            copyMenuItem = menu.Items.Add("复制当前内容  Ctrl+C", null, (s, e) => { if (preview != null) preview.PerformAction(CaptureAction.Copy); });
            saveMenuItem = menu.Items.Add("保存当前选区  Ctrl+S", null, (s, e) => { if (preview != null) preview.SaveImage(); });
            resetMenuItem = menu.Items.Add("还原预览大小  Ctrl+0", null, (s, e) => { if (preview != null) preview.ResetZoom(); });
            var extract = menu.Items.Add("提取文字", null, async (s, e) => { if (preview != null) await preview.ExtractAsync(); });
            askMenuItem = menu.Items.Add("回答问题  Ctrl+Enter", null, (s, e) => { if (preview != null) preview.OpenQuestion(); });
            previewActions = new ToolStripItem[] { previewSeparator, copyMenuItem, saveMenuItem, resetMenuItem, extract, askMenuItem };
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("设置…", null, (s, e) => OpenSettings());
            menu.Items.Add("退出", null, (s, e) => ExitThread());
            Point menuAnchor = Point.Empty;
            menu.Opening += (s, e) => {
                menuAnchor = Cursor.Position;
                bool hasPreview = preview != null && !preview.IsDisposed;
                foreach (ToolStripItem item in previewActions)
                    item.Available = hasPreview;
            };
            menu.Opened += (s, e) => menu.Location =
                TrayMenuLocation(menuAnchor, menu.Size, Screen.FromPoint(menuAnchor).WorkingArea);
            tray = new NotifyIcon {
                Icon = appIcon,
                Text = "AskAnywhere · F1 截图 / F3 贴图",
                ContextMenuStrip = menu,
                Visible = true
            };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) StartSelection(); };
            tray.MouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left) StartSelection(); };
            hotkey = new HotkeyWindow(
                () => { if (Volatile.Read(ref ModalDialogDepth) == 0 && Volatile.Read(ref ShortcutCaptureDepth) == 0) StartSelection(); },
                () => { if (Volatile.Read(ref ModalDialogDepth) == 0 && Volatile.Read(ref ShortcutCaptureDepth) == 0) PasteClipboard(); },
                HandleSelectionEscape,
                () => selecting && !closingSelections && !exited && Volatile.Read(ref ModalDialogDepth) == 0 && Volatile.Read(ref ShortcutCaptureDepth) == 0,
                AppPreferences.GetShortcut(ShortcutAction.Capture),
                AppPreferences.GetShortcut(ShortcutAction.Paste));
            shortcutsChangedHandler = ApplyShortcuts;
            AppPreferences.ShortcutsChanged += shortcutsChangedHandler;
            ApplyShortcuts();
            if (!hotkey.Register())
                MessageBox.Show(AppPreferences.FormatCompact(ShortcutAction.Capture) + " 不可用，请从托盘启动截图。", "AskAnywhere");
            // Both local models load on first use and are released again once the app
            // has been idle for a while. Eagerly warming them pinned 137 MB of ONNX
            // weights, plus the arenas they grow into, for the whole tray session.
            idleTrim = new System.Windows.Forms.Timer { Interval = ModelIdleSweepMs };
            idleTrim.Tick += (s, e) => TrimIdleModels();
            idleTrim.Start();
        }

        // Hands the model sessions back to the OS after a quiet period. Reloading
        // costs about 450 ms for the translator and 150 ms for the OCR engine, which
        // the next extraction hides behind its own progress state.
        private void TrimIdleModels()
        {
            if (exited || Interlocked.CompareExchange(ref trimmingModels, 1, 0) != 0) return;
            // A bridge from an older build, or a runtime without the teardown entry
            // point, must not take the tray down with it: the sessions simply stay.
            Task.Run(() =>
            {
                try
                {
                    int now = Environment.TickCount;
                    bool trimmedWorker = InferenceWorkerClient.TrimIfIdle(now, ModelIdleMs);
                    LocalTranslator.TrimIfIdle(now, ModelIdleMs);
                    PaddleOcr.TrimIfIdle(now, ModelIdleMs);
                    OcrEngine.TrimIfIdle(now, ModelIdleMs);
                    if (trimmedWorker)
                    {
                        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                        GC.Collect(2, GCCollectionMode.Forced, false);
                    }
                }
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                finally { Volatile.Write(ref trimmingModels, 0); }
            });
        }

        private static Point TrayMenuLocation(Point anchor, Size size, Rectangle work)
        {
            const int gap = 4;
            int x = anchor.X - size.Width / 2;
            int y = Math.Min(anchor.Y, work.Bottom) - size.Height - gap;
            if (anchor.X < work.Left || anchor.X >= work.Right)
            {
                x = anchor.X < work.Left ? work.Left + gap : work.Right - size.Width - gap;
                y = anchor.Y - size.Height / 2;
            }
            else if (y < work.Top)
            {
                y = Math.Max(anchor.Y, work.Top) + gap;
            }
            return new Point(
                Math.Max(work.Left, Math.Min(x, work.Right - size.Width)),
                Math.Max(work.Top, Math.Min(y, work.Bottom - size.Height)));
        }

        private void StartSelection()
        {
            if (selecting || exited) return;
            selecting = true;
            hotkey.ResetEscapeState();
            int sessionId = ++selectionSession;
            CancellationTokenSource previousCancel = uiaCancel;
            var cts = new CancellationTokenSource();
            uiaCancel = cts;
            if (previousCancel != null) { previousCancel.Cancel(); previousCancel.Dispose(); }
            try
            {
                if (settings != null && !settings.IsDisposed) { settings.Close(); settings = null; }
                Point initialCursor = Cursor.Position;
                IntPtr initialWindow = RegionPreselector.WindowAt(initialCursor);
                Rectangle initialBounds = RegionPreselector.BoundsOf(initialWindow);
                List<Rectangle> regions = RegionPreselector.CaptureWindows(initialCursor);
                // Capture every monitor before showing any overlay, so one
                // overlay cannot appear in another monitor's screenshot.
                foreach (Screen monitor in Screen.AllScreens)
                {
                    Rectangle bounds = monitor.Bounds;
                    var bright = new FrameBuffer(bounds.Width, bounds.Height);
                    try
                    {
                        using (Graphics g = Graphics.FromHdc(bright.Dc))
                            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                        bright.ForceOpaqueAlpha();
                        var overlay = new SelectionForm(bounds, bright, regions, initialCursor, initialBounds);
                        overlay.SelectionEngaged += () => {
                            foreach (SelectionForm other in selections)
                                if (other != overlay) other.ClearSelection();
                        };
                        overlay.PreviewRequested += EndSelection;
                        overlay.FormClosed += (s, e) => {
                            if (selectionSession == sessionId) EndSelection(null, Rectangle.Empty);
                        };
                        selections.Add(overlay);
                    }
                    catch { bright.Dispose(); throw; }
                }
                foreach (SelectionForm overlay in selections) overlay.Show();
                // Prefer focus on the display that currently contains the mouse.
                Screen active = Screen.FromPoint(Cursor.Position);
                SelectionForm focusedOverlay = null;
                foreach (SelectionForm overlay in selections)
                    if (overlay.Bounds == active.Bounds) { focusedOverlay = overlay; break; }
                if (focusedOverlay == null && selections.Count > 0) focusedOverlay = selections[0];
                FocusOverlay(focusedOverlay);
                if (initialWindow != IntPtr.Zero)
                {
                    IntPtr targetWindow = initialWindow;
                    SelectionForm dispatcher = selections[0];
                    Task.Run(async () =>
                    {
                        Task<List<Rectangle>> probe = Task.Run(() => RegionPreselector.CaptureControls(targetWindow, cts.Token));
                        // UI Automation calls into the target process can block for a long
                        // time when that app hangs. Refinement is optional, so drop it and
                        // keep the window rectangle instead of waiting forever.
                        if (await Task.WhenAny(probe, Task.Delay(UiaBudgetMs)) != probe) { cts.Cancel(); return; }
                        if (probe.IsFaulted || probe.IsCanceled || cts.IsCancellationRequested) return;
                        List<Rectangle> controls = probe.Result;
                        try
                        {
                            dispatcher.BeginInvoke(new Action(() => {
                                if (!selecting || selectionSession != sessionId || cts.IsCancellationRequested || dispatcher.IsDisposed) return;
                                foreach (SelectionForm overlay in selections)
                                    overlay.AddControlRegions(controls);
                                // Only apps that expose no useful controls need the visual pass.
                                if (controls.Count <= 4)
                                {
                                    SelectionForm activeOverlay = null;
                                    foreach (SelectionForm overlay in selections)
                                        if (overlay.Bounds.Contains(initialCursor)) { activeOverlay = overlay; break; }
                                    if (activeOverlay == null) return;
                                    Rectangle nearby = new Rectangle(initialCursor.X - 800, initialCursor.Y - 600, 1600, 1200);
                                    Rectangle area = Rectangle.Intersect(initialBounds, nearby);
                                    Point origin;
                                    Bitmap crop = activeOverlay.CopySnapshot(area, out origin);
                                    if (crop == null) return;
                                    Task.Run(() => {
                                        try { return VisualBlockDetector.Capture(crop, origin); }
                                        finally { crop.Dispose(); }
                                    }).ContinueWith(blocks => {
                                        if (blocks.IsFaulted || blocks.IsCanceled || cts.IsCancellationRequested) return;
                                        try
                                        {
                                            dispatcher.BeginInvoke(new Action(() => {
                                                if (!selecting || selectionSession != sessionId || cts.IsCancellationRequested || dispatcher.IsDisposed) return;
                                                foreach (SelectionForm overlay in selections)
                                                    overlay.AddControlRegions(blocks.Result);
                                            }));
                                        }
                                        catch (InvalidOperationException) { }
                                    });
                                }
                            }));
                        }
                        catch (InvalidOperationException) { }
                    });
                }
            }
            catch (Exception ex)
            {
                EndSelection(null, Rectangle.Empty);
                MessageBox.Show(ex.Message, "截图失败");
            }
        }

        private static void FocusOverlay(Form window)
        {
            if (window == null || window.IsDisposed || !window.IsHandleCreated) return;
            IntPtr target = window.Handle;
            IntPtr foreground = GetForegroundWindow();
            uint currentThread = GetCurrentThreadId();
            uint ignoredProcess;
            uint foregroundThread = foreground != IntPtr.Zero
                ? GetWindowThreadProcessId(foreground, out ignoredProcess)
                : 0;
            bool attached = false;
            try
            {
                if (foregroundThread != 0 && foregroundThread != currentThread)
                    attached = AttachThreadInput(currentThread, foregroundThread, true);
                BringWindowToTop(target);
                ShowWindow(target, SwShow);
                SetForegroundWindow(target);
                SetActiveWindow(target);
                SetFocus(target);
                window.Activate();
                window.Focus();
            }
            finally
            {
                if (attached) AttachThreadInput(currentThread, foregroundThread, false);
            }
        }

        private void HandleSelectionEscape()
        {
            if (!selecting || closingSelections || exited || Volatile.Read(ref ModalDialogDepth) != 0) return;
            foreach (SelectionForm overlay in new List<SelectionForm>(selections))
            {
                if (overlay != null && !overlay.IsDisposed && overlay.CancelActiveSubMode())
                    return;
            }
            EndSelection(null, Rectangle.Empty);
        }

        private void RegisterPreview(CapturePreviewForm created)
        {
            previews.Add(created);
            preview = created;
            // Local weights load only when a local translation is actually requested.
            created.Activated += (s, e) => { preview = created; };
            created.FormClosed += (s, e) =>
            {
                previews.Remove(created);
                if (preview == created)
                    preview = previews.Count > 0 ? previews[previews.Count - 1] : null;
            };
        }

        private void EndSelection(Bitmap image, Rectangle selectedBounds, CaptureAction action = CaptureAction.Preview)
        {
            if (closingSelections) { if (image != null) image.Dispose(); return; }
            closingSelections = true;
            try
            {
                CancellationTokenSource activeCancel = uiaCancel;
                uiaCancel = null;
                if (activeCancel != null) { activeCancel.Cancel(); activeCancel.Dispose(); }
                if (selecting || selections.Count > 0) selectionSession++;
                List<SelectionForm> dying = new List<SelectionForm>(selections);
                selections.Clear();
                selecting = false;
                if (image != null)
                {
                    CaptureToolbar handoff = null;
                    foreach (SelectionForm overlay in dying)
                    {
                        CaptureToolbar taken = overlay.TakeToolbar();
                        if (taken != null) handoff = taken;
                    }
                    // Show and paint the preview (and its question bar) before the overlay fades,
                    // so there is never an empty frame between the selection and the preview.
                    var created = new CapturePreviewForm(image, selectedBounds, OpenSettings, handoff);
                    RegisterPreview(created);
                    created.Show();
                    created.Update();
                    if (action != CaptureAction.Preview) created.PerformAction(action);
                }
                foreach (SelectionForm overlay in dying)
                {
                    SelectionForm tracked = overlay;
                    if (!tracked.IsDisposed)
                    {
                        fadingSelections.Add(tracked);
                        tracked.Disposed += (s, e) => fadingSelections.Remove(tracked);
                        tracked.DismissSmoothly();
                    }
                }
            }
            finally { closingSelections = false; }
        }

        // F3 pins the active capture selection or pastes the clipboard (image, Markdown,
        // HTML fragment, or simple table) as a floating preview or standalone card.
        public void PasteClipboard()
        {
            if (selecting)
            {
                foreach (SelectionForm overlay in selections)
                {
                    if (overlay.HasSelection)
                    {
                        overlay.PinSelection();
                        return;
                    }
                }
                EndSelection(null, Rectangle.Empty);
            }

            Bitmap clipImage;
            if (TryGetClipboardImage(out clipImage))
            {
                Rectangle bounds = ResolvePasteImageBounds(clipImage.Size);
                var pastedPreview = new CapturePreviewForm(clipImage, bounds, OpenSettings) { IsPaste = true };
                RegisterPreview(pastedPreview);
                pastedPreview.Show();
                pastedPreview.Update();
                return;
            }

            string markdown;
            string heading;
            if (TryGetClipboardText(out markdown, out heading))
            {
                PasteTextCard(markdown, heading);
            }
        }

        private Rectangle ResolvePasteImageBounds(Size imageSize)
        {
            Rectangle copied;
            if (CaptureExport.ConsumeCopiedBounds(imageSize, out copied))
            {
                bool occupied = false;
                foreach (CapturePreviewForm existing in previews)
                    if (!existing.IsDisposed && existing.ImageBounds.Location == copied.Location) { occupied = true; break; }
                if (!occupied) return new Rectangle(copied.Location, imageSize);
            }
            Point cursor = Cursor.Position;
            Rectangle work = Screen.FromPoint(cursor).WorkingArea;
            int w = imageSize.Width;
            int h = imageSize.Height;
            int x = Math.Max(work.Left + 8, Math.Min(cursor.X - w / 2, work.Right - w - 8));
            int y = Math.Max(work.Top + 8, Math.Min(cursor.Y - h / 2, work.Bottom - h - 8));
            Point location = AvoidOverlap(new Point(x, y), work, w, h);
            return new Rectangle(location.X, location.Y, w, h);
        }

        private Point AvoidOverlap(Point desired, Rectangle work, int width, int height)
        {
            Point pt = desired;
            for (int step = 0; step < 8; step++)
            {
                bool collision = false;
                foreach (CapturePreviewForm p in previews)
                    if (!p.IsDisposed && Math.Abs(p.ImageBounds.Left - pt.X) < 12 && Math.Abs(p.ImageBounds.Top - pt.Y) < 12) { collision = true; break; }
                if (!collision)
                {
                    foreach (ResultCard c in pastedCards)
                        if (!c.IsDisposed && Math.Abs(c.Left - pt.X) < 12 && Math.Abs(c.Top - pt.Y) < 12) { collision = true; break; }
                }
                if (!collision) break;
                pt = new Point(
                    Math.Min(Math.Max(work.Left + 8, work.Right - width - 8), pt.X + 22),
                    Math.Min(Math.Max(work.Top + 8, work.Bottom - height - 8), pt.Y + 22));
            }
            return pt;
        }

        private void PasteTextCard(string markdown, string heading)
        {
            Bitmap rendered = MarkdownView.RenderToBitmap(markdown);
            Rectangle bounds = ResolvePasteImageBounds(rendered.Size);
            var pastedPreview = new CapturePreviewForm(rendered, bounds, OpenSettings, null, markdown) { IsPaste = true };
            RegisterPreview(pastedPreview);
            pastedPreview.Show();
            pastedPreview.Update();
        }

        private static bool TryGetClipboardImage(out Bitmap result)
        {
            result = null;
            try
            {
                // Browsers, Snipping Tool and most editors publish real PNG bytes, which
                // keep their alpha intact. The DIB path below cannot be trusted with it.
                if (Clipboard.ContainsData("PNG"))
                {
                    var stream = Clipboard.GetData("PNG") as System.IO.Stream;
                    if (stream != null)
                    {
                        using (stream)
                        {
                            using (Image png = Image.FromStream(stream))
                                if (png.Width > 0 && png.Height > 0)
                                    result = Flatten(png, AlphaHandling.OverWhite);
                        }
                        if (result != null) return true;
                    }
                }
                if (Clipboard.ContainsImage())
                {
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        try
                        {
                            using (Image raw = Clipboard.GetImage())
                            {
                                if (raw != null && raw.Width > 0 && raw.Height > 0)
                                {
                                    result = Flatten(raw, AlphaHandling.Opaque);
                                    return true;
                                }
                            }
                            break;
                        }
                        catch (ExternalException)
                        {
                            // Another process still held the clipboard open. A half read
                            // is what produced the occasional black paste.
                            Thread.Sleep(40);
                        }
                    }
                }
                if (Clipboard.ContainsFileDropList())
                {
                    StringCollection files = Clipboard.GetFileDropList();
                    if (files != null && files.Count > 0)
                    {
                        string path = files[0];
                        string ext = Path.GetExtension(path);
                        if (!string.IsNullOrEmpty(ext) && File.Exists(path) &&
                            (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                             ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                             ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                             ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
                             ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)))
                        {
                            using (Image raw = Image.FromFile(path))
                            {
                                if (raw.Width > 0 && raw.Height > 0)
                                {
                                    result = Flatten(raw, ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ? AlphaHandling.OverWhite : AlphaHandling.Opaque);
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        // Copies the source into a bitmap this process owns.
        //
        // Clipboard images arrive as a DIB whose alpha bytes mean nothing: GDI+ hands
        // back a 32bpp bitmap where whole regions carry alpha 0. Anything drawn through
        // Graphics premultiplies by that alpha first and the colour is gone, which is
        // what produced the black blocks after F3. Reading the pixels directly and
        // writing them out keeps the colour values, and a real alpha channel is kept
        // when the bytes came from a PNG.
        // How the pasted pixels should treat transparency. A clipboard DIB carries alpha
        // bytes that mean nothing, a PNG carries a real ramp, and a screenshot tool should
        // show that ramp against paper rather than against the window's dark matte.
        private enum AlphaHandling { Opaque, Keep, OverWhite }

        private static Bitmap Flatten(Image source, AlphaHandling alpha)
        {
            var bitmap = source as Bitmap;
            if (bitmap != null)
            {
                Bitmap copied = CopyPixels(bitmap, true);
                if (copied != null)
                {
                    if (alpha == AlphaHandling.Opaque) DropAlpha(copied, false);
                    else if (alpha == AlphaHandling.OverWhite) DropAlpha(copied, true);
                    return copied;
                }
            }
            // Metafiles and exotic formats go through GDI+, which cannot rescue zeroed
            // alpha but does understand vector content.
            var fallback = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(fallback))
            {
                graphics.Clear(Color.White);
                graphics.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height));
            }
            return fallback;
        }

        private static unsafe Bitmap CopyPixels(Bitmap source, bool keepAlpha)
        {
            PixelFormat format = source.PixelFormat;
            bool bgr32 = format == PixelFormat.Format32bppArgb || format == PixelFormat.Format32bppPArgb ||
                         format == PixelFormat.Format32bppRgb;
            bool bgr24 = format == PixelFormat.Format24bppRgb;
            if (!bgr32 && !bgr24) return null;

            var target = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
            var area = new Rectangle(0, 0, source.Width, source.Height);
            BitmapData sourceData;
            try { sourceData = source.LockBits(area, ImageLockMode.ReadOnly, format); }
            catch (Exception) { target.Dispose(); return null; }
            BitmapData targetData = target.LockBits(area, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                bool premultiplied = format == PixelFormat.Format32bppPArgb;
                for (int y = 0; y < source.Height; y++)
                {
                    byte* from = (byte*)sourceData.Scan0 + y * sourceData.Stride;
                    byte* to = (byte*)targetData.Scan0 + y * targetData.Stride;
                    for (int x = 0; x < source.Width; x++, from += bgr24 ? 3 : 4, to += 4)
                    {
                        byte blue = from[0], green = from[1], red = from[2];
                        byte alpha = (bgr24 || format == PixelFormat.Format32bppRgb) ? (byte)255 : from[3];
                        if (premultiplied && alpha != 0 && alpha != 255)
                        {
                            blue = (byte)Math.Min(255, blue * 255 / alpha);
                            green = (byte)Math.Min(255, green * 255 / alpha);
                            red = (byte)Math.Min(255, red * 255 / alpha);
                        }
                        to[0] = blue;
                        to[1] = green;
                        to[2] = red;
                        to[3] = keepAlpha ? alpha : (byte)255;
                    }
                }
            }
            finally
            {
                source.UnlockBits(sourceData);
                target.UnlockBits(targetData);
            }
            return target;
        }



        // Drops the alpha channel. A clipboard DIB stores alpha bytes that mean nothing -
        // they come back as opaque or zero, never as a ramp - so forcing the channel
        // opaque keeps the picture as it looked. A real transparent PNG does carry a ramp,
        // and there "transparent" has to land on white: forcing it opaque would leave the
        // premultiplied zeroes behind as black.
        private static unsafe void DropAlpha(Bitmap bitmap, bool compositeOverWhite)
        {
            var area = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            BitmapData data = bitmap.LockBits(area, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < bitmap.Height; y++)
                {
                    byte* row = (byte*)data.Scan0 + y * data.Stride;
                    for (int x = 0; x < bitmap.Width; x++, row += 4)
                    {
                        byte alpha = row[3];
                        if (compositeOverWhite && alpha != 255)
                        {
                            int inverse = 255 - alpha;
                            row[0] = (byte)((row[0] * alpha + 255 * inverse) / 255);
                            row[1] = (byte)((row[1] * alpha + 255 * inverse) / 255);
                            row[2] = (byte)((row[2] * alpha + 255 * inverse) / 255);
                        }
                        row[3] = 255;
                    }
                }
            }
            finally { bitmap.UnlockBits(data); }
        }

        private static bool TryGetClipboardText(out string markdown, out string heading)
        {
            markdown = "";
            heading = "贴出文本";
            try
            {
                string plain = Clipboard.ContainsText(TextDataFormat.UnicodeText)
                    ? Clipboard.GetText(TextDataFormat.UnicodeText)
                    : (Clipboard.ContainsText() ? Clipboard.GetText() : "");
                string cfHtml = ReadClipboardHtml();

                if (!string.IsNullOrWhiteSpace(plain) && MarkdownView.LooksLikeHtml(plain))
                {
                    markdown = MarkdownView.HtmlToMarkdown(plain);
                    heading = DeriveHeading(markdown, "贴出 HTML");
                }
                else if (!HasExplicitMarkdownOrTsv(plain) && HasSemanticHtml(cfHtml))
                {
                    string converted = MarkdownView.HtmlToMarkdown(cfHtml);
                    if (!string.IsNullOrWhiteSpace(converted))
                    {
                        markdown = converted;
                        heading = DeriveHeading(markdown, "贴出富文本");
                    }
                    else if (!string.IsNullOrWhiteSpace(plain))
                    {
                        markdown = plain.Trim();
                        heading = DeriveHeading(markdown, "贴出文本");
                    }
                }
                else if (!string.IsNullOrWhiteSpace(plain))
                {
                    string trimmed = plain.Trim('\r', '\n');
                    string fence = MarkdownView.AsCodeBlock(trimmed);
                    if (fence != null)
                    {
                        // Copied from an editor or a terminal: keep it monospaced with the
                        // code background instead of letting it reflow as prose.
                        markdown = fence;
                        heading = "贴出代码 · " + MarkdownView.GuessLanguage(trimmed);
                    }
                    else
                    {
                        markdown = trimmed;
                        heading = DeriveHeading(markdown, "贴出文本");
                    }
                }
                else if (!string.IsNullOrWhiteSpace(cfHtml))
                {
                    markdown = MarkdownView.HtmlToMarkdown(cfHtml);
                    heading = DeriveHeading(markdown, "贴出 HTML");
                }
            }
            catch { }
            return !string.IsNullOrWhiteSpace(markdown);
        }

        // WinForms DataFormats.Html decodes CF_HTML using the system ANSI codepage (GBK on
        // Chinese Windows) instead of UTF-8, corrupting CJK text. Read the raw HGLOBAL bytes
        // directly from the clipboard and decode them as UTF-8 per the CF_HTML specification.
        private static string ReadClipboardHtml()
        {
            try
            {
                uint format = RegisterClipboardFormat("HTML Format");
                if (format == 0 || !IsClipboardFormatAvailable(format)) return "";
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (OpenClipboard(IntPtr.Zero))
                    {
                        try
                        {
                            IntPtr handle = GetClipboardData(format);
                            if (handle == IntPtr.Zero) return "";
                            int size = (int)GlobalSize(handle).ToUInt64();
                            if (size <= 0) return "";
                            IntPtr pointer = GlobalLock(handle);
                            if (pointer == IntPtr.Zero) return "";
                            try
                            {
                                var bytes = new byte[size];
                                Marshal.Copy(pointer, bytes, 0, size);
                                int len = Array.IndexOf(bytes, (byte)0);
                                if (len < 0) len = size;
                                return Encoding.UTF8.GetString(bytes, 0, len);
                            }
                            finally { GlobalUnlock(handle); }
                        }
                        finally { CloseClipboard(); }
                    }
                    Thread.Sleep(10);
                }
            }
            catch { }
            return "";
        }

        private static bool HasExplicitMarkdownOrTsv(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string s = text.Trim();
            if (s.Contains("```") || s.Contains("~~~") || s.Contains("**") || s.Contains("__") ||
                s.Contains("~~") || s.Contains("`"))
                return true;
            if (Regex.IsMatch(s, @"(^|\n)(#{1,6}\s+|>\s+|[-*+]\s+|\d+\.\s+)")) return true;
            if (Regex.IsMatch(s, @"\[[^\]]+\]\([^\)]+\)")) return true;
            string[] lines = s.Replace("\r\n", "\n").Split('\n');
            if (lines.Length >= 2 && lines[0].Contains("|") && lines[1].Contains("|")) return true;
            if (lines.Length >= 2 && lines[0].Contains("\t") && lines[1].Contains("\t")) return true;
            return false;
        }

        private static bool HasSemanticHtml(string cfHtml)
        {
            if (string.IsNullOrWhiteSpace(cfHtml)) return false;
            string fragment = MarkdownView.ExtractHtmlFragment(cfHtml);
            return Regex.IsMatch(fragment,
                @"<\s*(table|tr|th|td|h[1-6]|ul|ol|li|blockquote|pre|code|b|strong|i|em|del|s|a|hr)\b[^>]*>",
                RegexOptions.IgnoreCase);
        }

        private static string DeriveHeading(string markdown, string fallback)
        {
            if (string.IsNullOrWhiteSpace(markdown)) return fallback;
            string[] lines = markdown.Replace("\r\n", "\n").Split('\n');
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("```") || line.StartsWith("~~~")) continue;
                if (line.StartsWith("|") || line.Contains("\t")) return "贴出表格";
                while (line.StartsWith("#")) line = line.Substring(1).TrimStart();
                if (line.StartsWith("- ") || line.StartsWith("* ") || line.StartsWith("+ ") || line.StartsWith("> "))
                    line = line.Substring(2).TrimStart();
                line = Regex.Replace(line, @"\[([^\]]+)\]\([^\)]+\)", "$1");
                line = line.Replace("**", "").Replace("__", "").Replace("~~", "").Replace("`", "").Trim();
                if (line.Length > 0)
                    return line.Length > 28 ? line.Substring(0, 28) + "…" : line;
            }
            return fallback;
        }

        private void ApplyShortcuts()
        {
            if (exited) return;
            ShortcutBinding cap = AppPreferences.GetShortcut(ShortcutAction.Capture);
            ShortcutBinding paste = AppPreferences.GetShortcut(ShortcutAction.Paste);
            string capText = cap.ToCompactString();
            string pasteText = paste.ToCompactString();
            captureMenuItem.Text = "划取屏幕  " + capText;
            pasteMenuItem.Text = "贴出剪贴板  " + pasteText;
            copyMenuItem.Text = "复制当前内容  " + AppPreferences.FormatCompact(ShortcutAction.Copy);
            saveMenuItem.Text = "保存当前选区  " + AppPreferences.FormatCompact(ShortcutAction.Save);
            resetMenuItem.Text = "还原预览大小  " + AppPreferences.FormatCompact(ShortcutAction.ResetZoom);
            askMenuItem.Text = "回答问题  " + AppPreferences.FormatCompact(ShortcutAction.Ask);
            string tip = "AskAnywhere · " + capText + " 截图 / " + pasteText + " 贴图";
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            hotkey.UpdateBindings(cap, paste);
        }

        private void OpenSettings()
        {
            if (settings == null || settings.IsDisposed)
            {
                settings = new SettingsForm();
                settings.FormClosed += (s, e) => { settings = null; };
                settings.Show();
            }
            else { settings.WindowState = FormWindowState.Normal; settings.Activate(); }
        }

        protected override void ExitThreadCore()
        {
            exited = true;
            if (shortcutsChangedHandler != null) AppPreferences.ShortcutsChanged -= shortcutsChangedHandler;
            if (idleTrim != null) { idleTrim.Stop(); idleTrim.Dispose(); }
            if (uiaCancel != null) { uiaCancel.Cancel(); uiaCancel.Dispose(); uiaCancel = null; }
            InferenceWorkerClient.Shutdown();
            LocalTranslator.Release();
            PaddleOcr.Release();
            OcrEngine.Release();
            EndSelection(null, Rectangle.Empty);
            foreach (SelectionForm f in new List<SelectionForm>(fadingSelections))
                if (!f.IsDisposed) { f.Close(); f.Dispose(); }
            fadingSelections.Clear();
            foreach (CapturePreviewForm p in new List<CapturePreviewForm>(previews))
                if (!p.IsDisposed) p.Close();
            previews.Clear();
            foreach (ResultCard c in new List<ResultCard>(pastedCards))
                if (!c.IsDisposed) c.Close();
            pastedCards.Clear();
            if (settings != null) settings.Close();
            hotkey.Dispose();
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            appIcon.Dispose();
            base.ExitThreadCore();
        }
    }

    internal sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        private const int TriggerMessage = 0x8001;
        private const int PasteMessage = 0x8002;
        private const int EscapeMessage = 0x8003;
        private delegate IntPtr KeyboardHook(int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint key);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr SetWindowsHookEx(int hookId, KeyboardHook callback, IntPtr module, uint threadId);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern short GetAsyncKeyState(int key);
        private const int VkShift = 0x10;
        private const int VkControl = 0x11;
        private const int VkMenu = 0x12;
        private const int VkLWin = 0x5B;
        private const int VkRWin = 0x5C;
        private static int shiftDown;

        private static bool AnyModifierDown()
        {
            return (GetAsyncKeyState(VkShift) & 0x8000) != 0 ||
                   (GetAsyncKeyState(VkControl) & 0x8000) != 0 ||
                   (GetAsyncKeyState(VkMenu) & 0x8000) != 0 ||
                   (GetAsyncKeyState(VkLWin) & 0x8000) != 0 ||
                   (GetAsyncKeyState(VkRWin) & 0x8000) != 0;
        }

        // The hook sees every key event system wide, which makes this the only Shift
        // state that stays correct while the overlay is being dragged without keyboard
        // focus. Control.ModifierKeys reads this thread's last key message instead and
        // therefore went stale, which is why Shift "sometimes" did nothing.
        public static bool ShiftDown { get { return shiftDown != 0; } }

        // Called when a gesture starts, so a missed key up cannot leave Shift stuck on.
        public static void ResyncShift()
        {
            shiftDown = (GetAsyncKeyState(VkShift) & 0x8000) != 0 ? 1 : 0;
        }
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr GetModuleHandle(string moduleName);
        private readonly Action action;
        private readonly Action pasteAction;
        private readonly Action escapeAction;
        private readonly Func<bool> escapeArmed;
        private readonly KeyboardHook callback;
        private IntPtr hook;
        private bool registered;
        private bool registeredPaste;
        private bool registerAttempted;
        private ShortcutBinding captureBinding;
        private ShortcutBinding pasteBinding;
        private bool captureDown;
        private bool pasteDown;
        private bool escDown;
        public HotkeyWindow(Action action) : this(action, null, null, null)
        {
        }
        public HotkeyWindow(Action action, Action pasteAction) : this(action, pasteAction, null, null)
        {
        }
        public HotkeyWindow(Action action, Action pasteAction, Action escapeAction, Func<bool> escapeArmed)
            : this(action, pasteAction, escapeAction, escapeArmed,
                AppPreferences.DefaultShortcut(ShortcutAction.Capture),
                AppPreferences.DefaultShortcut(ShortcutAction.Paste))
        {
        }
        public HotkeyWindow(Action action, Action pasteAction, Action escapeAction, Func<bool> escapeArmed,
            ShortcutBinding captureBinding, ShortcutBinding pasteBinding)
        {
            this.action = action;
            this.pasteAction = pasteAction;
            this.escapeAction = escapeAction;
            this.escapeArmed = escapeArmed;
            this.captureBinding = captureBinding;
            this.pasteBinding = pasteBinding;
            callback = OnKeyboard;
            CreateHandle(new CreateParams());
        }
        public void ResetEscapeState()
        {
            escDown = false;
        }
        public void UpdateBindings(ShortcutBinding nextCapture, ShortcutBinding nextPaste)
        {
            if (captureBinding == nextCapture && pasteBinding == nextPaste) return;
            captureBinding = nextCapture;
            pasteBinding = nextPaste;
            captureDown = false;
            pasteDown = false;
            if (hook == IntPtr.Zero && registerAttempted)
                RegisterFallbackHotKeys();
        }
        private static uint HotKeyModifiers(ShortcutBinding binding)
        {
            uint mods = 0x4000; // MOD_NOREPEAT
            if (binding.Alt) mods |= 0x0001;
            if (binding.Control) mods |= 0x0002;
            if (binding.Shift) mods |= 0x0004;
            return mods;
        }
        private bool RegisterFallbackHotKeys()
        {
            if (registered) { UnregisterHotKey(Handle, 1); registered = false; }
            if (registeredPaste) { UnregisterHotKey(Handle, 2); registeredPaste = false; }
            if (!captureBinding.IsEmpty)
                registered = RegisterHotKey(Handle, 1, HotKeyModifiers(captureBinding), (uint)captureBinding.Key);
            if (pasteAction != null && !pasteBinding.IsEmpty)
                registeredPaste = RegisterHotKey(Handle, 2, HotKeyModifiers(pasteBinding), (uint)pasteBinding.Key);
            return registered;
        }
        private bool IsEscapeArmed()
        {
            return escapeAction != null && (escapeArmed == null || escapeArmed());
        }
        public bool Register()
        {
            registerAttempted = true;
            // A low-level hook can claim plain hotkeys even when RegisterHotKey
            // refuses them. It exists only while this process is running.
            hook = SetWindowsHookEx(13, callback, GetModuleHandle(null), 0);
            if (hook != IntPtr.Zero) return true;
            return RegisterFallbackHotKeys();
        }
        private IntPtr OnKeyboard(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0)
            {
                int vk = Marshal.ReadInt32(data);
                int kind = message.ToInt32();
                bool isDown = kind == 0x100 || kind == 0x104;
                bool isUp = kind == 0x101 || kind == 0x105;
                if (vk == VkShift || vk == 0xA0 || vk == 0xA1)
                {
                    if (isDown) shiftDown = 1;
                    else if (isUp) shiftDown = 0;
                }
                if (Volatile.Read(ref TrayContext.ShortcutCaptureDepth) > 0)
                {
                    captureDown = false;
                    pasteDown = false;
                    escDown = false;
                    return CallNextHookEx(hook, code, message, data);
                }
                Keys vkKey = ShortcutBinding.NormalizeKey((Keys)vk);
                bool ctrl = (GetAsyncKeyState(VkControl) & 0x8000) != 0;
                bool shift = (GetAsyncKeyState(VkShift) & 0x8000) != 0;
                bool alt = (GetAsyncKeyState(VkMenu) & 0x8000) != 0;
                bool win = (GetAsyncKeyState(VkLWin) & 0x8000) != 0 || (GetAsyncKeyState(VkRWin) & 0x8000) != 0;

                if (!captureBinding.IsEmpty && vkKey == captureBinding.Key)
                {
                    if (isUp && captureDown)
                    {
                        captureDown = false;
                        return new IntPtr(1);
                    }
                    if (isDown && (captureDown || (!win && captureBinding.MatchesHook(vkKey, ctrl, shift, alt))))
                    {
                        if (!captureDown)
                        {
                            captureDown = true;
                            PostMessage(Handle, TriggerMessage, IntPtr.Zero, IntPtr.Zero);
                        }
                        return new IntPtr(1);
                    }
                }
                if (pasteAction != null && !pasteBinding.IsEmpty && vkKey == pasteBinding.Key)
                {
                    if (isUp && pasteDown)
                    {
                        pasteDown = false;
                        return new IntPtr(1);
                    }
                    if (isDown && (pasteDown || (!win && pasteBinding.MatchesHook(vkKey, ctrl, shift, alt))))
                    {
                        if (!pasteDown)
                        {
                            pasteDown = true;
                            PostMessage(Handle, PasteMessage, IntPtr.Zero, IntPtr.Zero);
                        }
                        return new IntPtr(1);
                    }
                }
                if (vk == (int)Keys.Escape && escapeAction != null)
                {
                    if (isUp && escDown)
                    {
                        escDown = false;
                        return new IntPtr(1);
                    }
                    if (kind == 0x100 && (escDown || (!AnyModifierDown() && IsEscapeArmed())))
                    {
                        if (!escDown)
                        {
                            escDown = true;
                            PostMessage(Handle, EscapeMessage, IntPtr.Zero, IntPtr.Zero);
                        }
                        return new IntPtr(1);
                    }
                }
            }
            return CallNextHookEx(hook, code, message, data);
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == TriggerMessage || (m.Msg == 0x0312 && m.WParam.ToInt32() == 1))
            {
                if (action != null) action();
            }
            else if (m.Msg == PasteMessage || (m.Msg == 0x0312 && m.WParam.ToInt32() == 2))
            {
                if (pasteAction != null) pasteAction();
            }
            else if (m.Msg == EscapeMessage)
            {
                if (escapeAction != null) escapeAction();
            }
            base.WndProc(ref m);
        }
        public void Dispose()
        {
            if (hook != IntPtr.Zero) { UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
            if (registered) { UnregisterHotKey(Handle, 1); registered = false; }
            if (registeredPaste) { UnregisterHotKey(Handle, 2); registeredPaste = false; }
            DestroyHandle();
        }
    }

    internal sealed class SelectionForm : Form
    {
        private sealed class Candidate
        {
            public Rectangle Full;
            // Pieces of Full that no higher window covers. A candidate only wins where
            // one of these is under the pointer.
            public List<Rectangle> Visible;
        }

        private enum DragMode
        {
            None, New, Move, North, South, East, West, NorthWest, NorthEast, SouthWest, SouthEast
        }

        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
        [DllImport("shcore.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
        private const int VkShift = 0x10;
        private const uint MonitorDefaultToNearest = 2;

        // Control.ModifierKeys only reflects what this thread last read from its own
        // key messages, so it goes stale while the overlay is being dragged without
        // keyboard focus. The physical state is what the user means by "holding Shift".
        private static bool ShiftHeld
        {
            get { return HotkeyWindow.ShiftDown || (GetAsyncKeyState(VkShift) & 0x8000) != 0; }
        }
        private const int MinSize = 8;
        private double dpiScale = 1.0;
        private int hoverBorderWidth = 4;
        private int selectionBorderWidth = 2;
        private int handleSize = 7;
        private int grip = 7;
        private int S(int dip) { return (int)Math.Round(dip * dpiScale, MidpointRounding.AwayFromZero); }
        private int FrameOutset { get { return handleSize + 2; } }
        private int FrameInset { get { return Math.Max(handleSize, hoverBorderWidth + 2) + 2; } }
        private Bitmap brightBitmap;
        // Raw, dimmed and backbuffer DIB sections so dragging a selection is pure memory
        // composition + one BitBlt (~0.5 ms), bypassing WinForms DoubleBuffered overhead.
        private FrameBuffer brightSurface;
        private FrameBuffer dimmedSurface;
        private FrameBuffer canvasSurface;
        private Graphics canvasGraphics;
        private readonly SolidBrush hoverEdgeBrush = new SolidBrush(VisualTheme.SelectionHoverEdge);
        private readonly SolidBrush hoverInnerBrush = new SolidBrush(VisualTheme.SelectionHoverInner);
        private readonly SolidBrush selectionEdgeBrush = new SolidBrush(VisualTheme.SelectionEdge);
        private readonly SolidBrush paperBrush = new SolidBrush(VisualTheme.Paper);
        private readonly SolidBrush badgeBrush = new SolidBrush(Color.FromArgb(228, 24, 24, 27));
        private string cachedLabelText;
        private Size cachedLabelSize;
        private Point start;
        private Point end;
        private Rectangle hover;
        private readonly List<Candidate> candidates = new List<Candidate>();
        private readonly List<Candidate> controlCandidates = new List<Candidate>();
        private bool mousePressed;
        private bool dragging;
        // A picked rectangle stays editable while its toolbar is visible.
        private bool hasSelection;
        private Rectangle selection;
        // The rectangle currently being dragged out, already constrained (Shift = square).
        private Rectangle dragRect;
        private DragMode mode = DragMode.None;
        private Point gestureStart;
        private Rectangle gestureOrigin;
        private CaptureToolbar toolbar;
        public event Action SelectionEngaged;
        public event Action<Bitmap, Rectangle, CaptureAction> PreviewRequested;

        // ---- annotations -------------------------------------------------------

        private enum AnnoTool { None, Rectangle, Ellipse, Arrow, Brush, Mosaic }

        // Strokes are stored relative to the selection where they were drawn.
        private sealed class Annotation
        {
            public AnnoTool Kind;
            public Rectangle Rect;
            public Point Start;
            public Point End;
            public List<Point> Points;
            public Size Offset;
            public int Width;
            public Color Color;
        }

        private const int ToolCount = 5;          // tools 0..4, slot 5 is undo
        private const int AnnoWidth = 3;
        private const int MosaicBlock = 9;
        private const int MagnifierSource = 16;
        private int magnifierZoom = 8;
        private int magnifierPad = 6;      // inner padding around the zoomed pixels
        private int magnifierInfo = 24;    // height of the colour row under the pixels
        private int magnifierShadow = 6;   // margin reserved for the drop shadow
        private int magnifierGap = 20;     // distance kept from the pointer
        private static readonly Color AnnoInk = Color.FromArgb(255, 232, 61, 48);
        private readonly List<Annotation> annotations = new List<Annotation>();
        private Annotation activeAnnotation;
        private AnnoTool tool = AnnoTool.None;
        private Color annotationColor = Color.FromArgb(AppPreferences.AnnotationColor);
        private ColorPalette palette;
        private bool annotating;
        private Rectangle magnifierRect = Rectangle.Empty;
        // Alt hides the magnifier, the way Snipaste lets it be turned off; the selection
        // phase is the only time it appears at all.
        private bool magnifierOff;
        // The card and its shadow never change shape, so they are rendered once per size
        // instead of six paths and six brushes on every mouse move.
        private Bitmap magnifierChrome;
        private static readonly SolidBrush MagnifierGuide = new SolidBrush(Color.FromArgb(70, VisualTheme.Paper));
        private static readonly SolidBrush MagnifierMarker = new SolidBrush(Color.FromArgb(240, VisualTheme.Paper));
        private static readonly SolidBrush MagnifierCard = new SolidBrush(Color.FromArgb(242, 24, 24, 27));
        // Where the magnifier was before the current move; folded into the next present so
        // its old rectangle is erased in the same pass instead of a frame earlier.
        private Rectangle magnifierWas = Rectangle.Empty;
        private string hintText = "";
        private Rectangle hintRect = Rectangle.Empty;
        private string colorNotice = "";
        private int colorNoticeUntil;
        private readonly System.Windows.Forms.Timer colorNoticeTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        // HUD readout, kept on the app type scale so the copy confirmation is not bigger than the hex it replaces.

        public SelectionForm(Rectangle bounds, Bitmap screenImage, List<Rectangle> regions, Point initialCursor, Rectangle initialBounds)
        {
            if (screenImage == null) throw new ArgumentNullException("screenImage");
            try
            {
                brightSurface = new FrameBuffer(screenImage.Width, screenImage.Height);
                brightSurface.CopyPixels(screenImage, PixelFormat.Format32bppArgb);
            }
            catch
            {
                if (brightSurface != null) { brightSurface.Dispose(); brightSurface = null; }
                throw;
            }
            screenImage.Dispose();
            InitForm(bounds, regions, initialCursor, initialBounds);
        }

        internal SelectionForm(Rectangle bounds, FrameBuffer brightSurface, List<Rectangle> regions, Point initialCursor, Rectangle initialBounds)
        {
            if (brightSurface == null) throw new ArgumentNullException("brightSurface");
            this.brightSurface = brightSurface;
            InitForm(bounds, regions, initialCursor, initialBounds);
        }

        private static double ResolveDpiScale(Rectangle bounds)
        {
            try
            {
                Point center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                IntPtr monitor = MonitorFromPoint(center, MonitorDefaultToNearest);
                if (monitor != IntPtr.Zero)
                {
                    uint dpiX, dpiY;
                    if (GetDpiForMonitor(monitor, 0, out dpiX, out dpiY) == 0 && dpiX >= 96)
                        return dpiX / 96.0;
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return 1.0;
        }

        private void InitForm(Rectangle bounds, List<Rectangle> regions, Point initialCursor, Rectangle initialBounds)
        {
            dpiScale = ResolveDpiScale(bounds);
            hoverBorderWidth = Math.Max(3, (int)Math.Round(3.5 * dpiScale, MidpointRounding.AwayFromZero));
            selectionBorderWidth = Math.Max(2, (int)Math.Round(2.0 * dpiScale, MidpointRounding.AwayFromZero));
            handleSize = Math.Max(7, ((int)Math.Round(6.0 * dpiScale, MidpointRounding.AwayFromZero)) | 1);
            grip = Math.Max(7, (int)Math.Round(7.0 * dpiScale, MidpointRounding.AwayFromZero));
            magnifierZoom = Math.Max(8, (int)Math.Round(8 * Math.Min(dpiScale, 1.5), MidpointRounding.AwayFromZero));
            magnifierPad = S(6);
            magnifierShadow = S(6);
            magnifierGap = S(20);
            magnifierInfo = Math.Max(S(24), TextRenderer.MeasureText("已复制", VisualTheme.HudFont).Height + S(8));
            try
            {
                brightBitmap = new Bitmap(brightSurface.Width, brightSurface.Height, brightSurface.Stride,
                    PixelFormat.Format32bppArgb, brightSurface.Bits);
                dimmedSurface = new FrameBuffer(brightSurface.Width, brightSurface.Height);
                dimmedSurface.CopyDimmed(brightSurface, VisualTheme.SelectionShade);
                canvasSurface = new FrameBuffer(brightSurface.Width, brightSurface.Height);
                canvasSurface.CopyFrom(dimmedSurface, new Rectangle(0, 0, brightSurface.Width, brightSurface.Height));
                canvasGraphics = Graphics.FromHdc(canvasSurface.Dc);
            }
            catch
            {
                if (canvasGraphics != null) { canvasGraphics.Dispose(); canvasGraphics = null; }
                if (canvasSurface != null) { canvasSurface.Dispose(); canvasSurface = null; }
                if (dimmedSurface != null) { dimmedSurface.Dispose(); dimmedSurface = null; }
                if (brightBitmap != null) { brightBitmap.Dispose(); brightBitmap = null; }
                if (brightSurface != null) { brightSurface.Dispose(); brightSurface = null; }
                throw;
            }
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = bounds;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            Cursor = Cursors.Cross;
            Font = VisualTheme.BodyFont;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque, true);
            DoubleBuffered = false;
            // EnumWindows lists windows in z-order, and WindowFromPoint is the truth at
            // the pointer. Anything listed above the window the pointer actually reaches
            // at the cursor is click-through, so ignore those covering windows.
            int first = -1;
            for (int i = 0; i < regions.Count; i++)
                if (regions[i] == initialBounds) { first = i; break; }
            var above = new List<Rectangle>();
            for (int i = 0; i < regions.Count; i++)
            {
                Rectangle region = regions[i];
                if (first >= 0 && i < first && region.Contains(initialCursor)) continue;
                Rectangle clipped = Rectangle.Intersect(bounds, region);
                if (clipped.Width >= 16 && clipped.Height >= 16)
                {
                    var candidate = new Candidate { Full = Local(clipped, bounds) };
                    candidate.Visible = LocalParts(clipped, above, bounds);
                    candidates.Add(candidate);
                }
                above.Add(region);
            }
            if (bounds.Contains(initialCursor))
                UpdateHover(new Point(initialCursor.X - bounds.Left, initialCursor.Y - bounds.Top));
            KeyDown += OnKeyDownHandler;
            KeyUp += OnKeyUpHandler;
            MouseDown += OnMouseDownHandler;
            MouseMove += OnMouseMoveHandler;
            MouseUp += OnMouseUpHandler;
            colorNoticeTimer.Tick += (s, e) =>
            {
                colorNoticeTimer.Stop();
                colorNotice = "";
                if (magnifierRect.Width > 0) PresentArea(magnifierRect);
            };
            MouseLeave += (s, e) => {
                if (!hasSelection && !mousePressed && !annotating) SetHover(Rectangle.Empty);
                if (!mousePressed && !annotating) HideMagnifier();
            };
            MouseDoubleClick += (s, e) => {
                if (hasSelection && mode == DragMode.Move && selection == gestureOrigin && selection.Contains(e.Location))
                    OpenPreview(CaptureAction.Preview);
            };
        }

        public void AddControlRegions(List<Rectangle> regions)
        {
            foreach (Rectangle region in regions)
            {
                Rectangle clipped = Rectangle.Intersect(Bounds, region);
                if (clipped.Width < 16 || clipped.Height < 16) continue;
                var candidate = new Candidate { Full = Local(clipped, Bounds) };
                candidate.Visible = new List<Rectangle> { candidate.Full };
                controlCandidates.Add(candidate);
            }
            Point cursor = Cursor.Position;
            if (!hasSelection && !mousePressed && Bounds.Contains(cursor))
                UpdateHover(new Point(cursor.X - Bounds.Left, cursor.Y - Bounds.Top));
        }

        private static Rectangle Local(Rectangle global, Rectangle bounds)
        {
            Rectangle local = global;
            local.Offset(-bounds.Left, -bounds.Top);
            return local;
        }

        private static List<Rectangle> LocalParts(Rectangle global, List<Rectangle> above, Rectangle bounds)
        {
            List<Rectangle> parts = RegionPreselector.VisibleParts(global, above, 6);
            for (int i = 0; i < parts.Count; i++) parts[i] = Local(parts[i], bounds);
            return parts;
        }

        public Bitmap CopySnapshot(Rectangle globalArea, out Point origin)
        {
            Rectangle area = Rectangle.Intersect(Bounds, globalArea);
            origin = area.Location;
            if (area.Width < 24 || area.Height < 24) return null;
            area.Offset(-Bounds.Left, -Bounds.Top);
            return brightSurface.CloneRegion(area);
        }

        // ---- input -------------------------------------------------------------

        public bool HasSelection { get { return hasSelection; } }

        public void PinSelection()
        {
            PerformAction(CaptureAction.Preview);
        }

        private static bool IsShiftKey(Keys key)
        {
            return key == Keys.ShiftKey || key == Keys.LShiftKey || key == Keys.RShiftKey;
        }

        public bool CancelActiveSubMode()
        {
            if (palette != null && !palette.IsDisposed) { ClosePalette(); return true; }
            palette = null;
            if (annotating) { CancelAnnotation(); return true; }
            if (tool != AnnoTool.None) { SelectTool(AnnoTool.None); return true; }
            return false;
        }

        private void CancelAnnotation()
        {
            annotating = false;
            activeAnnotation = null;
            if (Capture) Capture = false;
            Invalidate();
        }

        private void OnKeyUpHandler(object sender, KeyEventArgs e)
        {
            if (mousePressed && mode == DragMode.New && dragging && IsShiftKey(e.KeyCode))
            {
                Rectangle before = DisplayedRectangle;
                Rectangle next = DragRectangleFor(end);
                if (next != dragRect)
                {
                    dragRect = next;
                    InvalidateChange(before, DisplayedRectangle);
                }
            }
        }

        private void OnKeyDownHandler(object sender, KeyEventArgs e)
        {
            if (mousePressed && mode == DragMode.New && dragging && IsShiftKey(e.KeyCode))
            {
                Rectangle beforeDrag = DisplayedRectangle;
                Rectangle nextDrag = DragRectangleFor(end);
                if (nextDrag != dragRect)
                {
                    dragRect = nextDrag;
                    InvalidateChange(beforeDrag, DisplayedRectangle);
                }
            }
            if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                if (CancelActiveSubMode()) return;
                DismissSmoothly();
                return;
            }
            // Colour picking works like Snipaste: while the magnifier is up, C copies the
            // pixel under the cursor and Shift on its own walks through the value formats.
            if (magnifierRect.Width > 0 && !mousePressed && IsShiftKey(e.KeyCode))
            {
                e.SuppressKeyPress = true;
                CycleColorFormat();
                return;
            }
            if (magnifierRect.Width > 0 && AppPreferences.Matches(ShortcutAction.CopyColor, e))
            {
                e.SuppressKeyPress = true;
                CopyColor();
                return;
            }
            if (!mousePressed && !annotating && AppPreferences.Matches(ShortcutAction.SelectAll, e))
            {
                e.SuppressKeyPress = true;
                ApplySelection(ClientRectangle);
                return;
            }
            if (e.KeyCode == Keys.Menu && !e.Control && !e.Shift)
            {
                e.SuppressKeyPress = true;
                magnifierOff = !magnifierOff;
                if (magnifierOff) HideMagnifier(); else MoveMagnifier(PointToClient(Cursor.Position));
                UpdateHints();
                return;
            }
            if (!hasSelection || mousePressed || annotating) return;
            if (AppPreferences.Matches(ShortcutAction.Undo, e))
            {
                e.SuppressKeyPress = true;
                UndoAnnotation();
                return;
            }
            if (AppPreferences.Matches(ShortcutAction.Paste, e))
            {
                e.SuppressKeyPress = true;
                PerformAction(CaptureAction.Preview);
                return;
            }
            if (AppPreferences.Matches(ShortcutAction.Ask, e))
            {
                e.SuppressKeyPress = true;
                PerformAction(CaptureAction.Ask);
                return;
            }
            if (e.KeyCode == Keys.Enter && !e.Alt && !e.Control && !e.Shift)
            {
                e.SuppressKeyPress = true;
                PerformAction(CaptureAction.Preview);
                return;
            }
            if (AppPreferences.Matches(ShortcutAction.Copy, e))
            {
                e.SuppressKeyPress = true;
                PerformAction(CaptureAction.Copy);
                return;
            }
            if (AppPreferences.Matches(ShortcutAction.Save, e))
            {
                e.SuppressKeyPress = true;
                PerformAction(CaptureAction.Save);
                return;
            }
            if (AppPreferences.Matches(ShortcutAction.Translate, e))
            {
                e.SuppressKeyPress = true;
                PerformAction(CaptureAction.Translate);
                return;
            }
            int step = e.Shift ? 10 : 1;
            int dx = 0, dy = 0;
            if (e.KeyCode == Keys.Left) dx = -step;
            else if (e.KeyCode == Keys.Right) dx = step;
            else if (e.KeyCode == Keys.Up) dy = -step;
            else if (e.KeyCode == Keys.Down) dy = step;
            else return;
            e.SuppressKeyPress = true;
            Rectangle moved = selection;
            moved.Offset(dx, dy);
            UpdateSelectionBounds(ClampToClient(moved), true);
        }

        private void OnMouseDownHandler(object sender, MouseEventArgs e)
        {
            ClosePalette();
            if (e.Button == MouseButtons.Right)
            {
                if (annotating) { CancelAnnotation(); return; }
                if (tool != AnnoTool.None) { SelectTool(AnnoTool.None); return; }
                DismissSmoothly();
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            if (hasSelection && tool != AnnoTool.None)
            {
                if (selection.Contains(e.Location)) { BeginAnnotation(e.Location); return; }
                // A press outside the frame leaves the tool and starts a new selection.
                SelectTool(AnnoTool.None);
            }
            Action engaged = SelectionEngaged;
            if (engaged != null) engaged();
            if (hasSelection)
            {
                DragMode hit = HitTest(e.Location);
                if (hit != DragMode.None)
                {
                    mode = hit;
                    gestureStart = e.Location;
                    gestureOrigin = selection;
                    mousePressed = true;
                    Capture = true;
                    return;
                }
                // A press outside the rectangle starts a fresh one.
                ClearSelection();
            }
            UpdateHover(e.Location);
            HotkeyWindow.ResyncShift();
            mode = DragMode.New;
            start = e.Location;
            end = start;
            dragRect = Rectangle.Empty;
            mousePressed = true;
            dragging = false;
            Capture = true;
        }

        private void OnMouseMoveHandler(object sender, MouseEventArgs e)
        {
            if (annotating && activeAnnotation != null)
            {
                ExtendAnnotation(e.Location);
                return;
            }
            if (mousePressed)
            {
                if (mode == DragMode.New)
                {
                    if (!dragging && Math.Abs(e.X - start.X) <= 3 && Math.Abs(e.Y - start.Y) <= 3) { MoveMagnifier(e.Location); return; }
                    Rectangle before = DisplayedRectangle;
                    dragging = true;
                    end = e.Location;
                    dragRect = DragRectangleFor(e.Location);
                    // Move the magnifier quietly first: the band repaint below then erases
                    // its old rectangle and draws the new one in the same pass.
                    MoveMagnifier(e.Location, false);
                    InvalidateChange(before, DisplayedRectangle);
                    return;
                }
                MoveMagnifier(e.Location, false);
                AdjustSelectionAt(e.Location);
                return;
            }
            if (!hasSelection)
            {
                // One composite per mouse move: painting the hover and the magnifier in
                // separate passes showed the magnifier at its old spot for a frame, which
                // is what made the pointer feel like it was flashing. While the pointer
                // stays over the desktop the highlight rect does not change, so only the
                // magnifier's two rectangles need repainting.
                Rectangle previousHover = hover;
                Rectangle previousMagnifier = magnifierRect;
                hover = HoverAt(e.Location);
                MoveMagnifier(e.Location, false);
                Rectangle dirty = UnionNonEmpty(previousMagnifier, magnifierRect);
                if (previousHover != hover)
                {
                    int outset = FrameOutset;
                    Rectangle hoverDirty = UnionNonEmpty(
                        previousHover.Width > 0 && previousHover.Height > 0 ? Rectangle.Inflate(previousHover, outset, outset) : Rectangle.Empty,
                        hover.Width > 0 && hover.Height > 0 ? Rectangle.Inflate(hover, outset, outset) : Rectangle.Empty);
                    dirty = UnionNonEmpty(dirty, hoverDirty);
                }
                PresentArea(dirty);
            }
            else
            {
                HideMagnifier();
            }
            Cursor = tool != AnnoTool.None ? Cursors.Cross : CursorFor(hasSelection ? HitTest(e.Location) : DragMode.None);
            UpdateHints();
        }

        private void OnMouseUpHandler(object sender, MouseEventArgs e)
        {
            if (annotating)
            {
                if (e.Button != MouseButtons.Left) return;
                annotating = false;
                Capture = false;
                Annotation finished = activeAnnotation;
                activeAnnotation = null;
                // A stroke that ended up entirely outside the frame would be clipped on
                // export, so it is dropped instead of counting as an undo step.
                if (finished != null && IsUsableAnnotation(finished) &&
                    AnnotationBounds(finished, selection.Location).IntersectsWith(selection))
                {
                    annotations.Add(finished);
                    if (toolbar != null) toolbar.ActiveTool = (int)tool - 1;
                }
                HideMagnifier();
                Invalidate();
                return;
            }
            if (e.Button != MouseButtons.Left || !mousePressed) return;
            mousePressed = false;
            Capture = false;
            if (mode == DragMode.New)
            {
                // Recompute with the live modifier state: the last mouse move may have
                // happened before Shift went down, which made the square "sometimes" work.
                if (dragging) dragRect = DragRectangleFor(e.Location);
                Rectangle r = dragging ? dragRect : hover;
                if (!dragging && !ClientRectangle.Contains(e.Location)) r = Rectangle.Empty;
                r.Intersect(ClientRectangle);
                mode = DragMode.None;
                if (r.Width >= MinSize && r.Height >= MinSize) ApplySelection(r);
                else
                {
                    Rectangle before = DisplayedRectangle;
                    dragging = false;
                    hover = HoverAt(e.Location);
                    InvalidateChange(before, hover);
                }
                return;
            }
            AdjustSelectionAt(e.Location);
            mode = DragMode.None;
            Cursor = CursorFor(HitTest(e.Location));
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (annotating)
            {
                annotating = false;
                activeAnnotation = null;
                Invalidate();
                return;
            }
            if (Capture || !mousePressed) return;
            Rectangle before = DisplayedRectangle;
            mousePressed = false;
            dragging = false;
            mode = DragMode.None;
            if (!hasSelection) hover = HoverAt(PointToClient(Cursor.Position));
            InvalidateChange(before, DisplayedRectangle);
        }

        public void ClearSelection()
        {
            Rectangle before = DisplayedRectangle;
            hasSelection = false;
            mousePressed = false;
            dragging = false;
            mode = DragMode.None;
            hover = Rectangle.Empty;
            annotations.Clear();
            activeAnnotation = null;
            annotating = false;
            SelectTool(AnnoTool.None);
            HideMagnifier();
            if (Capture) Capture = false;
            ClosePalette();
            if (toolbar != null) toolbar.Hide();
            InvalidateRect(before);
            UpdateHints();
        }

        // ---- annotation input --------------------------------------------------

        private void SelectTool(AnnoTool next)
        {
            tool = next;
            if (toolbar != null)
            {
                toolbar.ActiveTool = next == AnnoTool.None ? -1 : (int)next - 1;
                toolbar.ShowTools = hasSelection;
            }
            Cursor = Cursors.Cross;
            UpdateHints();
        }

        // Toolbar slot order: rectangle, ellipse, arrow, brush, mosaic, undo, palette.
        private void OnToolChosen(int index)
        {
            // Any other slot in the strip means the palette is finished with.
            if (index != CaptureToolbar.PaletteSlot) ClosePalette();
            if (index == CaptureToolbar.UndoSlot) { UndoAnnotation(); return; }
            if (index == CaptureToolbar.PaletteSlot) { TogglePalette(); return; }
            AnnoTool next = (AnnoTool)(index + 1);
            SelectTool(tool == next ? AnnoTool.None : next);
        }

        private void TogglePalette()
        {
            if (palette != null && !palette.IsDisposed && palette.Visible)
            {
                palette.Close();
                palette = null;
                return;
            }
            if (toolbar == null || !hasSelection) return;
            var picker = new ColorPalette(annotationColor, OnColorPicked);
            picker.FormClosed += (s, e) => { if (palette == picker) palette = null; };
            palette = picker;
            // Place before showing: the strip's live rectangle is read from the window, and
            // doing it first avoids a frame at the old location.
            picker.PositionNear(toolbar.PaletteSlotBounds(), toolbar.ScreenBounds);
            picker.Show(toolbar);
        }

        private void OnColorPicked(Color color)
        {
            annotationColor = color;
            AppPreferences.SetAnnotationColor(color.ToArgb());
            string error;
            AppPreferences.Save(out error);
            palette = null;
            if (toolbar != null) toolbar.PaletteColor = color;
            if (tool == AnnoTool.None) SelectTool(AnnoTool.Rectangle);
        }

        private void ClosePalette()
        {
            if (palette == null || palette.IsDisposed) { palette = null; return; }
            ColorPalette closing = palette;
            palette = null;
            closing.Close();
        }

        private void UndoAnnotation()
        {
            if (!hasSelection || annotations.Count == 0) return;
            Rectangle dirty = AnnotationBounds(annotations[annotations.Count - 1], selection.Location);
            annotations.RemoveAt(annotations.Count - 1);
            PresentArea(Rectangle.Intersect(dirty, selection));
        }

        private void BeginAnnotation(Point point)
        {
            Point rel = Relative(point);
            activeAnnotation = new Annotation { Kind = tool, Width = AnnoWidth, Start = rel, End = rel, Color = annotationColor };
            if (tool == AnnoTool.Brush || tool == AnnoTool.Mosaic)
                activeAnnotation.Points = new List<Point> { rel };
            else if (tool != AnnoTool.Arrow)
                activeAnnotation.Rect = new Rectangle(rel, Size.Empty);
            annotating = true;
            Capture = true;
            HideMagnifier();
        }

        private void ExtendAnnotation(Point point)
        {
            Point rel = Relative(point);
            Rectangle before = AnnotationBounds(activeAnnotation, selection.Location);
            switch (activeAnnotation.Kind)
            {
                case AnnoTool.Brush:
                case AnnoTool.Mosaic:
                    Point last = activeAnnotation.Points[activeAnnotation.Points.Count - 1];
                    if (Math.Abs(last.X - rel.X) < 2 && Math.Abs(last.Y - rel.Y) < 2) return;
                    activeAnnotation.Points.Add(rel);
                    break;
                case AnnoTool.Arrow:
                    activeAnnotation.End = rel;
                    break;
                default:
                    activeAnnotation.Rect = Rectangle.FromLTRB(
                        Math.Min(activeAnnotation.Start.X, rel.X), Math.Min(activeAnnotation.Start.Y, rel.Y),
                        Math.Max(activeAnnotation.Start.X, rel.X), Math.Max(activeAnnotation.Start.Y, rel.Y));
                    break;
            }
            PresentArea(UnionNonEmpty(before, AnnotationBounds(activeAnnotation, selection.Location)));
        }

        private Point Relative(Point client)
        {
            return new Point(client.X - selection.Left, client.Y - selection.Top);
        }

        // Snipaste behaviour: holding Shift keeps the new frame square, anchored at the
        // point where the drag started and snapped to the larger of the two deltas.
        private Rectangle DragRectangleFor(Point point)
        {
            return DragRectangleFor(point, ShiftHeld);
        }

        private Rectangle DragRectangleFor(Point point, bool square)
        {
            int dx = point.X - start.X;
            int dy = point.Y - start.Y;
            if (!square)
                return Rectangle.FromLTRB(Math.Min(start.X, point.X), Math.Min(start.Y, point.Y),
                    Math.Max(start.X, point.X), Math.Max(start.Y, point.Y));

            int size = Math.Max(Math.Abs(dx), Math.Abs(dy));
            // Shrink the square instead of clipping it at the edge, otherwise the result
            // is a rectangle the moment the pointer runs off screen.
            Rectangle limits = ClientRectangle;
            int roomX = dx < 0 ? start.X - limits.Left : limits.Right - start.X;
            int roomY = dy < 0 ? start.Y - limits.Top : limits.Bottom - start.Y;
            size = Math.Max(0, Math.Min(size, Math.Min(roomX, roomY)));
            Point corner = new Point(start.X + (dx < 0 ? -size : size), start.Y + (dy < 0 ? -size : size));
            return Rectangle.FromLTRB(Math.Min(start.X, corner.X), Math.Min(start.Y, corner.Y),
                Math.Max(start.X, corner.X), Math.Max(start.Y, corner.Y));
        }

        private static bool IsUsableAnnotation(Annotation annotation)
        {
            switch (annotation.Kind)
            {
                case AnnoTool.Rectangle:
                case AnnoTool.Ellipse:
                    return annotation.Rect.Width >= 3 && annotation.Rect.Height >= 3;
                case AnnoTool.Arrow:
                    return Math.Abs(annotation.End.X - annotation.Start.X) + Math.Abs(annotation.End.Y - annotation.Start.Y) >= 5;
                default:
                    return annotation.Points != null && annotation.Points.Count > 1;
            }
        }

        // Client-space bounds of one annotation, wide enough for the stroke and its caps.
        private static Rectangle AnnotationBounds(Annotation annotation, Point origin)
        {
            if (annotation == null) return Rectangle.Empty;
            Rectangle box;
            switch (annotation.Kind)
            {
                case AnnoTool.Brush:
                case AnnoTool.Mosaic:
                    if (annotation.Points == null || annotation.Points.Count == 0) return Rectangle.Empty;
                    int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
                    foreach (Point p in annotation.Points)
                    {
                        if (p.X < left) left = p.X;
                        if (p.Y < top) top = p.Y;
                        if (p.X > right) right = p.X;
                        if (p.Y > bottom) bottom = p.Y;
                    }
                    box = Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
                    break;
                case AnnoTool.Arrow:
                    box = Rectangle.FromLTRB(Math.Min(annotation.Start.X, annotation.End.X), Math.Min(annotation.Start.Y, annotation.End.Y),
                        Math.Max(annotation.Start.X, annotation.End.X) + 1, Math.Max(annotation.Start.Y, annotation.End.Y) + 1);
                    break;
                default:
                    box = annotation.Rect;
                    break;
            }
            int pad = annotation.Width * 3 + 6;
            box = Rectangle.Inflate(box, pad, pad);
            box.Offset(origin + annotation.Offset);
            return box;
        }

        // ---- selection geometry ------------------------------------------------

        private void ApplySelection(Rectangle rect)
        {
            Rectangle previous = DisplayedRectangle;
            selection = rect;
            hasSelection = true;
            dragging = false;
            hover = Rectangle.Empty;
            annotations.Clear();
            activeAnnotation = null;
            InvalidateChange(previous, rect);
            Cursor = tool != AnnoTool.None ? Cursors.Cross : CursorFor(DragMode.Move);
            UpdateToolbar();
            HideMagnifier();
            UpdateHints();
        }

        private void UpdateToolbar()
        {
            if (!Visible) return;
            if (toolbar == null)
            {
                toolbar = new CaptureToolbar(PerformAction);
                toolbar.SetToolHandler(OnToolChosen);
                toolbar.PaletteColor = annotationColor;
                toolbar.KeyDown += OnKeyDownHandler;
            }
            toolbar.ShowTools = hasSelection;
            toolbar.ActiveTool = tool == AnnoTool.None ? -1 : (int)tool - 1;
            toolbar.PositionNear(RectangleToScreen(selection));
            if (!toolbar.Visible) toolbar.Show(this);
        }

        private Rectangle ClampToClient(Rectangle rect)
        {
            Rectangle limits = ClientRectangle;
            if (rect.Left < limits.Left) rect.X = limits.Left;
            if (rect.Top < limits.Top) rect.Y = limits.Top;
            if (rect.Right > limits.Right) rect.X = limits.Right - rect.Width;
            if (rect.Bottom > limits.Bottom) rect.Y = limits.Bottom - rect.Height;
            return rect;
        }

        private DragMode HitTest(Point point)
        {
            Rectangle r = selection;
            int fromLeft = Math.Abs(point.X - r.Left), fromRight = Math.Abs(point.X - r.Right);
            int fromTop = Math.Abs(point.Y - r.Top), fromBottom = Math.Abs(point.Y - r.Bottom);
            bool nearLeft = fromLeft <= grip && fromLeft <= fromRight;
            bool nearRight = fromRight <= grip && fromRight < fromLeft;
            bool nearTop = fromTop <= grip && fromTop <= fromBottom;
            bool nearBottom = fromBottom <= grip && fromBottom < fromTop;
            bool insideX = point.X >= r.Left - grip && point.X <= r.Right + grip;
            bool insideY = point.Y >= r.Top - grip && point.Y <= r.Bottom + grip;
            if (nearLeft && nearTop) return DragMode.NorthWest;
            if (nearRight && nearTop) return DragMode.NorthEast;
            if (nearLeft && nearBottom) return DragMode.SouthWest;
            if (nearRight && nearBottom) return DragMode.SouthEast;
            if (nearTop && insideX) return DragMode.North;
            if (nearBottom && insideX) return DragMode.South;
            if (nearLeft && insideY) return DragMode.West;
            if (nearRight && insideY) return DragMode.East;
            if (r.Contains(point)) return DragMode.Move;
            return DragMode.None;
        }

        private void AdjustSelectionAt(Point point)
        {
            var delta = new Size(point.X - gestureStart.X, point.Y - gestureStart.Y);
            Rectangle r = gestureOrigin;
            if (mode == DragMode.Move)
            {
                r.Offset(delta.Width, delta.Height);
                r = ClampToClient(r);
            }
            else
            {
                Rectangle limits = ClientRectangle;
                int left = r.Left, top = r.Top, right = r.Right, bottom = r.Bottom;
                if (mode == DragMode.NorthWest || mode == DragMode.West || mode == DragMode.SouthWest)
                    left = Math.Max(limits.Left, Math.Min(left + delta.Width, right - MinSize));
                if (mode == DragMode.NorthEast || mode == DragMode.East || mode == DragMode.SouthEast)
                    right = Math.Min(limits.Right, Math.Max(right + delta.Width, left + MinSize));
                if (mode == DragMode.NorthWest || mode == DragMode.North || mode == DragMode.NorthEast)
                    top = Math.Max(limits.Top, Math.Min(top + delta.Height, bottom - MinSize));
                if (mode == DragMode.SouthWest || mode == DragMode.South || mode == DragMode.SouthEast)
                    bottom = Math.Min(limits.Bottom, Math.Max(bottom + delta.Height, top + MinSize));
                r = Rectangle.FromLTRB(left, top, right, bottom);
            }
            UpdateSelectionBounds(r, mode == DragMode.Move);
        }

        private void UpdateSelectionBounds(Rectangle bounds, bool moving)
        {
            if (bounds == selection) return;
            Rectangle previous = selection;
            var offset = new Size(previous.X - bounds.X, previous.Y - bounds.Y);
            if (!offset.IsEmpty)
            {
                // Resizing keeps strokes on the image. A move carries drawing tools with
                // the frame, while mosaics continue to cover the original screen pixels.
                foreach (Annotation annotation in annotations)
                    if (!moving || annotation.Kind == AnnoTool.Mosaic)
                        annotation.Offset += offset;
            }
            selection = bounds;
            UpdateToolbar();
            InvalidateChange(previous, selection);
        }

        private static Cursor CursorFor(DragMode mode)
        {
            switch (mode)
            {
                case DragMode.NorthWest:
                case DragMode.SouthEast: return Cursors.SizeNWSE;
                case DragMode.NorthEast:
                case DragMode.SouthWest: return Cursors.SizeNESW;
                case DragMode.North:
                case DragMode.South: return Cursors.SizeNS;
                case DragMode.East:
                case DragMode.West: return Cursors.SizeWE;
                case DragMode.Move: return Cursors.SizeAll;
                default: return Cursors.Cross;
            }
        }

        private void PerformAction(CaptureAction action)
        {
            if (!hasSelection || mousePressed || annotating) return;
            switch (action)
            {
                case CaptureAction.Copy:
                case CaptureAction.Save:
                    Rectangle bounds;
                    using (Bitmap cropped = CropSelection(out bounds))
                    {
                        if (cropped == null) return;
                        if (action == CaptureAction.Copy) CaptureExport.Copy(cropped, this, toolbar, bounds);
                        else CaptureExport.Save(cropped, this, toolbar);
                    }
                    break;
                case CaptureAction.Close: DismissSmoothly(); break;
                case CaptureAction.Extract:
                case CaptureAction.Translate:
                case CaptureAction.Ask:
                case CaptureAction.Preview: OpenPreview(action); break;
            }
        }

        private Bitmap CropSelection(out Rectangle bounds)
        {
            Rectangle r = Rectangle.Intersect(selection, new Rectangle(0, 0, brightSurface.Width, brightSurface.Height));
            bounds = Rectangle.Empty;
            if (r.Width < MinSize || r.Height < MinSize) return null;
            bounds = RectangleToScreen(r);
            Bitmap crop = brightSurface.CloneRegion(r);
            if (crop == null) return null;
            if (annotations.Count > 0)
            {
                using (Graphics graphics = Graphics.FromImage(crop))
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    DrawAnnotations(graphics, new Rectangle(Point.Empty, crop.Size), Point.Empty, selection.Location, Rectangle.Empty);
                }
            }
            return crop;
        }

        private void OpenPreview(CaptureAction action)
        {
            Action<Bitmap, Rectangle, CaptureAction> handler = PreviewRequested;
            if (handler != null)
            {
                Rectangle bounds;
                Bitmap cropped = CropSelection(out bounds);
                if (cropped == null) return;
                handler(cropped, bounds, action);
                return;
            }
            if (!IsDisposed) DismissSmoothly();
        }

        // Detaches the live toolbar so CapturePreviewForm can adopt it without blinking.
        public CaptureToolbar TakeToolbar()
        {
            if (toolbar == null || toolbar.IsDisposed || !toolbar.Visible) return null;
            CaptureToolbar taken = toolbar;
            toolbar = null;
            taken.ShowTools = false;
            taken.SetToolHandler(null);
            taken.KeyDown -= OnKeyDownHandler;
            taken.Owner = null;
            return taken;
        }

        private bool dismissing;

        // Fades out the grey shade over ~120 ms instead of snapping it off abruptly.
        // The preview is already visible on top of the selected area while the surrounding
        // mask dissolves away.
        public void DismissSmoothly()
        {
            if (dismissing || IsDisposed) return;
            dismissing = true;
            hasSelection = false;
            mousePressed = false;
            dragging = false;
            hover = Rectangle.Empty;
            if (Capture) Capture = false;
            ClosePalette();
            if (toolbar != null && !toolbar.IsDisposed) { toolbar.Close(); toolbar.Dispose(); toolbar = null; }
            Enabled = false;
            Action<Bitmap, Rectangle, CaptureAction> handler = PreviewRequested;
            if (handler != null) handler(null, Rectangle.Empty, CaptureAction.Preview);
            int startTick = Environment.TickCount;
            const int durationMs = 120;
            var timer = new System.Windows.Forms.Timer { Interval = 15 };
            timer.Tick += (s, e) =>
            {
                uint elapsed = unchecked((uint)(Environment.TickCount - startTick));
                if (IsDisposed || elapsed >= (uint)durationMs)
                {
                    timer.Stop();
                    timer.Dispose();
                    if (!IsDisposed) { Close(); Dispose(); }
                    return;
                }
                double t = 1.0 - elapsed / (double)durationMs;
                // Ease-out curve so the initial release feels immediate and settles gently.
                Opacity = t * t;
            };
            Opacity = 0.82;
            Invalidate();
            timer.Start();
        }

        // ---- painting ----------------------------------------------------------

        private void UpdateHover(Point local)
        {
            SetHover(HoverAt(local));
        }

        private void SetHover(Rectangle next)
        {
            if (next == hover) return;
            Rectangle before = hover;
            hover = next;
            InvalidateChange(before, next);
        }

        private Rectangle HoverAt(Point local)
        {
            if (!ClientRectangle.Contains(local)) return Rectangle.Empty;
            Rectangle next = Rectangle.Empty;
            foreach (Candidate candidate in controlCandidates)
                if (RegionPreselector.Covers(candidate.Visible, local) &&
                    (next.IsEmpty || Area(candidate.Full) < Area(next))) next = candidate.Full;
            if (!next.IsEmpty) return next;
            foreach (Candidate candidate in candidates)
                if (RegionPreselector.Covers(candidate.Visible, local)) return candidate.Full;
            return ClientRectangle;
        }

        private static long Area(Rectangle rectangle) { return (long)rectangle.Width * rectangle.Height; }

        private Rectangle LabelRect(Rectangle rect)
        {
            string text = Dimensions(rect);
            if (text != cachedLabelText)
            {
                cachedLabelText = text;
                Size size = TextRenderer.MeasureText(text, Font);
                cachedLabelSize = new Size(size.Width + S(16), size.Height + S(8));
            }
            int width = cachedLabelSize.Width;
            int height = cachedLabelSize.Height;
            int gap = S(8);
            int x = Math.Max(0, Math.Min(rect.Left, ClientSize.Width - width));
            int y = rect.Top >= height + gap ? rect.Top - height - gap : Math.Max(0, rect.Top + gap);
            return new Rectangle(x, y, width, height);
        }

        private static string Dimensions(Rectangle rect) { return rect.Width + " × " + rect.Height; }

        // The stroke and handles extend past the selection's geometric bounds.
        private void InvalidateRect(Rectangle rect)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            if (IsHandleCreated && Visible) { PresentRect(rect); return; }
            int outset = FrameOutset;
            InvalidateInside(Rectangle.Inflate(rect, outset, outset));
            InvalidateInside(LabelRect(rect));
        }

        private void InvalidateInside(Rectangle area)
        {
            area.Intersect(ClientRectangle);
            if (area.Width > 0 && area.Height > 0) Invalidate(area);
        }

        private static Rectangle UnionNonEmpty(Rectangle a, Rectangle b)
        {
            bool hasA = a.Width > 0 && a.Height > 0;
            bool hasB = b.Width > 0 && b.Height > 0;
            if (!hasA) return hasB ? b : Rectangle.Empty;
            if (!hasB) return a;
            return Rectangle.Union(a, b);
        }

        // Moving or resizing a selection leaves the shared interior bright; only the
        // strips that entered or left the rectangle (plus the old and new frames and
        // dimension badges) change pixels. Composing those strips in memory, drawing the
        // chrome clipped to the restored region, and blitting directly avoids ghost trails
        // and translucent overdraw outside the dirty strips.
        private void InvalidateChange(Rectangle before, Rectangle after)
        {
            if (!IsHandleCreated || !Visible)
            {
                InvalidateRect(before);
                if (after != before) InvalidateRect(after);
                return;
            }
            if (after == before) { PresentRect(before); return; }
            if (annotations.Count > 0 || activeAnnotation != null || magnifierRect.Width > 0)
            {
                PresentArea(UnionOf(before, after));
                return;
            }
            int outset = FrameOutset;
            int inset = FrameInset;
            Rectangle r = DisplayedRectangle;
            if (before.Width <= 0 || before.Height <= 0 || after.Width <= 0 || after.Height <= 0 ||
                !before.IntersectsWith(after))
            {
                Rectangle boxBefore = before.Width > 0 && before.Height > 0 ? Rectangle.Inflate(before, outset, outset) : Rectangle.Empty;
                Rectangle labelBefore = before.Width > 0 && before.Height > 0 ? LabelRect(before) : Rectangle.Empty;
                Rectangle boxAfter = after.Width > 0 && after.Height > 0 ? Rectangle.Inflate(after, outset, outset) : Rectangle.Empty;
                Rectangle labelAfter = after.Width > 0 && after.Height > 0 ? LabelRect(after) : Rectangle.Empty;
                PresentBands(r, boxBefore, labelBefore, boxAfter, labelAfter);
                return;
            }
            Rectangle outerBefore = Rectangle.Inflate(before, outset, outset);
            Rectangle outerAfter = Rectangle.Inflate(after, outset, outset);
            Rectangle visibleBefore = Rectangle.Intersect(before, ClientRectangle);
            Rectangle visibleAfter = Rectangle.Intersect(after, ClientRectangle);
            Rectangle innerBefore = Rectangle.Inflate(visibleBefore, -inset, -inset);
            Rectangle innerAfter = Rectangle.Inflate(visibleAfter, -inset, -inset);
            Rectangle unchanged = Rectangle.Intersect(innerBefore, innerAfter);
            Rectangle dirty = Rectangle.Union(outerBefore, outerAfter);
            Rectangle oldLabel = LabelRect(before);
            Rectangle newLabel = LabelRect(after);
            bool split = unchanged.Width > 64 && unchanged.Height > 64;
            Rectangle top = split ? Rectangle.FromLTRB(dirty.Left, dirty.Top, dirty.Right, unchanged.Top) : dirty;
            Rectangle bottom = split ? Rectangle.FromLTRB(dirty.Left, unchanged.Bottom, dirty.Right, dirty.Bottom) : Rectangle.Empty;
            Rectangle left = split ? Rectangle.FromLTRB(dirty.Left, unchanged.Top, unchanged.Left, unchanged.Bottom) : Rectangle.Empty;
            Rectangle right = split ? Rectangle.FromLTRB(unchanged.Right, unchanged.Top, dirty.Right, unchanged.Bottom) : Rectangle.Empty;
            PresentBands(r, top, bottom, left, right, oldLabel, newLabel);
        }

        private void PresentRect(Rectangle rect)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            int outset = FrameOutset;
            Rectangle r = DisplayedRectangle;
            Rectangle box = Rectangle.Inflate(rect, outset, outset);
            Rectangle label = LabelRect(rect);
            PresentBands(r, box, label);
        }

        private void PresentBands(Rectangle r, params Rectangle[] bands)
        {
            if (bands == null || bands.Length == 0) return;
            Rectangle union = Rectangle.Empty;
            var clippedBands = new List<Rectangle>(bands.Length);
            foreach (Rectangle band in bands)
            {
                Rectangle clipped = Rectangle.Intersect(band, ClientRectangle);
                if (clipped.Width <= 0 || clipped.Height <= 0) continue;
                RestoreBand(clipped, r);
                clippedBands.Add(clipped);
                union = UnionNonEmpty(union, clipped);
            }
            if (clippedBands.Count == 0 || union.IsEmpty) return;
            using (var region = new Region())
            {
                region.MakeEmpty();
                foreach (Rectangle clipped in clippedBands)
                    region.Union(clipped);
                DrawChromeRegion(r, region, union);
            }
            IntPtr hdc = GetDC(Handle);
            try
            {
                foreach (Rectangle clipped in clippedBands)
                    canvasSurface.Present(hdc, clipped);
            }
            finally { ReleaseDC(Handle, hdc); }
        }

        // Everything the old and the new geometry touched: both frames, both labels and
        // the magnifier. Used when the repaint has to be a self-contained redraw.
        private Rectangle UnionOf(Rectangle before, Rectangle after)
        {
            int outset = FrameOutset;
            Rectangle union = Rectangle.Empty;
            if (before.Width > 0 && before.Height > 0)
            {
                union = UnionNonEmpty(union, Rectangle.Inflate(before, outset, outset));
                union = UnionNonEmpty(union, LabelRect(before));
            }
            if (after.Width > 0 && after.Height > 0)
            {
                union = UnionNonEmpty(union, Rectangle.Inflate(after, outset, outset));
                union = UnionNonEmpty(union, LabelRect(after));
            }
            union = UnionNonEmpty(union, magnifierRect);
            union = UnionNonEmpty(union, magnifierWas);
            return union;
        }


        private Rectangle DisplayedRectangle
        {
            get { return hasSelection ? selection : (dragging ? dragRect : hover); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle clip = Rectangle.Intersect(e.ClipRectangle, ClientRectangle);
            if (clip.IsEmpty) return;
            Rectangle r = DisplayedRectangle;
            RestoreBand(clip, r);
            DrawChrome(r, clip);
            IntPtr target = e.Graphics.GetHdc();
            try { canvasSurface.Present(target, clip); }
            finally { e.Graphics.ReleaseHdc(target); }
        }

        private void RestoreBand(Rectangle area, Rectangle r)
        {
            Rectangle band = Rectangle.Intersect(area, ClientRectangle);
            if (band.Width <= 0 || band.Height <= 0) return;
            canvasSurface.CopyFrom(dimmedSurface, band);
            if (r.Width > 0 && r.Height > 0)
            {
                Rectangle visible = Rectangle.Intersect(r, band);
                if (!visible.IsEmpty) canvasSurface.CopyFrom(brightSurface, visible);
            }
        }

        private void DrawChrome(Rectangle r, Rectangle clip)
        {
            canvasGraphics.SetClip(clip, CombineMode.Replace);
            try { DrawChromeContents(r, clip); }
            finally { canvasGraphics.ResetClip(); }
        }

        private void DrawChromeRegion(Rectangle r, Region clipRegion, Rectangle clipBounds)
        {
            canvasGraphics.SetClip(clipRegion, CombineMode.Replace);
            try { DrawChromeContents(r, clipBounds); }
            finally { canvasGraphics.ResetClip(); }
        }

        private void DrawChromeContents(Rectangle r, Rectangle clipBounds)
        {
            if (r.Width > 0 && r.Height > 0)
            {
                DrawSelectionBorder(canvasGraphics, r);
                if (hasSelection) DrawAnnotations(canvasGraphics, clipBounds, selection.Location, selection.Location, selection);
                if (hasSelection) DrawHandles(canvasGraphics, r);
                if (hasSelection || dragging) DrawDimensions(canvasGraphics, r);
            }
            DrawMagnifier(canvasGraphics, clipBounds);
            DrawHints(canvasGraphics, clipBounds);
            canvasGraphics.Flush(FlushIntention.Sync);
        }

        private void DrawSelectionBorder(Graphics g, Rectangle r)
        {
            GraphicsState state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.None;
                g.PixelOffsetMode = PixelOffsetMode.Default;
                if (!hasSelection && !dragging)
                {
                    FillFrame(g, hoverEdgeBrush, r, ClientRectangle, hoverBorderWidth);
                    Rectangle visible = Rectangle.Intersect(r, ClientRectangle);
                    Rectangle inner = Rectangle.Inflate(visible, -hoverBorderWidth, -hoverBorderWidth);
                    if (inner.Width >= 4 && inner.Height >= 4)
                        FillFrame(g, hoverInnerBrush, inner, ClientRectangle, 1);
                }
                else
                {
                    FillFrame(g, selectionEdgeBrush, r, ClientRectangle, selectionBorderWidth);
                }
            }
            finally { g.Restore(state); }
        }

        private static void FillFrame(Graphics g, Brush brush, Rectangle rect, Rectangle bounds, int thickness)
        {
            if (thickness <= 0) return;
            Rectangle r = Rectangle.Intersect(rect, bounds);
            if (r.Width <= 0 || r.Height <= 0) return;
            int t = Math.Min(thickness, Math.Min((r.Width + 1) / 2, (r.Height + 1) / 2));
            if (r.Width <= t * 2 || r.Height <= t * 2)
            {
                g.FillRectangle(brush, r);
                return;
            }
            g.FillRectangle(brush, r.Left, r.Top, r.Width, t);
            g.FillRectangle(brush, r.Left, r.Bottom - t, r.Width, t);
            g.FillRectangle(brush, r.Left, r.Top + t, t, r.Height - t * 2);
            g.FillRectangle(brush, r.Right - t, r.Top + t, t, r.Height - t * 2);
        }

        // ---- annotation painting -----------------------------------------------

        // origin is where relative coordinates are drawn; sampleOrigin is where the raw
        // screen pixels for the mosaic live. On screen both are the selection's top left,
        // while an export draws at (0,0) and still samples from the same place.
        private void DrawAnnotations(Graphics graphics, Rectangle clip, Point origin, Point sampleOrigin, Rectangle limits)
        {
            if (annotations.Count == 0 && activeAnnotation == null) return;
            GraphicsState state = graphics.Save();
            try
            {
                graphics.SetClip(clip, CombineMode.Intersect);
                if (limits.Width > 0 && limits.Height > 0) graphics.SetClip(limits, CombineMode.Intersect);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                foreach (Annotation annotation in annotations)
                    if (AnnotationBounds(annotation, origin).IntersectsWith(clip))
                        DrawAnnotation(graphics, annotation, origin, sampleOrigin);
                if (activeAnnotation != null && AnnotationBounds(activeAnnotation, origin).IntersectsWith(clip))
                    DrawAnnotation(graphics, activeAnnotation, origin, sampleOrigin);
            }
            finally { graphics.Restore(state); }
        }

        private void DrawAnnotation(Graphics graphics, Annotation annotation, Point origin, Point sampleOrigin)
        {
            var sampleOffset = new Size(sampleOrigin.X - origin.X, sampleOrigin.Y - origin.Y);
            origin += annotation.Offset;
            switch (annotation.Kind)
            {
                case AnnoTool.Rectangle:
                case AnnoTool.Ellipse:
                    if (annotation.Rect.Width <= 0 || annotation.Rect.Height <= 0) return;
                    Rectangle box = annotation.Rect;
                    box.Offset(origin);
                    Pen pen = StrokePenCached(StrokeColor(annotation), annotation.Width);
                    if (annotation.Kind == AnnoTool.Rectangle) graphics.DrawRectangle(pen, box);
                    else graphics.DrawEllipse(pen, box);
                    return;
                case AnnoTool.Arrow:
                    DrawArrow(graphics, annotation, origin);
                    return;
                case AnnoTool.Brush:
                    DrawFreehand(graphics, annotation, origin);
                    return;
                case AnnoTool.Mosaic:
                    DrawMosaic(graphics, annotation, origin, sampleOffset);
                    return;
            }
        }

        private static Color StrokeColor(Annotation annotation)
        {
            return annotation.Color.IsEmpty ? AnnoInk : annotation.Color;
        }

        // A repaint walks every annotation, so the pen is rebuilt only when the colour
        // or width actually changes instead of once per shape per frame.
        private Pen strokeCache;
        private Color strokeCacheColor;
        private int strokeCacheWidth;

        private Pen StrokePenCached(Color color, int width)
        {
            if (strokeCache != null && strokeCacheColor == color && strokeCacheWidth == width) return strokeCache;
            if (strokeCache != null) strokeCache.Dispose();
            strokeCache = StrokePen(color, width);
            strokeCacheColor = color;
            strokeCacheWidth = width;
            return strokeCache;
        }

        private static Pen StrokePen(Color color, int width)
        {
            var pen = new Pen(color, width);
            pen.LineJoin = LineJoin.Round;
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            return pen;
        }

        private void DrawArrow(Graphics graphics, Annotation annotation, Point origin)
        {
            float fromX = annotation.Start.X + origin.X, fromY = annotation.Start.Y + origin.Y;
            float toX = annotation.End.X + origin.X, toY = annotation.End.Y + origin.Y;
            if (Math.Abs(toX - fromX) + Math.Abs(toY - fromY) < 3) return;
            double angle = Math.Atan2(toY - fromY, toX - fromX);
            float head = 11f + annotation.Width * 1.8f;
            var tip = new PointF(toX, toY);
            var left = new PointF((float)(toX - head * Math.Cos(angle - 0.45)), (float)(toY - head * Math.Sin(angle - 0.45)));
            var right = new PointF((float)(toX - head * Math.Cos(angle + 0.45)), (float)(toY - head * Math.Sin(angle + 0.45)));
            Pen pen = StrokePenCached(StrokeColor(annotation), annotation.Width);
            graphics.DrawLine(pen, fromX, fromY,
                (float)(toX - head * 0.35 * Math.Cos(angle)), (float)(toY - head * 0.35 * Math.Sin(angle)));
            using (var brush = new SolidBrush(StrokeColor(annotation)))
                graphics.FillPolygon(brush, new[] { tip, left, right });
        }

        private void DrawFreehand(Graphics graphics, Annotation annotation, Point origin)
        {
            if (annotation.Points == null || annotation.Points.Count == 0) return;
            var points = new Point[annotation.Points.Count];
            for (int i = 0; i < points.Length; i++)
                points[i] = new Point(annotation.Points[i].X + origin.X, annotation.Points[i].Y + origin.Y);
            Pen pen = StrokePenCached(StrokeColor(annotation), annotation.Width);
            if (points.Length == 1) graphics.DrawLine(pen, points[0].X, points[0].Y, points[0].X + 1, points[0].Y);
            else graphics.DrawLines(pen, points);
        }

        private void DrawMosaic(Graphics graphics, Annotation annotation, Point origin, Size sampleOffset)
        {
            if (annotation.Points == null || annotation.Points.Count == 0) return;
            var points = new Point[annotation.Points.Count];
            for (int i = 0; i < points.Length; i++)
                points[i] = new Point(annotation.Points[i].X + origin.X, annotation.Points[i].Y + origin.Y);
            using (var path = new GraphicsPath())
            {
                if (points.Length == 1)
                    path.AddEllipse(points[0].X - annotation.Width, points[0].Y - annotation.Width,
                        annotation.Width * 2, annotation.Width * 2);
                else path.AddLines(points);
                using (var widen = new Pen(Color.Black, annotation.Width * 3f))
                {
                    widen.LineJoin = LineJoin.Round;
                    widen.StartCap = LineCap.Round;
                    widen.EndCap = LineCap.Round;
                    path.Widen(widen);
                }
                Rectangle source = Rectangle.Round(path.GetBounds());
                if (source.Width < 2 || source.Height < 2) return;
                // Use the same grid in the overlay and in a cropped export.
                source.Offset(sampleOffset.Width, sampleOffset.Height);
                source = Rectangle.FromLTRB(
                    FloorTo(source.Left, MosaicBlock), FloorTo(source.Top, MosaicBlock),
                    CeilTo(source.Right, MosaicBlock), CeilTo(source.Bottom, MosaicBlock));
                source = Rectangle.Intersect(new Rectangle(0, 0, brightSurface.Width, brightSurface.Height), source);
                if (source.Width < 1 || source.Height < 1) return;
                Rectangle box = source;
                box.Offset(-sampleOffset.Width, -sampleOffset.Height);
                using (Bitmap patch = Pixelate(source))
                {
                    if (patch == null) return;
                    GraphicsState state = graphics.Save();
                    try
                    {
                        graphics.SetClip(path, CombineMode.Intersect);
                        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                        graphics.PixelOffsetMode = PixelOffsetMode.Half;
                        graphics.DrawImage(patch, box);
                    }
                    finally { graphics.Restore(state); }
                }
            }
        }

        // Downscale with nearest neighbour so scaling back up produces hard blocks.
        private Bitmap Pixelate(Rectangle area)
        {
            Rectangle source = Rectangle.Intersect(new Rectangle(0, 0, brightSurface.Width, brightSurface.Height), area);
            if (source.Width < 1 || source.Height < 1) return null;
            int width = Math.Max(1, source.Width / MosaicBlock);
            int height = Math.Max(1, source.Height / MosaicBlock);
            var small = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(small))
            {
                graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                graphics.DrawImage(brightBitmap, new Rectangle(0, 0, width, height), source, GraphicsUnit.Pixel);
            }
            return small;
        }

        private static int FloorTo(int value, int step)
        {
            return value >= 0 ? value - value % step : value - (step + value % step) % step;
        }

        private static int CeilTo(int value, int step)
        {
            int floor = FloorTo(value, step);
            return floor == value ? value : floor + step;
        }

        // ---- magnifier and colour readout --------------------------------------

        // Snipaste shows the magnifier while the frame is being chosen. Once a frame exists
        // it stays out of the way: moving or resizing it is a different gesture and the
        // panel only covered the pixels being adjusted.
        private bool MagnifierWanted
        {
            get { return !magnifierOff && !hasSelection && !annotating; }
        }

        private void MoveMagnifier(Point at, bool present = true)
        {
            if (!MagnifierWanted) { HideMagnifier(); return; }
            Rectangle next = MagnifierBounds(at);
            if (next == magnifierRect) return;
            magnifierWas = magnifierRect;
            magnifierRect = next;
            if (present) PresentArea(UnionNonEmpty(magnifierWas, magnifierRect));
        }

        private void HideMagnifier()
        {
            if (magnifierRect.Width <= 0 || magnifierRect.Height <= 0) return;
            Rectangle previous = magnifierRect;
            magnifierWas = Rectangle.Empty;
            magnifierRect = Rectangle.Empty;
            PresentArea(previous);
        }

        private Rectangle MagnifierBounds(Point at)
        {
            // The bounds include the shadow margin; the card itself sits inset by
            // magnifierShadow so the shadow has room to fade.
            int zoomed = MagnifierSource * magnifierZoom;
            int width = zoomed + magnifierPad * 2 + magnifierShadow * 2;
            int height = zoomed + magnifierPad * 2 + magnifierInfo + magnifierShadow * 2;
            int gap = magnifierGap;
            Rectangle avoid = Rectangle.Inflate(DisplayedRectangle, 2, 2);
            // While the pointer is over the desktop the highlight is the whole client, so
            // there is nothing meaningful to dodge; only the screen edges matter then.
            if (avoid.Width >= ClientSize.Width - 4 && avoid.Height >= ClientSize.Height - 4)
                avoid = Rectangle.Empty;

            // Try the four corners around the pointer and take the first one that fits on
            // screen and does not cover the frame being dragged; covering the corner the
            // user is watching makes the selection look broken.
            Point[] candidates = {
                new Point(at.X + gap, at.Y + gap),
                new Point(at.X - gap - width, at.Y + gap),
                new Point(at.X + gap, at.Y - gap - height),
                new Point(at.X - gap - width, at.Y - gap - height)
            };
            Rectangle fallback = Rectangle.Empty;
            foreach (Point candidate in candidates)
            {
                var rect = new Rectangle(candidate, new Size(width, height));
                if (fallback.IsEmpty)
                {
                    int x = Math.Max(0, Math.Min(candidate.X, Math.Max(0, ClientSize.Width - width)));
                    int y = Math.Max(0, Math.Min(candidate.Y, Math.Max(0, ClientSize.Height - height)));
                    fallback = new Rectangle(x, y, width, height);
                }
                bool fits = rect.Left >= 0 && rect.Top >= 0 && rect.Right <= ClientSize.Width && rect.Bottom <= ClientSize.Height;
                if (!fits) continue;
                if (avoid.Width > 0 && avoid.Height > 0 && rect.IntersectsWith(avoid)) continue;
                return rect;
            }
            return fallback;
        }

        // Snipaste's readout: the pixel under the crosshair in the format the user last
        // picked, with C copying it and a bare Shift press walking through the three
        // formats.
        private void CopyColor()
        {
            if (magnifierRect.Width <= 0) return;
            Color sample = SamplePixel(PointToClient(Cursor.Position));
            if (sample.A == 0) return;
            string text = FormatColor(sample, AppPreferences.ColorFormat);
            try { Clipboard.SetDataObject(text, true, 4, 40); }
            catch (Exception) { return; }
            colorNotice = "已复制";
            colorNoticeUntil = Environment.TickCount + 1400;
            colorNoticeTimer.Stop();
            colorNoticeTimer.Start();
            PresentArea(magnifierRect);
        }

        private void CycleColorFormat()
        {
            AppPreferences.SetColorFormat((AppPreferences.ColorFormat + 1) % 3);
            string error;
            AppPreferences.Save(out error);
            if (magnifierRect.Width > 0) PresentArea(magnifierRect);
        }


        private static string FormatColor(Color color, int format)
        {
            if (format == 1)
                return string.Format("rgb({0}, {1}, {2})", color.R, color.G, color.B);
            if (format == 2)
            {
                double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
                double max = Math.Max(r, Math.Max(g, b));
                double min = Math.Min(r, Math.Min(g, b));
                double l = (max + min) / 2.0;
                double h = 0, s = 0;
                if (max != min)
                {
                    double d = max - min;
                    s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
                    if (max == r) h = (g - b) / d + (g < b ? 6.0 : 0.0);
                    else if (max == g) h = (b - r) / d + 2.0;
                    else h = (r - g) / d + 4.0;
                    h /= 6.0;
                }
                return string.Format("hsl({0}, {1}%, {2}%)",
                    (int)Math.Round(h * 360.0), (int)Math.Round(s * 100.0), (int)Math.Round(l * 100.0));
            }
            return string.Format("#{0:X2}{1:X2}{2:X2}", color.R, color.G, color.B);
        }

        private Bitmap BuildMagnifierChrome(Rectangle bounds, Rectangle card)
        {
            var chrome = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(chrome))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                // Soft drop shadow, same recipe the toolbar uses, so the panel sits on the
                // screenshot instead of looking pasted onto it.
                int maxSpread = Math.Max(4, magnifierShadow);
                for (int spread = maxSpread; spread > 0; spread--)
                {
                    Rectangle edge = Rectangle.Inflate(card, spread - 1, spread - 1);
                    edge.Offset(-bounds.X, 1 - bounds.Y);
                    int alpha = Math.Max(1, (maxSpread + 2) - spread);
                    using (GraphicsPath path = VisualTheme.Round(edge, VisualTheme.RadiusCard + spread))
                    using (var fill = new SolidBrush(Color.FromArgb(alpha, VisualTheme.Ink)))
                        g.FillPath(fill, path);
                }
                Rectangle body = new Rectangle(card.X - bounds.X, card.Y - bounds.Y, card.Width, card.Height);
                using (GraphicsPath path = VisualTheme.Round(body, VisualTheme.RadiusCard))
                using (var rim = new Pen(Color.FromArgb(52, 255, 255, 255)))
                {
                    g.FillPath(MagnifierCard, path);
                    g.DrawPath(rim, path);
                }
            }
            return chrome;
        }

        private void DrawMagnifier(Graphics graphics, Rectangle clip)
        {
            Rectangle bounds = magnifierRect;
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            if (Rectangle.Intersect(bounds, clip).Width <= 0) return;

            int zoomed = MagnifierSource * magnifierZoom;
            Rectangle card = Rectangle.Inflate(bounds, -magnifierShadow, -magnifierShadow);
            var content = new Rectangle(card.X + magnifierPad, card.Y + magnifierPad, zoomed, zoomed);
            var info = new Rectangle(card.X + magnifierPad, content.Bottom + S(2), zoomed, magnifierInfo - S(3));
            Point at = PointToClient(Cursor.Position);
            var source = new Rectangle(at.X - MagnifierSource / 2, at.Y - MagnifierSource / 2,
                MagnifierSource, MagnifierSource);
            Color sample = SamplePixel(at);
            bool notice = colorNotice.Length > 0 && unchecked(colorNoticeUntil - Environment.TickCount) > 0;

            GraphicsState state = graphics.Save();
            try
            {
                graphics.SetClip(Rectangle.Intersect(bounds, clip), CombineMode.Intersect);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                if (magnifierChrome == null || magnifierChrome.Width != bounds.Width || magnifierChrome.Height != bounds.Height)
                {
                    if (magnifierChrome != null) magnifierChrome.Dispose();
                    magnifierChrome = BuildMagnifierChrome(bounds, card);
                }
                graphics.DrawImageUnscaled(magnifierChrome, bounds.X, bounds.Y);

                graphics.SmoothingMode = SmoothingMode.None;
                Rectangle available = Rectangle.Intersect(source, new Rectangle(0, 0, brightSurface.Width, brightSurface.Height));
                if (available.Width > 0 && available.Height > 0)
                {
                    // Zoom the sampled window to fill the panel; near an edge the mapped
                    // rectangle keeps the remaining pixels on their true side.
                    var target = new Rectangle(content.X + (available.X - source.X) * magnifierZoom,
                        content.Y + (available.Y - source.Y) * magnifierZoom,
                        available.Width * magnifierZoom, available.Height * magnifierZoom);
                    graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                    graphics.PixelOffsetMode = PixelOffsetMode.Half;
                    graphics.DrawImage(brightBitmap, target, available, GraphicsUnit.Pixel);
                }

                // Guides through the centre of the sampled pixel plus a frame around that
                // pixel, so the reported value is visually tied to one square.
                graphics.SmoothingMode = SmoothingMode.None;
                graphics.PixelOffsetMode = PixelOffsetMode.Default;
                int markerX = content.X + (MagnifierSource / 2) * magnifierZoom;
                int markerY = content.Y + (MagnifierSource / 2) * magnifierZoom;
                int centerX = markerX + magnifierZoom / 2;
                int centerY = markerY + magnifierZoom / 2;
                graphics.FillRectangle(MagnifierGuide, content.Left, centerY, content.Width, 1);
                graphics.FillRectangle(MagnifierGuide, centerX, content.Top, 1, content.Height);
                graphics.FillRectangle(hoverEdgeBrush, markerX - 1, markerY - 1, magnifierZoom + 2, 1);
                graphics.FillRectangle(hoverEdgeBrush, markerX - 1, markerY + magnifierZoom, magnifierZoom + 2, 1);
                graphics.FillRectangle(hoverEdgeBrush, markerX - 1, markerY, 1, magnifierZoom);
                graphics.FillRectangle(hoverEdgeBrush, markerX + magnifierZoom, markerY, 1, magnifierZoom);
                graphics.FillRectangle(MagnifierMarker, markerX, markerY, magnifierZoom, 1);
                graphics.FillRectangle(MagnifierMarker, markerX, markerY + magnifierZoom - 1, magnifierZoom, 1);
                graphics.FillRectangle(MagnifierMarker, markerX, markerY + 1, 1, magnifierZoom - 2);
                graphics.FillRectangle(MagnifierMarker, markerX + magnifierZoom - 1, markerY + 1, 1, magnifierZoom - 2);
                using (var outline = new Pen(Color.FromArgb(36, VisualTheme.Paper)))
                    graphics.DrawRectangle(outline, content.X - 1, content.Y - 1, content.Width + 1, content.Height + 1);

                // Colour row: swatch, then the value in the current format, or the copy
                // confirmation for a moment after C.
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                int swatchSize = S(14);
                int swatchGap = S(6);
                int swatchTop = info.Y + (info.Height - swatchSize) / 2;
                if (sample.A > 0)
                {
                    using (GraphicsPath chip = VisualTheme.Round(new Rectangle(info.X, swatchTop, swatchSize, swatchSize), S(3)))
                    using (var fill = new SolidBrush(sample))
                    using (var edge = new Pen(Color.FromArgb(120, VisualTheme.Paper)))
                    {
                        graphics.FillPath(fill, chip);
                        graphics.DrawPath(edge, chip);
                    }
                }
                string text = notice
                    ? "已复制"
                    : (sample.A > 0 ? FormatColor(sample, AppPreferences.ColorFormat) : "—");
                Color textColor = notice ? VisualTheme.Success : VisualTheme.Paper;
                var textBounds = new Rectangle(info.X + swatchSize + swatchGap, info.Y,
                    Math.Max(1, info.Width - swatchSize - swatchGap), info.Height);
                TextRenderer.DrawText(graphics, text, VisualTheme.HudFont, textBounds, textColor,
                    TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping);
            }
            finally { graphics.Restore(state); }
        }

        // ---- hint bar ----------------------------------------------------------

        // Snipaste keeps a one-line reminder in the bottom left corner while the mask is
        // up, worded for whatever the pointer is currently doing.
        private string HintText()
        {
            if (annotating || (hasSelection && tool != AnnoTool.None))
                return AppPreferences.FormatCompact(ShortcutAction.Undo) + " 撤销标注 · 拖拽绘制 · Esc 退出工具";
            if (hasSelection)
                return AppPreferences.FormatCompact(ShortcutAction.Copy) + " 复制 · " +
                    AppPreferences.FormatCompact(ShortcutAction.Save) + " 保存 · " +
                    AppPreferences.FormatCompact(ShortcutAction.Translate) + " 英译中 · Enter 预览 · Esc 退出";
            string toggle = magnifierOff ? "Alt 显示放大镜" : "Alt 隐藏放大镜";
            if (magnifierRect.Width > 0)
                return "Shift 切换色彩空间 · " + AppPreferences.FormatCompact(ShortcutAction.CopyColor) + " 复制颜色 · " + toggle + " · 拖拽框选";
            if (mousePressed)
                return "Shift 正方形选区 · Esc 取消";
            return "拖拽框选 · " + AppPreferences.FormatCompact(ShortcutAction.SelectAll) + " 全屏 · " + toggle + " · Esc 退出";
        }

        private void UpdateHints()
        {
            string text = HintText();
            if (text == hintText) return;
            hintText = text;
            Rectangle previous = hintRect;
            hintRect = HintBounds(text);
            if (Visible && IsHandleCreated) PresentArea(UnionNonEmpty(previous, hintRect));
        }

        private Rectangle HintBounds(string text)
        {
            if (string.IsNullOrEmpty(text)) return Rectangle.Empty;
            Size size = TextRenderer.MeasureText(text, Font);
            int height = Math.Max(S(28), size.Height + S(10));
            return new Rectangle(S(16), Math.Max(0, ClientSize.Height - height - S(18)), size.Width + S(26), height);
        }

        private void DrawHints(Graphics graphics, Rectangle clip)
        {
            Rectangle box = hintRect;
            if (box.Width <= 0 || box.Height <= 0 || hintText.Length == 0) return;
            if (Rectangle.Intersect(box, clip).Width <= 0) return;
            GraphicsState state = graphics.Save();
            try
            {
                graphics.SetClip(Rectangle.Intersect(box, clip), CombineMode.Intersect);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath path = VisualTheme.Round(box, box.Height / 2))
                using (var fill = new SolidBrush(Color.FromArgb(196, 24, 24, 27)))
                using (var rim = new Pen(Color.FromArgb(48, 255, 255, 255)))
                {
                    graphics.FillPath(fill, path);
                    graphics.DrawPath(rim, path);
                }
                int padX = S(13);
                TextRenderer.DrawText(graphics, hintText, Font,
                    new Rectangle(box.X + padX, box.Y, box.Width - padX * 2, box.Height),
                    Color.FromArgb(244, VisualTheme.Paper),
                    TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.PreserveGraphicsClipping);
            }
            finally { graphics.Restore(state); }
        }

        // One pixel from the untouched snapshot, without paying for Bitmap.GetPixel.
        private Color SamplePixel(Point at)
        {
            return brightSurface != null ? brightSurface.ReadPixel(at.X, at.Y) : Color.Empty;
        }

        // Repaints one band of the composed surface: an annotation stroke or the magnifier
        // then costs a few thousand pixels instead of a whole frame.
        private void PresentArea(Rectangle area)
        {
            if (area.Width <= 0 || area.Height <= 0) return;
            if (!IsHandleCreated || !Visible) { InvalidateInside(area); return; }
            Rectangle dirty = Rectangle.Intersect(area, ClientRectangle);
            if (dirty.Width <= 0 || dirty.Height <= 0) return;
            Rectangle r = DisplayedRectangle;
            RestoreBand(dirty, r);
            DrawChrome(r, dirty);
            IntPtr dc = GetDC(Handle);
            try { canvasSurface.Present(dc, dirty); }
            finally { ReleaseDC(Handle, dc); }
        }

        private void DrawDimensions(Graphics graphics, Rectangle rect)
        {
            Rectangle label = LabelRect(rect);
            GraphicsState state = graphics.Save();
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = VisualTheme.Round(label, S(6)))
            using (var rim = new Pen(Color.FromArgb(52, 255, 255, 255)))
            {
                graphics.FillPath(badgeBrush, path);
                graphics.DrawPath(rim, path);
            }
            graphics.Restore(state);
            TextRenderer.DrawText(graphics, Dimensions(rect), Font, label, VisualTheme.Paper,
                TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.PreserveGraphicsClipping);
        }

        private void DrawHandles(Graphics g, Rectangle r)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            int half = handleSize / 2;
            int rightX = r.Right - 1;
            int bottomY = r.Bottom - 1;
            int midX = r.Left + (r.Width - 1) / 2;
            int midY = r.Top + (r.Height - 1) / 2;
            int maxX = Math.Max(0, ClientSize.Width - handleSize);
            int maxY = Math.Max(0, ClientSize.Height - handleSize);
            var points = new[] {
                new Point(r.Left, r.Top), new Point(rightX, r.Top),
                new Point(r.Left, bottomY), new Point(rightX, bottomY),
                new Point(midX, r.Top), new Point(midX, bottomY),
                new Point(r.Left, midY), new Point(rightX, midY)
            };
            GraphicsState state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.None;
                g.PixelOffsetMode = PixelOffsetMode.Default;
                foreach (Point point in points)
                {
                    int x = Math.Max(0, Math.Min(maxX, point.X - half));
                    int y = Math.Max(0, Math.Min(maxY, point.Y - half));
                    g.FillRectangle(selectionEdgeBrush, x, y, handleSize, handleSize);
                    if (handleSize > 2)
                        g.FillRectangle(paperBrush, x + 1, y + 1, handleSize - 2, handleSize - 2);
                }
            }
            finally { g.Restore(state); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (toolbar != null && !toolbar.IsDisposed) toolbar.Dispose();
                if (palette != null && !palette.IsDisposed) palette.Dispose();
                if (strokeCache != null) strokeCache.Dispose();
                if (magnifierChrome != null) magnifierChrome.Dispose();
                colorNoticeTimer.Dispose();
                if (hoverEdgeBrush != null) hoverEdgeBrush.Dispose();
                if (hoverInnerBrush != null) hoverInnerBrush.Dispose();
                if (selectionEdgeBrush != null) selectionEdgeBrush.Dispose();
                if (paperBrush != null) paperBrush.Dispose();
                if (badgeBrush != null) badgeBrush.Dispose();
                if (canvasGraphics != null) canvasGraphics.Dispose();
                if (canvasSurface != null) canvasSurface.Dispose();
                if (brightBitmap != null) brightBitmap.Dispose();
                if (brightSurface != null) brightSurface.Dispose();
                if (dimmedSurface != null) dimmedSurface.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
























