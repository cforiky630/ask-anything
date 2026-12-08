using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AskEverywhere
{
    // One placement rule for every floating surface: under its anchor, above it when the
    // screen runs out, otherwise pinned inside the work area. Panels never jump beside the
    // anchor - landing next to the frame reads as a different window instead of a
    // continuation of the one that opened it.
    internal static class FloatingPanel
    {
        public const int Edge = 8;
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetFocus();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowOwner(IntPtr window, int index, IntPtr owner);

        public static void ClearImplicitOwner(Form window)
        {
            // ShowInTaskbar=false can attach independent forms to a shared hidden
            // HWND. Unpinning one then changes its siblings' native topmost band.
            if (window.IsHandleCreated && window.Owner == null && GetWindow(window.Handle, 4) != IntPtr.Zero)
                SetWindowOwner(window.Handle, -8, IntPtr.Zero);
        }

        public static void SetTopMost(Form window, bool value)
        {
            ClearImplicitOwner(window);
            if (window.TopMost == value) return;
            IntPtr foreground = GetForegroundWindow();
            IntPtr focus = GetFocus();
            window.TopMost = value;
            // Framework 4.x activates even a passive card when TopMost changes.
            // Restore the original input target synchronously, without pumping
            // messages or bringing any unrelated application group forward.
            if (foreground != IntPtr.Zero && GetForegroundWindow() != foreground && IsWindow(foreground))
            {
                if (SetForegroundWindow(foreground) && focus != IntPtr.Zero && IsWindow(focus) && GetAncestor(focus, 2) == foreground)
                    SetFocus(focus);
            }
        }

        public static Point UnderOrAbove(Rectangle anchor, int width, int height, int minimumRoom,
            Rectangle work, int gap, int preferredX)
        {
            int x = Clamp(preferredX, work.Left + Edge, Math.Max(work.Left + Edge, work.Right - width - Edge));
            int below = anchor.Bottom + gap;
            if (below + Math.Max(minimumRoom, height) <= work.Bottom) return new Point(x, below);
            int above = anchor.Top - height - gap;
            if (above >= work.Top) return new Point(x, above);
            // Neither side has room: stay under the anchor and let the caller cap the height.
            return new Point(x, Math.Min(below, Math.Max(work.Top, work.Bottom - Math.Max(height, 24))));
        }

        public static int Clamp(int value, int minimum, int maximum)
        {
            if (maximum < minimum) return minimum;
            return value < minimum ? minimum : (value > maximum ? maximum : value);
        }
    }

    internal static class VisualTheme
    {
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("dwmapi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWCP_ROUND = 2;
        private delegate bool ThreadWindowVisitor(IntPtr window, IntPtr parameter);
        [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, ThreadWindowVisitor visitor, IntPtr parameter);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int count);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLong(IntPtr window, int index, IntPtr value);
        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] private static extern IntPtr GetClassLong(IntPtr window, int index);
        [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")] private static extern IntPtr SetClassLong(IntPtr window, int index, IntPtr value);
        [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [StructLayout(LayoutKind.Sequential)]
        private struct TipInfo
        {
            public uint Size, Flags;
            public IntPtr Window, Id;
            public int Left, Top, Right, Bottom;
            public IntPtr Instance, Text, Data, Reserved;
        }

        // Crisp neutral-zinc palette on pure white surfaces.
        public static readonly Color Ink = Color.FromArgb(24, 24, 27);
        public static readonly Color Muted = Color.FromArgb(113, 113, 122);
        public static readonly Color Graphite = Color.FromArgb(24, 24, 27);
        public static readonly Color GraphiteHover = Color.FromArgb(63, 63, 70);
        public static readonly Color AccentSoft = Color.FromArgb(236, 236, 240);
        public static readonly Color Surface = Color.FromArgb(244, 244, 246);
        public static readonly Color Paper = Color.FromArgb(255, 255, 255);
        public static readonly Color Field = Color.FromArgb(244, 244, 246);
        public static readonly Color Hover = Color.FromArgb(232, 232, 236);
        public static readonly Color Track = Color.FromArgb(212, 212, 216);
        public static readonly Color Border = Color.FromArgb(20, 24, 24, 27);
        // The light sheet used by the floating strips (toolbar, colour palette).
        public static readonly Color SheetTop = Color.FromArgb(255, 255, 255);
        public static readonly Color SheetBottom = Color.FromArgb(248, 250, 252);
        public static readonly Color CloudFill = Color.FromArgb(255, 244, 218);
        public static readonly Color CloudInk = Color.FromArgb(161, 104, 20);
        public static readonly Color SelectionShade = Color.FromArgb(100, 12, 12, 14);
        public static readonly Color SelectionEdge = Color.FromArgb(59, 130, 246);
        public static readonly Color SelectionHoverEdge = Color.FromArgb(0, 174, 255);
        public static readonly Color SelectionHoverInner = Color.FromArgb(205, 255, 255, 255);
        public static readonly Color Accent = Color.FromArgb(37, 99, 235);
        public static readonly Color AccentHover = Color.FromArgb(29, 78, 216);
        public static readonly Color AccentTint = Color.FromArgb(239, 246, 255);
        public static readonly Color AccentRing = Color.FromArgb(147, 197, 253);
        public static readonly Color Success = Color.FromArgb(16, 185, 129);
        public static readonly Color SuccessFill = Color.FromArgb(236, 253, 245);
        public static readonly Color SuccessInk = Color.FromArgb(4, 120, 87);
        public static readonly Color Warning = Color.FromArgb(245, 158, 11);
        public static readonly Color WarningFill = Color.FromArgb(255, 251, 235);
        public static readonly Color WarningInk = Color.FromArgb(180, 83, 9);
        public static readonly Color Danger = Color.FromArgb(239, 68, 68);
        public static readonly Color DangerFill = Color.FromArgb(254, 242, 242);
        public static readonly Color DangerInk = Color.FromArgb(185, 28, 28);
        public static readonly Color BorderStrong = Color.FromArgb(42, 24, 24, 27);

        public static float ScreenDpiScale()
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                return Math.Max(1f, g.DpiX / 96f);
        }

        public static int Scale(int dip, float scale)
        {
            return (int)Math.Round(dip * scale);
        }

        // One type scale for the whole app. Every label, HUD readout and tooltip uses one
        // of these, so nothing ends up visibly larger than its neighbours.
        public static readonly Font CaptionFont = new Font("Microsoft YaHei UI", 8.25f);
        public static readonly Font BodyFont = new Font("Microsoft YaHei UI", 9f);
        // Long-form reading text (answers, OCR output, question input).
        public static readonly Font ReadingFont = new Font("Microsoft YaHei UI", 9.5f);
        public static readonly Font EmphasisFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
        public static readonly Font TitleFont = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold);
        // The overlay HUD sits on screenshots, where a compact face reads better.
        public static readonly Font HudFont = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);

        // WinForms tooltips use the system message font, which at 125-150% scaling looks
        // much bigger than the app's own text. Owner drawing keeps them on the scale.
        public static void StyleToolTip(ToolTip tip)
        {
            if (tip == null) return;
            tip.OwnerDraw = true;
            tip.BackColor = Paper;
            tip.ForeColor = GraphiteHover;
            const TextFormatFlags measureFlags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            tip.Popup += delegate(object sender, PopupEventArgs e)
            {
                string caption = tip.GetToolTip(e.AssociatedControl) ?? "";
                float scale = ScreenDpiScale();
                Size text = TextRenderer.MeasureText(caption, CaptionFont, Size.Empty, measureFlags);
                e.ToolTipSize = new Size(
                    Math.Max(Scale(24, scale), Math.Min(Scale(440, scale), text.Width + Scale(18, scale))),
                    Math.Max(Scale(22, scale), text.Height + Scale(10, scale)));
                RoundToolTipFor(e.AssociatedControl, e.ToolTipSize);
            };
            tip.Draw += delegate(object sender, DrawToolTipEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                Rectangle bounds = new Rectangle(Point.Empty, e.Bounds.Size);
                g.Clear(Paper);
                using (GraphicsPath path = Round(bounds, 5))
                using (var fill = new SolidBrush(Paper))
                using (var edge = new Pen(BorderStrong))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(edge, path);
                }
                TextRenderer.DrawText(g, e.ToolTipText ?? "", CaptionFont, bounds, GraphiteHover, Paper,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            };
        }

        private static bool IsToolTip(IntPtr window)
        {
            if (window == IntPtr.Zero) return false;
            var name = new System.Text.StringBuilder(64);
            GetClassName(window, name, name.Capacity);
            return name.ToString().IndexOf("tooltips_class32", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void RoundToolTipFor(Control control, Size size)
        {
            if (control == null || !control.IsHandleCreated) return;
            EnumThreadWindows(GetCurrentThreadId(), delegate(IntPtr window, IntPtr ignored)
            {
                if (!IsToolTip(window)) return true;
                int bytes = Marshal.SizeOf(typeof(TipInfo));
                IntPtr buffer = Marshal.AllocHGlobal(bytes);
                try
                {
                    for (int at = 0; at < bytes; at++) Marshal.WriteByte(buffer, at, 0);
                    Marshal.WriteInt32(buffer, bytes);
                    if (SendMessage(window, 0x043B, IntPtr.Zero, buffer) != IntPtr.Zero)
                    {
                        var info = (TipInfo)Marshal.PtrToStructure(buffer, typeof(TipInfo));
                        if (info.Id == control.Handle) RoundToolTipWindow(window, size);
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
                return true;
            }, IntPtr.Zero);
        }

        private static void RoundToolTipWindow(IntPtr window, Size size)
        {
            if (size.Width < 1 || size.Height < 1) return;
            long style = GetWindowLong(window, -16).ToInt64();
            long extended = GetWindowLong(window, -20).ToInt64();
            long plain = style & ~0x00800000L;
            long flat = extended & ~(0x100L | 0x200L | 0x20000L);
            if (plain != style) SetWindowLong(window, -16, new IntPtr(plain));
            if (flat != extended) SetWindowLong(window, -20, new IntPtr(flat));
            long classStyle = GetClassLong(window, -26).ToInt64();
            if ((classStyle & 0x20000) != 0) SetClassLong(window, -26, new IntPtr(classStyle & ~0x20000L));
            int corner = Scale(10, ScreenDpiScale());
            IntPtr region = CreateRoundRectRgn(0, 0, size.Width, size.Height, corner, corner);
            if (region != IntPtr.Zero && SetWindowRgn(window, region, false) == 0) DeleteObject(region);
        }
        public const int RadiusWindow = 12;
        public const int RadiusCard = 10;
        public const int RadiusField = 8;
        public const int RadiusChip = 6;
        private static readonly object fontGate = new object();
        private static readonly Dictionary<string, Font> labelFontCache = new Dictionary<string, Font>(StringComparer.Ordinal);

        public static GraphicsPath Round(Rectangle bounds, int radius)
        {
            var path = new GraphicsPath();
            Rectangle r = new Rectangle(bounds.X, bounds.Y, Math.Max(1, bounds.Width - 1), Math.Max(1, bounds.Height - 1));
            if (r.Width < 3 || r.Height < 3 || radius <= 0)
            {
                path.AddRectangle(r);
                return path;
            }
            int diameter = Math.Max(2, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            path.AddArc(r.Left, r.Top, diameter, diameter, 180, 90);
            path.AddArc(r.Right - diameter, r.Top, diameter, diameter, 270, 90);
            path.AddArc(r.Right - diameter, r.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(r.Left, r.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        // Prefer Windows 11 DWM hardware-antialiased rounded corners and 1px native border;
        // fall back to GDI Region only when DWM corner attributes are unsupported.
        public static bool ApplyWindowFrame(Control control, int radius)
        {
            if (control.IsHandleCreated)
            {
                try
                {
                    int pref = DWMWCP_ROUND;
                    int hr = DwmSetWindowAttribute(control.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
                    if (hr == 0)
                    {
                        // COLORREF 0x00BBGGRR -> subtle zinc border #E4E4E7 (R=228, G=228, B=231)
                        int borderColor = (231 << 16) | (228 << 8) | 228;
                        DwmSetWindowAttribute(control.Handle, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
                        if (control.Region != null)
                        {
                            Region old = control.Region;
                            control.Region = null;
                            old.Dispose();
                        }
                        return true;
                    }
                }
                catch { }
            }
            RoundWindow(control, radius);
            return false;
        }

        public static void RoundWindow(Control control, int radius)
        {
            if (control.Width < radius * 2 || control.Height < radius * 2) return;
            using (GraphicsPath path = Round(control.ClientRectangle, radius))
            {
                Region old = control.Region;
                control.Region = new Region(path);
                if (old != null) old.Dispose();
            }
        }

        private static Font CachedLabelFont(float size, bool bold)
        {
            string key = size.ToString("R", CultureInfo.InvariantCulture) + (bold ? "|B" : "|R");
            lock (fontGate)
            {
                Font cached;
                if (!labelFontCache.TryGetValue(key, out cached))
                {
                    cached = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
                    labelFontCache[key] = cached;
                }
                return cached;
            }
        }

        internal static Color ResolveSurfaceColor(Control control)
        {
            for (Control cur = control != null ? control.Parent : null; cur != null; cur = cur.Parent)
            {
                SurfacePanel panel = cur as SurfacePanel;
                if (panel != null && panel.Fill.A == 255) return panel.Fill;
                if (cur.BackColor.A == 255) return cur.BackColor;
            }
            return Paper;
        }

        public static Label Label(string text, int x, int y, int width, int height, float size, Color color, bool bold)
        {
            return new CrispLabel {
                Text = text, Location = new Point(x, y), Size = new Size(width, height),
                ForeColor = color, BackColor = Color.Transparent,
                Font = CachedLabelFont(size, bold),
                TextAlign = ContentAlignment.MiddleLeft
            };
        }

        private sealed class CrispLabel : Label
        {
            public CrispLabel() { SetStyle(ControlStyles.StandardDoubleClick, false); }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
                if (AutoEllipsis) flags |= TextFormatFlags.EndEllipsis;
                if (TextAlign == ContentAlignment.MiddleRight) flags |= TextFormatFlags.Right;
                else if (TextAlign == ContentAlignment.MiddleCenter) flags |= TextFormatFlags.HorizontalCenter;
                Color bg = ResolveSurfaceColor(this);
                TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor, bg, flags);
            }
        }

        public static void AllowDrag(Control handle, Form window, Action onDrag = null)
        {
            Point start = Point.Empty;
            bool down = false;
            handle.MouseDown += (s, e) => {
                if (e.Button != MouseButtons.Left) return;
                start = handle.PointToScreen(e.Location);
                down = true;
            };
            handle.MouseMove += (s, e) => {
                if (!down || (e.Button & MouseButtons.Left) == 0) { down = false; return; }
                Point cur = handle.PointToScreen(e.Location);
                if (Math.Abs(cur.X - start.X) <= 3 && Math.Abs(cur.Y - start.Y) <= 3) return;
                down = false;
                if (onDrag != null) onDrag();
                ReleaseCapture();
                SendMessage(window.Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
            };
            handle.MouseUp += (s, e) => down = false;
        }

        public static ContextMenuStrip CreateMenu()
        {
            var menu = new ContextMenuStrip {
                ShowImageMargin = false,
                BackColor = Paper,
                ForeColor = Ink,
                Font = VisualTheme.BodyFont,
                Padding = new Padding(6, 6, 6, 6),
                Renderer = new ThemedMenuRenderer()
            };
            menu.HandleCreated += (s, e) => ApplyWindowFrame(menu, 8);
            menu.SizeChanged += (s, e) => ApplyWindowFrame(menu, 8);
            return menu;
        }

        private sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
        {
            public ThemedMenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                using (var brush = new SolidBrush(Paper))
                    e.Graphics.FillRectangle(brush, e.AffectedBounds);
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Rectangle rect = new Rectangle(0, 0, e.ToolStrip.Width, e.ToolStrip.Height);
                using (GraphicsPath path = Round(rect, 10))
                using (var pen = new Pen(BorderStrong))
                    e.Graphics.DrawPath(pen, path);
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if (!e.Item.Selected || !e.Item.Enabled) return;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Rectangle box = new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2);
                using (GraphicsPath path = Round(box, 6))
                using (var fill = new SolidBrush(Hover))
                    e.Graphics.FillPath(fill, path);
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                string raw = e.Text ?? "";
                int split = raw.IndexOf("  ", StringComparison.Ordinal);
                Rectangle bounds = new Rectangle(10, 0, e.Item.Width - 20, e.Item.Height);
                Color mainColor = e.Item.Enabled ? Ink : Muted;
                if (split < 0)
                {
                    TextRenderer.DrawText(e.Graphics, raw, e.TextFont, bounds, mainColor,
                        TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    return;
                }
                string label = raw.Substring(0, split).TrimEnd();
                string shortcut = raw.Substring(split).TrimStart();
                TextRenderer.DrawText(e.Graphics, label, e.TextFont, bounds, mainColor,
                    TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(e.Graphics, shortcut, e.TextFont, bounds, Muted,
                    TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPrefix);
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                int y = e.Item.Height / 2;
                using (var pen = new Pen(Field))
                    e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
            }
        }

        private sealed class MenuColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground { get { return Paper; } }
            public override Color MenuBorder { get { return Track; } }
            public override Color MenuItemBorder { get { return Hover; } }
            public override Color MenuItemSelected { get { return Hover; } }
            public override Color SeparatorDark { get { return Field; } }
            public override Color SeparatorLight { get { return Paper; } }
        }

        // Window icons share an immutable process-lifetime copy. The tray owns
        // an independent small icon and disposes it at shutdown.
        private static Icon windowIcon;
        public static Icon WindowIcon
        {
            get { return windowIcon ?? (windowIcon = LoadBrandIcon("App", SystemInformation.IconSize)); }
        }

        public static Icon CreateAppIcon()
        {
            return LoadBrandIcon("Tray", SystemInformation.SmallIconSize);
        }

        private static Icon LoadBrandIcon(string kind, Size size)
        {
            using (var stream = typeof(VisualTheme).Assembly.GetManifestResourceStream("AskAnywhere." + kind + ".ico"))
            using (var icon = new Icon(stream, size)) return (Icon)icon.Clone();
        }
    }

    internal sealed class PillButton : Control
    {
        private bool hover;
        private bool pressed;
        private bool primary;
        private int radius = VisualTheme.RadiusChip;
        public bool Primary { get { return primary; } set { primary = value; Invalidate(); } }
        public bool Bordered { get; set; }
        // Rounded rectangle by default; set to half the height for a capsule.
        public int Radius { get { return radius; } set { radius = Math.Max(1, value); Invalidate(); } }

        public PillButton()
        {
            SetStyle(ControlStyles.StandardDoubleClick, false);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            ForeColor = VisualTheme.Ink;
            Font = VisualTheme.BodyFont;
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.PushButton;
            TabStop = true;
            Size = new Size(90, 34);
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
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            bool hot = Enabled && hover;
            Color surface = VisualTheme.ResolveSurfaceColor(this);
            Color fill = !Enabled ? VisualTheme.Field : (Primary ? VisualTheme.Paper : (pressed ? VisualTheme.AccentSoft : (hot ? VisualTheme.Hover : Color.Transparent)));
            using (GraphicsPath path = VisualTheme.Round(ClientRectangle, Math.Min(radius, Math.Min(Width, Height) / 2)))
            using (var brush = new SolidBrush(fill))
            using (var strongLine = new Pen(VisualTheme.BorderStrong))
            using (var line = new Pen(VisualTheme.Border))
            {
                e.Graphics.FillPath(brush, path);
                if (Primary || !Enabled) e.Graphics.DrawPath(strongLine, path);
                else if (Bordered || hot) e.Graphics.DrawPath(line, path);
            }
            Color bg = !Enabled ? VisualTheme.Field : (Primary ? VisualTheme.Paper : (pressed ? VisualTheme.AccentSoft : (hot ? VisualTheme.Hover : surface)));
            Color fg = !Enabled ? VisualTheme.Track : (Primary ? VisualTheme.Ink : (hot ? VisualTheme.Ink : VisualTheme.Muted));
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, fg, bg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    // Minimal pill scrollbar painted in the theme's neutral palette, paired with a
    // RichTextBox whose native scrollbar chrome is turned off.
    internal sealed class ThemedScrollBar : Control
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ScrollPoint { public int X, Y; }
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, ref ScrollPoint point);
        private const int EM_GETSCROLLPOS = 0x04DD;
        private const int EM_SETSCROLLPOS = 0x04DE;
        private const int MinThumb = 24;
        private readonly RichTextBox target;
        private readonly Timer syncTimer = new Timer { Interval = 30 };
        private int contentHeight;
        private int offset;
        private bool hover;
        private bool dragging;
        private int dragStartY;
        private int dragStartOffset;

        public ThemedScrollBar(RichTextBox target)
        {
            this.target = target;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            TabStop = false;
            Width = 8;
            Visible = false;
            target.MouseWheel += OnTargetWheel;
            target.KeyUp += (s, e) => SyncFromTarget();
            target.MouseUp += (s, e) => SyncFromTarget();
            target.VScroll += (s, e) => SyncFromTarget();
            syncTimer.Tick += (s, e) =>
            {
                if (!Visible || !target.IsHandleCreated) { syncTimer.Stop(); return; }
                // Drag-selecting past the bottom edge scrolls natively without raising VScroll.
                if ((MouseButtons & MouseButtons.Left) != 0 && target.Focused) SyncFromTarget();
                else syncTimer.Stop();
            };
            target.MouseDown += (s, e) => { if (Visible) syncTimer.Start(); };
        }

        public int MaximumScroll { get { return Math.Max(0, contentHeight - target.Height); } }

        public void UpdateMetrics(int content, bool stickToBottom = false)
        {
            contentHeight = Math.Max(0, content);
            int max = MaximumScroll;
            bool needed = max > 2;
            if (Visible != needed) Visible = needed;
            if (!needed)
            {
                if (offset != 0) SetScroll(0);
                return;
            }
            if (stickToBottom) SetScroll(max);
            else SetScroll(Math.Min(offset, max));
            Invalidate();
        }

        public void ScrollBy(int deltaPixels)
        {
            if (MaximumScroll <= 0) return;
            SetScroll(offset + deltaPixels);
        }

        public void SyncFromTarget()
        {
            if (!target.IsHandleCreated || MaximumScroll <= 0) return;
            ScrollPoint pt = new ScrollPoint();
            SendMessage(target.Handle, EM_GETSCROLLPOS, IntPtr.Zero, ref pt);
            int clamped = Math.Max(0, Math.Min(MaximumScroll, pt.Y));
            if (pt.Y > MaximumScroll)
            {
                pt.Y = clamped;
                SendMessage(target.Handle, EM_SETSCROLLPOS, IntPtr.Zero, ref pt);
            }
            if (offset != clamped)
            {
                offset = clamped;
                Invalidate();
            }
        }

        public void SetScroll(int value)
        {
            int max = MaximumScroll;
            int next = Math.Max(0, Math.Min(max, value));
            offset = next;
            if (target.IsHandleCreated)
            {
                ScrollPoint pt = new ScrollPoint { X = 0, Y = next };
                SendMessage(target.Handle, EM_SETSCROLLPOS, IntPtr.Zero, ref pt);
            }
            Invalidate();
        }

        private void OnTargetWheel(object sender, MouseEventArgs e)
        {
            if (MaximumScroll <= 0 || e.Delta == 0) return;
            HandledMouseEventArgs handled = e as HandledMouseEventArgs;
            if (handled != null) handled.Handled = true;
            SetScroll(offset - e.Delta * 48 / 120);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            OnTargetWheel(this, e);
        }

        private Rectangle ThumbBounds()
        {
            int trackHeight = Math.Max(1, Height - 4);
            int max = MaximumScroll;
            if (max <= 0 || contentHeight <= 0) return new Rectangle(1, 2, Width - 2, trackHeight);
            int thumbHeight = Math.Max(MinThumb, Math.Min(trackHeight, (int)Math.Round((double)target.Height / contentHeight * trackHeight)));
            int travel = Math.Max(0, trackHeight - thumbHeight);
            int top = 2 + (travel == 0 ? 0 : (int)Math.Round((double)offset / max * travel));
            return new Rectangle(1, top, Width - 2, thumbHeight);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || MaximumScroll <= 0) return;
            Rectangle thumb = ThumbBounds();
            if (!thumb.Contains(e.Location))
            {
                // Click on the track jumps the thumb center to the pointer, then drags.
                int trackHeight = Math.Max(1, Height - 4);
                int travel = Math.Max(1, trackHeight - thumb.Height);
                double ratio = (e.Y - 2 - thumb.Height / 2.0) / travel;
                SetScroll((int)Math.Round(ratio * MaximumScroll));
                thumb = ThumbBounds();
            }
            dragging = true;
            dragStartY = e.Y;
            dragStartOffset = offset;
            Capture = true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;
            Rectangle thumb = ThumbBounds();
            int travel = Math.Max(1, Height - 4 - thumb.Height);
            int deltaY = e.Y - dragStartY;
            SetScroll(dragStartOffset + (int)Math.Round((double)deltaY / travel * MaximumScroll));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging) return;
            dragging = false;
            Capture = false;
            Invalidate();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && dragging) { dragging = false; Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (MaximumScroll <= 0) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle track = new Rectangle(1, 2, Width - 2, Math.Max(4, Height - 4));
            if (hover || dragging)
            {
                using (GraphicsPath trackPath = VisualTheme.Round(track, track.Width / 2))
                using (var trackBrush = new SolidBrush(VisualTheme.Field))
                    e.Graphics.FillPath(trackBrush, trackPath);
            }
            Rectangle thumb = ThumbBounds();
            Color thumbColor = dragging ? VisualTheme.Graphite : (hover ? VisualTheme.Muted : VisualTheme.Track);
            using (GraphicsPath thumbPath = VisualTheme.Round(thumb, thumb.Width / 2))
            using (var thumbBrush = new SolidBrush(thumbColor))
                e.Graphics.FillPath(thumbBrush, thumbPath);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) syncTimer.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class SurfacePanel : Panel
    {
        private bool focusedRing;
        public int Radius { get; set; }
        public Color Fill { get; set; }
        public bool Bordered { get; set; }
        public bool FocusedRing
        {
            get { return focusedRing; }
            set { if (focusedRing == value) return; focusedRing = value; Invalidate(); }
        }
        public SurfacePanel()
        {
            SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Color.Transparent;
            Fill = VisualTheme.Field;
            Radius = VisualTheme.RadiusCard;
            Bordered = true;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = VisualTheme.Round(ClientRectangle, Radius))
            using (var fill = new SolidBrush(Fill))
            {
                e.Graphics.FillPath(fill, path);
                if (focusedRing)
                {
                    Rectangle ringRect = Width > 4 && Height > 4 ? Rectangle.Inflate(ClientRectangle, -1, -1) : ClientRectangle;
                    using (GraphicsPath ringPath = VisualTheme.Round(ringRect, Math.Max(1, Radius - 1)))
                    using (var ringPen = new Pen(VisualTheme.AccentRing, 1.5f))
                        e.Graphics.DrawPath(ringPen, ringPath);
                }
                else if (Bordered)
                {
                    using (var line = new Pen(VisualTheme.Border))
                        e.Graphics.DrawPath(line, path);
                }
            }
        }
    }
}







