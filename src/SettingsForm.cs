using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AskEverywhere
{
    internal sealed class SettingsForm : GlassWindow
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, string lParam);
        private const int EM_SETCUEBANNER = 0x1501;

        private const int WindowWidth = 410;
        private const int WindowHeight = 270;
        private const int PageWidth = WindowWidth - 32;
        private const int PageHeight = WindowHeight - 52 - 16;

        private readonly PillButton generalTab;
        private readonly PillButton shortcutTab;
        private readonly PillButton cloudTab;
        private readonly Panel generalPage;
        private readonly Panel shortcutPage;
        private readonly Panel cloudPage;
        private TextBox aliyunIdInput, aliyunSecretInput;
        private StatusPill cloudStatus;
        private Label cloudHint;
        private PillButton cloudTestButton;
        private System.Threading.CancellationTokenSource cloudTest;
        // Typing an API key should not hit the disk on every character.
        private readonly Timer saveTimer = new Timer { Interval = 650 };
        private readonly ToolTip hintTip = new ToolTip();
        private readonly Font keyInputFont = new Font("Consolas", 9.5f);
        private readonly float dpiScale;
        private readonly int pageWidth;
        private readonly int pageHeight;
        private Label keyHint;
        private StatusPill keyStatus;
        private TextBox keyInput;
        private bool pendingSave;

        private int S(int dip) { return (int)Math.Round(dip * dpiScale); }

        public SettingsForm() : base(VisualTheme.RadiusWindow)
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpiScale = Math.Max(1f, g.DpiX / 96f);
            int winWidth = S(WindowWidth);
            int winHeight = S(WindowHeight);
            pageWidth = winWidth - S(32);
            pageHeight = winHeight - S(52) - S(16);

            Icon = VisualTheme.WindowIcon;
            Text = "AskAnywhere · 设置";
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = VisualTheme.SheetBottom;
            TopMost = true;
            VisualTheme.StyleToolTip(hintTip);
            ClientSize = new Size(winWidth, winHeight);
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
            saveTimer.Tick += (s, e) => PersistSettings();
            FormClosing += (s, e) => PersistSettings();

            var title = VisualTheme.Label("设置", S(18), S(12), S(120), S(28), 10.5f, VisualTheme.GraphiteHover, true);
            Controls.Add(title);
            VisualTheme.AllowDrag(title, this);
            VisualTheme.AllowDrag(this, this);

            int tabsWidth = S(218);
            int tabW = S(70);
            int tabH = S(26);
            int tabPad = S(2);
            int tabGap = S(2);
            tabsWidth = Math.Max(tabsWidth, tabPad * 2 + tabW * 3 + tabGap * 2);
            var tabs = new SurfacePanel {
                Location = new Point(winWidth - S(46) - tabsWidth, S(11)),
                Size = new Size(tabsWidth, S(30)),
                Radius = VisualTheme.RadiusField,
                Bordered = false
            };
            generalTab = new PillButton { Text = "常规", Location = new Point(tabPad, tabPad), Size = new Size(tabW, tabH), Primary = true };
            cloudTab = new PillButton { Text = "云翻译", Location = new Point(tabPad + tabW + tabGap, tabPad), Size = new Size(tabW, tabH) };
            shortcutTab = new PillButton { Text = "快捷键", Location = new Point(tabPad + (tabW + tabGap) * 2, tabPad), Size = new Size(tabW, tabH) };
            generalTab.Click += (s, e) => SelectPage(false);
            shortcutTab.Click += (s, e) => SelectPage(true);
            cloudTab.Click += (s, e) => ShowCloudPage();
            tabs.Controls.Add(generalTab);
            tabs.Controls.Add(cloudTab);
            tabs.Controls.Add(shortcutTab);
            Controls.Add(tabs);

            var close = new IconButton {
                Glyph = Glyph.Close,
                Size = new Size(S(28), S(28)),
                Location = new Point(winWidth - S(42), S(12)),
                AccessibleName = "关闭设置"
            };
            close.Click += (s, e) => Close();
            hintTip.SetToolTip(close, "关闭 · Esc");
            Controls.Add(close);

            generalPage = new Panel {
                Location = new Point(S(16), S(52)),
                Size = new Size(pageWidth, pageHeight),
                BackColor = Color.Transparent
            };
            shortcutPage = new Panel {
                Location = generalPage.Location,
                Size = generalPage.Size,
                BackColor = Color.Transparent,
                Visible = false
            };
            Controls.Add(generalPage);
            Controls.Add(shortcutPage);
            cloudPage = new Panel { Location = generalPage.Location, Size = generalPage.Size, BackColor = Color.Transparent, Visible = false };
            Controls.Add(cloudPage);
            BuildGeneralPage();
            BuildShortcutPage();
            BuildCloudPage();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            PrepareBackdrop();
        }

        private void SelectPage(bool shortcuts)
        {
            if (shortcutPage.Visible == shortcuts && !cloudPage.Visible) return;
            generalPage.Visible = !shortcuts;
            shortcutPage.Visible = shortcuts;
            generalTab.Primary = !shortcuts;
            shortcutTab.Primary = shortcuts;
            cloudTab.Primary = false;
            cloudPage.Visible = false;
            if (shortcuts) shortcutPage.BringToFront(); else generalPage.BringToFront();
        }

        internal void ShowCloudPage()
        {
            generalPage.Visible = shortcutPage.Visible = false;
            cloudPage.Visible = true; cloudPage.BringToFront();
            generalTab.Primary = shortcutTab.Primary = false; cloudTab.Primary = true;
        }

        internal static void OpenCloudSettings(Action openSettings)
        {
            if (openSettings != null) openSettings();
            foreach (Form form in Application.OpenForms)
            {
                var settings = form as SettingsForm;
                if (settings != null) { settings.ShowCloudPage(); settings.Activate(); break; }
            }
        }

        private void BuildCloudPage()
        {
            var card = new SurfacePanel { Size = new Size(pageWidth, S(126)), Fill = VisualTheme.Paper };
            card.Controls.Add(VisualTheme.Label("阿里云 · 通用翻译", S(14), S(10), S(200), S(24), 9f, VisualTheme.GraphiteHover, false));
            cloudStatus = new StatusPill { Location = new Point(pageWidth - S(80), S(11)), Size = new Size(S(66), S(22)),
                Text = AliyunTranslationClient.IsConfigured ? "已配置" : "未配置", Active = AliyunTranslationClient.IsConfigured };
            card.Controls.Add(cloudStatus);
            cloudTestButton = new PillButton { Text = "测试", Location = new Point(pageWidth - S(137), S(11)), Size = new Size(S(50), S(22)), AccessibleName = "测试云翻译连接" };
            cloudTestButton.Click += async (s, e) => await TestCloudAsync();
            hintTip.SetToolTip(cloudTestButton, "发送一条测试短句，验证真实接口；不使用缓存或本地翻译。");
            card.Controls.Add(cloudTestButton);
            card.Controls.Add(VisualTheme.Label("AccessKey ID", S(14), S(44), S(115), S(22), 8.5f, VisualTheme.Muted, false));
            card.Controls.Add(VisualTheme.Label("AccessKey Secret", S(14), S(84), S(115), S(22), 8.5f, VisualTheme.Muted, false));
            aliyunIdInput = CloudKeyField(card, S(38), AppPreferences.AliyunAccessKeyId, "阿里云 AccessKey ID");
            aliyunSecretInput = CloudKeyField(card, S(78), AppPreferences.AliyunAccessKeySecret, "阿里云 AccessKey Secret");
            EventHandler changed = (s, e) => {
                var pending = cloudTest;
                if (pending != null) { try { pending.Cancel(); } catch (ObjectDisposedException) { } }
                AppPreferences.SetAliyunKeys(aliyunIdInput.Text, aliyunSecretInput.Text);
                cloudStatus.Text = AliyunTranslationClient.IsConfigured ? "待保存" : "未配置";
                cloudStatus.Active = AliyunTranslationClient.IsConfigured;
                pendingSave = true; saveTimer.Stop(); saveTimer.Start();
            };
            aliyunIdInput.TextChanged += changed; aliyunSecretInput.TextChanged += changed;
            cloudPage.Controls.Add(card);
            cloudHint = VisualTheme.Label("默认本地；右键翻译切换云端，仅发送文字。", S(3), S(132), pageWidth - S(6), S(22), 8.25f, VisualTheme.Muted, false);
            cloudPage.Controls.Add(cloudHint);
            var billing = VisualTheme.Label("每月100万字符免费，超额按阿里云计费。", S(3), S(154), pageWidth - S(6), S(22), 8.25f, VisualTheme.Muted, false);
            hintTip.SetToolTip(billing, "免费额度由阿里云账户共享；以云端实际用量为准。");
            cloudPage.Controls.Add(billing);
            var help = new LinkLabel { Text = "开通通用版 / 获取凭证", AutoSize = true, Location = new Point(S(3), S(184)),
                Font = VisualTheme.BodyFont, LinkColor = VisualTheme.Muted, ActiveLinkColor = VisualTheme.GraphiteHover,
                VisitedLinkColor = VisualTheme.Muted, LinkBehavior = LinkBehavior.HoverUnderline };
            help.LinkClicked += (s, e) => {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "https://help.aliyun.com/zh/machine-translation/developer-reference/api-alimt-2018-10-12-translategeneral") { UseShellExecute = true }); }
                catch (Exception) { cloudHint.Text = "无法打开帮助页面。"; }
            };
            hintTip.SetToolTip(help, "开通阿里云机器翻译通用版；建议使用仅有翻译权限的 RAM 凭证。");
            cloudPage.Controls.Add(help);
        }

        private async System.Threading.Tasks.Task TestCloudAsync()
        {
            if (cloudTest != null) return;
            PersistSettings();
            var request = new System.Threading.CancellationTokenSource(); cloudTest = request;
            cloudTestButton.Enabled = false; cloudStatus.Text = "测试中"; cloudStatus.Active = false;
            try
            {
                long ms = await AliyunTranslationClient.Default.TestConnectionAsync(request.Token);
                if (IsDisposed) return;
                cloudStatus.Text = "可用"; cloudStatus.Active = true;
                cloudHint.Text = "真实接口调用成功 · " + ms + " ms";
                hintTip.SetToolTip(cloudHint, "已请求 TranslateGeneral 并收到译文；没有使用缓存或本地降级。");
            }
            catch (OperationCanceledException) { if (!IsDisposed) cloudStatus.Text = "已取消"; }
            catch (CloudTranslationException ex)
            {
                if (IsDisposed) return;
                cloudStatus.Text = "不可用"; cloudStatus.Active = false; cloudHint.Text = ex.Message;
                hintTip.SetToolTip(cloudHint, ex.Message == "云端权限不足" ? "请核对 RAM 的 alimt:TranslateGeneral 权限，并确认机器翻译通用版已开通。" : ex.Message);
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                cloudStatus.Text = "不可用"; cloudStatus.Active = false; cloudHint.Text = "测试失败：" + ex.Message;
            }
            finally
            {
                if (ReferenceEquals(cloudTest, request)) cloudTest = null;
                request.Dispose();
                if (!IsDisposed) cloudTestButton.Enabled = true;
            }
        }

        private TextBox CloudKeyField(Control parent, int top, string value, string name)
        {
            var field = new SurfacePanel { Location = new Point(S(130), top), Size = new Size(pageWidth - S(144), S(32)), Radius = VisualTheme.RadiusField, Bordered = false };
            var input = new TextBox { Location = new Point(S(9), S(7)), Size = new Size(field.Width - S(46), S(21)),
                Text = value, UseSystemPasswordChar = true, BorderStyle = BorderStyle.None,
                Font = VisualTheme.BodyFont, BackColor = VisualTheme.Field, ForeColor = VisualTheme.GraphiteHover, AccessibleName = name, MaxLength = 256 };
            var show = new IconButton { Glyph = Glyph.Eye, Size = new Size(S(28), S(28)), Location = new Point(field.Width - S(29), S(2)), AccessibleName = "显示凭证" };
            show.Click += (s, e) => { input.UseSystemPasswordChar = !input.UseSystemPasswordChar;
                show.Glyph = input.UseSystemPasswordChar ? Glyph.Eye : Glyph.EyeOff;
                show.AccessibleName = input.UseSystemPasswordChar ? "显示凭证" : "隐藏凭证"; hintTip.SetToolTip(show, show.AccessibleName); };
            hintTip.SetToolTip(show, "显示凭证");
            field.Controls.Add(input); field.Controls.Add(show); parent.Controls.Add(field); return input;
        }

        private void BuildGeneralPage()
        {
            var keyCard = new SurfacePanel { Size = new Size(pageWidth, S(112)), Fill = VisualTheme.Paper };
            keyCard.Controls.Add(VisualTheme.Label("DeepSeek API 密钥", S(14), S(11), S(220), S(22), 9f, VisualTheme.GraphiteHover, false));
            bool hasKey = !string.IsNullOrWhiteSpace(AppPreferences.ApiKey);
            keyStatus = new StatusPill {
                Location = new Point(pageWidth - S(14) - S(66), S(11)),
                Size = new Size(S(66), S(22)),
                Text = hasKey ? "已配置" : "未配置",
                Active = hasKey
            };
            keyCard.Controls.Add(keyStatus);

            var keyField = new SurfacePanel {
                Location = new Point(S(14), S(39)),
                Size = new Size(pageWidth - S(28), S(36)),
                Radius = VisualTheme.RadiusField,
                Bordered = false
            };
            keyInput = new TextBox {
                Location = new Point(S(10), S(8)),
                Size = new Size(keyField.Width - S(50), S(22)),
                Text = AppPreferences.ApiKey,
                UseSystemPasswordChar = true,
                BorderStyle = BorderStyle.None,
                BackColor = VisualTheme.Field,
                ForeColor = VisualTheme.GraphiteHover,
                AccessibleName = "DeepSeek API 密钥",
                Font = keyInputFont
            };
            keyInput.HandleCreated += (s, e) => SendMessage(keyInput.Handle, EM_SETCUEBANNER, new IntPtr(1), "sk-...");
            keyInput.TextChanged += (s, e) => {
                if (keyInput.Text == AppPreferences.ApiKey) return;
                AppPreferences.SetApiKey(keyInput.Text);
                bool configured = !string.IsNullOrWhiteSpace(keyInput.Text);
                keyStatus.Text = configured ? "待保存" : "未配置";
                keyStatus.Active = configured;
                pendingSave = true;
                saveTimer.Stop();
                saveTimer.Start();
            };
            keyField.Controls.Add(keyInput);

            var show = new IconButton {
                Glyph = Glyph.Eye,
                Size = new Size(S(28), S(28)),
                Location = new Point(keyField.Width - S(32), S(4)),
                AccessibleName = "显示密钥"
            };
            show.Click += (s, e) => {
                keyInput.UseSystemPasswordChar = !keyInput.UseSystemPasswordChar;
                show.Glyph = keyInput.UseSystemPasswordChar ? Glyph.Eye : Glyph.EyeOff;
                show.Invalidate();
                show.AccessibleName = keyInput.UseSystemPasswordChar ? "显示密钥" : "隐藏密钥";
                hintTip.SetToolTip(show, show.AccessibleName);
            };
            hintTip.SetToolTip(show, "显示密钥");
            keyField.Controls.Add(show);
            keyCard.Controls.Add(keyField);

            keyHint = VisualTheme.Label("", S(14), S(83), pageWidth - S(28), S(22), 8.5f, VisualTheme.Muted, false);
            keyHint.AutoEllipsis = true;
            SetKeyHint(AppPreferences.LoadNotice ?? "");
            keyCard.Controls.Add(keyHint);
            generalPage.Controls.Add(keyCard);

            var behavior = new SurfacePanel {
                Location = new Point(0, S(122)),
                Size = new Size(pageWidth, S(54)),
                Fill = VisualTheme.Paper
            };
            var behaviorTitle = VisualTheme.Label("复制或保存图片后关闭截图", S(14), S(16), pageWidth - S(80), S(22), 9f, VisualTheme.GraphiteHover, false);
            var toggle = new Switch {
                Location = new Point(pageWidth - S(14) - S(38), S(16)),
                Size = new Size(S(38), S(22)),
                On = AppPreferences.CloseAfterExport,
                AccessibleName = "导出后关闭截图"
            };
            Action applyToggle = () => {
                AppPreferences.SetCloseAfterExport(toggle.On);
                pendingSave = true;
                saveTimer.Stop(); saveTimer.Start();
            };
            toggle.Click += (s, e) => applyToggle();
            behaviorTitle.Cursor = Cursors.Hand;
            behaviorTitle.Click += (s, e) => { toggle.On = !toggle.On; applyToggle(); };
            behavior.Controls.Add(behaviorTitle);
            behavior.Controls.Add(toggle);
            generalPage.Controls.Add(behavior);

            var dataFolder = new LinkLabel {
                Text = "打开设置文件夹", AutoSize = true, Location = new Point(S(3), S(184)),
                Font = VisualTheme.BodyFont, LinkColor = VisualTheme.Muted,
                ActiveLinkColor = VisualTheme.Ink, VisitedLinkColor = VisualTheme.Muted,
                LinkBehavior = LinkBehavior.HoverUnderline, AccessibleName = "打开设置文件夹"
            };
            hintTip.SetToolTip(dataFolder, AppPreferences.FilePath);
            dataFolder.LinkClicked += (s, e) => {
                try
                {
                    string folder = System.IO.Path.GetDirectoryName(AppPreferences.FilePath);
                    System.IO.Directory.CreateDirectory(folder);
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
                }
                catch (Exception ex) { SetKeyHint("无法打开设置文件夹：" + ex.Message); }
            };
            generalPage.Controls.Add(dataFolder);
        }

        private void SetKeyHint(string text)
        {
            keyHint.Text = text;
            hintTip.SetToolTip(keyHint, text);
        }

        private bool PersistSettings()
        {
            saveTimer.Stop();
            if (!pendingSave) return true;
            string error;
            if (AppPreferences.Save(out error))
            {
                pendingSave = false;
                bool hasKey = !string.IsNullOrWhiteSpace(AppPreferences.ApiKey);
                keyStatus.Text = hasKey ? "已保存" : "未配置";
                keyStatus.Active = hasKey;
                SetKeyHint("");
                cloudStatus.Text = AliyunTranslationClient.IsConfigured ? "已保存" : "未配置";
                cloudStatus.Active = AliyunTranslationClient.IsConfigured;
                return true;
            }
            else
            {
                keyStatus.Text = "保存失败";
                keyStatus.Active = false;
                SetKeyHint("保存设置失败：" + error);
                if (cloudStatus != null) { cloudStatus.Text = "保存失败"; cloudStatus.Active = false; }
                return false;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                var pending = cloudTest;
                if (pending != null) { try { pending.Cancel(); } catch (ObjectDisposedException) { } }
                saveTimer.Dispose();
                hintTip.Dispose();
                keyInputFont.Dispose();
            }
            base.Dispose(disposing);
        }

        private void BuildShortcutPage()
        {
            shortcutPage.Controls.Add(new ShortcutList { Dock = DockStyle.Fill });
        }

        private sealed class StatusPill : Control
        {
            private bool active;
            public bool Active { get { return active; } set { active = value; Invalidate(); } }

            public StatusPill()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
                BackColor = Color.Transparent;
                Font = VisualTheme.CaptionFont;
                TabStop = false;
            }

            protected override void OnTextChanged(EventArgs e)
            {
                base.OnTextChanged(e);
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath path = VisualTheme.Round(ClientRectangle, Height / 2))
                using (var fill = new SolidBrush(VisualTheme.Field))
                    e.Graphics.FillPath(fill, path);
                int dotX = 10;
                int dotY = (Height - 6) / 2;
                using (var dot = new SolidBrush(active ? VisualTheme.GraphiteHover : VisualTheme.Track))
                    e.Graphics.FillEllipse(dot, dotX, dotY, 6, 6);
                Rectangle textBounds = new Rectangle(18, 0, Width - 22, Height);
                TextRenderer.DrawText(e.Graphics, Text, Font, textBounds,
                    active ? VisualTheme.GraphiteHover : VisualTheme.Muted, VisualTheme.Field,
                    TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

    }

    internal sealed class ShortcutList : Control
    {
        private const int RowHeight = 18;
        private const int ColumnGap = 20;
        private const int CaptionHeight = 15;

        // Two columns so every shortcut the app actually handles fits the page.
        private static readonly string[] captureActions = {
            "截图", "全屏选区", "贴出剪贴板", "复制图片", "保存图片", "翻译",
            "复制颜色", "颜色格式", "关闭截图"
        };
        private static readonly string[] captureKeys = {
            "F1", "Ctrl + A", "F3", "Ctrl + C", "Ctrl + S", "Ctrl + T",
            "C", "Shift", "Esc"
        };
        private static readonly string[] editActions = {
            "提问", "发送问题", "换行", "选区微调", "粗调", "正方形", "撤销标注", "还原预览"
        };
        private static readonly string[] editKeys = {
            "Ctrl + Enter", "Enter", "Shift + Enter", "← ↑ → ↓", "Shift + 方向", "Shift + 拖动", "Ctrl + Z", "Ctrl + 0"
        };

        public ShortcutList()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Font = VisualTheme.BodyFont;
            TabStop = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath card = VisualTheme.Round(ClientRectangle, VisualTheme.RadiusCard))
            using (var white = new SolidBrush(VisualTheme.Paper))
            using (var border = new Pen(VisualTheme.Border))
            {
                e.Graphics.FillPath(white, card);
                e.Graphics.DrawPath(border, card);
            }
            int half = Width / 2;
            using (var divider = new Pen(VisualTheme.Field))
                e.Graphics.DrawLine(divider, half, 12, half, Height - 12);
            DrawColumn(e.Graphics, 0, half, "截图", captureActions, captureKeys);
            DrawColumn(e.Graphics, half + ColumnGap / 2, Width - half - ColumnGap / 2, "预览与标注", editActions, editKeys);
        }

        private void DrawColumn(Graphics graphics, int left, int width, string caption, string[] actions, string[] keys)
        {
            int right = left + width - 12;
            TextRenderer.DrawText(graphics, caption, Font, new Rectangle(left + 14, 6, width, CaptionHeight),
                VisualTheme.Muted, VisualTheme.Paper,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
            for (int i = 0; i < actions.Length; i++)
            {
                int y = 6 + CaptionHeight + i * RowHeight;
                if (y + RowHeight > Height - 2) return;
                int keyLeft = DrawKeycaps(graphics, keys[i], y, RowHeight, right);
                int labelWidth = Math.Max(0, keyLeft - left - 14 - 6);
                TextRenderer.DrawText(graphics, actions[i], Font, new Rectangle(left + 14, y, labelWidth, RowHeight),
                    VisualTheme.GraphiteHover, VisualTheme.Paper,
                    TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }

        // Draws the key capsules right-aligned to right and returns the x they start at,
        // so the action label can be clipped before it runs underneath them.
        private int DrawKeycaps(Graphics g, string spec, int rowTop, int rowHeight, int right)
        {
            string[] parts = spec.Split(new[] { " + " }, StringSplitOptions.RemoveEmptyEntries);
            int capHeight = 14;
            int capTop = rowTop + (rowHeight - capHeight) / 2;
            for (int i = parts.Length - 1; i >= 0; i--)
            {
                string part = parts[i];
                Size measured = TextRenderer.MeasureText(part, Font);
                int capWidth = Math.Max(22, measured.Width + 8);
                Rectangle cap = new Rectangle(right - capWidth, capTop, capWidth, capHeight);
                using (GraphicsPath path = VisualTheme.Round(cap, 4))
                using (var fill = new SolidBrush(VisualTheme.Field))
                using (var edge = new Pen(VisualTheme.Border))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(edge, path);
                }
                TextRenderer.DrawText(g, part, Font, cap, VisualTheme.Muted, VisualTheme.Field,
                    TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                right = cap.Left - 2;
                if (i > 0)
                {
                    Rectangle plusBox = new Rectangle(right - 8, capTop, 8, capHeight);
                    TextRenderer.DrawText(g, "+", Font, plusBox, VisualTheme.Track, VisualTheme.Paper,
                        TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    right = plusBox.Left - 2;
                }
            }
            return right;
        }
    }
}










