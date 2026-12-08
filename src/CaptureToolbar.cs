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
        private readonly float dpiScale;
        private readonly int slotWidth;
        private readonly int edge;
        private readonly int stripHeight;
        private readonly int gap;
        private readonly int dividerGap;
        private readonly int shadowInset;
        private readonly int zoomWidth;
        private readonly int radius;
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
        private const int WsExToolWindow = 0x00000080;
        private const int WsExLayered = 0x00080000;
        private const int WsExNoActivate = 0x08000000;
        private const int WmNcHitTest = 0x0084;
        private static readonly Color SurfaceTop = VisualTheme.SheetTop;
        private static readonly Color SurfaceBottom = VisualTheme.SheetBottom;
        private readonly Font zoomBadgeFont;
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
        private readonly string[] toolTips = {
            "矩形", "椭圆", "箭头", "画笔", "马赛克", "撤销 · Ctrl+Z", "颜色"
        };
        private readonly Action shortcutsChangedHandler;
        private bool textCopyMode;
        private bool pinControlMode;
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
        private int pressedSlot = -1;
        private int confirmedSlot = -1;
        private readonly Timer confirmTimer = new Timer { Interval = 1400 };
        private int S(int dip) { return VisualTheme.Scale(dip, dpiScale); }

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
            string key = AppPreferences.FormatCompact(ShortcutAction.Translate);
            tips[(int)CaptureAction.Translate] = (translateActive ? ("还原 · " + key) :
                (cloudTranslation ? ("云翻译 · " + key) : ("翻译 · " + key))) +
                (cloudToggleEnabled ? (cloudTranslation ? " · 右键切换本地" : " · 右键切换云端") : "");
            RefreshHoverHint();
        }

        public void RefreshShortcutTips()
        {
            tips[(int)CaptureAction.Copy] = (textCopyMode ? "复制文本 · " : "复制 · ") + AppPreferences.FormatCompact(ShortcutAction.Copy);
            tips[(int)CaptureAction.Save] = "保存 · " + AppPreferences.FormatCompact(ShortcutAction.Save);
            tips[(int)CaptureAction.Ask] = "提问 · " + AppPreferences.FormatCompact(ShortcutAction.Ask);
            tips[(int)CaptureAction.Preview] = pinControlMode
                ? (pinActive ? "取消置顶" : "置顶")
                : ("贴图 · " + AppPreferences.FormatCompact(ShortcutAction.Paste));
            toolTips[UndoSlot] = "撤销 · " + AppPreferences.FormatCompact(ShortcutAction.Undo);
            UpdateTranslationTip();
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
                pinControlMode = true;
                if (pinActive == value)
                {
                    tips[(int)CaptureAction.Preview] = value ? "取消置顶" : "置顶";
                    return;
                }
                pinActive = value;
                tips[(int)CaptureAction.Preview] = value ? "取消置顶" : "置顶";
                RefreshSurface();
            }
        }

        public CaptureToolbar(Action<CaptureAction> perform)
        {
            dpiScale = VisualTheme.ScreenDpiScale();
            slotWidth = S(34);
            edge = S(6);
            stripHeight = S(36);
            gap = S(8);
            dividerGap = S(8);
            shadowInset = S(6);
            zoomWidth = S(56);
            radius = S(11);
            zoomBadgeFont = new Font("Microsoft YaHei UI", 11f * dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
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
            shortcutsChangedHandler = RefreshShortcutTips;
            AppPreferences.ShortcutsChanged += shortcutsChangedHandler;
            RefreshShortcutTips();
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
            textCopyMode = true;
            tips[(int)CaptureAction.Copy] = "复制文本 · " + AppPreferences.FormatCompact(ShortcutAction.Copy);
            RefreshHoverHint();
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
            Point next = FloatingPanel.UnderOrAbove(selected, Width, Height, Height, work, gap, preferredX);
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
                int divider = showTools ? dividerGap : 0;
                return new Size(edge * 2 + slotWidth * slots + dividerGap + divider + shadowInset * 2 + (showZoom ? zoomWidth : 0),
                    stripHeight + shadowInset * 2);
            }
        }

        private Rectangle BodyBounds
        {
            get { return new Rectangle(shadowInset, shadowInset, BarSize.Width - shadowInset * 2, stripHeight); }
        }

        private Rectangle SlotBounds(int index)
        {
            int x = shadowInset + edge + index * slotWidth;
            if (index >= glyphs.Length) x += dividerGap * 2;
            else if (index == (int)CaptureAction.Close) x += dividerGap;
            return new Rectangle(x, shadowInset + S(4), slotWidth, stripHeight - S(8));
        }

        private string TipFor(int index)
        {
            if (showZoom && index == SlotCount) return "原始大小 · " + AppPreferences.FormatCompact(ShortcutAction.ResetZoom);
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
            get { return new Rectangle(BodyBounds.Right - edge - zoomWidth, shadowInset + S(4), zoomWidth, stripHeight - S(8)); }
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
            int centerX = Math.Max(body.Left + radius, Math.Min(point.X, body.Right - radius - 1));
            int centerY = Math.Max(body.Top + radius, Math.Min(point.Y, body.Bottom - radius - 1));
            int dx = point.X - centerX;
            int dy = point.Y - centerY;
            return dx * dx + dy * dy <= radius * radius;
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

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int next = HitSlot(e.Location);
            if (next != pressedSlot) { pressedSlot = next; RefreshSurface(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (pressedSlot != -1) { pressedSlot = -1; RefreshSurface(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hovered = -1;
            pressedSlot = -1;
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
                    using (GraphicsPath outline = VisualTheme.Round(BodyBounds, radius)) Region = new Region(outline);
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
            using (GraphicsPath outline = VisualTheme.Round(BodyBounds, radius)) Region = new Region(outline);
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
                int maxSpread = Math.Max(4, S(5));
                for (int spread = maxSpread; spread > 0; spread--)
                {
                    Rectangle softEdge = Rectangle.Inflate(body, spread, spread);
                    softEdge.Offset(0, 1);
                    int alpha = Math.Max(1, (maxSpread + 3) - spread);
                    using (GraphicsPath path = VisualTheme.Round(softEdge, radius + spread))
                    using (var fill = new SolidBrush(Color.FromArgb(alpha, VisualTheme.Ink)))
                        graphics.FillPath(fill, path);
                }
            }
            using (GraphicsPath path = VisualTheme.Round(body, radius))
            using (var surface = new LinearGradientBrush(body, SurfaceTop, SurfaceBottom, LinearGradientMode.Vertical))
            using (var edge = new Pen(VisualTheme.BorderStrong))
            {
                graphics.FillPath(surface, path);
                graphics.DrawPath(edge, path);
            }
            int divPad = S(11);
            int divider = SlotBounds((int)CaptureAction.Close).Left - dividerGap / 2;
            using (var line = new Pen(VisualTheme.Border)) graphics.DrawLine(line, divider, body.Top + divPad, divider, body.Bottom - divPad);
            if (showTools)
            {
                int toolDivider = SlotBounds(glyphs.Length).Left - dividerGap / 2;
                using (var line = new Pen(VisualTheme.Border))
                    graphics.DrawLine(line, toolDivider, body.Top + divPad, toolDivider, body.Bottom - divPad);
            }
            int slotRadius = S(7);
            int insetX = -S(2);
            int insetY = -S(1);
            for (int i = 0; i < SlotCount; i++)
            {
                Rectangle slot = SlotBounds(i);
                bool isTool = i >= glyphs.Length;
                bool confirmed = !isTool && confirmedSlot == i;
                bool closeHover = !isTool && i == (int)CaptureAction.Close && (hovered == i || pressedSlot == i);
                bool active = !confirmed && (isTool
                    ? activeTool == i - glyphs.Length
                    : (translateActive && i == (int)CaptureAction.Translate) ||
                      (askActive && i == (int)CaptureAction.Ask) ||
                      (pinActive && i == (int)CaptureAction.Preview));
                bool cloud = !isTool && i == (int)CaptureAction.Translate && cloudTranslation;
                if (confirmed || closeHover || hovered == i || pressedSlot == i || active || cloud)
                {
                    Color fillColor = confirmed ? VisualTheme.SuccessFill :
                        (closeHover ? (pressedSlot == i ? Color.FromArgb(254, 226, 226) : VisualTheme.DangerFill) :
                        (cloud ? VisualTheme.CloudFill :
                        (active ? VisualTheme.AccentTint :
                        (pressedSlot == i ? VisualTheme.AccentSoft : VisualTheme.Hover))));
                    using (GraphicsPath path = VisualTheme.Round(Rectangle.Inflate(slot, insetX, insetY), slotRadius))
                    using (var fill = new SolidBrush(fillColor))
                    {
                        graphics.FillPath(fill, path);
                        if (confirmed)
                        {
                            using (var ring = new Pen(Color.FromArgb(80, VisualTheme.SuccessInk)))
                                graphics.DrawPath(ring, path);
                        }
                        else if (cloud && active)
                        {
                            using (var ring = new Pen(Color.FromArgb(140, VisualTheme.CloudInk)))
                                graphics.DrawPath(ring, path);
                        }
                        else if (active && !cloud)
                        {
                            using (var ring = new Pen(Color.FromArgb(65, VisualTheme.Accent)))
                                graphics.DrawPath(ring, path);
                        }
                    }
                }
                Glyph glyph;
                if (isTool) glyph = toolGlyphs[i - glyphs.Length];
                else if (confirmed) glyph = Glyph.Check;
                else if (pinActive && i == (int)CaptureAction.Preview) glyph = Glyph.Pinned;
                else glyph = glyphs[i];
                if (isTool && i - glyphs.Length == PaletteSlot)
                {
                    // The palette slot shows the colour that will actually be painted.
                    int dotSize = S(14);
                    var dot = new Rectangle(slot.Left + (slot.Width - dotSize) / 2, slot.Top + (slot.Height - dotSize) / 2, dotSize, dotSize);
                    using (var fill = new SolidBrush(paletteColor))
                    using (var inner = new Pen(Color.FromArgb(180, VisualTheme.Paper), 1.5f))
                    using (var ring = new Pen(Color.FromArgb(70, VisualTheme.Ink)))
                    {
                        graphics.FillEllipse(fill, dot);
                        if (dotSize > 6) graphics.DrawEllipse(inner, Rectangle.Inflate(dot, -1, -1));
                        graphics.DrawEllipse(ring, dot);
                    }
                    continue;
                }
                Color color = confirmed ? VisualTheme.SuccessInk :
                    (closeHover ? VisualTheme.DangerInk :
                    (active && !cloud ? VisualTheme.Accent :
                    (glyph == Glyph.Close ? VisualTheme.Muted : VisualTheme.Ink)));
                int icon = glyph == Glyph.Close ? S(15) : S(19);
                var iconBounds = new Rectangle(slot.Left + (slot.Width - icon) / 2,
                    slot.Top + (slot.Height - icon) / 2, icon, icon);
                if (glyph == Glyph.Translate) Glyphs.DrawTranslation(graphics, iconBounds, color, cloud);
                else Glyphs.Draw(graphics, glyph, iconBounds, color);
            }
            if (showZoom)
            {
                Rectangle badge = ZoomBounds;
                if (hovered == SlotCount || pressedSlot == SlotCount)
                    using (var path = VisualTheme.Round(Rectangle.Inflate(badge, insetX, insetY), slotRadius))
                    using (var fill = new SolidBrush(pressedSlot == SlotCount ? VisualTheme.AccentSoft : VisualTheme.Hover))
                        graphics.FillPath(fill, path);
                using (var line = new Pen(VisualTheme.Border))
                    graphics.DrawLine(line, badge.Left, badge.Top + S(5), badge.Left, badge.Bottom - S(5));
                // GDI text ignores Graphics transforms and cannot preserve the alpha
                // channel of the layered surface. Draw through GDI+ like the icons.
                using (var ink = new SolidBrush(VisualTheme.GraphiteHover))
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    graphics.DrawString(ZoomPercent + "%", zoomBadgeFont, ink, badge, format);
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
            if (disposing)
            {
                AppPreferences.ShortcutsChanged -= shortcutsChangedHandler;
                confirmTimer.Dispose(); hints.Dispose(); zoomBadgeFont.Dispose(); if (layer != null) layer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}









