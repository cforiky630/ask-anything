using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AskEverywhere
{
    internal enum ResultKind { Answer, Extraction }

    // One answer (or one OCR result) per card. A card sits under the question bar and
    // follows the preview until it is detached, by its button or by dragging it away.
    // Detached cards no longer belong to the preview, so they outlive it. Only the
    // close button dismisses a card; clicking elsewhere never does.
    internal sealed class ResultCard : GlassWindow
    {
        private static string CopyTipText() { return "复制 · " + AppPreferences.FormatCompact(ShortcutAction.Copy); }
        private readonly Action shortcutsChangedHandler;
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        private const int WM_VSCROLL = 0x0115, SB_TOP = 6;
        public const int CardWidth = QuestionBar.BarWidth;
        private const int Header = 40;
        private const int Inset = 8;
        private const int BodyPad = 6;
        private const int StatusHeight = 20;
        private const int MinCardWidth = 256;
        private readonly KeyEventHandler forward;
        private readonly Action openQuestion;
        private readonly float dpiScale;
        private readonly int headerHeight;
        private readonly int statusHeight;
        private readonly int inset;
        private readonly int bodyPad;
        private readonly int buttonSize;
        private readonly int buttonStep;
        private int S(int dip) { return VisualTheme.Scale(dip, dpiScale); }
        private readonly Label title;
        private readonly IconButton ask;
        private readonly IconButton translate;
        private bool cloudTranslation, cachedFallback, cachedCloudMode;
        public Action ConfigureCloud { get; set; }
        public bool CloudTranslation
        {
            get { return cloudTranslation; }
            set
            {
                if (cloudTranslation == value || Busy) return;
                cloudTranslation = value;
                UpdateTranslateButton();
            }
        }
        private readonly IconButton pin;
        private readonly IconButton detach;
        private readonly IconButton copy;
        private readonly IconButton close;
        private readonly SurfacePanel body;
        private readonly RichTextBox view;
        private readonly MarkdownView answer;
        private readonly ThemedScrollBar scroll;
        private readonly Label status;
        private readonly ToolTip tips = new ToolTip();
        private readonly System.Windows.Forms.Timer noticeTimer = new System.Windows.Forms.Timer { Interval = 1600 };
        private CancellationTokenSource request;
        private string extractedText = "";
        private string originalHeading = "";
        private string originalText = "";
        private string cachedTranslation = "";
        private string cachedTranslationHeading = "";
        private bool showingTranslation;
        private string baseStatus = "";
        private int contentHeight;
        private int maxHeight;
        private bool layoutQueued;
        private bool stickToBottom;
        private bool userSized;

        public ResultCard(ResultKind kind, string heading, KeyEventHandler forward)
            : this(kind, heading, forward, null)
        {
        }

        public ResultCard(ResultKind kind, string heading, KeyEventHandler forward, Action openQuestion) : base(VisualTheme.RadiusWindow)
        {
            Kind = kind;
            BackColor = VisualTheme.SheetBottom;
            TopMost = true;
            this.forward = forward;
            this.openQuestion = openQuestion;
            dpiScale = VisualTheme.ScreenDpiScale();
            headerHeight = S(Header);
            statusHeight = S(StatusHeight);
            inset = S(Inset);
            bodyPad = S(BodyPad);
            buttonSize = S(28);
            buttonStep = buttonSize + Math.Max(1, S(1));
            int scaledCardWidth = S(CardWidth);

            originalHeading = heading ?? "";
            Icon = VisualTheme.WindowIcon;
            Text = kind == ResultKind.Answer ? "AskAnywhere · 回答" : "AskAnywhere · 识别文字";
            MinimumSize = new Size(S(MinCardWidth), headerHeight + inset);
            Size = new Size(scaledCardWidth, S(80));
            maxHeight = Math.Max(S(240), Screen.PrimaryScreen.WorkingArea.Height * 2 / 3);

            int titleTop = Math.Max(4, (headerHeight - buttonSize) / 2);
            title = VisualTheme.Label(heading, S(14), titleTop, 200, buttonSize, 9.5f, VisualTheme.Ink, true);
            title.AutoEllipsis = true;
            title.UseMnemonic = false;
            tips.SetToolTip(title, heading);
            Controls.Add(title);

            if (kind == ResultKind.Extraction && openQuestion != null)
            {
                ask = HeaderButton(Glyph.Ask, "提问 · " + AppPreferences.FormatCompact(ShortcutAction.Ask));
                ask.Click += (s, e) => this.openQuestion();
            }
            translate = HeaderButton(Glyph.Translate, "翻译 · " + AppPreferences.FormatCompact(ShortcutAction.Translate));
            translate.Click += async (s, e) => await ToggleTranslateAsync();
            translate.MouseUp += (s, e) => {
                if (e.Button != MouseButtons.Right || Busy) return;
                CloudTranslation = !CloudTranslation;
                if (CloudTranslation && !AliyunTranslationClient.IsConfigured && ConfigureCloud != null) ConfigureCloud();
            };
            UpdateTranslateButton();
            pin = HeaderButton(Glyph.Pinned, "取消置顶");
            pin.Active = true;
            pin.Click += (s, e) => SetPinned(!Pinned);
            detach = HeaderButton(Glyph.Detach, "分离");
            detach.Click += (s, e) => Detach();
            copy = HeaderButton(Glyph.Copy, CopyTipText());
            copy.Click += (s, e) => CopyResult();
            close = HeaderButton(Glyph.Close, "关闭");
            close.DangerHover = true;
            close.Click += (s, e) => Close();

            body = new SurfacePanel { Location = new Point(inset, headerHeight), Radius = VisualTheme.RadiusField,
                Fill = VisualTheme.Paper, Bordered = true, Visible = false };
            int viewWidth = scaledCardWidth - inset * 2 - bodyPad * 2;
            if (kind == ResultKind.Answer)
            {
                answer = new MarkdownView { AccessibleName = "回答", HideSelection = false };
                view = answer;
            }
            else
            {
                view = new RichTextBox {
                    BorderStyle = BorderStyle.None, ReadOnly = true, DetectUrls = false, WordWrap = true,
                    ScrollBars = RichTextBoxScrollBars.None, AccessibleName = "识别文字", HideSelection = false,
                    BackColor = VisualTheme.Paper, ForeColor = VisualTheme.Ink, Font = VisualTheme.ReadingFont
                };
            }
            VisualTheme.StyleToolTip(tips);
            view.Bounds = new Rectangle(bodyPad, bodyPad, viewWidth, 20);
            scroll = new ThemedScrollBar(view);
            view.ContentsResized += (s, e) => { contentHeight = e.NewRectangle.Height; QueueLayout(); };
            body.MouseWheel += (s, e) => scroll.ScrollBy(-e.Delta * 48 / 120);
            MouseWheel += (s, e) => scroll.ScrollBy(-e.Delta * 48 / 120);
            body.Controls.Add(scroll);
            body.Controls.Add(view);
            Controls.Add(body);

            status = VisualTheme.Label("", title.Left, headerHeight, scaledCardWidth - title.Left * 2, statusHeight, 9, VisualTheme.Muted, false);
            status.AutoEllipsis = true;
            status.UseMnemonic = false;
            Controls.Add(status);
            noticeTimer.Tick += (s, e) =>
            {
                noticeTimer.Stop();
                copy.Glyph = Glyph.Copy;
                copy.Active = false;
                tips.SetToolTip(copy, CopyTipText());
                if (status.Text != baseStatus) ApplyStatus(baseStatus);
            };
            shortcutsChangedHandler = RefreshShortcutTips;
            AppPreferences.ShortcutsChanged += shortcutsChangedHandler;

            // Dragging a card (past the 4px threshold) pulls it off the preview.
            VisualTheme.AllowDrag(this, this, Detach);
            VisualTheme.AllowDrag(title, this, Detach);
            KeyDown += OnKey;
            LayoutButtons();
            LayoutCard();
        }

        public event EventHandler Detached;
        public ResultKind Kind { get; private set; }
        public bool IsDetached { get; private set; }
        public bool Pinned { get { return TopMost; } }
        public bool Busy { get { return request != null; } }
        public string ResultText { get { return Kind == ResultKind.Answer ? answer.Markdown : extractedText; } }
        public string SelectedText { get { return view.SelectionLength > 0 ? view.SelectedText : ""; } }
        public string Status { get { return status.Text; } }
        public bool HasSelectedText { get { return view.Focused && view.SelectionLength > 0; } }

        // Height available below the card's top edge; the preview updates it while attached.
        public int MaxHeight
        {
            get { return maxHeight; }
            set { int next = Math.Max(120, value); if (next == maxHeight) return; maxHeight = next; LayoutCard(); }
        }

        // The card appears without taking focus, so the next question can be typed at once.
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override bool ResizeWidth { get { return true; } }
        protected override bool ResizeHeight { get { return true; } }

        protected override void OnUserSizing()
        {
            if (userSized) return;
            userSized = true;
            MinimumSize = new Size(MinimumSize.Width, headerHeight + bodyPad * 2 + inset + statusHeight + 20);
        }

        private IconButton HeaderButton(Glyph glyph, string tip)
        {
            var button = new IconButton { Glyph = glyph, AccessibleName = tip, Size = new Size(buttonSize, buttonSize) };
            tips.SetToolTip(button, tip);
            Controls.Add(button);
            return button;
        }

        private void LayoutButtons()
        {
            int x = ClientSize.Width - inset - buttonSize;
            int top = Math.Max(4, (headerHeight - buttonSize) / 2);
            foreach (IconButton button in new[] { close, copy, detach, pin, translate, ask })
            {
                if (button == null || (button == detach && IsDetached)) continue;
                button.Location = new Point(x, top);
                x -= buttonStep;
            }
            title.Width = Math.Max(40, x + buttonStep - title.Left - 4);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (status == null || IsDisposed) return;
            int statusW = Math.Max(40, ClientSize.Width - title.Left * 2);
            bool widthChanged = status.Width != statusW;
            if (widthChanged)
            {
                status.Width = statusW;
                LayoutButtons();
            }
            if (widthChanged || userSized) LayoutCard();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
        }

        public void SetAskActive(bool value)
        {
            if (ask != null) ask.Active = value;
        }

        public void SetPinned(bool value)
        {
            // Keep managed and native state together, including handle recreation.
            // Cards are tracked by the preview without a native owner: Windows
            // otherwise propagates topmost changes through the ownership chain.
            if (Owner != null) Owner = null;
            FloatingPanel.SetTopMost(this, value);
            pin.Glyph = value ? Glyph.Pinned : Glyph.Pin;
            pin.Active = value;
            pin.AccessibleName = value ? "取消置顶" : "置顶";
            tips.SetToolTip(pin, pin.AccessibleName);
        }

        public void Detach()
        {
            if (IsDetached || IsDisposed) return;
            IsDetached = true;
            // Without an owner the card is no longer closed together with the preview.
            Owner = null;
            FloatingPanel.ClearImplicitOwner(this);
            detach.Visible = false;
            LayoutButtons();
            Screen screen = IsHandleCreated ? Screen.FromControl(this) : Screen.PrimaryScreen;
            maxHeight = Math.Max(240, screen.WorkingArea.Height * 2 / 3);
            LayoutCard();
            EventHandler handler = Detached;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private async void OnKey(object sender, KeyEventArgs e)
        {
            if (AppPreferences.Matches(ShortcutAction.Copy, e))
            {
                if (e.Control && !e.Shift && !e.Alt && e.KeyCode == Keys.C && HasSelectedText) return;
                e.SuppressKeyPress = true;
                CopyResult();
                return;
            }
            if (e.Control && e.Shift && !e.Alt && e.KeyCode == Keys.C)
            {
                e.SuppressKeyPress = true;
                CopyResult();
                return;
            }
            if (e.Control && !e.Shift && !e.Alt && e.KeyCode == Keys.C && HasSelectedText) return;
            if (AppPreferences.Matches(ShortcutAction.Translate, e))
            {
                e.SuppressKeyPress = true;
                await ToggleTranslateAsync();
                return;
            }
            if (AppPreferences.Matches(ShortcutAction.Ask, e) && ask != null && openQuestion != null)
            {
                e.SuppressKeyPress = true;
                openQuestion();
                return;
            }
            // An attached card shares the preview's shortcuts; a detached one stands alone.
            if (!IsDetached && forward != null) forward(sender, e);
        }

        public CancellationToken BeginRequest()
        {
            EndRequest();
            request = new CancellationTokenSource();
            return request.Token;
        }

        public void EndRequest()
        {
            CancellationTokenSource pending = request;
            request = null;
            if (pending != null) pending.Dispose();
        }

        public void SetStatus(string value)
        {
            if (noticeTimer.Enabled)
            {
                noticeTimer.Stop();
                copy.Glyph = Glyph.Copy;
                copy.Active = false;
                tips.SetToolTip(copy, CopyTipText());
            }
            baseStatus = value ?? "";
            ApplyStatus(baseStatus);
        }

        // A short confirmation that fades back to the regular status.
        private void ShowNotice(string value)
        {
            ApplyStatus(value);
            noticeTimer.Stop();
            noticeTimer.Start();
        }

        private void ApplyStatus(string value)
        {
            if (IsDisposed) return;
            string text = value ?? "";
            status.Text = text;
            if (text.IndexOf("已复制", StringComparison.Ordinal) >= 0 ||
                text.IndexOf("已完成", StringComparison.Ordinal) >= 0)
                status.ForeColor = VisualTheme.SuccessInk;
            else if (text.IndexOf("失败", StringComparison.Ordinal) >= 0 ||
                text.IndexOf("错误", StringComparison.Ordinal) >= 0 ||
                text.IndexOf("不可用", StringComparison.Ordinal) >= 0 ||
                text.IndexOf("未配置", StringComparison.Ordinal) >= 0 ||
                text.IndexOf("先配置", StringComparison.Ordinal) >= 0)
                status.ForeColor = VisualTheme.DangerInk;
            else
                status.ForeColor = VisualTheme.Muted;
            tips.SetToolTip(status, TextRenderer.MeasureText(text, status.Font).Width > status.Width ? text : "");
            LayoutCard();
        }

        // Streaming: called once per delta, on the UI thread.
        public void AppendResult(string chunk)
        {
            if (answer == null) return;
            // Clear the waiting prompt as soon as streaming tokens arrive so no bottom
            // status strip lingers and jumps away when the stream finishes.
            if (!string.IsNullOrEmpty(chunk) && baseStatus == "正在回答…")
            {
                baseStatus = "";
                if (!noticeTimer.Enabled) status.Text = "";
            }
            stickToBottom = true;
            answer.AppendMarkdown(chunk);
        }

        public void FinishResult(string text)
        {
            if (answer == null) return;
            stickToBottom = false;
            originalText = text ?? "";
            cachedTranslation = "";
            showingTranslation = false;
            UpdateTranslateButton();
            answer.SetMarkdown(originalText);
            answer.Flush();
        }

        public void SetExtractedText(string text)
        {
            stickToBottom = false;
            extractedText = text ?? "";
            originalText = extractedText;
            cachedTranslation = "";
            showingTranslation = false;
            UpdateTranslateButton();
            view.Text = extractedText;
            LayoutCard();
        }

        public void SetTranslatedResult(string sourceText, string translated, string headingText)
        {
            stickToBottom = false;
            originalText = sourceText ?? "";
            cachedTranslation = translated ?? "";
            cachedCloudMode = cloudTranslation;
            cachedTranslationHeading = headingText ?? "离线翻译";
            showingTranslation = true;
            SetHeading(cachedTranslationHeading);
            UpdateTranslateButton();
            if (Kind == ResultKind.Answer)
            {
                answer.SetMarkdown(cachedTranslation);
                answer.Flush();
            }
            else
            {
                extractedText = cachedTranslation;
                view.Text = cachedTranslation;
                LayoutCard();
            }
        }

        public async System.Threading.Tasks.Task ToggleTranslateAsync()
        {
            if (Busy) return;
            if (showingTranslation && originalText.Length > 0)
            {
                showingTranslation = false;
                SetHeading(originalHeading);
                UpdateTranslateButton();
                ApplyBodyText(originalText);
                if (!noticeTimer.Enabled && status.Text.Length > 0) SetStatus("");
                if (cachedFallback || cachedCloudMode != cloudTranslation) { cachedTranslation = ""; cachedFallback = false; }
                return;
            }
            string selection = SelectedText.Trim();
            if (selection.Length == 0 && !showingTranslation && cachedTranslation.Length > 0 && cachedCloudMode == cloudTranslation)
            {
                showingTranslation = true;
                SetHeading(cachedTranslationHeading);
                UpdateTranslateButton();
                ApplyBodyText(cachedTranslation);
                if (!noticeTimer.Enabled && status.Text.Length > 0) SetStatus("");
                return;
            }

            string source = selection.Length > 0 ? selection : (originalText.Length > 0 ? originalText : ResultText);
            if (string.IsNullOrWhiteSpace(source))
            {
                ShowNotice("没有可翻译的文字");
                return;
            }

            if (cloudTranslation && !AliyunTranslationClient.IsConfigured)
            {
                ShowNotice("先配置云翻译"); if (ConfigureCloud != null) ConfigureCloud(); return;
            }

            if (originalText.Length == 0) originalText = ResultText;
            SetStatus("");
            CancellationToken cancel = BeginRequest();
            translate.Enabled = false;
            var run = new TranslationRun(cloudTranslation);
            run.Progress = new Progress<string>(message => {
                if (!IsDisposed && request != null && request.Token == cancel) SetStatus(message);
            });
            try
            {
                TranslationResult res = await run.TranslateAsync(source, cancel);
                if (IsDisposed) return;
                if (!res.HasEnglish)
                {
                    ShowNotice(LocalTranslator.NoEnglishMessage);
                    return;
                }
                if (string.IsNullOrWhiteSpace(res.Text))
                {
                    ShowNotice("未能生成译文");
                    return;
                }
                string newHeading = (selection.Length > 0 ? "选段 · " : "") +
                    (cloudTranslation && !run.FellBack ? "云翻译" : "本地翻译") + " · 英 → 中";
                if (selection.Length == 0)
                {
                    cachedTranslation = res.Text;
                    cachedCloudMode = cloudTranslation;
                    cachedTranslationHeading = newHeading;
                    cachedFallback = run.FellBack;
                }
                showingTranslation = true;
                SetHeading(newHeading);
                UpdateTranslateButton();
                ApplyBodyText(res.Text);
                if (run.FellBack) ShowNotice(run.Notice);
                else SetStatus("");
            }
            catch (OperationCanceledException) { if (!IsDisposed) SetStatus("已取消"); }
            catch (Exception ex) { if (!IsDisposed) SetStatus("翻译失败：" + ex.Message); }
            finally
            {
                EndRequest();
                if (!IsDisposed) translate.Enabled = true;
            }
        }

        private void ApplyBodyText(string text)
        {
            stickToBottom = false;
            if (Kind == ResultKind.Answer)
            {
                answer.SetMarkdown(text);
                answer.Flush();
            }
            else
            {
                extractedText = text;
                view.Text = text;
                LayoutCard();
            }
        }

        private void SetHeading(string text)
        {
            if (IsDisposed) return;
            title.Text = text;
            tips.SetToolTip(title, text);
        }

        private void RefreshShortcutTips()
        {
            if (IsDisposed) return;
            if (ask != null) tips.SetToolTip(ask, "提问 · " + AppPreferences.FormatCompact(ShortcutAction.Ask));
            if (copy != null && !noticeTimer.Enabled) tips.SetToolTip(copy, CopyTipText());
            UpdateTranslateButton();
        }

        private void UpdateTranslateButton()
        {
            if (translate == null || IsDisposed) return;
            translate.Active = showingTranslation;
            translate.CloudTranslation = cloudTranslation;
            string trans = AppPreferences.FormatCompact(ShortcutAction.Translate);
            string tip = (showingTranslation ? ("还原 · " + trans) : (cloudTranslation ? ("云翻译 · " + trans) : ("翻译 · " + trans))) +
                (cloudTranslation ? " · 右键切换本地" : " · 右键切换云端");
            translate.AccessibleName = tip;
            tips.SetToolTip(translate, tip);
        }

        public void CopyResult()
        {
            if (ResultText.Length == 0) { ShowNotice("没有可复制的结果"); return; }
            try
            {
                Clipboard.SetDataObject(ResultText, true, 3, 50);
                // Show confirmation right on the copy button so the card height never jumps.
                copy.Glyph = Glyph.Check;
                copy.Active = true;
                tips.SetToolTip(copy, "已复制");
                noticeTimer.Stop();
                noticeTimer.Start();
            }
            catch (Exception ex) { ShowNotice("复制失败：" + ex.Message); }
        }

        // Content size arrives while the text is being rebuilt; resize once afterwards.
        private void QueueLayout()
        {
            if (IsDisposed || Disposing) return;
            if (!IsHandleCreated) { LayoutCard(); return; }
            if (layoutQueued) return;
            layoutQueued = true;
            try
            {
                BeginInvoke(new Action(() => { layoutQueued = false; if (!IsDisposed && !Disposing) LayoutCard(); }));
            }
            catch (ObjectDisposedException) { layoutQueued = false; }
            catch (InvalidOperationException) { layoutQueued = false; }
        }

        private void LayoutCard()
        {
            if (IsDisposed) return;
            bool hasContent = view.TextLength > 0 && contentHeight > 0;
            bool hasStatus = status.Text.Length > 0;
            int height;
            if (hasContent)
            {
                int chrome = headerHeight + bodyPad * 2 + inset + (hasStatus ? statusHeight : 0);
                int maxViewHeight = Math.Max(20, (userSized ? ClientSize.Height : maxHeight) - chrome);
                bool overflows = contentHeight > maxViewHeight + 2;
                int bodyWidth = ClientSize.Width - inset * 2;
                int desiredWidth = bodyWidth - bodyPad * 2 - (overflows ? scroll.Width + S(6) : 0);
                if (view.Width != desiredWidth) view.Width = desiredWidth;
                int viewHeight = userSized ? maxViewHeight : Math.Max(S(20), Math.Min(contentHeight, maxViewHeight));
                view.Height = viewHeight;
                body.Bounds = new Rectangle(inset, headerHeight, bodyWidth, viewHeight + bodyPad * 2);
                scroll.Bounds = new Rectangle(bodyWidth - scroll.Width - S(5), bodyPad - S(2), scroll.Width, viewHeight + S(4));
                body.Visible = true;
                scroll.UpdateMetrics(contentHeight, stickToBottom);
                stickToBottom = false;
                status.Top = body.Bottom + S(3);
                height = body.Bottom + (hasStatus ? statusHeight : 0) + inset;
                // Everything fits: keep the first line in view instead of a scrolled tail.
                if (contentHeight <= viewHeight && view.IsHandleCreated)
                    SendMessage(view.Handle, WM_VSCROLL, new IntPtr(SB_TOP), IntPtr.Zero);
            }
            else
            {
                scroll.UpdateMetrics(0);
                body.Visible = false;
                status.Top = headerHeight - S(4);
                height = headerHeight + (hasStatus ? statusHeight : 0) + inset;
            }
            status.Visible = hasStatus;
            if (!userSized && Height != height) Height = height;
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (shortcutsChangedHandler != null) AppPreferences.ShortcutsChanged -= shortcutsChangedHandler;
                // Closing a card abandons its request; the caller still disposes the source.
                CancellationTokenSource pending = request;
                if (pending != null) { try { pending.Cancel(); } catch (ObjectDisposedException) { } }
                noticeTimer.Dispose();
                tips.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}




