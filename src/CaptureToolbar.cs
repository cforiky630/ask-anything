using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AskEverywhere
{
    internal enum CaptureAction
    {
        Copy, Save, Extract, Translate, Ask, Preview, Close, ResetZoom
    }

    // Icon-only strip: the glyphs carry the meaning, the tooltip carries the wording.
    internal sealed class CaptureToolbar : Form
    {
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
        private struct WindowRect { public int Left, Top, Right, Bottom; }
        private const uint SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_NOOWNERZORDER = 0x0200;
        private const int SlotWidth = 34;
        private const int Edge = 6;
        private const int StripHeight = 36;
        private const int Gap = 8;
        private const int DividerGap = 8;
        private const int ShadowInset = 6;
        private const int ZoomWidth = 56;
        private bool cloudTranslation;
        private bool cloudToggleEnabled = true;
        public event EventHandler CloudTranslationChanged;
        public bool CloudToggleEnabled
        {
            get { return cloudToggleEnabled; }
            set { cloudToggleEnabled = value; UpdateTranslationTip(); RefreshSurface(); }
        }
        public bool CloudTranslation
        {
            get { return cloudTranslation; }
            set
            {
                if (cloudTranslation == value) return;
                cloudTranslation = value; UpdateTranslationTip(); RefreshSurface();
                var changed = CloudTranslationChanged; if (changed != null) changed(this, EventArgs.Empty);
            }
        }
        private bool showZoom;
        public int ZoomPercent { get; private set; }
        private const int Radius = 11;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExLayered = 0x00080000;
        private const int WsExNoActivate = 0x08000000;
        private const int WmNcHitTest = 0x0084;
        private static readonly Color SurfaceTop = VisualTheme.SheetTop;
        private static readonly Color SurfaceBottom = VisualTheme.SheetBottom;
        private static readonly Font ZoomBadgeFont = new Font("Microsoft YaHei UI", 11f, FontStyle.Regular, GraphicsUnit.Pixel);
        private Action<CaptureAction> perform;
        private readonly ToolTip hints = new ToolTip();
        private readonly string[] tips = {
            "复制 · Ctrl+C", "保存 · Ctrl+S", "识别文字",
            "翻译 · Ctrl+T", "提问 · Ctrl+Enter", "贴图 · F3", "关闭 · Esc"
        };
        private readonly Glyph[] glyphs = {
            Glyph.Copy, Glyph.Save, Glyph.Text, Glyph.Translate, Glyph.Ask, Glyph.Pin, Glyph.Close
        };
        // Annotation tools sit after the action group and only exist while a selection
        // is still being edited; the preview hides them when it adopts this toolbar.
        internal const int UndoSlot = 5;
        internal const int PaletteSlot = 6;
        private static readonly Glyph[] toolGlyphs = {
            Glyph.Rect, Glyph.Ellipse, Glyph.Arrow, Glyph.Brush, Glyph.Mosaic, Glyph.Undo, Glyph.Palette
        };
        private static readonly string[] toolTips = {
            "矩形", "椭圆", "箭头", "画笔", "马赛克", "撤销 · Ctrl+Z", "颜色"
        };
        private Color paletteColor = Color.FromArgb(255, 232, 61, 48);

        public Color PaletteColor
        {
            get { return paletteColor; }
            set { if (paletteColor == value) return; paletteColor = value; RefreshSurface(); }
        }
        private Action<int> toolAction;
        private bool showTools;
        private int activeTool = -1;
        private FrameBuffer layer;
        private bool fallbackPaint;
        private Size lastFallbackSize;
        private bool translateActive;
        private bool askActive;
        private bool pinActive;
        private int hovered = -1;
        private int confirmedSlot = -1;
        private readonly Timer confirmTimer = new Timer { Interval = 1400 };

        public bool ShowTools
        {
            get { return showTools; }
            set
            {
                if (showTools == value) return;
                showTools = value;
                if (!value) activeTool = -1;
                Size = BarSize;
                RefreshSurface();
            }
        }

        public int ActiveTool
        {
            get { return activeTool; }
            set
            {
                if (activeTool == value) return;
                activeTool = value;
                RefreshSurface();
            }
        }

        public void SetToolHandler(Action<int> handler)
        {
            toolAction = handler;
        }

        private int SlotCount
        {
            get { return glyphs.Length + (showTools ? toolGlyphs.Length : 0); }
        }

        public bool TranslateActive
        {
            get { return translateActive; }
            set
            {
                if (translateActive == value) return;
                translateActive = value;
                UpdateTranslationTip();
                RefreshSurface();
            }
        }

        private void UpdateTranslationTip()
        {
            tips[(int)CaptureAction.Translate] = (translateActive ? "还原 · Ctrl+T" :
                (cloudTranslation ? "云翻译 · Ctrl+T" : "翻译 · Ctrl+T")) +
                (cloudToggleEnabled ? (cloudTranslation ? " · 右键切换本地" : " · 右键切换云端") : "");
            RefreshHoverHint();
        }

        private void RefreshHoverHint()
        {
            if (hovered < 0) return;
            bool valid = hovered < SlotCount || (showZoom && hovered == SlotCount);
            hints.SetToolTip(this, valid ? TipFor(hovered) : "");
        }

        public bool AskActive
        {
            get { return askActive; }
            set { if (askActive == value) return; askActive = value; RefreshSurface(); }
        }

        public bool IsConfirming
        {
            get { return confirmTimer.Enabled; }
        }

        public bool PinActive
        {
            get { return pinActive; }
            set
            {
                if (pinActive == value) return;
                pinActive = value;
                tips[(int)CaptureAction.Preview] = value ? "取消置顶" : "置顶";
                RefreshSurface();
            }
        }

        public CaptureToolbar(Action<CaptureAction> perform)
        {
            this.perform = perform;
            // Each press is an action, including the second press of a rapid pair.
            SetStyle(ControlStyles.StandardDoubleClick, false);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            TopMost = true;
            Size = BarSize;
            BackColor = SurfaceBottom;
            KeyPreview = true;
            AccessibleName = "截图操作";
            confirmTimer.Tick += (s, e) => { confirmTimer.Stop(); confirmedSlot = -1; RefreshSurface(); };
            VisualTheme.StyleToolTip(hints);
            UpdateTranslationTip();
        }

        public void Bind(Action<CaptureAction> handler)
        {
            perform = handler;
        }

        public void SetZoom(double value)
        {
            int percent = (int)Math.Round(value * 100);
            if (showZoom && ZoomPercent == percent) return;
            showZoom = true;
            ZoomPercent = percent;
            Size = BarSize;
            RefreshSurface();
        }

        public void UseTextCopy()
        {
            tips[(int)CaptureAction.Copy] = "复制文本 · Ctrl+C";
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.Style |= unchecked((int)0x80000000); // WS_POPUP
                parameters.ExStyle |= WsExToolWindow | WsExNoActivate;
                if (!fallbackPaint) parameters.ExStyle |= WsExLayered;
                return parameters;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            RefreshSurface();
        }

        public void PositionNear(Rectangle selected)
        {
            Rectangle work = Screen.FromRectangle(selected).WorkingArea;
            Rectangle visible = Rectangle.Intersect(selected, work);
            if (visible.Width > 0 && visible.Height > 0) selected = visible;
            // Right aligned with the frame when it is wide, centred on it when not, and
            // placed by the same rule the question bar and the palette use.
            int preferredX = selected.Width >= Width ? selected.Right - Width : selected.Left + (selected.Width - Width) / 2;
            Point next = FloatingPanel.UnderOrAbove(selected, Width, Height, Height, work, Gap, preferredX);
            if (Location == next) return;
            if (IsHandleCreated && Visible)
                SetWindowPos(Handle, IntPtr.Zero, next.X, next.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            else
                Location = next;
        }

        private Size BarSize
        {
            get
            {
                int slots = SlotCount;
                int divider = showTools ? DividerGap : 0;
                return new Size(Edge * 2 + SlotWidth * slots + DividerGap + divider + ShadowInset * 2 + (showZoom ? ZoomWidth : 0),
                    StripHeight + ShadowInset * 2);
            }
        }

        private Rectangle BodyBounds
        {
            get { return new Rectangle(ShadowInset, ShadowInset, BarSize.Width - ShadowInset * 2, StripHeight); }
        }

        private Rectangle SlotBounds(int index)
        {
            int x = ShadowInset + Edge + index * SlotWidth;
            if (index >= glyphs.Length) x += DividerGap * 2;
            else if (index == (int)CaptureAction.Close) x += DividerGap;
            return new Rectangle(x, ShadowInset + 4, SlotWidth, StripHeight - 8);
        }

        private string TipFor(int index)
        {
            if (showZoom && index == SlotCount) return "原始大小 · Ctrl+0";
            if (index < glyphs.Length) return tips[index];
            return toolTips[index - glyphs.Length];
        }

        private int HitSlot(Point point)
        {
            if (!HitBody(point)) return -1;
            if (showZoom && ZoomBounds.Contains(point)) return SlotCount;
            for (int i = 0; i < SlotCount; i++)
                if (SlotBounds(i).Contains(point)) return i;
            return -1;
        }

        private Rectangle ZoomBounds
        {
            get { return new Rectangle(BodyBounds.Right - Edge - ZoomWidth, ShadowInset + 4, ZoomWidth, StripHeight - 8); }
        }

        // Live window rectangle. UpdateLayeredWindow can resize the HWND without WinForms
        // seeing a size message, so Bounds here is frequently a frame behind - which put
        // anything anchored to this strip in the wrong place.
        public Rectangle ScreenBounds
        {
            get
            {
                WindowRect rect;
                if (IsHandleCreated && GetWindowRect(Handle, out rect))
                    return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                return Bounds;
            }
        }

        // Same index space as OnToolChosen: tool index + the action slots in front of it.
        public Rectangle PaletteSlotBounds()
        {
            return SlotScreenBounds(glyphs.Length + PaletteSlot);
        }

        // Screen rectangle of one slot, used to hang the colour palette off its button
        // instead of the middle of the whole strip.
        public Rectangle SlotScreenBounds(int index)
        {
            if (index < 0 || index >= SlotCount) return Rectangle.Empty;
            Rectangle slot = SlotBounds(index);
            Rectangle window = ScreenBounds;
            return new Rectangle(window.X + slot.X, window.Y + slot.Y, slot.Width, slot.Height);
        }

        public bool ContainsPointer(Point screenPoint)
        {
            return HitBody(PointToClient(screenPoint));
        }

        private bool HitBody(Point point)
        {
            Rectangle body = BodyBounds;
            if (!body.Contains(point)) return false;
            int centerX = Math.Max(body.Left + Radius, Math.Min(point.X, body.Right - Radius - 1));
            int centerY = Math.Max(body.Top + Radius, Math.Min(point.Y, body.Bottom - Radius - 1));
            int dx = point.X - centerX;
            int dy = point.Y - centerY;
            return dx * dx + dy * dy <= Radius * Radius;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int next = HitSlot(e.Location);
            if (next != hovered)
            {
                hovered = next;
                Cursor = next >= 0 ? Cursors.Hand : Cursors.Default;
                hints.SetToolTip(this, next >= 0 ? TipFor(next) : "");
                RefreshSurface();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hovered = -1;
            Cursor = Cursors.Default;
            hints.SetToolTip(this, "");
            RefreshSurface();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int slot = HitSlot(e.Location);
            if (slot < 0) return;
            if (e.Button == MouseButtons.Right && slot == (int)CaptureAction.Translate)
            {
                if (cloudToggleEnabled) CloudTranslation = !CloudTranslation;
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            if (showZoom && slot == SlotCount) { perform(CaptureAction.ResetZoom); return; }
            if (slot < glyphs.Length) { perform((CaptureAction)slot); return; }
            Action<int> handler = toolAction;
            if (handler != null) handler(slot - glyphs.Length);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x007B && m.LParam != new IntPtr(-1)) // WM_CONTEXTMENU, mouse origin
            {
                int position = unchecked((int)m.LParam.ToInt64());
                Point point = PointToClient(new Point(unchecked((short)position), unchecked((short)(position >> 16))));
                // This slot owns the right-click gesture; keep the shared preview menu
                // available on the rest of the strip and for the keyboard menu key.
                if (HitSlot(point) == (int)CaptureAction.Translate) { m.Result = IntPtr.Zero; return; }
            }
            if (m.Msg == WmNcHitTest)
            {
                int position = unchecked((int)m.LParam.ToInt64());
                Point point = PointToClient(new Point(unchecked((short)position), unchecked((short)(position >> 16))));
                if (!HitBody(point))
                {
                    m.Result = new IntPtr(-1); // HTTRANSPARENT: the shadow is visual only.
                    return;
                }
            }
            base.WndProc(ref m);
        }

        private void RefreshSurface()
        {
            if (!IsHandleCreated || IsDisposed) return;
            Size size = BarSize;
            if (fallbackPaint)
            {
                if (lastFallbackSize != size)
                {
                    lastFallbackSize = size;
                    Region oldRegion = Region;
                    using (GraphicsPath outline = VisualTheme.Round(BodyBounds, Radius)) Region = new Region(outline);
                    if (oldRegion != null) oldRegion.Dispose();
                }
                Invalidate();
                return;
            }
            // The strip changes width when the annotation tools appear or go away.
            if (layer == null || layer.Width != size.Width || layer.Height != size.Height)
            {
                var next = new FrameBuffer(size.Width, size.Height);
                FrameBuffer old = layer;
                layer = next;
                if (old != null) old.Dispose();
            }
            if (layer.Bits != IntPtr.Zero)
            {
                using (var pixels = new Bitmap(layer.Width, layer.Height, PixelFormat.Format32bppPArgb))
                {
                    using (Graphics graphics = Graphics.FromImage(pixels)) DrawBar(graphics, true);
                    layer.CopyPixels(pixels, PixelFormat.Format32bppPArgb);
                }
                if (layer.PresentLayer(Handle)) return;
            }
            fallbackPaint = true;
            UpdateStyles();
            lastFallbackSize = size;
            Region prevRegion = Region;
            using (GraphicsPath outline = VisualTheme.Round(BodyBounds, Radius)) Region = new Region(outline);
            if (prevRegion != null) prevRegion.Dispose();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (fallbackPaint) DrawBar(e.Graphics, false);
        }

        private void DrawBar(Graphics graphics, bool shadow)
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle body = BodyBounds;
            if (shadow)
            {
                for (int spread = 5; spread > 0; spread--)
                {
                    Rectangle softEdge = Rectangle.Inflate(body, spread, spread);
                    softEdge.Offset(0, 1);
                    using (GraphicsPath path = VisualTheme.Round(softEdge, Radius + spread))
                    using (var fill = new SolidBrush(Color.FromArgb(8 - spread, VisualTheme.Ink)))
                        graphics.FillPath(fill, path);
                }
            }
            using (GraphicsPath path = VisualTheme.Round(body, Radius))
            using (var surface = new LinearGradientBrush(body, SurfaceTop, SurfaceBottom, LinearGradientMode.Vertical))
            using (var edge = new Pen(Color.FromArgb(23, VisualTheme.Ink)))
            {
                graphics.FillPath(surface, path);
                graphics.DrawPath(edge, path);
            }
            int divider = SlotBounds((int)CaptureAction.Close).Left - DividerGap / 2;
            using (var line = new Pen(VisualTheme.Border)) graphics.DrawLine(line, divider, body.Top + 12, divider, body.Bottom - 12);
            if (showTools)
            {
                int toolDivider = SlotBounds(glyphs.Length).Left - DividerGap / 2;
                using (var line = new Pen(VisualTheme.Border))
                    graphics.DrawLine(line, toolDivider, body.Top + 12, toolDivider, body.Bottom - 12);
            }
            for (int i = 0; i < SlotCount; i++)
            {
                Rectangle slot = SlotBounds(i);
                bool isTool = i >= glyphs.Length;
                bool active = isTool
                    ? activeTool == i - glyphs.Length
                    : confirmedSlot == i ||
                      (translateActive && i == (int)CaptureAction.Translate) ||
                      (askActive && i == (int)CaptureAction.Ask) ||
                      (pinActive && i == (int)CaptureAction.Preview);
                bool cloud = !isTool && i == (int)CaptureAction.Translate && cloudTranslation;
                if (hovered == i || active || cloud)
                {
                    using (GraphicsPath path = VisualTheme.Round(Rectangle.Inflate(slot, -2, -1), 7))
                    using (var fill = new SolidBrush(cloud ? VisualTheme.CloudFill : (active ? VisualTheme.AccentSoft : VisualTheme.Hover)))
                    {
                        graphics.FillPath(fill, path);
                        if (cloud && active)
                        {
                            using (var ring = new Pen(Color.FromArgb(140, VisualTheme.CloudInk)))
                                graphics.DrawPath(ring, path);
                        }
                    }
                }
                Glyph glyph;
                if (isTool) glyph = toolGlyphs[i - glyphs.Length];
                else if (confirmedSlot == i) glyph = Glyph.Check;
                else if (pinActive && i == (int)CaptureAction.Preview) glyph = Glyph.Pinned;
                else glyph = glyphs[i];
                if (isTool && i - glyphs.Length == PaletteSlot)
                {
                    // The palette slot shows the colour that will actually be painted.
                    var dot = new Rectangle(slot.Left + (slot.Width - 13) / 2, slot.Top + (slot.Height - 13) / 2, 13, 13);
                    using (var fill = new SolidBrush(paletteColor))
                    using (var ring = new Pen(Color.FromArgb(70, VisualTheme.Ink)))
                    {
                        graphics.FillEllipse(fill, dot);
                        graphics.DrawEllipse(ring, dot);
                    }
                    continue;
                }
                Color color = active ? VisualTheme.Graphite : (glyph == Glyph.Close ? VisualTheme.Muted : VisualTheme.Ink);
                int icon = glyph == Glyph.Close ? 16 : 20;
                var iconBounds = new Rectangle(slot.Left + (slot.Width - icon) / 2,
                    slot.Top + (slot.Height - icon) / 2, icon, icon);
                if (glyph == Glyph.Translate) Glyphs.DrawTranslation(graphics, iconBounds, color, cloud);
                else Glyphs.Draw(graphics, glyph, iconBounds, color);
            }
            if (showZoom)
            {
                Rectangle badge = ZoomBounds;
                if (hovered == SlotCount)
                    using (var path = VisualTheme.Round(Rectangle.Inflate(badge, -2, -1), 7))
                    using (var fill = new SolidBrush(VisualTheme.Hover)) graphics.FillPath(fill, path);
                using (var line = new Pen(VisualTheme.Border))
                    graphics.DrawLine(line, badge.Left, badge.Top + 5, badge.Left, badge.Bottom - 5);
                // GDI text ignores Graphics transforms and cannot preserve the alpha
                // channel of the layered surface. Draw through GDI+ like the icons.
                using (var ink = new SolidBrush(VisualTheme.GraphiteHover))
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    graphics.DrawString(ZoomPercent + "%", ZoomBadgeFont, ink, badge, format);
            }
        }

        public void SetStatus(string value)
        {
            if (value == "已复制" || value == "已保存")
            {
                confirmedSlot = value == "已复制" ? (int)CaptureAction.Copy : (int)CaptureAction.Save;
                confirmTimer.Stop();
                confirmTimer.Start();
                RefreshSurface();
                return;
            }
            if (IsHandleCreated)
            {
                hints.SetToolTip(this, value);
                hints.Show(value, this, Width / 2, Height - 4, 2600);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { confirmTimer.Dispose(); hints.Dispose(); if (layer != null) layer.Dispose(); }
            base.Dispose(disposing);
        }
    }
}









