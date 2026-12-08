using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AskEverywhere
{
    // Swatch strip that drops out of the annotation toolbar. Same visual language as the
    // toolbar: rounded dark card, soft shadow, no chrome, no focus stealing.
    internal sealed class ColorPalette : Form
    {
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);
        private const uint SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_NOOWNERZORDER = 0x0200;
        private readonly float dpiScale;
        private readonly int shadowInset;
        private readonly int swatchSize;
        private readonly int gap;
        private readonly int edge;
        private readonly int radius;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExLayered = 0x00080000;
        private const int WsExNoActivate = 0x08000000;
        private const int WmNcHitTest = 0x0084;

        private const int CustomSlot = 7;

        private static readonly Color[] Swatches =
        {
            Color.FromArgb(232, 61, 48),    // red
            Color.FromArgb(245, 158, 11),   // amber
            Color.FromArgb(34, 197, 94),    // green
            Color.FromArgb(59, 130, 246),   // blue
            Color.FromArgb(168, 85, 247),   // purple
            Color.FromArgb(24, 24, 27),     // ink
            Color.FromArgb(255, 255, 255),  // white
        };

        private readonly Action<Color> picked;
        private readonly Color current;
        private readonly ToolTip hints = new ToolTip();
        private int hovered = -1;
        private FrameBuffer layer;
        private bool fallbackPaint;
        private int S(int dip) { return VisualTheme.Scale(dip, dpiScale); }

        public ColorPalette(Color current, Action<Color> picked)
        {
            dpiScale = VisualTheme.ScreenDpiScale();
            shadowInset = S(6);
            swatchSize = S(22);
            gap = S(6);
            edge = S(8);
            radius = S(11);
            this.current = current;
            this.picked = picked;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = VisualTheme.SheetBottom;
            Size = StripSize;
            KeyPreview = true;
            AccessibleName = "标注颜色";
            VisualTheme.StyleToolTip(hints);
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Close(); } };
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

        private const int SlotCount = CustomSlot + 1;

        private Size StripSize
        {
            get
            {
                return new Size(shadowInset * 2 + edge * 2 + SlotCount * swatchSize + (SlotCount - 1) * gap,
                    shadowInset * 2 + edge * 2 + swatchSize);
            }
        }

        private Rectangle BodyBounds
        {
            get { return new Rectangle(shadowInset, shadowInset, StripSize.Width - shadowInset * 2, StripSize.Height - shadowInset * 2); }
        }

        private Rectangle SwatchBounds(int index)
        {
            return new Rectangle(shadowInset + edge + index * (swatchSize + gap), shadowInset + edge, swatchSize, swatchSize);
        }

        private int HitSwatch(Point point)
        {
            int inflate = S(2);
            for (int i = 0; i < SlotCount; i++)
                if (Rectangle.Inflate(SwatchBounds(i), inflate, inflate).Contains(point)) return i;
            return -1;
        }

        // Anchored to the swatch button itself, above the toolbar, so it drops out of the
        // control that opened it instead of the middle of the strip.
        public void PositionNear(Rectangle slot, Rectangle bar)
        {
            Size size = StripSize;
            Rectangle work = Screen.FromRectangle(bar).WorkingArea;
            // Same rule as every other floating panel: under the strip, above it when the
            // screen runs out, never beside it.
            Point next = FloatingPanel.UnderOrAbove(bar, size.Width, size.Height, size.Height, work, gap,
                slot.Left + slot.Width / 2 - size.Width / 2);
            if (Location == next && Visible) return;
            if (IsHandleCreated && Visible)
                SetWindowPos(Handle, IntPtr.Zero, next.X, next.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            else
                Location = next;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            RefreshSurface();
        }


        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int next = HitSwatch(e.Location);
            if (next == hovered) return;
            hovered = next;
            Cursor = next >= 0 ? Cursors.Hand : Cursors.Default;
            hints.SetToolTip(this, next == CustomSlot ? "自定义颜色" :
                (next >= 0 ? "选择颜色 · #" + (Swatches[next].ToArgb() & 0xFFFFFF).ToString("X6") : ""));
            RefreshSurface();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hovered = -1;
            hints.SetToolTip(this, "");
            Cursor = Cursors.Default;
            RefreshSurface();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            int index = HitSwatch(e.Location);
            if (index < 0) { Close(); return; }
            Action<Color> handler = picked;
            if (index == CustomSlot)
            {
                using (var dialog = new ColorDialog { FullOpen = true, AnyColor = true, Color = current })
                {
                    DialogResult dialogResult;
                    Interlocked.Increment(ref TrayContext.ModalDialogDepth);
                    try { dialogResult = dialog.ShowDialog(this); }
                    finally { Interlocked.Decrement(ref TrayContext.ModalDialogDepth); }
                    if (dialogResult != DialogResult.OK) return;
                    Color custom = dialog.Color;
                    Close();
                    if (handler != null) handler(custom);
                }
                return;
            }
            Color chosen = Swatches[index];
            Close();
            if (handler != null) handler(chosen);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmNcHitTest)
            {
                int position = unchecked((int)m.LParam.ToInt64());
                Point point = PointToClient(new Point(unchecked((short)position), unchecked((short)(position >> 16))));
                if (!BodyBounds.Contains(point))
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
            if (fallbackPaint) { Invalidate(); return; }
            Size size = StripSize;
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
                    using (Graphics graphics = Graphics.FromImage(pixels)) DrawStrip(graphics, true);
                    layer.CopyPixels(pixels, PixelFormat.Format32bppPArgb);
                }
                if (layer.PresentLayer(Handle)) return;
            }
            fallbackPaint = true;
            UpdateStyles();
            Region prevRegion = Region;
            using (GraphicsPath outline = VisualTheme.Round(BodyBounds, radius)) Region = new Region(outline);
            if (prevRegion != null) prevRegion.Dispose();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (fallbackPaint) DrawStrip(e.Graphics, false);
        }

        private void DrawStrip(Graphics graphics, bool shadow)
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
            using (GraphicsPath bodyPath = VisualTheme.Round(body, radius))
            using (var surface = new LinearGradientBrush(body, VisualTheme.SheetTop, VisualTheme.SheetBottom, LinearGradientMode.Vertical))
            using (var edgePen = new Pen(VisualTheme.BorderStrong))
            {
                graphics.FillPath(surface, bodyPath);
                graphics.DrawPath(edgePen, bodyPath);
            }
            int chipRadius = S(6);
            int haloPad = S(2);
            int haloRadius = S(7);
            float focusWidth = Math.Max(1.5f, 1.8f * dpiScale);
            for (int i = 0; i < SlotCount; i++)
            {
                Rectangle swatch = SwatchBounds(i);
                if (i == CustomSlot)
                {
                    DrawCustomSlot(graphics, swatch);
                    continue;
                }
                bool selected = Swatches[i].ToArgb() == current.ToArgb();
                if (hovered == i && !selected)
                {
                    using (GraphicsPath halo = VisualTheme.Round(Rectangle.Inflate(swatch, haloPad, haloPad), haloRadius))
                    using (var fill = new SolidBrush(VisualTheme.Hover))
                        graphics.FillPath(fill, halo);
                }
                // A white swatch on a white sheet needs a real hairline to read at all.
                int ringAlpha = Swatches[i].GetBrightness() > 0.85f ? 85 : 34;
                using (GraphicsPath chip = VisualTheme.Round(swatch, chipRadius))
                using (var fill = new SolidBrush(Swatches[i]))
                using (var ring = new Pen(Color.FromArgb(ringAlpha, VisualTheme.Ink)))
                {
                    graphics.FillPath(fill, chip);
                    graphics.DrawPath(ring, chip);
                }
                if (selected)
                {
                    using (GraphicsPath activeRing = VisualTheme.Round(Rectangle.Inflate(swatch, haloPad, haloPad), haloRadius))
                    using (var accentPen = new Pen(VisualTheme.Accent, focusWidth))
                        graphics.DrawPath(accentPen, activeRing);
                    Rectangle mark = Rectangle.Inflate(swatch, -S(7), -S(7));
                    Color tick = Swatches[i].GetBrightness() > 0.62f ? VisualTheme.Ink : VisualTheme.Paper;
                    using (var check = new Pen(Color.FromArgb(240, tick), 1.7f * dpiScale))
                    {
                        check.StartCap = LineCap.Round;
                        check.EndCap = LineCap.Round;
                        graphics.DrawLines(check, new[]
                        {
                            new PointF(mark.Left, mark.Top + mark.Height / 2f),
                            new PointF(mark.Left + mark.Width / 2f, mark.Bottom - 1f),
                            new PointF(mark.Right, mark.Top + 1f)
                        });
                    }
                }
            }
        }

        // Last slot: any colour the presets do not cover. It doubles as the "current
        // colour" chip when that colour came from the dialog.
        private void DrawCustomSlot(Graphics graphics, Rectangle swatch)
        {
            bool active = true;
            foreach (Color candidate in Swatches)
                if (candidate.ToArgb() == current.ToArgb()) { active = false; break; }
            int haloPad = S(2);
            int haloRadius = S(7);
            if (hovered == CustomSlot && !active)
            {
                using (GraphicsPath halo = VisualTheme.Round(Rectangle.Inflate(swatch, haloPad, haloPad), haloRadius))
                using (var fill = new SolidBrush(VisualTheme.Hover))
                    graphics.FillPath(fill, halo);
            }
            // A colour wheel distinguishes the dialog from the preset chips even
            // before hover. Its centre stays legible on both light and dark colours.
            Color[] wheel = { Color.FromArgb(239, 68, 68), Color.FromArgb(249, 158, 34),
                Color.FromArgb(234, 200, 48), Color.FromArgb(52, 168, 83),
                Color.FromArgb(37, 166, 187), Color.FromArgb(59, 130, 246),
                Color.FromArgb(139, 92, 246), Color.FromArgb(223, 73, 157) };
            Rectangle disc = Rectangle.Inflate(swatch, -S(1), -S(1));
            for (int i = 0; i < wheel.Length; i++)
            {
                using (var sector = new SolidBrush(wheel[i]))
                    graphics.FillPie(sector, disc, -90 + i * 45, 46);
            }
            var centre = Rectangle.Inflate(swatch, -S(5), -S(5));
            Color centreColor = active ? current : VisualTheme.Paper;
            using (var fill = new SolidBrush(centreColor)) graphics.FillEllipse(fill, centre);
            using (var ring = new Pen(Color.FromArgb(45, VisualTheme.Ink))) graphics.DrawEllipse(ring, disc);
            if (active)
            {
                using (GraphicsPath activeRing = VisualTheme.Round(Rectangle.Inflate(swatch, haloPad, haloPad), haloRadius))
                using (var accentPen = new Pen(VisualTheme.Accent, Math.Max(1.5f, 1.8f * dpiScale)))
                    graphics.DrawPath(accentPen, activeRing);
            }
            var mark = Rectangle.Inflate(swatch, -S(7), -S(7));
            double luminance = centreColor.R * .299 + centreColor.G * .587 + centreColor.B * .114;
            Color plusColor = luminance >= 150 ? VisualTheme.Ink : Color.White;
            using (var plus = new Pen(plusColor, 1.7f * dpiScale))
            {
                plus.StartCap = LineCap.Round;
                plus.EndCap = LineCap.Round;
                graphics.DrawLine(plus, mark.Left, mark.Top + mark.Height / 2f, mark.Right, mark.Top + mark.Height / 2f);
                graphics.DrawLine(plus, mark.Left + mark.Width / 2f, mark.Top, mark.Left + mark.Width / 2f, mark.Bottom);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { hints.Dispose(); if (layer != null) layer.Dispose(); }
            base.Dispose(disposing);
        }
    }
}








