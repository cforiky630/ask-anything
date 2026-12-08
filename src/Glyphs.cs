using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace AskEverywhere
{
    internal enum Glyph
    {
        Copy, Save, Text, Translate, Ask, Close, Send, Eye, EyeOff, Pin, Pinned, Detach, Check,
        Rect, Ellipse, Arrow, Brush, Mosaic, Undo, Palette, Lightning
    }

    // Every icon is drawn from strokes on a 24x24 grid, so one set works at any size.
    internal static class Glyphs
    {
        public static void DrawTranslation(Graphics g, Rectangle box, Color ink, bool cloud)
        {
            Draw(g, Glyph.Translate, box, ink);
            if (!cloud) return;
            var badge = new Rectangle(box.Right - 6, box.Top - 3, 11, 13);
            using (var background = new SolidBrush(VisualTheme.CloudFill))
                g.FillEllipse(background, badge);
            Draw(g, Glyph.Lightning, badge, VisualTheme.CloudInk);
        }

        public static void Draw(Graphics g, Glyph kind, Rectangle box, Color color)
        {
            float scale = Math.Min(box.Width, box.Height) / 24f;
            if (scale <= 0) return;
            var state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TranslateTransform(box.Left + box.Width / 2f, box.Top + box.Height / 2f);
            g.ScaleTransform(scale, scale);
            using (var pen = new Pen(color, 1.7f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                float c = 0f;
                switch (kind)
                {
                    case Glyph.Lightning:
                        using (var bolt = new SolidBrush(color))
                            g.FillPolygon(bolt, new[] { new PointF(1,-10), new PointF(-7,2), new PointF(-1,2),
                                new PointF(-3,10), new PointF(8,-3), new PointF(2,-3), new PointF(4,-10) });
                        break;
                    case Glyph.Copy:
                        // Upright overlapping pages, with a clear five-unit offset.
                        // Only the exposed edges of the back page are drawn.
                        using (var back = new GraphicsPath())
                        {
                            back.AddLine(-5f, 4f, -6f, 4f);
                            back.AddArc(-8f, 0f, 4f, 4f, 90f, 90f);
                            back.AddLine(-8f, 2f, -8f, -6f);
                            back.AddArc(-8f, -8f, 4f, 4f, 180f, 90f);
                            back.AddLine(-6f, -8f, 1f, -8f);
                            back.AddArc(-1f, -8f, 4f, 4f, 270f, 90f);
                            back.AddLine(3f, -6f, 3f, -5f);
                            g.DrawPath(pen, back);
                        }
                        using (var sheet = VisualTheme.Round(new Rectangle(-3, -3, 11, 12), 2))
                            g.DrawPath(pen, sheet);
                        break;
                    case Glyph.Save:
                        g.DrawLine(pen, c, -9f, c, 3f);
                        g.DrawLine(pen, -5f, -2f, c, 3f);
                        g.DrawLine(pen, 5f, -2f, c, 3f);
                        using (var tray = new GraphicsPath())
                        {
                            tray.AddLines(new[] { new PointF(-8f, 5f), new PointF(-8f, 9f), new PointF(8f, 9f), new PointF(8f, 5f) });
                            g.DrawPath(pen, tray);
                        }
                        break;
                    case Glyph.Text:
                        g.DrawLine(pen, -9f, -9f, -9f, -4f);
                        g.DrawLine(pen, -9f, -9f, -4f, -9f);
                        g.DrawLine(pen, 9f, -9f, 9f, -4f);
                        g.DrawLine(pen, 9f, -9f, 4f, -9f);
                        g.DrawLine(pen, -9f, 9f, -9f, 4f);
                        g.DrawLine(pen, -9f, 9f, -4f, 9f);
                        g.DrawLine(pen, 9f, 9f, 9f, 4f);
                        g.DrawLine(pen, 9f, 9f, 4f, 9f);
                        g.DrawLine(pen, -4f, -3f, 5f, -3f);
                        g.DrawLine(pen, -4f, 2f, 3f, 2f);
                        break;
                    case Glyph.Translate:
                        // Bilingual "文 / A" mark on the 24x24 grid.
                        g.DrawLine(pen, -4.5f, -9f, -4.5f, -6.5f);
                        g.DrawLine(pen, -9f, -6.5f, 0f, -6.5f);
                        g.DrawLine(pen, -2f, -6.5f, -8.2f, 2f);
                        g.DrawLine(pen, -7f, -4.8f, -0.8f, 2f);
                        g.DrawLine(pen, 4.8f, -1.5f, 1.2f, 8.8f);
                        g.DrawLine(pen, 4.8f, -1.5f, 8.4f, 8.8f);
                        g.DrawLine(pen, 2.3f, 5.5f, 7.3f, 5.5f);
                        break;
                    case Glyph.Ask:
                        using (var bubble = new GraphicsPath())
                        {
                            bubble.AddArc(-9f, -8f, 6f, 6f, 180f, 90f);
                            bubble.AddArc(3f, -8f, 6f, 6f, 270f, 90f);
                            bubble.AddArc(3f, 2f, 6f, 6f, 0f, 90f);
                            bubble.AddLines(new[] { new PointF(6f, 8f), new PointF(-2f, 8f), new PointF(-7f, 11f), new PointF(-6f, 7f) });
                            bubble.AddArc(-9f, 2f, 6f, 6f, 90f, 90f);
                            bubble.CloseFigure();
                            g.DrawPath(pen, bubble);
                        }
                        using (var dot = new SolidBrush(color))
                            for (int x = -4; x <= 4; x += 4) g.FillEllipse(dot, x - 1, -1.5f, 2, 2);
                        break;
                    case Glyph.Close:
                        g.DrawLine(pen, -6f, -6f, 6f, 6f);
                        g.DrawLine(pen, 6f, -6f, -6f, 6f);
                        break;
                    case Glyph.Send:
                        // Up arrow: unambiguous at 20 px, unlike a paper plane.
                        g.DrawLine(pen, 0f, 9f, 0f, -7f);
                        g.DrawLine(pen, -6f, -1f, 0f, -7f);
                        g.DrawLine(pen, 6f, -1f, 0f, -7f);
                        break;
                    case Glyph.Eye:
                        g.DrawEllipse(pen, -9f, -6f, 18f, 12f);
                        g.DrawEllipse(pen, -2.6f, -2.6f, 5.2f, 5.2f);
                        break;
                    case Glyph.EyeOff:
                        g.DrawEllipse(pen, -9f, -6f, 18f, 12f);
                        g.DrawEllipse(pen, -2.6f, -2.6f, 5.2f, 5.2f);
                        g.DrawLine(pen, -8f, -8f, 8f, 8f);
                        break;
                    case Glyph.Pin:
                    case Glyph.Pinned:
                        // Push pin: a cap, a flared collar and the needle.
                        var head = new[] {
                            new PointF(-3.5f, -8f), new PointF(3.5f, -8f), new PointF(3.5f, -3f),
                            new PointF(7f, 1.5f), new PointF(-7f, 1.5f), new PointF(-3.5f, -3f)
                        };
                        if (kind == Glyph.Pinned)
                            using (var fill = new SolidBrush(color)) g.FillPolygon(fill, head);
                        g.DrawPolygon(pen, head);
                        g.DrawLine(pen, -5.5f, -8f, 5.5f, -8f);
                        g.DrawLine(pen, c, 1.5f, c, 9.5f);
                        break;
                    case Glyph.Detach:
                        // Pop-out: an open frame with an arrow leaving its corner.
                        g.DrawLine(pen, -1f, -8f, -8f, -8f);
                        g.DrawLine(pen, -8f, -8f, -8f, 8f);
                        g.DrawLine(pen, -8f, 8f, 8f, 8f);
                        g.DrawLine(pen, 8f, 8f, 8f, 1f);
                        g.DrawLine(pen, -1f, 1f, 9f, -9f);
                        g.DrawLine(pen, 3f, -9f, 9f, -9f);
                        g.DrawLine(pen, 9f, -9f, 9f, -3f);
                        break;
                    case Glyph.Check:
                        g.DrawLines(pen, new[] { new PointF(-7f, 0.5f), new PointF(-2f, 5.5f), new PointF(7.5f, -5f) });
                        break;
                    case Glyph.Rect:
                        using (var rectangle = VisualTheme.Round(new Rectangle(-9, -7, 18, 14), 2))
                            g.DrawPath(pen, rectangle);
                        break;
                    case Glyph.Ellipse:
                        g.DrawEllipse(pen, -9f, -7f, 18f, 14f);
                        break;
                    case Glyph.Arrow:
                        g.DrawLine(pen, -8f, 8f, 6f, -6f);
                        g.DrawLine(pen, 6f, -6f, -1.5f, -6f);
                        g.DrawLine(pen, 6f, -6f, 6f, 1.5f);
                        break;
                    case Glyph.Brush:
                        // A diagonal pen nib makes the drawing action explicit.
                        using (var pencil = new GraphicsPath())
                        {
                            pencil.AddLines(new[] { new PointF(-8f, 8f), new PointF(-6f, 1f), new PointF(4f, -9f), new PointF(9f, -4f), new PointF(-1f, 6f), new PointF(-8f, 8f) });
                            g.DrawPath(pen, pencil);
                            g.DrawLine(pen, 1f, -6f, 6f, -1f);
                            g.DrawLine(pen, -6f, 1f, -1f, 6f);
                        }
                        break;
                    case Glyph.Mosaic:
                        for (int row = 0; row < 2; row++)
                            for (int col = 0; col < 2; col++)
                            {
                                var cell = new RectangleF(-8f + col * 8.4f, -8f + row * 8.4f, 7f, 7f);
                                if ((row + col) % 2 == 0)
                                    using (var fill = new SolidBrush(color)) g.FillRectangle(fill, cell);
                                else
                                    g.DrawRectangle(pen, cell.X, cell.Y, cell.Width, cell.Height);
                            }
                        break;
                    case Glyph.Palette:
                        // Three pigment dots: only used when a swatch colour is unavailable.
                        using (var dot = new SolidBrush(color))
                        {
                            g.FillEllipse(dot, -8f, -7f, 5.5f, 5.5f);
                            g.FillEllipse(dot, 1.5f, -8f, 5.5f, 5.5f);
                            g.FillEllipse(dot, -3.5f, 2f, 5.5f, 5.5f);
                        }
                        break;
                    case Glyph.Undo:
                        // One continuous return arrow, with its head on the path.
                        g.DrawLines(pen, new[] { new PointF(-3f, -8f), new PointF(-8f, -3f), new PointF(-3f, 2f) });
                        using (var back = new GraphicsPath())
                        {
                            back.AddLine(-8f, -3f, 2f, -3f);
                            back.AddBezier(2f, -3f, 10f, -3f, 10f, 8f, 2f, 8f);
                            back.AddLine(2f, 8f, 0f, 8f);
                            g.DrawPath(pen, back);
                        }
                        break;
                }
            }
            g.Restore(state);
        }
    }

    // Icon-only button: same surfaces as PillButton, no text.
    internal sealed class IconButton : Control
    {
        private bool hover;
        private bool pressed;
        private bool primary;
        private bool active;
        private Glyph glyph;
        private int radius = VisualTheme.RadiusChip;
        public Glyph Glyph { get { return glyph; } set { glyph = value; Invalidate(); } }
        public bool Primary { get { return primary; } set { primary = value; Invalidate(); } }
        public bool DangerHover { get; set; }
        // Toggle buttons keep a quiet fill while switched on.
        public bool Active { get { return active; } set { active = value; Invalidate(); } }
        private bool cloudTranslation;
        public bool CloudTranslation { get { return cloudTranslation; } set { cloudTranslation = value; Invalidate(); } }
        public int Radius { get { return radius; } set { radius = Math.Max(1, value); Invalidate(); } }

        public IconButton()
        {
            SetStyle(ControlStyles.StandardDoubleClick, false);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.PushButton;
            TabStop = true;
            Size = new Size(28, 28);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            if (!Enabled) { hover = false; pressed = false; }
            Invalidate();
            base.OnEnabledChanged(e);
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (Enabled && e.Button == MouseButtons.Left) { pressed = true; Invalidate(); }
            base.OnMouseDown(e);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (pressed) { pressed = false; Invalidate(); }
            base.OnMouseUp(e);
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (Enabled && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space))
            {
                e.SuppressKeyPress = true;
                OnClick(EventArgs.Empty);
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            bool hot = Enabled && hover;
            bool down = Enabled && pressed;
            bool checkSuccess = active && Glyph == Glyph.Check;
            Color fill;
            if (!Enabled) fill = VisualTheme.Field;
            else if (Primary) fill = (hot || down) ? VisualTheme.AccentHover : VisualTheme.Accent;
            else if (checkSuccess) fill = VisualTheme.SuccessFill;
            else if (cloudTranslation) fill = VisualTheme.CloudFill;
            else if (DangerHover && hot) fill = down ? Color.FromArgb(254, 226, 226) : VisualTheme.DangerFill;
            else if (active) fill = VisualTheme.AccentTint;
            else if (down) fill = VisualTheme.AccentSoft;
            else fill = hot ? VisualTheme.Hover : Color.Transparent;

            if (fill.A > 0)
            {
                using (GraphicsPath path = VisualTheme.Round(ClientRectangle, Math.Min(radius, Math.Min(Width, Height) / 2)))
                using (var brush = new SolidBrush(fill))
                {
                    e.Graphics.FillPath(brush, path);
                    if (Enabled && !Primary && active)
                    {
                        Color ringColor = checkSuccess ? Color.FromArgb(80, VisualTheme.SuccessInk) :
                            (cloudTranslation ? Color.FromArgb(120, VisualTheme.CloudInk) : Color.FromArgb(60, VisualTheme.Accent));
                        using (var ring = new Pen(ringColor))
                            e.Graphics.DrawPath(ring, path);
                    }
                }
            }
            Color ink = !Enabled ? VisualTheme.Muted :
                (Primary ? VisualTheme.Paper :
                (checkSuccess ? VisualTheme.SuccessInk :
                (DangerHover && hot ? VisualTheme.DangerInk :
                (active && !cloudTranslation ? VisualTheme.Accent : VisualTheme.Ink))));
            int icon = Math.Max(14, (int)Math.Round(Math.Min(Width, Height) * 0.58));
            var box = new Rectangle((Width - icon) / 2, (Height - icon) / 2, icon, icon);
            if (Glyph == Glyph.Translate) Glyphs.DrawTranslation(e.Graphics, box, ink, cloudTranslation);
            else Glyphs.Draw(e.Graphics, Glyph, box, ink);
        }
    }

    // macOS style switch: the track says on/off without a word.
    internal sealed class Switch : Control
    {
        private bool on;
        private bool hover;
        public bool On { get { return on; } set { on = value; Invalidate(); } }

        public Switch()
        {
            SetStyle(ControlStyles.StandardDoubleClick, false);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.CheckButton;
            TabStop = true;
            Size = new Size(38, 22);
        }

        protected override AccessibleObject CreateAccessibilityInstance()
        {
            return new SwitchAccessibleObject(this);
        }

        internal void PerformToggle()
        {
            if (Enabled) OnClick(EventArgs.Empty);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            if (!Enabled) hover = false;
            Invalidate();
            base.OnEnabledChanged(e);
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnClick(EventArgs e)
        {
            if (!Enabled) return;
            on = !on;
            Invalidate();
            base.OnClick(e);
            this.AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (Enabled && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space))
            {
                e.SuppressKeyPress = true;
                OnClick(EventArgs.Empty);
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            bool hot = Enabled && hover;
            int height = Height - 2;
            var track = new Rectangle(1, 1, Width - 2, height);
            using (GraphicsPath path = VisualTheme.Round(track, height / 2))
            using (var brush = new SolidBrush(on
                ? (hot ? VisualTheme.AccentHover : VisualTheme.Accent)
                : (hot ? VisualTheme.Muted : VisualTheme.Track)))
                e.Graphics.FillPath(brush, path);
            int pad = Math.Max(2, height / 10);
            int knob = Math.Max(4, height - pad * 2);
            int x = on ? track.Right - knob - pad : track.Left + pad;
            int y = track.Top + (height - knob) / 2;
            using (var shadow = new SolidBrush(Color.FromArgb(42, 0, 0, 0)))
                e.Graphics.FillEllipse(shadow, new Rectangle(x, y + 1, knob, knob));
            using (var white = new SolidBrush(Color.White))
                e.Graphics.FillEllipse(white, new Rectangle(x, y, knob, knob));
        }

        private sealed class SwitchAccessibleObject : ControlAccessibleObject
        {
            private readonly Switch owner;
            public SwitchAccessibleObject(Switch owner) : base(owner) { this.owner = owner; }

            public override AccessibleStates State
            {
                get
                {
                    AccessibleStates state = base.State;
                    return owner.On ? (state | AccessibleStates.Checked) : (state & ~AccessibleStates.Checked);
                }
            }

            public override void DoDefaultAction()
            {
                owner.PerformToggle();
            }
        }
    }
}



