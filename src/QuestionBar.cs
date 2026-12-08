using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AskEverywhere
{
    // Rounded floating window with hardware DWM corners and a 1px border on Windows 11.
    internal class GlassWindow : Form
    {
        protected const int ResizeBorder = 6;
        private const int WmNcCalcSize = 0x0083, WmNcHitTest = 0x0084, WmNcPaint = 0x0085, WmSizing = 0x0214;
        private const int HtClient = 1, HtLeft = 10, HtRight = 11, HtTop = 12, HtBottom = 15;
        private const int SizeTop = 3, SizeTopLeft = 4, SizeTopRight = 5;
        private readonly int radius;
        private System.Windows.Forms.Timer entranceTimer;
        private bool dwmFramed;

        protected GlassWindow(int radius)
        {
            this.radius = radius;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            BackColor = VisualTheme.Paper;
            Font = VisualTheme.BodyFont;
            KeyPreview = true;
            DoubleBuffered = true;
        }

        protected virtual bool ResizeWidth { get { return false; } }
        protected virtual bool ResizeHeight { get { return false; } }
        protected virtual void OnUserSizing() { }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                // Native edge hit tests still start the Windows sizing loop. A
                // WS_THICKFRAME also paints an unwanted grey frame during moves.
                parameters.Style &= ~0x00040000;
                parameters.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW: no taskbar/Alt+Tab entry without an owner.
                return parameters;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmNcPaint)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            // Keep the full window as client area while letting Windows run the sizing loop.
            if (ResizeWidth && m.Msg == WmNcCalcSize)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            if (ResizeWidth && m.Msg == WmSizing)
            {
                OnUserSizing();
                // A frameless window still uses native edge sizing, but enforces
                // its own minimum rectangle instead of relying on WS_THICKFRAME.
                int left = Marshal.ReadInt32(m.LParam, 0);
                int top = Marshal.ReadInt32(m.LParam, 4);
                int right = Marshal.ReadInt32(m.LParam, 8);
                int bottom = Marshal.ReadInt32(m.LParam, 12);
                int sizingEdge = m.WParam.ToInt32();
                bool clamped = false;
                if (right - left < MinimumSize.Width)
                {
                    if (sizingEdge == 1 || sizingEdge == SizeTopLeft || sizingEdge == 7)
                        left = right - MinimumSize.Width;
                    else right = left + MinimumSize.Width;
                    clamped = true;
                }
                if (ResizeHeight && bottom - top < MinimumSize.Height)
                {
                    if (sizingEdge == SizeTop || sizingEdge == SizeTopLeft || sizingEdge == SizeTopRight)
                        top = bottom - MinimumSize.Height;
                    else bottom = top + MinimumSize.Height;
                    clamped = true;
                }
                if (clamped)
                {
                    Marshal.WriteInt32(m.LParam, 0, left);
                    Marshal.WriteInt32(m.LParam, 4, top);
                    Marshal.WriteInt32(m.LParam, 8, right);
                    Marshal.WriteInt32(m.LParam, 12, bottom);
                    m.Result = new IntPtr(1);
                    return;
                }
            }
            base.WndProc(ref m);
            if (!ResizeWidth || m.Msg != WmNcHitTest || m.Result.ToInt32() != HtClient) return;

            int packed = unchecked((int)m.LParam.ToInt64());
            Point point = PointToClient(new Point(unchecked((short)packed), unchecked((short)(packed >> 16))));
            int edge = point.X < ResizeBorder ? HtLeft :
                point.X >= ClientSize.Width - ResizeBorder ? HtRight : HtClient;
            if (ResizeHeight)
            {
                int corner = edge == HtClient ? 0 : edge == HtLeft ? 1 : 2;
                if (point.Y < ResizeBorder) edge = HtTop + corner;
                else if (point.Y >= ClientSize.Height - ResizeBorder) edge = HtBottom + corner;
            }
            m.Result = new IntPtr(edge);
        }

        public void PrepareBackdrop()
        {
            Invalidate();
        }

        // Gentle 90 ms fade-in so opening the question bar or a new card feels smooth.
        public void ShowSmooth(Form owner)
        {
            if (entranceTimer != null) { entranceTimer.Stop(); entranceTimer.Dispose(); entranceTimer = null; }
            Opacity = 0.01;
            // Show(null) adopts the current active HWND as an implicit native owner.
            // Independent cards must use the parameterless overload instead.
            if (owner == null) Show();
            else Show(owner);
            Update();
            int startTick = Environment.TickCount;
            const int durationMs = 95;
            entranceTimer = new System.Windows.Forms.Timer { Interval = 15 };
            entranceTimer.Tick += (s, e) =>
            {
                int elapsed = unchecked(Environment.TickCount - startTick);
                if (elapsed < 0) elapsed = 0;
                if (IsDisposed || elapsed >= durationMs)
                {
                    entranceTimer.Stop();
                    entranceTimer.Dispose();
                    entranceTimer = null;
                    if (!IsDisposed) Opacity = 1.0;
                    return;
                }
                double t = elapsed / (double)durationMs;
                Opacity = 1.0 - (1.0 - t) * (1.0 - t);
            };
            entranceTimer.Start();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            FloatingPanel.ClearImplicitOwner(this);
            dwmFramed = VisualTheme.ApplyWindowFrame(this, radius);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            FloatingPanel.ClearImplicitOwner(this);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            dwmFramed = VisualTheme.ApplyWindowFrame(this, radius);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (var fill = new SolidBrush(BackColor))
                e.Graphics.FillRectangle(fill, ClientRectangle);
            if (!dwmFramed)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var path = VisualTheme.Round(ClientRectangle, radius))
                using (var pen = new Pen(VisualTheme.Border))
                    e.Graphics.DrawPath(pen, path);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (entranceTimer != null) { entranceTimer.Stop(); entranceTimer.Dispose(); entranceTimer = null; }
            }
            base.Dispose(disposing);
        }
    }

    // Multiline edit with a placeholder. EM_SETCUEBANNER only works for single-line
    // edits, so the cue is painted after the control's own WM_PAINT.
    internal sealed class CueTextBox : TextBox
    {
        private const int WM_PAINT = 0x000F;
        private const int WM_IME_STARTCOMPOSITION = 0x010D;
        private const int WM_IME_ENDCOMPOSITION = 0x010E;
        private string cue = "";
        private bool composing;
        private bool wasEmpty = true;
        public string Cue { get { return cue; } set { cue = value ?? ""; Invalidate(); } }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_IME_STARTCOMPOSITION) { composing = true; Invalidate(); }
            else if (m.Msg == WM_IME_ENDCOMPOSITION) { composing = false; Invalidate(); }
            base.WndProc(ref m);
            if (m.Msg != WM_PAINT || composing || TextLength > 0 || cue.Length == 0) return;
            using (Graphics g = CreateGraphics())
                TextRenderer.DrawText(g, cue, Font, new Rectangle(1, 0, Width - 1, Height), VisualTheme.Muted, VisualTheme.Paper,
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPadding |
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            // The edit draws typed characters straight away; repaint so the cue
            // disappears cleanly on single-char typing or multi-char paste and returns when empty.
            bool emptyNow = TextLength == 0;
            if (emptyNow != wasEmpty || TextLength <= 1)
            {
                wasEmpty = emptyNow;
                Invalidate();
            }
        }
    }

    // The question entry: one rounded field with the send button inside it. Answers
    // open as separate cards below it, so the bar never carries empty result space.
    internal sealed class QuestionBar : GlassWindow
    {
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        private const int EM_LINESCROLL = 0x00B6;
        private const int EM_GETFIRSTVISIBLELINE = 0x00CE;
        public const int BarWidth = 392;
        private const int MaxLines = 5;
        private readonly float dpiScale;
        private readonly int pad;
        private readonly int sidePad;
        private readonly int fieldMin;
        private readonly int sendSize;
        private readonly SurfacePanel field;
        private readonly CueTextBox question;
        private readonly LineScrollBar scroll;
        private readonly IconButton send;
        private readonly CheckBox includeFullText;
        private readonly ToolTip tips = new ToolTip();
        private readonly int lineHeight;
        private bool hasPartialSelection;
        private int S(int dip) { return VisualTheme.Scale(dip, dpiScale); }

        public QuestionBar(CapturePreviewForm preview)
            : this(preview.TopMost, () => preview.AskAsync(), preview.OnShortcut)
        {
        }

        public QuestionBar(bool topMost, Func<Task> onAsk, KeyEventHandler onShortcut) : base(VisualTheme.RadiusWindow)
        {
            dpiScale = VisualTheme.ScreenDpiScale();
            pad = S(4);
            sidePad = Math.Max(ResizeBorder, S(ResizeBorder));
            fieldMin = S(40);
            sendSize = S(30);
            int barWidth = S(BarWidth);

            Icon = VisualTheme.WindowIcon;
            Text = "AskAnywhere · 提问";
            BackColor = VisualTheme.SheetBottom;
            TopMost = topMost;
            MinimumSize = new Size(S(240), fieldMin + pad * 2);
            Size = new Size(barWidth, fieldMin + pad * 2);

            field = new SurfacePanel { Location = new Point(sidePad, pad), Radius = S(10), Fill = VisualTheme.Paper, Bordered = true };
            question = new CueTextBox {
                Multiline = true, WordWrap = true, AcceptsReturn = true,
                // No scrollbar chrome: the field grows to a few lines, then scrolls by wheel or keys.
                ScrollBars = ScrollBars.None, BorderStyle = BorderStyle.None,
                BackColor = VisualTheme.Paper, ForeColor = VisualTheme.Ink, AccessibleName = "问题",
                Font = VisualTheme.ReadingFont, Cue = "输入关于此选区的问题…"
            };
            lineHeight = TextRenderer.MeasureText("中", question.Font).Height;
            field.Controls.Add(question);
            scroll = new LineScrollBar(question, MaxLines);
            field.Controls.Add(scroll);
            send = new IconButton { Glyph = Glyph.Send, Size = new Size(sendSize, sendSize), Radius = S(8),
                Primary = true, AccessibleName = "发送" };
            send.Click += async (s, e) => { if (onAsk != null) await onAsk(); };
            field.Controls.Add(send);
            Controls.Add(field);
            includeFullText = new CheckBox {
                AutoSize = true, Visible = false, Text = "附带全文", AccessibleName = "附带全文",
                Font = VisualTheme.CaptionFont, ForeColor = VisualTheme.Muted, BackColor = VisualTheme.SheetBottom
            };
            includeFullText.CheckedChanged += (s, e) =>
                includeFullText.ForeColor = includeFullText.Checked ? VisualTheme.Ink : VisualTheme.Muted;
            Controls.Add(includeFullText);
            tips.SetToolTip(send, "发送 · Enter");
            tips.SetToolTip(includeFullText, "发送所选片段时，也发送来源卡片的全部文字");
            VisualTheme.StyleToolTip(tips);

            question.GotFocus += (s, e) => field.FocusedRing = true;
            question.LostFocus += (s, e) => field.FocusedRing = false;
            // Clicking the field's padding puts the caret in the text, the glass rim drags.
            field.MouseDown += (s, e) => question.Focus();
            VisualTheme.AllowDrag(this, this);
            question.TextChanged += (s, e) => LayoutField();
            KeyDown += async (s, e) =>
            {
                // Enter sends, Shift+Enter starts a new line. IME composition keeps its own Enter.
                if (e.KeyCode == Keys.Enter && !e.Shift && !e.Control && !e.Alt)
                {
                    e.SuppressKeyPress = true;
                    if (onAsk != null) await onAsk();
                    return;
                }
                if (onShortcut != null) onShortcut(s, e);
            };
            LayoutField();
        }

        public string Question { get { return question.Text; } }
        public string Cue { get { return question.Cue; } set { question.Cue = value; } }
        public bool HasSelectedText { get { return question.Focused && question.SelectionLength > 0; } }
        public bool IncludeFullText { get { return hasPartialSelection && includeFullText.Checked; } }
        public bool Busy
        {
            get { return !send.Enabled; }
            set { send.Enabled = includeFullText.Enabled = !value; }
        }

        protected override bool ResizeWidth { get { return true; } }

        protected override void OnSizeChanged(EventArgs e)
        {
            if (field != null && field.Width != ClientSize.Width - sidePad * 2)
                LayoutField();
            base.OnSizeChanged(e);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            if (!Visible && includeFullText != null) ResetFullText();
            base.OnVisibleChanged(e);
        }

        public void SetTextScope(bool partialSelection)
        {
            ResetFullText();
            if (hasPartialSelection == partialSelection) return;
            hasPartialSelection = partialSelection;
            includeFullText.Visible = partialSelection;
            LayoutField();
        }

        public void ResetFullText()
        {
            includeFullText.Checked = false;
        }

        public void ClearQuestion()
        {
            question.Clear();
        }

        public void FocusInput()
        {
            Activate();
            question.Focus();
        }

        private void LayoutField()
        {
            int width = ClientSize.Width - sidePad * 2;
            int left = S(12);
            int rightGap = S(12);
            int textWidth = width - left - sendSize - rightGap;
            question.Width = textWidth;
            int totalLines = CountWrappedLines();
            if (totalLines > MaxLines)
            {
                textWidth -= scroll.Width + S(4);
                question.Width = textWidth;
                totalLines = CountWrappedLines();
            }
            int lines = Math.Min(MaxLines, totalLines);
            int textHeight = lines * lineHeight;
            int fieldHeight = Math.Max(fieldMin, textHeight + S(18));
            bool grew = question.Height != textHeight;
            question.Bounds = new Rectangle(left, (fieldHeight - textHeight) / 2, textWidth, textHeight);
            // The button sits on the last line, the way chat inputs keep it reachable.
            int sendInset = S(5);
            send.Location = new Point(width - sendSize - sendInset, fieldHeight - sendSize - sendInset);
            scroll.Bounds = new Rectangle(send.Left - scroll.Width - S(2), question.Top, scroll.Width, textHeight);
            scroll.UpdateLines(totalLines);
            field.Size = new Size(width, fieldHeight);
            includeFullText.Location = new Point(sidePad + left, field.Bottom + S(2));
            int height = fieldHeight + pad * 2;
            if (hasPartialSelection) height += includeFullText.PreferredSize.Height + S(4);
            if (Height != height) Height = height;
            // A one-line edit scrolls its first line away when the text wraps; once the
            // field has grown to fit, bring that line back.
            if (grew && question.IsHandleCreated && totalLines <= MaxLines)
            {
                SendMessage(question.Handle, EM_LINESCROLL, IntPtr.Zero, new IntPtr(-MaxLines * 4));
                question.ScrollToCaret();
            }
        }

        private int CountWrappedLines()
        {
            return question.IsHandleCreated && question.TextLength > 0
                ? Math.Max(1, question.GetLineFromCharIndex(question.TextLength) + 1)
                : 1;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tips.Dispose();
            base.Dispose(disposing);
        }
    }

    // Line-based themed pill scrollbar for a standard multiline TextBox once it
    // exceeds its maximum auto-expand line count.
    internal sealed class LineScrollBar : Control
    {
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        private const int EM_LINESCROLL = 0x00B6;
        private const int EM_GETFIRSTVISIBLELINE = 0x00CE;
        private readonly TextBox target;
        private readonly int visibleLines;
        private int totalLines = 1;
        private bool hover;
        private bool dragging;
        private int dragStartY;
        private int dragStartLine;
        private int wheelRemainder;

        public LineScrollBar(TextBox target, int visibleLines)
        {
            this.target = target;
            this.visibleLines = visibleLines;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            TabStop = false;
            Width = VisualTheme.Scale(6, VisualTheme.ScreenDpiScale());
            Visible = false;
            target.MouseWheel += (s, e) => HandleWheel(e.Delta);
            target.KeyUp += (s, e) => Invalidate();
            target.MouseUp += (s, e) => Invalidate();
        }

        private void HandleWheel(int delta)
        {
            wheelRemainder += delta;
            int lines = -(wheelRemainder / 40);
            wheelRemainder %= 40;
            if (lines != 0) ScrollLines(lines);
        }

        private int MaxFirstLine { get { return Math.Max(0, totalLines - visibleLines); } }

        private int FirstLine
        {
            get
            {
                if (!target.IsHandleCreated) return 0;
                return Math.Max(0, Math.Min(MaxFirstLine, SendMessage(target.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero).ToInt32()));
            }
        }

        public void UpdateLines(int lines)
        {
            totalLines = Math.Max(1, lines);
            bool needed = totalLines > visibleLines;
            if (Visible != needed) Visible = needed;
            if (needed) Invalidate();
        }

        private void ScrollToLine(int line)
        {
            if (!target.IsHandleCreated || MaxFirstLine <= 0) return;
            int targetLine = Math.Max(0, Math.Min(MaxFirstLine, line));
            int current = SendMessage(target.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero).ToInt32();
            int delta = targetLine - current;
            if (delta != 0) SendMessage(target.Handle, EM_LINESCROLL, IntPtr.Zero, new IntPtr(delta));
            Invalidate();
        }

        private void ScrollLines(int delta)
        {
            if (MaxFirstLine <= 0 || delta == 0) return;
            ScrollToLine(FirstLine + delta);
        }

        private Rectangle ThumbBounds()
        {
            int trackHeight = Math.Max(1, Height);
            int max = MaxFirstLine;
            if (max <= 0) return new Rectangle(0, 0, Width, trackHeight);
            int thumbHeight = Math.Max(18, Math.Min(trackHeight, (int)Math.Round((double)visibleLines / totalLines * trackHeight)));
            int travel = Math.Max(0, trackHeight - thumbHeight);
            int top = travel == 0 ? 0 : (int)Math.Round((double)FirstLine / max * travel);
            return new Rectangle(0, top, Width, thumbHeight);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); HandleWheel(e.Delta); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || MaxFirstLine <= 0) return;
            Rectangle thumb = ThumbBounds();
            if (!thumb.Contains(e.Location))
            {
                int travel = Math.Max(1, Height - thumb.Height);
                double ratio = (e.Y - thumb.Height / 2.0) / travel;
                ScrollToLine((int)Math.Round(ratio * MaxFirstLine));
            }
            dragging = true;
            dragStartY = e.Y;
            dragStartLine = FirstLine;
            Capture = true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;
            Rectangle thumb = ThumbBounds();
            int travel = Math.Max(1, Height - thumb.Height);
            ScrollToLine(dragStartLine + (int)Math.Round((double)(e.Y - dragStartY) / travel * MaxFirstLine));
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
            if (MaxFirstLine <= 0) return;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            Rectangle thumb = ThumbBounds();
            Color color = dragging ? VisualTheme.Graphite : (hover ? VisualTheme.Muted : VisualTheme.Track);
            using (var path = VisualTheme.Round(thumb, Width / 2))
            using (var brush = new SolidBrush(color))
                e.Graphics.FillPath(brush, path);
        }
    }
}

