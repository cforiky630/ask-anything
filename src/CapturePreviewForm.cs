using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AskEverywhere
{
    internal sealed class CapturePreviewForm : Form
    {
        private readonly Bitmap image;
        // Full image geometry is independent of the native presentation tile. Moving
        // the image reveals new pixels instead of imposing a maximum-sized viewport.
        private Rectangle imageBounds;
        public Rectangle ImageBounds { get { return imageBounds; } }
        private readonly Action openSettings;
        private readonly CaptureToolbar toolbar;
        private readonly System.Windows.Forms.Timer blurTimer = new System.Windows.Forms.Timer { Interval = 120 };
        private readonly System.Windows.Forms.Timer toolbarHideTimer = new System.Windows.Forms.Timer { Interval = 240 };
        // Wheel notches arrive faster than a full repaint can keep up with, so the
        // requested zoom is accumulated here and applied at most once per tick.
        private readonly System.Windows.Forms.Timer zoomTimer = new System.Windows.Forms.Timer { Interval = 15 };
        private double zoomTarget = 1.0;
        private Point zoomAnchor;
        private bool zoomPending;
        private int lastWheelAt;
        // Raw pixels of the capture and a DIB section that a frame is composed into.
        private readonly CaptureImage capture;
        private Bitmap translatedImage;
        private CaptureImage translatedCapture;
        private bool showingTranslatedImage;
        private bool translatedFallback;
        private bool translatedCloudMode;
        private bool translatingImage;
        private CancellationTokenSource translationRequest;
        private OcrRead cachedOcrRead;
        private Task<OcrRead> pendingOcr;
        private FrameBuffer frame;
        private Rectangle frameArea;
        private Size frameLogicalSize;
        private CaptureImage frameSource;
        private bool frameDirty = true;
        private int composedFrames;
        private int presentedVersion = -1;
        private IntPtr presentedHandle;
        private Rectangle presentedBounds;
        private const double MinZoom = 0.10;
        private const double MaxZoom = 6.0;
        private static readonly double[] ZoomStops = { .25, .5, 1, 2, 3, 4, 5, 6 };
        private bool presentingLayer;
        private bool updatingPresentation;
        private bool renderingFrame;
        // The question entry and the card currently attached below it. Detached cards
        // are on their own and are not tracked here.
        private QuestionBar questionBar;
        private ResultCard attachedCard;
        private ResultCard lastCard;
        // The card whose request currently keeps the send button disabled.
        private ResultCard askingCard;
        // Distinguishes asking about the image (toolbar Ask button) from asking about
        // OCR-extracted text (extraction card Ask button) or pasted text.
        private readonly bool isTextPaste;
        private bool textMode;
        private ResultCard textTargetCard;
        // Freeze the card's text and selection before the question bar takes focus.
        private string textQuestionContext;
        private string textQuestionSelection = "";
        private string extractedContext = "";
        private const string ImageQuestionCue = "输入关于此选区图片的问题…";
        private const string TextQuestionCue = "针对识别出的文字提问（翻译、总结、解答）…";
        private const string SelectedTextQuestionCue = "针对选中的文字提问…";
        private const string PastedTextQuestionCue = "针对贴出的文本提问（翻译、总结、解答）…";
        private const int PanelGap = 8;
        // Room kept under the question bar so the first answer lines are visible.
        private const int CardReserve = 240;
        private Point dragPointer;
        private Point dragOrigin;
        // A preview opened from the clipboard paints its surround as a light sheet; a
        // capture preview keeps the dark matte it always had.
        public bool IsPaste { get; set; }
        private bool movingPreview;
        private double zoom = 1.0;

        public CapturePreviewForm(Bitmap image, Rectangle selectedBounds, Action openSettings)
            : this(image, selectedBounds, openSettings, null, null)
        {
        }

        public CapturePreviewForm(Bitmap image, Rectangle selectedBounds, Action openSettings, CaptureToolbar existingToolbar)
            : this(image, selectedBounds, openSettings, existingToolbar, null)
        {
        }

        public CapturePreviewForm(Bitmap image, Rectangle selectedBounds, Action openSettings, CaptureToolbar existingToolbar, string sourceText)
        {
            this.image = image;
            imageBounds = selectedBounds;
            this.openSettings = openSettings;
            if (!string.IsNullOrWhiteSpace(sourceText))
            {
                isTextPaste = true;
                textMode = true;
                IsPaste = true;
                extractedContext = sourceText;
            }
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = selectedBounds;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            // A complete frame is already buffered before it reaches the window.
            SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint, true);
            Cursor = Cursors.SizeAll;
            Icon = VisualTheme.WindowIcon;
            Text = isTextPaste ? "AskAnywhere · 文本贴图" : "AskAnywhere · 选区预览";
            ContextMenuStrip = CreateMenu();
            if (existingToolbar != null && !existingToolbar.IsDisposed)
            {
                toolbar = existingToolbar;
                toolbar.Bind(PerformAction);
                toolbar.ContextMenuStrip = ContextMenuStrip;
            }
            else
            {
                toolbar = new CaptureToolbar(PerformAction) { ContextMenuStrip = ContextMenuStrip };
            }
            if (isTextPaste) toolbar.UseTextCopy();
            toolbar.SetZoom(zoom);
            toolbar.PinActive = true;
            toolbar.CloudTranslationChanged += OnCloudTranslationChanged;
            toolbar.KeyDown += OnShortcut;
            toolbar.MouseEnter += (s, e) => toolbarHideTimer.Stop();
            toolbar.MouseLeave += (s, e) => QueueToolbarHide(240);
            capture = new CaptureImage(image);
            blurTimer.Tick += (s, e) => { blurTimer.Stop(); if (!IsDisposed) RefreshGlass(); };
            toolbarHideTimer.Tick += (s, e) => TryHideToolbar();
            zoomTimer.Tick += (s, e) => ApplyPending();
            textEffectTimer.Tick += (s, e) => AnimateTextEffect();

            KeyDown += OnShortcut;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                // The preview opens at the crop's exact pixel size, even below
                // the system minimum for an overlapped desktop window.
                parameters.Style |= unchecked((int)0x80000000); // WS_POPUP
                parameters.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                parameters.ExStyle |= 0x00080000; // WS_EX_LAYERED, for every zoom level.
                return parameters;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            RenderFrame(imageBounds.Size, imageBounds.Location);
            TryPresentLayer(imageBounds.Location);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            FloatingPanel.ClearImplicitOwner(this);
            ShowToolbar();
            QueueToolbarHide(520);
            // The first paint can land before the window has its final client size, which
            // left the opened preview showing an unpainted band. Compose once more now that
            // it is on screen.
            Invalidate();
            Update();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            FloatingPanel.ClearImplicitOwner(this);
        }

        private void ShowToolbar()
        {
            toolbarHideTimer.Stop();
            if (toolbar == null || toolbar.IsDisposed) return;
            toolbar.PositionNear(Bounds);
            FloatingPanel.SetTopMost(toolbar, TopMost);
            if (!toolbar.Visible) toolbar.Show(this);
            else if (toolbar.Owner != this) toolbar.Owner = this;
        }

        private void QueueToolbarHide(int delayMs = 240)
        {
            if (IsDisposed || toolbar == null || toolbar.IsDisposed) return;
            toolbarHideTimer.Stop();
            toolbarHideTimer.Interval = delayMs;
            toolbarHideTimer.Start();
        }

        private void TryHideToolbar()
        {
            toolbarHideTimer.Stop();
            if (IsDisposed || toolbar == null || toolbar.IsDisposed || !toolbar.Visible) return;
            if (movingPreview || translatingImage) return;
            if (toolbar.IsConfirming) { QueueToolbarHide(); return; }
            if (ContextMenuStrip != null && ContextMenuStrip.Visible) return;
            if ((Alive(questionBar) && questionBar.Visible) || (Alive(attachedCard) && attachedCard.Visible)) return;
            Point pointer = Cursor.Position;
            if (Bounds.Contains(pointer) || toolbar.ContainsPointer(pointer))
                return;
            toolbar.Hide();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (presentingLayer || renderingFrame || capture == null || IsDisposed || Disposing) return;
            RenderFrame(imageBounds.Size, imageBounds.Location);
            TryPresentLayer(imageBounds.Location);
        }

        private bool TryPresentLayer(Point position)
        {
            if (!IsHandleCreated || frame == null) return false;
            presentingLayer = true;
            try
            {
                if (translatingImage && blurOriginal != null) BlendTextEffect();
                position.Offset(frameArea.Location);
                var target = new Rectangle(position, new Size(frame.Width, frame.Height));
                if (presentedHandle == Handle && presentedVersion == composedFrames && presentedBounds == target) return true;
                if (frame.PresentOpaqueLayer(Handle, position))
                {
                    // This API can change the HWND without a WinForms size event.
                    UpdateBounds();
                    presentedHandle = Handle;
                    presentedVersion = composedFrames;
                    presentedBounds = target;
                    return true;
                }
                Trace.WriteLine("CapturePreviewForm UpdateLayeredWindow failed: " + Marshal.GetLastWin32Error());
                return false;
            }
            catch (Exception ex)
            {
                Trace.WriteLine("CapturePreviewForm TryPresentLayer error: " + ex.Message);
                return false;
            }
            finally { presentingLayer = false; }
        }

        private void RenderFrame(Size size, Point position)
        {
            if (renderingFrame) return;
            renderingFrame = true;
            try { ComposeFrame(size, position); }
            finally { renderingFrame = false; }
        }

        private void ComposeFrame(Size size, Point position)
        {
            Rectangle viewport = new Rectangle(Point.Empty, size);
            Rectangle area = Rectangle.Intersect(new Rectangle(position, size), SystemInformation.VirtualScreen);
            area.Offset(-position.X, -position.Y);
            area.Intersect(viewport);
            if (area.Width <= 0 || area.Height <= 0) area = Rectangle.Empty;
            CaptureImage activeSurface = showingTranslatedImage && translatedCapture != null ? translatedCapture : capture;
            if (!frameDirty && frame != null && frameArea == area && frameLogicalSize == size && frameSource == activeSurface) return;
            frameArea = area;
            frameLogicalSize = size;
            frameSource = activeSurface;
            frameDirty = true;
            if (area.Width <= 0 || area.Height <= 0)
            {
                frameArea = Rectangle.Empty;
                EnsureFrame(new Size(1, 1));
                frameDirty = false;
                composedFrames++;
                return;
            }
            EnsureFrame(area.Size);
            // Repaint the whole surface before composing. The window is presented with an
            // opaque layered blit, so any byte that was never written shows up as pure
            // black - which is exactly how a freshly pasted image ended up with a black
            // band wherever the compose pass had not reached yet.
            Rectangle content = ContentRect();
            Rectangle visible = Rectangle.Intersect(area, content);
            if (visible != area)
                using (Graphics clear = Graphics.FromHdc(frame.Dc)) clear.Clear(IsPaste ? VisualTheme.Surface : VisualTheme.Ink);
            if (visible.Width > 0 && visible.Height > 0)
            {
                ComposeSurface(activeSurface, content, visible);
            }
            using (Graphics graphics = Graphics.FromHdc(frame.Dc))
            {
                graphics.TranslateTransform(-area.X, -area.Y);
                if (translatingImage && visible.Width > 0 && visible.Height > 0)
                    DrawBlurLoading(graphics, content, visible);
                using (var pen = new Pen(TopMost ? VisualTheme.SelectionEdge : VisualTheme.Track))
                    graphics.DrawRectangle(pen, 0, 0, size.Width - 1, size.Height - 1);
            }
            frameDirty = false;
            composedFrames++;
        }

        // Scales the part of a surface that lands in `area` (window coordinates) into the frame.
        private void ComposeSurface(CaptureImage surface, Rectangle content, Rectangle area)
        {
            area.Offset(-frameArea.X, -frameArea.Y);
            content.Offset(-frameArea.X, -frameArea.Y);
            var source = new Rectangle(Point.Empty, surface.Size);
            if (content.Width < surface.Size.Width || content.Height < surface.Size.Height)
                Scaler.ComposeArea(surface.Bits, surface.Stride, source, frame.Bits, frame.Stride, area, content);
            else
                Scaler.Compose(surface.Bits, surface.Stride, source, frame.Bits, frame.Stride, area, content, true);
        }

        // ---- translation feedback ---------------------------------------------
        // Blur recognized text while the model translates it.

        private Bitmap blurOriginal;
        private List<OcrBlock> translationBlocks;
        private readonly System.Windows.Forms.Timer textEffectTimer = new System.Windows.Forms.Timer { Interval = 20 };
        private byte[] textEffectBase, textEffectBlur;
        private Rectangle[] textEffectBands;
        private Rectangle textEffectArea;
        private int textEffectVersion = -1, textEffectStartedAt, animatedTextFrames;
        private int textEffectAlpha = -1;

        private async void StartTextEffect(CancellationTokenSource request)
        {
            try
            {
                if (IsDisposed || image == null || translationBlocks == null || translationBlocks.Count == 0) return;
                Size imageSize = image.Size;
                int radius = ImageBlur.RadiusFor(imageSize);
                Rectangle textBounds = PaddedTextBounds(translationBlocks[0]);
                for (int i = 1; i < translationBlocks.Count; i++)
                    textBounds = Rectangle.Union(textBounds, PaddedTextBounds(translationBlocks[i]));
                Rectangle area = ImageBlur.SourceArea(textBounds, imageSize, radius);
                if (area.Width <= 0 || area.Height <= 0) return;
                CancellationToken cancel = request.Token;
                Bitmap blurred;
                using (Bitmap copy = image.Clone(area, image.PixelFormat))
                {
                    // Copy the text and the surrounding pixels sampled by the blur.
                    blurred = await Task.Run(() => cancel.IsCancellationRequested
                        ? null : ImageBlur.Gaussian(copy, radius, imageSize, area.Location));
                }
                if (blurred == null) return;
                if (IsDisposed || translationRequest != request)
                {
                    blurred.Dispose();
                    return;
                }
                blurOriginal = blurred;
                frameDirty = true;
                textEffectStartedAt = Environment.TickCount;
                textEffectTimer.Start();
                AnimateTextEffect();
            }
            catch (Exception ex) { Trace.WriteLine(ex.Message); }
        }

        private static Rectangle PaddedTextBounds(OcrBlock block)
        {
            int pad = Math.Max(2, block.Bounds.Height / 4);
            return Rectangle.Inflate(block.Bounds, pad, pad);
        }

        // Window-space region covering the recognized text lines.
        private Region TextRegion(Rectangle content, Rectangle visible)
        {
            double scaleX = content.Width / (double)Math.Max(1, image.Width);
            double scaleY = content.Height / (double)Math.Max(1, image.Height);
            using (var path = new System.Drawing.Drawing2D.GraphicsPath(System.Drawing.Drawing2D.FillMode.Winding))
            {
                foreach (OcrBlock block in translationBlocks)
                {
                    Rectangle bounds = PaddedTextBounds(block);
                    path.AddRectangle(new RectangleF(
                        (float)(content.Left + bounds.X * scaleX),
                        (float)(content.Top + bounds.Y * scaleY),
                        (float)(bounds.Width * scaleX),
                        (float)(bounds.Height * scaleY)));
                }
                var region = new Region(path);
                region.Intersect(visible);
                return region;
            }
        }

        private static void DrawBlurLayer(Graphics g, Bitmap blur, Rectangle content, Region region)
        {
            if (blur == null) return;
            var state = g.Save();
            g.SetClip(region, System.Drawing.Drawing2D.CombineMode.Replace);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(blur, content, 0, 0, blur.Width, blur.Height, GraphicsUnit.Pixel, null);
            g.Restore(state);
        }

        private void DrawBlurLoading(Graphics g, Rectangle content, Rectangle visible)
        {
            if (blurOriginal == null || translationBlocks == null || translationBlocks.Count == 0) return;
            using (Region text = TextRegion(content, visible))
                DrawBlurLayer(g, blurOriginal, content, text);
        }

        // The original cubic defocus and soft breathing, using cached pixel patches.
        // No scaling, Gaussian blur, GDI paths or bitmap allocations on animation ticks.
        private void AnimateTextEffect()
        {
            if (IsDisposed || !Visible || !translatingImage || blurOriginal == null || translationBlocks == null) return;
            RenderFrame(imageBounds.Size, imageBounds.Location);
            TryPresentLayer(imageBounds.Location);
        }

        private static double TextEffectOpacity(uint elapsed)
        {
            double t = Math.Min(1.0, elapsed / 380.0), inverse = 1.0 - t;
            double breath = 0.92 + 0.08 * Math.Sin(elapsed / 1000.0 * Math.PI * 1.8);
            return (1.0 - inverse * inverse * inverse) * breath;
        }

        private unsafe void BlendTextEffect()
        {
            if (frame == null || frameArea.IsEmpty) return;
            Rectangle content = ContentRect();
            if (textEffectBase == null || textEffectVersion != composedFrames)
            {
                textEffectBase = textEffectBlur = null;
                using (Graphics g = Graphics.FromHdc(frame.Dc))
                using (Region text = TextRegion(content, frameArea))
                {
                    textEffectArea = Rectangle.Intersect(Rectangle.Ceiling(text.GetBounds(g)), frameArea);
                    textEffectArea.Intersect(Rectangle.Inflate(content, -1, -1));
                    if (textEffectArea.Width <= 0 || textEffectArea.Height <= 0) return;
                    using (var matrix = new System.Drawing.Drawing2D.Matrix())
                        textEffectBands = text.GetRegionScans(matrix).Select(bounds => Rectangle.Intersect(Rectangle.Ceiling(bounds), textEffectArea))
                            .Where(bounds => bounds.Width > 0 && bounds.Height > 0).ToArray();
                }
                int stride = textEffectArea.Width * 4;
                textEffectBase = new byte[stride * textEffectArea.Height];
                textEffectBlur = new byte[textEffectBase.Length];
                // Compose the unblurred patch once at the current zoom and clipping.
                using (var original = new FrameBuffer(textEffectArea.Width, textEffectArea.Height))
                {
                    Rectangle scaled = content; scaled.Offset(-textEffectArea.X, -textEffectArea.Y);
                    var source = new Rectangle(Point.Empty, capture.Size);
                    var target = new Rectangle(0, 0, original.Width, original.Height);
                    if (content.Width < capture.Size.Width || content.Height < capture.Size.Height)
                        Scaler.ComposeArea(capture.Bits, capture.Stride, source, original.Bits, original.Stride, target, scaled);
                    else Scaler.Compose(capture.Bits, capture.Stride, source, original.Bits, original.Stride, target, scaled, true);
                    Marshal.Copy(original.Bits, textEffectBase, 0, textEffectBase.Length);
                }
                for (int row = 0; row < textEffectArea.Height; row++)
                    Marshal.Copy(IntPtr.Add(frame.Bits, (textEffectArea.Top - frameArea.Top + row) * frame.Stride + (textEffectArea.Left - frameArea.Left) * 4),
                        textEffectBlur, row * stride, stride);
                textEffectVersion = composedFrames;
                textEffectAlpha = -1;
            }
            int alpha = (int)Math.Round(TextEffectOpacity(unchecked((uint)(Environment.TickCount - textEffectStartedAt))) * 256);
            if (alpha == textEffectAlpha) return;
            uint blurredWeight = (uint)alpha, originalWeight = 256 - blurredWeight;
            fixed (byte* originalBytes = textEffectBase, blurredBytes = textEffectBlur)
            {
                foreach (Rectangle band in textEffectBands)
                {
                    for (int y = band.Top; y < band.Bottom; y++)
                    {
                        int offset = ((y - textEffectArea.Top) * textEffectArea.Width + band.Left - textEffectArea.Left) * 4;
                        uint* original = (uint*)(originalBytes + offset), blurred = (uint*)(blurredBytes + offset);
                        uint* target = (uint*)((byte*)frame.Bits + (y - frameArea.Top) * frame.Stride + (band.Left - frameArea.Left) * 4);
                        for (int x = 0; x < band.Width; x++)
                        {
                            uint a = original[x], b = blurred[x];
                            uint rb = (((a & 0x00ff00ff) * originalWeight + (b & 0x00ff00ff) * blurredWeight) >> 8) & 0x00ff00ff;
                            uint green = (((a & 0x0000ff00) * originalWeight + (b & 0x0000ff00) * blurredWeight) >> 8) & 0x0000ff00;
                            target[x] = 0xff000000 | rb | green;
                        }
                    }
                }
            }
            textEffectAlpha = alpha;
            animatedTextFrames++;
            presentedVersion = -1;
        }

        private void EnsureFrame(Size size)
        {
            if (frame != null && frame.Width == size.Width && frame.Height == size.Height) return;
            var next = new FrameBuffer(size.Width, size.Height);
            FrameBuffer old = frame;
            frame = next;
            if (old != null) old.Dispose();
        }
        private Size DisplayImageSize
        {
            get { return showingTranslatedImage && translatedImage != null ? translatedImage.Size : image.Size; }
        }

        private Size ContentSize()
        {
            Size source = DisplayImageSize;
            return new Size(Math.Max(1, (int)Math.Round(source.Width * zoom)),
                Math.Max(1, (int)Math.Round(source.Height * zoom)));
        }

        // Full image coordinates; only the presentation tile is clipped by the desktop.
        private Rectangle ContentRect()
        {
            return new Rectangle(Point.Empty, ContentSize());
        }

        private static int Clamp(int value, int min, int max)
        {
            if (max < min) return min;
            return value < min ? min : (value > max ? max : value);
        }

        protected override void OnMove(EventArgs e)
        {
            base.OnMove(e);
            if (presentingLayer || renderingFrame || capture == null || !Visible) return;
            // Accommodate external position changes as well as the image drag path.
            Point origin = new Point(Left - frameArea.X, Top - frameArea.Y);
            ApplyZoomViewport(new Rectangle(origin, imageBounds.Size));
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (presentingLayer || renderingFrame || capture == null || !Visible) return;
            // Growing the window only invalidates the newly exposed strip. Without a full
            // repaint the middle keeps the previous zoom's pixels, which reads as the old
            // size nested inside the new frame.
            Invalidate();
            RepositionPanels();
        }

        private void RepositionPanels()
        {
            if (toolbar == null || toolbar.IsDisposed) return;
            toolbar.PositionNear(Bounds);
            LayoutPanels();
        }

        private static bool Alive(Form form)
        {
            return form != null && !form.IsDisposed;
        }

        // The bar opens right under the toolbar where the user clicked the entry button;
        // the attached card hangs directly below the bar (or under the toolbar for OCR).
        // Both use a consistent anchor so opening/closing the bar or card never jumps the X/Y.
        private void LayoutPanels()
        {
            if (Alive(questionBar))
                questionBar.Location = PlaceNearEntry(questionBar.Width, questionBar.Height, PanelGap + CardReserve);
            PlaceAttachedCard();
        }

        private void PlaceAttachedCard()
        {
            if (!Alive(attachedCard)) return;
            bool barVisible = Alive(questionBar) && questionBar.Visible;
            Point location = barVisible
                ? new Point(questionBar.Left, questionBar.Bottom + PanelGap)
                : PlaceNearEntry(attachedCard.Width, Math.Min(attachedCard.Height, 180), PanelGap + CardReserve);
            Rectangle work = Screen.FromRectangle(barVisible ? questionBar.Bounds : Bounds).WorkingArea;
            if (!movingPreview)
                attachedCard.MaxHeight = work.Bottom - location.Y - PanelGap;
            location.X = Clamp(location.X, work.Left, Math.Max(work.Left, work.Right - attachedCard.Width));
            location.Y = Clamp(location.Y, work.Top, Math.Max(work.Top, work.Bottom - attachedCard.Height));
            attachedCard.Location = location;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            ShowToolbar();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            QueueToolbarHide(240);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            ShowToolbar();
            if (e.Button != MouseButtons.Left) return;
            movingPreview = true;
            dragPointer = PointToScreen(e.Location);
            dragOrigin = imageBounds.Location;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!movingPreview) return;
            Point move = PointToScreen(e.Location);
            ApplyZoomViewport(new Rectangle(new Point(dragOrigin.X + move.X - dragPointer.X,
                dragOrigin.Y + move.Y - dragPointer.Y), imageBounds.Size));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (!movingPreview) return;
            movingPreview = false;
            Capture = false;
            PlaceAttachedCard();
            RefreshGlass();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (Capture) return;

            if (movingPreview) { movingPreview = false; PlaceAttachedCard(); RefreshGlass(); }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (e.Delta == 0) return;
            ShowToolbar();
            RequestZoom(Math.Pow(1.16, e.Delta / 120.0), PointToScreen(e.Location));
            QueueToolbarHide(600);
        }

        // Leading edge: the first notch of a gesture is applied straight away, so the
        // zoom feels attached to the wheel; the rest are coalesced to one per interval.
        private void RequestZoom(double factor, Point anchor)
        {
            bool leading = lastWheelAt == 0 || unchecked((uint)(Environment.TickCount - lastWheelAt)) > 120;
            if (!zoomPending) zoomTarget = zoom;
            zoomTarget = SnapZoom(zoomTarget, Math.Max(MinZoom, Math.Min(MaxZoom, zoomTarget * factor)));
            zoomAnchor = anchor;
            zoomPending = true;
            if (leading && !renderingFrame && !updatingPresentation) ApplyPending();
            else if (!zoomTimer.Enabled) zoomTimer.Start();
            lastWheelAt = Environment.TickCount;
        }

        private static double SnapZoom(double previous, double requested)
        {
            if (requested > previous)
            {
                foreach (double stop in ZoomStops) if (stop > previous + .0001 && stop <= requested) return stop;
            }
            else
                for (int i = ZoomStops.Length - 1; i >= 0; i--)
                    if (ZoomStops[i] < previous - .0001 && ZoomStops[i] >= requested) return ZoomStops[i];
            return requested;
        }

        private void ApplyPending()
        {
            zoomTimer.Stop();
            if (!zoomPending || IsDisposed) return;
            if (renderingFrame || updatingPresentation) { zoomTimer.Start(); return; }
            zoomPending = false;
            SetZoom(zoomTarget, zoomAnchor);
        }

        private void SetZoom(double requested, Point anchor)
        {
            if (double.IsNaN(requested)) return;
            double next = Math.Max(MinZoom, Math.Min(MaxZoom, requested));
            Size source = DisplayImageSize;
            Size scaled = new Size(Math.Max(1, (int)Math.Round(source.Width * next)),
                Math.Max(1, (int)Math.Round(source.Height * next)));
            if (Math.Abs(next - zoom) < 0.0005 && imageBounds.Size == scaled) return;
            Rectangle current = ContentRect();
            double fx = current.Width <= 0 ? 0.5 : (anchor.X - (imageBounds.Left + current.X)) / (double)current.Width;
            double fy = current.Height <= 0 ? 0.5 : (anchor.Y - (imageBounds.Top + current.Y)) / (double)current.Height;
            Rectangle work = Screen.FromPoint(anchor).WorkingArea;
            int left = (int)Math.Round(anchor.X - fx * scaled.Width);
            int top = (int)Math.Round(anchor.Y - fy * scaled.Height);
            int reachableX = Math.Min(96, scaled.Width), reachableY = Math.Min(96, scaled.Height);
            left = Clamp(left, work.Left - scaled.Width + reachableX, work.Right - reachableX);
            top = Clamp(top, work.Top - scaled.Height + reachableY, work.Bottom - reachableY);
            zoom = next;
            if (toolbar != null && !toolbar.IsDisposed) toolbar.SetZoom(zoom);
            ApplyZoomViewport(new Rectangle(new Point(left, top), scaled));
        }

        private void ApplyZoomViewport(Rectangle bounds)
        {
            updatingPresentation = true;
            try
            {

                imageBounds = bounds;
                if (!IsHandleCreated) return;
                // Every size uses one compositor transaction. The HWND holds only the
                // visible tile; the full image and its drag/zoom origin stay intact.
                RenderFrame(bounds.Size, bounds.Location);
                TryPresentLayer(bounds.Location);
                RepositionPanels();
                QueueGlassRefresh();
            }
            finally { updatingPresentation = false; }
        }
        private void QueueGlassRefresh()
        {
            blurTimer.Stop();
            blurTimer.Start();
        }

        private void RefreshGlass()
        {
            blurTimer.Stop();
            if (Alive(questionBar) && questionBar.Visible) questionBar.PrepareBackdrop();
            if (Alive(attachedCard) && attachedCard.Visible) attachedCard.PrepareBackdrop();
        }

        public async void PerformAction(CaptureAction action)
        {
            switch (action)
            {
                case CaptureAction.Copy: CopyPreview(); break;
                case CaptureAction.Save: SaveImage(); break;
                case CaptureAction.Extract: await ExtractAsync(); break;
                case CaptureAction.Translate: await TranslateAsync(); break;
                case CaptureAction.Ask: ToggleQuestion(); break;
                case CaptureAction.Preview: TogglePinned(); break;
                case CaptureAction.Close: Close(); break;
                case CaptureAction.ResetZoom: ResetZoom(); break;
            }
        }

        public void TogglePinned()
        {
            FloatingPanel.SetTopMost(this, !TopMost);
            frameDirty = true;
            Invalidate();
            if (toolbar != null && !toolbar.IsDisposed)
            {
                FloatingPanel.SetTopMost(toolbar, TopMost);
                toolbar.PinActive = TopMost;
            }
            if (Alive(questionBar)) FloatingPanel.SetTopMost(questionBar, TopMost);
        }

        private ContextMenuStrip CreateMenu()
        {
            var menu = VisualTheme.CreateMenu();
            ToolStripItem copyTextItem = isTextPaste ? menu.Items.Add("", null, (s, e) => CopySourceText()) : null;
            ToolStripItem copyImageItem = menu.Items.Add("", null, (s, e) => CopyImage());
            ToolStripItem saveItem = menu.Items.Add("", null, (s, e) => SaveImage());
            ToolStripItem resetItem = menu.Items.Add("", null, (s, e) => ResetZoom());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(isTextPaste ? "查看原始文字" : "提取文字", null, async (s, e) => await ExtractAsync());
            ToolStripItem translateItem = menu.Items.Add("", null, async (s, e) => await TranslateAsync());
            ToolStripItem askItem = menu.Items.Add("", null, (s, e) => OpenQuestion());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("设置…", null, (s, e) => openSettings());
            menu.Items.Add("关闭预览  Esc", null, (s, e) => Close());
            Action refreshMenuLabels = () => {
                string copy = AppPreferences.FormatCompact(ShortcutAction.Copy);
                if (copyTextItem != null) copyTextItem.Text = "复制原始文本  " + copy;
                copyImageItem.Text = isTextPaste ? "复制图片" : ("复制图片  " + copy);
                saveItem.Text = "保存图片  " + AppPreferences.FormatCompact(ShortcutAction.Save);
                resetItem.Text = "还原预览大小  " + AppPreferences.FormatCompact(ShortcutAction.ResetZoom);
                translateItem.Text = "翻译  " + AppPreferences.FormatCompact(ShortcutAction.Translate);
                askItem.Text = (isTextPaste ? "针对文本提问  " : "回答图中问题  ") + AppPreferences.FormatCompact(ShortcutAction.Ask);
            };
            refreshMenuLabels();
            menu.Opening += (s, e) => refreshMenuLabels();
            menu.Closed += (s, e) => QueueToolbarHide();
            return menu;
        }

        public async void OnShortcut(object sender, KeyEventArgs e)
        {
            if (AppPreferences.Matches(ShortcutAction.ResetZoom, e))
            {
                e.SuppressKeyPress = true;
                ResetZoom();
            }
            else if (AppPreferences.Matches(ShortcutAction.Copy, e))
            {
                if (Alive(questionBar) && questionBar.HasSelectedText) return;
                e.SuppressKeyPress = true;
                CopyPreview();
            }
            else if (e.Control && e.Shift && !e.Alt && e.KeyCode == Keys.C)
            {
                e.SuppressKeyPress = true;
                CopyResult();
            }
            else if (AppPreferences.Matches(ShortcutAction.Save, e))
            {
                e.SuppressKeyPress = true;
                SaveImage();
            }
            else if (AppPreferences.Matches(ShortcutAction.Translate, e))
            {
                e.SuppressKeyPress = true;
                await TranslateAsync();
            }
            else if (AppPreferences.Matches(ShortcutAction.Ask, e))
            {
                e.SuppressKeyPress = true;
                var cardSender = sender as ResultCard;
                if (cardSender != null && cardSender.Kind == ResultKind.Extraction)
                {
                    if (!Alive(questionBar) || !questionBar.Visible || !textMode || !MatchesTextQuestion(cardSender))
                    {
                        OpenTextQuestion(cardSender);
                        return;
                    }
                }
                await AskAsync();
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                Close();
            }
        }

        public void ResetZoom()
        {
            // A queued zoom must not land on top of the reset.
            zoomTimer.Stop();
            zoomPending = false;
            Size content = DisplayImageSize;
            Rectangle work = Screen.FromRectangle(Bounds).WorkingArea;
            zoom = 1.0;
            if (toolbar != null && !toolbar.IsDisposed) toolbar.SetZoom(zoom);
            int minLeft = content.Width <= work.Width ? work.Left : work.Left - content.Width + 96;
            int maxLeft = content.Width <= work.Width ? work.Right - content.Width : work.Right - 96;
            int minTop = content.Height <= work.Height ? work.Top : work.Top - content.Height + 96;
            int maxTop = content.Height <= work.Height ? work.Bottom - content.Height : work.Bottom - 96;
            Rectangle bounds = new Rectangle(Clamp(imageBounds.Left, minLeft, maxLeft), Clamp(imageBounds.Top, minTop, maxTop), content.Width, content.Height);
            ApplyZoomViewport(bounds);
        }

        public void CopyImage()
        {
            Bitmap active = showingTranslatedImage && translatedImage != null ? translatedImage : image;
            CaptureExport.Copy(active, this, toolbar);
        }

        public void SaveImage()
        {
            Bitmap active = showingTranslatedImage && translatedImage != null ? translatedImage : image;
            CaptureExport.Save(active, this, toolbar);
        }

        private QuestionBar EnsureQuestionBar()
        {
            if (!Alive(questionBar))
            {
                questionBar = new QuestionBar(this);
                questionBar.SetTextScope(textQuestionSelection.Length > 0);
                // The attached card hangs under the bar, also when the bar grows or is dragged.
                questionBar.Move += (s, e) => PlaceAttachedCard();
                questionBar.SizeChanged += (s, e) => PlaceAttachedCard();
                questionBar.Activated += (s, e) => RefreshTextQuestionSelection();
                questionBar.FormClosed += (s, e) => SyncAskState(false);
                LayoutPanels();
                questionBar.ShowSmooth(this);
                SyncAskState(true);
                QueueGlassRefresh();
            }
            else if (!questionBar.Visible)
            {
                LayoutPanels();
                questionBar.ShowSmooth(this);
                SyncAskState(true);
                QueueGlassRefresh();
            }
            return questionBar;
        }

        private void SyncAskState(bool active)
        {
            if (Alive(questionBar))
                questionBar.Cue = textMode && textQuestionSelection.Length > 0 ? SelectedTextQuestionCue :
                    (isTextPaste ? PastedTextQuestionCue : (textMode ? TextQuestionCue : ImageQuestionCue));
            if (toolbar != null && !toolbar.IsDisposed)
                toolbar.AskActive = active && (!textMode || (isTextPaste && textQuestionContext == null));
            if (Alive(textTargetCard)) textTargetCard.SetAskActive(active && textMode);
        }

        // Each answer or recognition gets a new card. The previous attached card makes
        // room for it; a card the user wants to keep is detached first.
        private ResultCard CreateCard(ResultKind kind, string heading)
        {
            if (Alive(attachedCard)) attachedCard.Close();
            ResultCard card = null;
            Action askHandler = delegate
            {
                if (card == null || card.IsDisposed) return;
                if (!IsDisposed && !Disposing)
                {
                    ToggleTextQuestion(card);
                    return;
                }
                DetachedQuestionHost.ToggleFor(card, openSettings);
            };
            card = new ResultCard(kind, heading, OnShortcut, askHandler);
            card.ConfigureCloud = () => SettingsForm.OpenCloudSettings(openSettings);
            if (toolbar != null && !toolbar.IsDisposed) card.CloudTranslation = toolbar.CloudTranslation;
            card.Detached += (s, e) => { if (attachedCard == card) { attachedCard = null; QueueToolbarHide(260); } };
            card.FormClosed += (s, e) =>
            {
                if (attachedCard == card) attachedCard = null;
                if (lastCard == card) lastCard = null;
                if (textTargetCard == card) textTargetCard = null;
                QueueToolbarHide(260);
            };
            card.Activated += (s, e) => lastCard = card;
            attachedCard = card;
            lastCard = card;
            ShowToolbar();
            LayoutPanels();
            // Logical attachment controls layout/lifetime, while independent HWNDs
            // prevent pinning one preview from changing other cards' z-order bands.
            card.ShowSmooth(null);
            QueueGlassRefresh();
            return card;
        }

        // Places the question bar or extraction card right next to the toolbar entry
        // (or next to a detached extraction card when asking from it) with a stable anchor.
        private Point PlaceNearEntry(int width, int panelHeight, int reserveHeight)
        {
            if (textMode && Alive(textTargetCard) && textTargetCard.IsDetached)
            {
                Rectangle cardRect = textTargetCard.Bounds;
                Rectangle cardWork = Screen.FromRectangle(cardRect).WorkingArea;
                int cx = Clamp(cardRect.Left, cardWork.Left + 8, cardWork.Right - width - 8);
                int cy = cardRect.Bottom + 6;
                if (cy + reserveHeight > cardWork.Bottom)
                {
                    int aboveCard = cardRect.Top - 52 - PanelGap;
                    if (aboveCard >= cardWork.Top + 8) cy = aboveCard;
                    else cy = Clamp(cardRect.Bottom + 6, cardWork.Top + 8, cardWork.Bottom - 64);
                }
                return new Point(cx, cy);
            }
            Rectangle selected = Bounds;
            Rectangle work = Screen.FromRectangle(selected).WorkingArea;
            // Ensure toolbar coordinates are current even before OnShown completes.
            if (toolbar != null && !toolbar.Visible) toolbar.PositionNear(selected);
            Rectangle entry = toolbar != null ? toolbar.ScreenBounds : selected;
            // Right aligned with the strip when the capture is wide, centred on it when not.
            int preferredX = selected.Width >= width ? entry.Right - width : entry.Left + (entry.Width - width) / 2;
            return FloatingPanel.UnderOrAbove(entry, width, panelHeight, reserveHeight, work, 6, preferredX);
        }

        public void OpenQuestion()
        {
            textMode = isTextPaste;
            SetTextQuestionSource(null);
            ShowToolbar();
            QuestionBar bar = EnsureQuestionBar();
            SyncAskState(true);
            LayoutPanels();
            bar.FocusInput();
        }

        public void OpenTextQuestion(ResultCard sourceCard)
        {
            textMode = true;
            SetTextQuestionSource(sourceCard);
            if (!Alive(sourceCard) || !sourceCard.IsDetached) ShowToolbar();
            QuestionBar bar = EnsureQuestionBar();
            SyncAskState(true);
            LayoutPanels();
            bar.FocusInput();
        }

        private static string PartialSelection(ResultCard card)
        {
            string selection = card.SelectedText;
            string normalized = selection.Trim().Replace("\r\n", "\n");
            return normalized == card.ResultText.Trim().Replace("\r\n", "\n") ? "" : selection;
        }

        private void SetTextQuestionSource(ResultCard sourceCard)
        {
            if (Alive(textTargetCard)) textTargetCard.SetAskActive(false);
            textTargetCard = Alive(sourceCard) ? sourceCard : null;
            textQuestionContext = textTargetCard == null ? null : textTargetCard.ResultText;
            textQuestionSelection = textTargetCard == null ? "" : PartialSelection(textTargetCard);
            if (Alive(questionBar)) questionBar.SetTextScope(textQuestionSelection.Length > 0);
        }

        private bool MatchesTextQuestion(ResultCard sourceCard)
        {
            return textTargetCard == sourceCard && (!Alive(sourceCard) ||
                (textQuestionContext == sourceCard.ResultText && textQuestionSelection == PartialSelection(sourceCard)));
        }

        private void RefreshTextQuestionSelection()
        {
            if (!textMode || !Alive(textTargetCard)) return;
            string selection = PartialSelection(textTargetCard);
            string displayed = textTargetCard.ResultText;
            if (selection == textQuestionSelection && displayed == textQuestionContext) return;
            // The live card can finish OCR or switch to a translation while the
            // question is open. A changed body or selection updates the draft scope.
            textQuestionContext = displayed;
            textQuestionSelection = selection;
            if (Alive(questionBar)) questionBar.SetTextScope(selection.Length > 0);
            SyncAskState(true);
        }

        // The two question buttons (toolbar for image Q&A, extraction card for text Q&A)
        // switch modes if the bar is open in the other mode, or toggle the bar off when
        // clicked again in the same mode, without closing any answer or extraction card.
        public void ToggleQuestion()
        {
            if (Alive(questionBar) && questionBar.Visible)
            {
                if (textMode && (!isTextPaste || textQuestionContext != null))
                {
                    OpenQuestion();
                    return;
                }
                questionBar.Hide();
                SyncAskState(false);
                LayoutPanels();
                QueueToolbarHide(260);
                QueueGlassRefresh();
                return;
            }
            OpenQuestion();
        }

        public void ToggleTextQuestion(ResultCard sourceCard)
        {
            if (Alive(questionBar) && questionBar.Visible)
            {
                if (!textMode || !MatchesTextQuestion(sourceCard))
                {
                    OpenTextQuestion(sourceCard);
                    return;
                }
                questionBar.Hide();
                SyncAskState(false);
                LayoutPanels();
                QueueToolbarHide(260);
                QueueGlassRefresh();
                return;
            }
            OpenTextQuestion(sourceCard);
        }

        public async Task ExtractAsync()
        {
            ResultCard card = CreateCard(ResultKind.Extraction, "识别文字");
            if (!string.IsNullOrWhiteSpace(extractedContext))
            {
                card.SetStatus("");
                card.SetExtractedText(extractedContext);
                return;
            }
            card.SetStatus("正在识别…");
            try
            {
                OcrRead read = await ReadOcrAsync();
                if (!card.IsDisposed)
                {
                    bool empty = string.IsNullOrWhiteSpace(read.Text);
                    card.SetStatus(empty ? "未识别出文字" : "");
                    if (!empty) card.SetExtractedText(read.Text);
                }
            }
            catch (Exception ex) { if (!card.IsDisposed) card.SetStatus("识别失败：" + ex.Message); }
        }

        private async Task<OcrRead> ReadOcrAsync()
        {
            if (cachedOcrRead != null)
            {
                Trace.WriteLine("OCR cache_hit=true elapsed_ms=0");
                return cachedOcrRead;
            }
            var clock = Stopwatch.StartNew();
            bool shared = pendingOcr != null;
            Task<OcrRead> pending = pendingOcr ?? (pendingOcr = LocalOcr.ReadAsync(image));
            try
            {
                cachedOcrRead = await pending;
                if (!string.IsNullOrWhiteSpace(cachedOcrRead.Text)) extractedContext = cachedOcrRead.Text;
                return cachedOcrRead;
            }
            finally
            {
                Trace.WriteLine("OCR cache_hit=false shared_pending=" + shared + " elapsed_ms=" + clock.ElapsedMilliseconds);
                if (pendingOcr == pending) pendingOcr = null;
            }
        }

        // Translates text directly onto the preview image (in-place visual translation),
        // or toggles between the original image and the translated image once generated.
        public async Task TranslateAsync()
        {
            if (translatingImage || IsDisposed || toolbar == null || toolbar.IsDisposed) return;

            if (translatedCapture != null)
            {
                if (showingTranslatedImage || translatedCloudMode == toolbar.CloudTranslation)
                {
                    showingTranslatedImage = !showingTranslatedImage;
                    toolbar.TranslateActive = showingTranslatedImage;
                    if (!showingTranslatedImage && (translatedFallback || translatedCloudMode != toolbar.CloudTranslation)) ClearTranslationCache();
                    RefreshImageGeometry();
                    return;
                }
                ClearTranslationCache();
            }

            if (toolbar.CloudTranslation && !AliyunTranslationClient.IsConfigured)
            {
                toolbar.SetStatus("先配置云翻译"); SettingsForm.OpenCloudSettings(openSettings); return;
            }

            bool requestedCloud = toolbar.CloudTranslation;
            translatingImage = true;
            toolbar.CloudToggleEnabled = false;
            frameDirty = true;
            var request = new CancellationTokenSource();
            translationRequest = request;
            var run = new TranslationRun(requestedCloud);
            var translationClock = Stopwatch.StartNew();
            run.Progress = new Progress<string>(message => {
                if (!IsDisposed && translationRequest == request && toolbar != null && !toolbar.IsDisposed) toolbar.SetStatus(message);
            });
            try
            {
                ShowToolbar();
                toolbar.SetStatus(isTextPaste ? (requestedCloud ? "云端翻译中…" : "本地翻译中…") : "正在识别…");
                if (isTextPaste && !string.IsNullOrWhiteSpace(extractedContext))
                {
                    TranslationResult textRes = await run.TranslateAsync(extractedContext, request.Token);
                    if (IsDisposed) return;
                    if (!textRes.HasEnglish)
                    {
                        if (toolbar != null && !toolbar.IsDisposed) toolbar.SetStatus(LocalTranslator.NoEnglishMessage);
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(textRes.Text))
                    {
                        if (toolbar != null && !toolbar.IsDisposed) toolbar.SetStatus("未能生成译文");
                        return;
                    }
                    // Preserve all translated lines rather than fitting/cropping them
                    // back into the original text bitmap.
                    ApplyTranslatedBitmap(MarkdownView.RenderToBitmap(textRes.Text));
                    translatedFallback = run.FellBack;
                    if (run.FellBack && toolbar != null && !toolbar.IsDisposed) toolbar.SetStatus(run.Notice);
                    return;
                }

                OcrRead read = await ReadOcrAsync();
                if (IsDisposed) return;
                translationBlocks = read.Blocks == null ? null : read.Blocks.Where(LocalTranslator.IsEnglishBlock).ToList();
                if (translationBlocks == null || translationBlocks.Count == 0)
                {
                    if (toolbar != null && !toolbar.IsDisposed)
                        toolbar.SetStatus(string.IsNullOrWhiteSpace(read.Text) ? "未识别出文字" : LocalTranslator.NoEnglishMessage);
                    return;
                }

                StartTextEffect(request);
                if (toolbar != null && !toolbar.IsDisposed)
                    toolbar.SetStatus(requestedCloud ? "云端翻译中…" : "本地翻译中…");
                Bitmap translated = await run.TranslateImageAsync(image, read, request.Token);
                if (IsDisposed)
                {
                    if (translated != null) translated.Dispose();
                    return;
                }
                if (translated == null)
                {
                    if (toolbar != null && !toolbar.IsDisposed) toolbar.SetStatus("未能生成图上译文");
                    return;
                }
                ApplyTranslatedBitmap(translated);
                translatedFallback = run.FellBack;
                if (run.FellBack && toolbar != null && !toolbar.IsDisposed) toolbar.SetStatus(run.Notice);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!IsDisposed && toolbar != null && !toolbar.IsDisposed)
                    toolbar.SetStatus("翻译失败：" + ex.Message);
            }
            finally
            {
                Trace.WriteLine("Translation requested_provider=" + (requestedCloud ? "cloud" : "local") + " fallback=" + run.FellBack + " total_ms=" + translationClock.ElapsedMilliseconds);
                translationRequest = null;
                request.Dispose();
                translatingImage = false;
                DisposeTextEffect();
                if (!IsDisposed && toolbar != null && !toolbar.IsDisposed)
                {
                    toolbar.CloudToggleEnabled = true;
                    if (frameDirty) Invalidate();
                    QueueToolbarHide();
                }
                else if (!IsDisposed && frameDirty)
                {
                    Invalidate();
                }
            }
        }

        private void DisposeTextEffect()
        {
            textEffectTimer.Stop();
            textEffectBase = textEffectBlur = null; textEffectBands = null;
            textEffectVersion = -1;
            if (blurOriginal == null) return;
            blurOriginal.Dispose();
            blurOriginal = null;
            frameDirty = true;
        }

        private void OnCloudTranslationChanged(object sender, EventArgs e)
        {
            if (toolbar == null || toolbar.IsDisposed) return;
            if (translatingImage) { if (translationRequest != null) translationRequest.Cancel(); return; }
            if (Visible && toolbar.CloudTranslation && !AliyunTranslationClient.IsConfigured)
                SettingsForm.OpenCloudSettings(openSettings);
        }

        private void ClearTranslationCache()
        {
            bool changedImage = showingTranslatedImage;
            showingTranslatedImage = false; translatedFallback = false;
            if (translatedCapture != null) { translatedCapture.Dispose(); translatedCapture = null; }
            if (translatedImage != null) { translatedImage.Dispose(); translatedImage = null; }
            if (changedImage) frameDirty = true;
        }

        private void ApplyTranslatedBitmap(Bitmap rendered)
        {
            if (rendered == null) throw new InvalidOperationException("未能生成译文图像。");
            try { translatedCapture = new CaptureImage(rendered); }
            catch { rendered.Dispose(); throw; }
            translatedImage = rendered;
            translatedCloudMode = toolbar != null && !toolbar.IsDisposed && toolbar.CloudTranslation;
            showingTranslatedImage = true;
            DisposeTextEffect();
            RefreshImageGeometry();
            if (toolbar != null && !toolbar.IsDisposed)
                toolbar.TranslateActive = true;
        }

        private void RefreshImageGeometry()
        {
            ApplyZoomViewport(new Rectangle(imageBounds.Location, ContentSize()));
        }

        public async Task AskAsync()
        {
            QuestionBar bar = EnsureQuestionBar();
            string key = AppPreferences.ApiKey.Trim();
            if (key.Length == 0)
            {
                if (toolbar != null && !toolbar.IsDisposed) toolbar.SetStatus("请先填写 DeepSeek API 密钥");
                if (openSettings != null) openSettings();
                return;
            }
            if (bar.Busy) return;
            RefreshTextQuestionSelection();
            string question = bar.Question.Trim();

            string contextText = "";
            string selectedText = "";
            bool askOnText = textMode || isTextPaste;
            if (askOnText)
            {
                selectedText = textQuestionSelection;
                if (selectedText.Length == 0 || bar.IncludeFullText)
                    contextText = textQuestionContext ?? extractedContext;
                if (string.IsNullOrWhiteSpace(contextText) && string.IsNullOrWhiteSpace(selectedText))
                {
                    if (toolbar != null && !toolbar.IsDisposed)
                        toolbar.SetStatus(selectedText.Length > 0 ? "选中的片段没有可提问的文字" : "未识别出可提问的文字");
                    return;
                }
            }

            string defaultHeading = askOnText
                ? (selectedText.Length > 0 ? "解释选中文字" : (isTextPaste ? "解答贴出文本" : "解答识别文字"))
                : "回答图中问题";
            ResultCard card = CreateCard(ResultKind.Answer, question.Length == 0 ? defaultHeading : question);
            bar.ClearQuestion();
            bar.ResetFullText();
            bar.Busy = true;
            askingCard = card;
            // A streaming answer that is detached keeps going on its own; the bar is free
            // for the next question straight away.
            card.Detached += (s, e) => ReleaseBar(card);
            card.SetStatus("正在回答…");
            CancellationToken cancel = card.BeginRequest();
            bool receiving = true;
            try
            {
                // Progress<T> is created here, so each delta is delivered on the UI thread.
                var stream = new Progress<string>(delegate(string delta)
                {
                    if (!receiving || card.IsDisposed) return;
                    card.AppendResult(delta);
                });
                Answer answer = askOnText
                    ? await DeepSeekClient.AskTextStreamAsync(contextText, selectedText, question, key, stream, cancel)
                    : await DeepSeekClient.AskStreamAsync(image, question, key, stream, cancel);
                if (!card.IsDisposed)
                {
                    card.FinishResult(answer.Text);
                    card.SetStatus(answer.Text.Length == 0 ? "没有返回内容" : "");
                }
            }
            catch (OperationCanceledException) { if (!card.IsDisposed) card.SetStatus("已取消"); }
            catch (IncompleteAnswerException ex)
            {
                if (!card.IsDisposed)
                {
                    card.FinishResult(ex.PartialText);
                    card.SetStatus(ex.Message);
                }
            }
            catch (TimeoutException ex)
            {
                if (!card.IsDisposed)
                {
                    card.FinishResult(card.ResultText);
                    card.SetStatus(ex.Message);
                }
            }
            catch (Exception ex) { if (!card.IsDisposed) card.SetStatus("请求失败：" + ex.Message); }
            finally
            {
                receiving = false;
                card.EndRequest();
                ReleaseBar(card);
            }
        }

        private void ReleaseBar(ResultCard card)
        {
            if (askingCard != card) return;
            askingCard = null;
            if (Alive(questionBar)) questionBar.Busy = false;
        }

        public string SourceText { get { return extractedContext; } }

        private void CopyPreview()
        {
            if (isTextPaste) CopySourceText();
            else CopyImage();
        }

        public void CopyResult()
        {
            ResultCard card = Alive(attachedCard) ? attachedCard : (Alive(lastCard) ? lastCard : null);
            if (card != null && card.ResultText.Length > 0)
            {
                card.CopyResult();
                return;
            }
            CopySourceText();
        }

        private void CopySourceText()
        {
            if (!string.IsNullOrEmpty(extractedContext))
            {
                try
                {
                    Clipboard.SetDataObject(extractedContext, true, 3, 50);
                    if (toolbar != null && !toolbar.IsDisposed) toolbar.SetStatus("已复制");
                }
                catch (Exception ex) { if (toolbar != null && !toolbar.IsDisposed) toolbar.SetStatus("复制失败：" + ex.Message); }
                return;
            }
            if (toolbar != null && !toolbar.IsDisposed) toolbar.SetStatus("没有可复制的结果");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (translationRequest != null) { try { translationRequest.Cancel(); } catch (ObjectDisposedException) { } }
                // Detached cards are no longer owned and stay open with their answers.
                if (attachedCard != null && !attachedCard.IsDetached) attachedCard.Dispose();
                if (questionBar != null) questionBar.Dispose();
                ContextMenuStrip menu = ContextMenuStrip;
                if (menu != null)
                {
                    ContextMenuStrip = null;
                    if (toolbar != null && !toolbar.IsDisposed) toolbar.ContextMenuStrip = null;
                    menu.Dispose();
                }
                if (toolbar != null && !toolbar.IsDisposed) toolbar.Dispose();
                blurTimer.Dispose();
                toolbarHideTimer.Dispose();
                zoomTimer.Dispose();

                DisposeTextEffect();
                textEffectTimer.Dispose();
                if (translatedCapture != null) translatedCapture.Dispose();
                if (translatedImage != null) translatedImage.Dispose();
                capture.Dispose();
                if (frame != null) frame.Dispose();
                image.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // Standalone question + answer controller for a detached Extraction card whose source
    // CapturePreviewForm has already closed. Runs purely on card text without requiring preview.
    internal sealed class DetachedQuestionHost
    {
        private static readonly Dictionary<ResultCard, DetachedQuestionHost> hosts = new Dictionary<ResultCard, DetachedQuestionHost>();
        private readonly ResultCard sourceCard;
        private readonly Action openSettings;
        private QuestionBar questionBar;
        private ResultCard attachedCard;
        private ResultCard askingCard;
        private string textContext = "";
        private string textSelection = "";
        private bool disposed;

        private DetachedQuestionHost(ResultCard sourceCard, Action openSettings)
        {
            this.sourceCard = sourceCard;
            this.openSettings = openSettings;
            sourceCard.FormClosed += (s, e) => Dispose();
        }

        public static void ToggleFor(ResultCard card, Action openSettings)
        {
            if (card == null || card.IsDisposed) return;
            DetachedQuestionHost host;
            if (!hosts.TryGetValue(card, out host))
            {
                host = new DetachedQuestionHost(card, openSettings);
                hosts[card] = host;
            }
            host.Toggle();
        }

        private void Toggle()
        {
            if (disposed || sourceCard.IsDisposed) return;
            if (questionBar != null && !questionBar.IsDisposed && questionBar.Visible)
            {
                questionBar.Hide();
                sourceCard.SetAskActive(false);
                return;
            }
            Open();
        }

        private void Open()
        {
            textContext = sourceCard.ResultText;
            textSelection = PartialSelection(sourceCard);
            if (questionBar == null || questionBar.IsDisposed)
            {
                questionBar = new QuestionBar(sourceCard.TopMost, () => AskAsync(), OnShortcut);
                questionBar.Move += (s, e) => PlaceAnswerCard();
                questionBar.SizeChanged += (s, e) => PlaceAnswerCard();
                questionBar.Activated += (s, e) => RefreshSelection();
                questionBar.FormClosed += (s, e) => { if (!sourceCard.IsDisposed) sourceCard.SetAskActive(false); };
            }
            questionBar.SetTextScope(textSelection.Length > 0);
            questionBar.Cue = textSelection.Length > 0 ? "针对选中的文字提问…" : "针对识别出的文字提问（翻译、总结、解答）…";
            LayoutPanels();
            if (!questionBar.Visible) questionBar.ShowSmooth(null);
            sourceCard.SetAskActive(true);
            questionBar.FocusInput();
        }

        private static string PartialSelection(ResultCard card)
        {
            string selection = card.SelectedText;
            string normalized = selection.Trim().Replace("\r\n", "\n");
            return normalized == card.ResultText.Trim().Replace("\r\n", "\n") ? "" : selection;
        }

        private void RefreshSelection()
        {
            if (disposed || sourceCard.IsDisposed || questionBar == null || questionBar.IsDisposed) return;
            string selection = PartialSelection(sourceCard);
            string displayed = sourceCard.ResultText;
            if (selection == textSelection && displayed == textContext) return;
            textContext = displayed;
            textSelection = selection;
            questionBar.SetTextScope(selection.Length > 0);
            questionBar.Cue = textSelection.Length > 0 ? "针对选中的文字提问…" : "针对识别出的文字提问（翻译、总结、解答）…";
        }

        private void LayoutPanels()
        {
            if (questionBar == null || questionBar.IsDisposed || sourceCard.IsDisposed) return;
            Rectangle cardRect = sourceCard.Bounds;
            Rectangle work = Screen.FromRectangle(cardRect).WorkingArea;
            int x = Math.Max(work.Left + 8, Math.Min(cardRect.Left, Math.Max(work.Left + 8, work.Right - questionBar.Width - 8)));
            int y = cardRect.Bottom + 6;
            if (y + 240 > work.Bottom)
            {
                int above = cardRect.Top - questionBar.Height - 8;
                y = above >= work.Top + 8 ? above : Math.Max(work.Top + 8, Math.Min(cardRect.Bottom + 6, work.Bottom - 64));
            }
            questionBar.Location = new Point(x, y);
            PlaceAnswerCard();
        }

        private void PlaceAnswerCard()
        {
            if (attachedCard == null || attachedCard.IsDisposed || questionBar == null || questionBar.IsDisposed) return;
            Rectangle work = Screen.FromRectangle(questionBar.Bounds).WorkingArea;
            int y = questionBar.Bottom + 8;
            attachedCard.MaxHeight = work.Bottom - y - 8;
            int x = Math.Max(work.Left, Math.Min(questionBar.Left, Math.Max(work.Left, work.Right - attachedCard.Width)));
            y = Math.Max(work.Top, Math.Min(y, Math.Max(work.Top, work.Bottom - attachedCard.Height)));
            attachedCard.Location = new Point(x, y);
        }

        private async void OnShortcut(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                if (questionBar != null && !questionBar.IsDisposed) questionBar.Hide();
                if (!sourceCard.IsDisposed) sourceCard.SetAskActive(false);
            }
            else if (AppPreferences.Matches(ShortcutAction.Ask, e))
            {
                e.SuppressKeyPress = true;
                await AskAsync();
            }
        }

        private async Task AskAsync()
        {
            if (disposed || sourceCard.IsDisposed || questionBar == null || questionBar.IsDisposed) return;
            string key = AppPreferences.ApiKey.Trim();
            if (key.Length == 0)
            {
                sourceCard.SetStatus("请先填写 DeepSeek API 密钥");
                if (openSettings != null) openSettings();
                return;
            }
            if (questionBar.Busy) return;
            RefreshSelection();
            string question = questionBar.Question.Trim();
            string selectedText = textSelection;
            string contextText = (selectedText.Length == 0 || questionBar.IncludeFullText) ? textContext : "";
            if (string.IsNullOrWhiteSpace(contextText) && string.IsNullOrWhiteSpace(selectedText))
            {
                sourceCard.SetStatus("未识别出可提问的文字");
                return;
            }

            if (attachedCard != null && !attachedCard.IsDisposed && !attachedCard.IsDetached) attachedCard.Close();
            ResultCard card = null;
            card = new ResultCard(ResultKind.Answer, question.Length == 0 ? (selectedText.Length > 0 ? "解释选中文字" : "解答识别文字") : question, OnShortcut);
            card.ConfigureCloud = () => SettingsForm.OpenCloudSettings(openSettings);
            card.CloudTranslation = sourceCard.CloudTranslation;
            card.Detached += (s, e) => { if (attachedCard == card) attachedCard = null; ReleaseBar(card); };
            card.FormClosed += (s, e) => { if (attachedCard == card) attachedCard = null; };
            attachedCard = card;
            PlaceAnswerCard();
            card.ShowSmooth(null);

            questionBar.ClearQuestion();
            questionBar.ResetFullText();
            questionBar.Busy = true;
            askingCard = card;
            card.SetStatus("正在回答…");
            CancellationToken cancel = card.BeginRequest();
            bool receiving = true;
            try
            {
                var stream = new Progress<string>(delta => { if (receiving && !card.IsDisposed) card.AppendResult(delta); });
                Answer answer = await DeepSeekClient.AskTextStreamAsync(contextText, selectedText, question, key, stream, cancel);
                if (!card.IsDisposed)
                {
                    card.FinishResult(answer.Text);
                    card.SetStatus(answer.Text.Length == 0 ? "没有返回内容" : "");
                }
            }
            catch (OperationCanceledException) { if (!card.IsDisposed) card.SetStatus("已取消"); }
            catch (IncompleteAnswerException ex)
            {
                if (!card.IsDisposed) { card.FinishResult(ex.PartialText); card.SetStatus(ex.Message); }
            }
            catch (TimeoutException ex)
            {
                if (!card.IsDisposed) { card.FinishResult(card.ResultText); card.SetStatus(ex.Message); }
            }
            catch (Exception ex) { if (!card.IsDisposed) card.SetStatus("请求失败：" + ex.Message); }
            finally
            {
                receiving = false;
                card.EndRequest();
                ReleaseBar(card);
            }
        }

        private void ReleaseBar(ResultCard card)
        {
            if (askingCard != card) return;
            askingCard = null;
            if (questionBar != null && !questionBar.IsDisposed) questionBar.Busy = false;
        }

        private void Dispose()
        {
            if (disposed) return;
            disposed = true;
            hosts.Remove(sourceCard);
            if (attachedCard != null && !attachedCard.IsDisposed && !attachedCard.IsDetached) attachedCard.Dispose();
            if (questionBar != null && !questionBar.IsDisposed) questionBar.Dispose();
        }
    }

    internal static class CaptureExport
    {
        private static Rectangle lastCopiedBounds;
        private static Size lastCopiedSize;

        public static void Copy(Bitmap image, Form owner, CaptureToolbar toolbar)
        {
            var preview = owner as CapturePreviewForm;
            Copy(image, owner, toolbar, preview != null ? preview.ImageBounds : (owner != null ? owner.Bounds : Rectangle.Empty));
        }

        public static void Copy(Bitmap image, Form owner, CaptureToolbar toolbar, Rectangle screenBounds)
        {
            try
            {
                Clipboard.SetDataObject(image, true, 3, 50);
                lastCopiedBounds = screenBounds;
                lastCopiedSize = image.Size;
                if (AppPreferences.CloseAfterExport) owner.Close();
                else toolbar.SetStatus("已复制");
            }
            catch (Exception ex) { toolbar.SetStatus("复制失败：" + ex.Message); }
        }

        public static bool ConsumeCopiedBounds(Size imageSize, out Rectangle bounds)
        {
            if (!lastCopiedBounds.IsEmpty && lastCopiedSize == imageSize)
            {
                bounds = lastCopiedBounds;
                lastCopiedBounds = Rectangle.Empty;
                return true;
            }
            bounds = Rectangle.Empty;
            return false;
        }

        public static void Save(Bitmap image, Form owner, CaptureToolbar toolbar)
        {
            using (var dialog = new SaveFileDialog())
            {
                dialog.Title = "保存选区图片";
                dialog.Filter = "PNG 图片 (*.png)|*.png";
                dialog.DefaultExt = "png";
                dialog.AddExtension = true;
                dialog.OverwritePrompt = true;
                dialog.FileName = "AskAnywhere_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png";
                string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                if (!string.IsNullOrEmpty(pictures) && Directory.Exists(pictures)) dialog.InitialDirectory = pictures;
                DialogResult saveResult;
                Interlocked.Increment(ref TrayContext.ModalDialogDepth);
                try { saveResult = dialog.ShowDialog(owner); }
                finally { Interlocked.Decrement(ref TrayContext.ModalDialogDepth); }
                if (saveResult != DialogResult.OK) return;
                try
                {
                    image.Save(dialog.FileName, ImageFormat.Png);
                    if (AppPreferences.CloseAfterExport) owner.Close();
                    else toolbar.SetStatus("已保存");
                }
                catch (Exception ex) { toolbar.SetStatus("保存失败：" + ex.Message); }
            }
        }
    }
}






