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
        private const int ShadowInset = 6;
        private const int SwatchSize = 22;
        private const int Gap = 6;
        private const int Edge = 8;
        private const int Radius = 11;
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

        public ColorPalette(Color current, Action<Color> picked)
        {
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
                return new Size(ShadowInset * 2 + Edge * 2 + SlotCount * SwatchSize + (SlotCount - 1) * Gap,
                    ShadowInset * 2 + Edge * 2 + SwatchSize);
            }
        }

        private Rectangle BodyBounds
        {
            get { return new Rectangle(ShadowInset, ShadowInset, StripSize.Width - ShadowInset * 2, StripSize.Height - ShadowInset * 2); }
        }

        private Rectangle SwatchBounds(int index)
        {
            return new Rectangle(ShadowInset + Edge + index * (SwatchSize + Gap), ShadowInset + Edge, SwatchSize, SwatchSize);
        }

        private int HitSwatch(Point point)
        {
            for (int i = 0; i < SlotCount; i++)
                if (Rectangle.Inflate(SwatchBounds(i), 2, 2).Contains(point)) return i;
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
            Point next = FloatingPanel.UnderOrAbove(bar, size.Width, size.Height, size.Height, work, Gap,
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
            using (GraphicsPath outline = VisualTheme.Round(BodyBounds, Radius)) Region = new Region(outline);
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
                for (int spread = 5; spread > 0; spread--)
                {
                    Rectangle softEdge = Rectangle.Inflate(body, spread, spread);
                    softEdge.Offset(0, 1);
                    using (GraphicsPath path = VisualTheme.Round(softEdge, Radius + spread))
                    using (var fill = new SolidBrush(Color.FromArgb(8 - spread, VisualTheme.Ink)))
                        graphics.FillPath(fill, path);
                }
            }
            using (GraphicsPath bodyPath = VisualTheme.Round(body, Radius))
            using (var surface = new LinearGradientBrush(body, VisualTheme.SheetTop, VisualTheme.SheetBottom, LinearGradientMode.Vertical))
            using (var edge = new Pen(Color.FromArgb(23, VisualTheme.Ink)))
            {
                graphics.FillPath(surface, bodyPath);
                graphics.DrawPath(edge, bodyPath);
            }
            for (int i = 0; i < SlotCount; i++)
            {
                Rectangle swatch = SwatchBounds(i);
                if (i == CustomSlot)
                {
                    DrawCustomSlot(graphics, swatch);
                    continue;
                }
                if (hovered == i)
                {
                    using (GraphicsPath halo = VisualTheme.Round(Rectangle.Inflate(swatch, 2, 2), 7))
                    using (var fill = new SolidBrush(VisualTheme.Hover))
                        graphics.FillPath(fill, halo);
                }
                // A white swatch on a white sheet needs a real hairline to read at all.
                int ringAlpha = Swatches[i].GetBrightness() > 0.85f ? 80 : 28;
                using (GraphicsPath chip = VisualTheme.Round(swatch, 6))
                using (var fill = new SolidBrush(Swatches[i]))
                using (var ring = new Pen(Color.FromArgb(ringAlpha, VisualTheme.Ink)))
                {
                    graphics.FillPath(fill, chip);
                    graphics.DrawPath(ring, chip);
                }
                if (Swatches[i].ToArgb() == current.ToArgb())
                {
                    Rectangle mark = Rectangle.Inflate(swatch, -7, -7);
                    Color tick = Swatches[i].GetBrightness() > 0.62f ? VisualTheme.Ink : VisualTheme.Paper;
                    using (var check = new Pen(Color.FromArgb(235, tick), 1.7f))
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
            if (hovered == CustomSlot)
            {
                using (GraphicsPath halo = VisualTheme.Round(Rectangle.Inflate(swatch, 2, 2), 7))
                using (var fill = new SolidBrush(VisualTheme.Hover))
                    graphics.FillPath(fill, halo);
            }
            // A colour wheel distinguishes the dialog from the preset chips even
            // before hover. Its centre stays legible on both light and dark colours.
            Color[] wheel = { Color.FromArgb(239, 68, 68), Color.FromArgb(249, 158, 34),
                Color.FromArgb(234, 200, 48), Color.FromArgb(52, 168, 83),
                Color.FromArgb(37, 166, 187), Color.FromArgb(59, 130, 246),
                Color.FromArgb(139, 92, 246), Color.FromArgb(223, 73, 157) };
            Rectangle disc = Rectangle.Inflate(swatch, -1, -1);
            for (int i = 0; i < wheel.Length; i++)
            {
                using (var sector = new SolidBrush(wheel[i]))
                    graphics.FillPie(sector, disc, -90 + i * 45, 46);
            }
            var centre = Rectangle.Inflate(swatch, -5, -5);
            Color centreColor = active ? current : VisualTheme.Paper;
            using (var fill = new SolidBrush(centreColor)) graphics.FillEllipse(fill, centre);
            using (var ring = new Pen(Color.FromArgb(45, VisualTheme.Ink))) graphics.DrawEllipse(ring, disc);
            var mark = Rectangle.Inflate(swatch, -7, -7);
            double luminance = centreColor.R * .299 + centreColor.G * .587 + centreColor.B * .114;
            Color plusColor = luminance >= 150 ? VisualTheme.Ink : Color.White;
            using (var plus = new Pen(plusColor, 1.7f))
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








