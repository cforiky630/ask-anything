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

        private const int WindowWidth = 460;
        private const int WindowHeight = 358;
        private const int HeaderHeight = 54;
        private const string DefaultKeyHint = "采用当前 Windows 账户 DPAPI 加密存储，不明文落盘。";
        private const string DefaultShortcutHint = "点击左侧或右上任意快捷键可重新录制，Esc 取消";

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
        private ShortcutList shortcutList;
        private Label shortcutHint;
        private PillButton resetShortcutsButton;
        private bool pendingSave;

        private int S(int dip) { return VisualTheme.Scale(dip, dpiScale); }

        public SettingsForm() : base(VisualTheme.RadiusWindow)
        {
            dpiScale = VisualTheme.ScreenDpiScale();
            int winWidth = S(WindowWidth);
            int winHeight = S(WindowHeight);
            int headerH = S(HeaderHeight);
            pageWidth = winWidth - S(32);
            pageHeight = winHeight - headerH - S(16);

            Icon = VisualTheme.WindowIcon;
            Text = "AskAnywhere · 设置";
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = VisualTheme.SheetBottom;
            TopMost = true;
            VisualTheme.StyleToolTip(hintTip);
            ClientSize = new Size(winWidth, winHeight);
            KeyDown += (s, e) => {
                if (e.KeyCode == Keys.Escape)
                {
                    if (shortcutList != null && shortcutList.IsRecording)
                    {
                        shortcutList.CancelRecording();
                        e.SuppressKeyPress = true;
                        return;
                    }
                    Close();
                }
            };
            Deactivate += (s, e) => { if (shortcutList != null) shortcutList.CancelRecording(); };
            saveTimer.Tick += (s, e) => PersistSettings();
            FormClosing += (s, e) => {
                if (shortcutList != null) shortcutList.CancelRecording();
                PersistSettings();
            };

            var title = VisualTheme.Label("设置", S(18), S(13), S(100), S(28), 10.5f, VisualTheme.Ink, true);
            Controls.Add(title);
            VisualTheme.AllowDrag(title, this);
            VisualTheme.AllowDrag(this, this);

            int tabW = S(72);
            int tabH = S(26);
            int tabPad = S(2);
            int tabGap = S(2);
            int tabsWidth = tabPad * 2 + tabW * 3 + tabGap * 2;
            var tabs = new SurfacePanel {
                Location = new Point(winWidth - S(50) - tabsWidth, S(12)),
                Size = new Size(tabsWidth, tabH + tabPad * 2),
                Fill = VisualTheme.Surface,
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
                Location = new Point(winWidth - S(42), S(13)),
                DangerHover = true,
                AccessibleName = "关闭设置"
            };
            close.Click += (s, e) => Close();
            hintTip.SetToolTip(close, "关闭 · Esc");
            Controls.Add(close);

            generalPage = new Panel {
                Location = new Point(S(16), headerH),
                Size = new Size(pageWidth, pageHeight),
                BackColor = VisualTheme.SheetBottom
            };
            shortcutPage = new Panel {
                Location = generalPage.Location,
                Size = generalPage.Size,
                BackColor = VisualTheme.SheetBottom,
                Visible = false
            };
            Controls.Add(generalPage);
            Controls.Add(shortcutPage);
            cloudPage = new Panel { Location = generalPage.Location, Size = generalPage.Size, BackColor = VisualTheme.SheetBottom, Visible = false };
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
            if (!shortcuts && shortcutList != null) shortcutList.CancelRecording();
            generalPage.Visible = !shortcuts;
            shortcutPage.Visible = shortcuts;
            generalTab.Primary = !shortcuts;
            shortcutTab.Primary = shortcuts;
            cloudTab.Primary = false;
            cloudPage.Visible = false;
            if (shortcuts)
            {
                if (resetShortcutsButton != null && !resetShortcutsButton.IsDisposed)
                    resetShortcutsButton.Enabled = AppPreferences.HasCustomShortcuts();
                shortcutPage.BringToFront();
            }
            else generalPage.BringToFront();
        }

        internal void ShowCloudPage()
        {
            if (shortcutList != null) shortcutList.CancelRecording();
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
            var card = new SurfacePanel { Size = new Size(pageWidth, S(136)), Fill = VisualTheme.Paper };
            card.Controls.Add(VisualTheme.Label("阿里云 · 通用翻译", S(14), S(12), S(180), S(22), 9f, VisualTheme.Ink, false));
            int statusW = S(72);
            int testW = S(52);
            cloudStatus = new StatusPill { Location = new Point(pageWidth - S(14) - statusW, S(12)), Size = new Size(statusW, S(22)),
                Text = AliyunTranslationClient.IsConfigured ? "已配置" : "未配置",
                Tone = AliyunTranslationClient.IsConfigured ? PillTone.Success : PillTone.Neutral };
            card.Controls.Add(cloudStatus);
            cloudTestButton = new PillButton { Text = "测试", Location = new Point(cloudStatus.Left - S(8) - testW, S(12)),
                Size = new Size(testW, S(22)), Bordered = true, AccessibleName = "测试云翻译连接" };
            cloudTestButton.Click += async (s, e) => await TestCloudAsync();
            hintTip.SetToolTip(cloudTestButton, "发送一条测试短句，验证真实接口；不使用缓存或本地翻译。");
            card.Controls.Add(cloudTestButton);
            card.Controls.Add(VisualTheme.Label("AccessKey ID", S(14), S(48), S(116), S(22), 8.5f, VisualTheme.Muted, false));
            card.Controls.Add(VisualTheme.Label("AccessKey Secret", S(14), S(89), S(116), S(22), 8.5f, VisualTheme.Muted, false));
            aliyunIdInput = CloudKeyField(card, S(42), AppPreferences.AliyunAccessKeyId, "阿里云 AccessKey ID");
            aliyunSecretInput = CloudKeyField(card, S(83), AppPreferences.AliyunAccessKeySecret, "阿里云 AccessKey Secret");
            EventHandler changed = (s, e) => {
                var pending = cloudTest;
                if (pending != null) { try { pending.Cancel(); } catch (ObjectDisposedException) { } }
                AppPreferences.SetAliyunKeys(aliyunIdInput.Text, aliyunSecretInput.Text);
                cloudStatus.Text = AliyunTranslationClient.IsConfigured ? "待保存" : "未配置";
                cloudStatus.Tone = AliyunTranslationClient.IsConfigured ? PillTone.Warning : PillTone.Neutral;
                pendingSave = true; saveTimer.Stop(); saveTimer.Start();
            };
            aliyunIdInput.TextChanged += changed; aliyunSecretInput.TextChanged += changed;
            cloudPage.Controls.Add(card);
            cloudHint = VisualTheme.Label("默认本地；右键翻译切换云端，仅发送文字。", S(2), S(148), pageWidth - S(4), S(22), 8.25f, VisualTheme.Muted, false);
            cloudPage.Controls.Add(cloudHint);
            var billing = VisualTheme.Label("每月 100 万字符免费，超额按阿里云官方标准计费。", S(2), S(172), pageWidth - S(4), S(22), 8.25f, VisualTheme.Muted, false);
            hintTip.SetToolTip(billing, "免费额度由阿里云账户共享；以云端实际用量为准。");
            cloudPage.Controls.Add(billing);
            var help = new LinkLabel { Text = "开通通用版 / 获取凭证", AutoSize = true, Location = new Point(S(2), S(220)),
                Font = VisualTheme.BodyFont, LinkColor = VisualTheme.Muted, ActiveLinkColor = VisualTheme.Accent,
                VisitedLinkColor = VisualTheme.Muted, LinkBehavior = LinkBehavior.HoverUnderline };
            help.LinkClicked += (s, e) => {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "https://help.aliyun.com/zh/machine-translation/developer-reference/api-alimt-2018-10-12-translategeneral") { UseShellExecute = true }); }
                catch (Exception) { cloudHint.ForeColor = VisualTheme.DangerInk; cloudHint.Text = "无法打开帮助页面。"; }
            };
            hintTip.SetToolTip(help, "开通阿里云机器翻译通用版；建议使用仅有翻译权限的 RAM 凭证。");
            cloudPage.Controls.Add(help);
        }

        private async System.Threading.Tasks.Task TestCloudAsync()
        {
            if (cloudTest != null) return;
            PersistSettings();
            var request = new System.Threading.CancellationTokenSource(); cloudTest = request;
            cloudTestButton.Enabled = false; cloudStatus.Text = "测试中"; cloudStatus.Tone = PillTone.Warning;
            cloudHint.ForeColor = VisualTheme.Muted;
            try
            {
                long ms = await AliyunTranslationClient.Default.TestConnectionAsync(request.Token);
                if (IsDisposed) return;
                cloudStatus.Text = "可用"; cloudStatus.Tone = PillTone.Success;
                cloudHint.ForeColor = VisualTheme.SuccessInk;
                cloudHint.Text = "真实接口调用成功 · " + ms + " ms";
                hintTip.SetToolTip(cloudHint, "已请求 TranslateGeneral 并收到译文；没有使用缓存或本地降级。");
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed) { cloudStatus.Text = "已取消"; cloudStatus.Tone = PillTone.Neutral; }
            }
            catch (CloudTranslationException ex)
            {
                if (IsDisposed) return;
                cloudStatus.Text = "不可用"; cloudStatus.Tone = PillTone.Danger;
                cloudHint.ForeColor = VisualTheme.DangerInk;
                cloudHint.Text = ex.Message;
                hintTip.SetToolTip(cloudHint, ex.Message == "云端权限不足" ? "请核对 RAM 的 alimt:TranslateGeneral 权限，并确认机器翻译通用版已开通。" : ex.Message);
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                cloudStatus.Text = "不可用"; cloudStatus.Tone = PillTone.Danger;
                cloudHint.ForeColor = VisualTheme.DangerInk;
                cloudHint.Text = "测试失败：" + ex.Message;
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
            var field = new SurfacePanel { Location = new Point(S(134), top), Size = new Size(pageWidth - S(148), S(34)),
                Radius = VisualTheme.RadiusField, Fill = VisualTheme.Field, Bordered = true };
            var input = new TextBox { Location = new Point(S(9), S(8)), Size = new Size(field.Width - S(46), S(20)),
                Text = value, UseSystemPasswordChar = true, BorderStyle = BorderStyle.None,
                Font = keyInputFont, BackColor = VisualTheme.Field, ForeColor = VisualTheme.Ink, AccessibleName = name, MaxLength = 256 };
            input.GotFocus += (s, e) => { field.FocusedRing = true; field.Fill = VisualTheme.Paper; input.BackColor = VisualTheme.Paper; };
            input.LostFocus += (s, e) => { field.FocusedRing = false; field.Fill = VisualTheme.Field; input.BackColor = VisualTheme.Field; };
            var show = new IconButton { Glyph = Glyph.Eye, Size = new Size(S(28), S(28)), Location = new Point(field.Width - S(31), S(3)), AccessibleName = "显示凭证" };
            show.Click += (s, e) => { input.UseSystemPasswordChar = !input.UseSystemPasswordChar;
                show.Glyph = input.UseSystemPasswordChar ? Glyph.Eye : Glyph.EyeOff;
                show.AccessibleName = input.UseSystemPasswordChar ? "显示凭证" : "隐藏凭证"; hintTip.SetToolTip(show, show.AccessibleName); };
            hintTip.SetToolTip(show, "显示凭证");
            field.Controls.Add(input); field.Controls.Add(show); parent.Controls.Add(field); return input;
        }

        private void BuildGeneralPage()
        {
            var keyCard = new SurfacePanel { Size = new Size(pageWidth, S(118)), Fill = VisualTheme.Paper };
            keyCard.Controls.Add(VisualTheme.Label("DeepSeek API 密钥", S(14), S(12), S(220), S(22), 9f, VisualTheme.Ink, false));
            bool hasKey = !string.IsNullOrWhiteSpace(AppPreferences.ApiKey);
            int statusW = S(72);
            keyStatus = new StatusPill {
                Location = new Point(pageWidth - S(14) - statusW, S(12)),
                Size = new Size(statusW, S(22)),
                Text = hasKey ? "已配置" : "未配置",
                Tone = hasKey ? PillTone.Success : PillTone.Neutral
            };
            keyCard.Controls.Add(keyStatus);

            var keyField = new SurfacePanel {
                Location = new Point(S(14), S(42)),
                Size = new Size(pageWidth - S(28), S(36)),
                Radius = VisualTheme.RadiusField,
                Fill = VisualTheme.Field,
                Bordered = true
            };
            keyInput = new TextBox {
                Location = new Point(S(10), S(9)),
                Size = new Size(keyField.Width - S(50), S(20)),
                Text = AppPreferences.ApiKey,
                UseSystemPasswordChar = true,
                BorderStyle = BorderStyle.None,
                BackColor = VisualTheme.Field,
                ForeColor = VisualTheme.Ink,
                AccessibleName = "DeepSeek API 密钥",
                Font = keyInputFont
            };
            keyInput.GotFocus += (s, e) => { keyField.FocusedRing = true; keyField.Fill = VisualTheme.Paper; keyInput.BackColor = VisualTheme.Paper; };
            keyInput.LostFocus += (s, e) => { keyField.FocusedRing = false; keyField.Fill = VisualTheme.Field; keyInput.BackColor = VisualTheme.Field; };
            keyInput.HandleCreated += (s, e) => SendMessage(keyInput.Handle, EM_SETCUEBANNER, new IntPtr(1), "sk-...");
            keyInput.TextChanged += (s, e) => {
                if (keyInput.Text == AppPreferences.ApiKey) return;
                AppPreferences.SetApiKey(keyInput.Text);
                bool configured = !string.IsNullOrWhiteSpace(keyInput.Text);
                keyStatus.Text = configured ? "待保存" : "未配置";
                keyStatus.Tone = configured ? PillTone.Warning : PillTone.Neutral;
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

            keyHint = VisualTheme.Label("", S(14), S(85), pageWidth - S(28), S(22), 8.25f, VisualTheme.Muted, false);
            keyHint.AutoEllipsis = true;
            SetKeyHint(AppPreferences.LoadNotice ?? "");
            keyCard.Controls.Add(keyHint);
            generalPage.Controls.Add(keyCard);

            var behavior = new SurfacePanel {
                Location = new Point(0, S(128)),
                Size = new Size(pageWidth, S(68)),
                Fill = VisualTheme.Paper
            };
            var behaviorTitle = VisualTheme.Label("复制或保存图片后关闭截图", S(14), S(12), pageWidth - S(80), S(22), 9f, VisualTheme.Ink, false);
            var behaviorDesc = VisualTheme.Label("复制或保存完成后自动关闭悬浮预览", S(14), S(35), pageWidth - S(80), S(20), 8.25f, VisualTheme.Muted, false);
            var toggle = new Switch {
                Location = new Point(pageWidth - S(14) - S(40), S(22)),
                Size = new Size(S(40), S(22)),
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
            behavior.Controls.Add(behaviorDesc);
            behavior.Controls.Add(toggle);
            generalPage.Controls.Add(behavior);

            var dataFolder = new LinkLabel {
                Text = "打开设置文件夹", AutoSize = true, Location = new Point(S(2), S(220)),
                Font = VisualTheme.BodyFont, LinkColor = VisualTheme.Muted,
                ActiveLinkColor = VisualTheme.Accent, VisitedLinkColor = VisualTheme.Muted,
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
                catch (Exception ex) { SetKeyHint("无法打开设置文件夹：" + ex.Message, true); }
            };
            generalPage.Controls.Add(dataFolder);
        }

        private void SetKeyHint(string text, bool isError = false)
        {
            string value = string.IsNullOrWhiteSpace(text) ? DefaultKeyHint : text;
            bool warn = isError || (!string.IsNullOrWhiteSpace(text) &&
                (text.IndexOf("失败", StringComparison.Ordinal) >= 0 ||
                 text.IndexOf("无法", StringComparison.Ordinal) >= 0 ||
                 text.IndexOf("损坏", StringComparison.Ordinal) >= 0));
            keyHint.ForeColor = warn ? VisualTheme.DangerInk : VisualTheme.Muted;
            keyHint.Text = value;
            hintTip.SetToolTip(keyHint, value);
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
                keyStatus.Tone = hasKey ? PillTone.Success : PillTone.Neutral;
                SetKeyHint("");
                cloudStatus.Text = AliyunTranslationClient.IsConfigured ? "已保存" : "未配置";
                cloudStatus.Tone = AliyunTranslationClient.IsConfigured ? PillTone.Success : PillTone.Neutral;
                return true;
            }
            else
            {
                keyStatus.Text = "保存失败";
                keyStatus.Tone = PillTone.Danger;
                SetKeyHint("保存设置失败：" + error, true);
                if (cloudStatus != null) { cloudStatus.Text = "保存失败"; cloudStatus.Tone = PillTone.Danger; }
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
            int footerHeight = S(30);
            int listHeight = Math.Max(S(180), pageHeight - footerHeight);
            shortcutList = new ShortcutList { Location = new Point(0, 0), Size = new Size(pageWidth, listHeight) };
            shortcutList.RecordingChanged += (recording) => {
                if (recording) SetShortcutHint("请按下新快捷键组合（Esc 取消，不支持 Win 键）", VisualTheme.Accent);
            };
            shortcutList.Feedback += (ok, message) => {
                if (ok)
                {
                    pendingSave = true;
                    saveTimer.Stop();
                    saveTimer.Start();
                    if (resetShortcutsButton != null) resetShortcutsButton.Enabled = AppPreferences.HasCustomShortcuts();
                    SetShortcutHint(message, VisualTheme.SuccessInk);
                }
                else
                {
                    SetShortcutHint(message, VisualTheme.DangerInk);
                }
            };
            // Keep ShortcutList at index 0 for deterministic layout inspection and tab order.
            shortcutPage.Controls.Add(shortcutList);

            int resetW = S(84);
            int resetH = S(24);
            int footerTop = pageHeight - S(25);
            shortcutHint = VisualTheme.Label(DefaultShortcutHint, S(2), footerTop + S(2),
                Math.Max(S(120), pageWidth - resetW - S(10)), S(20), 8.25f, VisualTheme.Muted, false);
            shortcutHint.AutoEllipsis = true;
            hintTip.SetToolTip(shortcutHint, DefaultShortcutHint);
            shortcutPage.Controls.Add(shortcutHint);

            resetShortcutsButton = new PillButton {
                Text = "恢复默认",
                Location = new Point(pageWidth - resetW, footerTop),
                Size = new Size(resetW, resetH),
                Bordered = true,
                Enabled = AppPreferences.HasCustomShortcuts(),
                AccessibleName = "恢复默认快捷键"
            };
            resetShortcutsButton.Click += (s, e) => {
                shortcutList.CancelRecording();
                if (AppPreferences.ResetShortcuts())
                {
                    pendingSave = true;
                    saveTimer.Stop();
                    saveTimer.Start();
                }
                resetShortcutsButton.Enabled = AppPreferences.HasCustomShortcuts();
                SetShortcutHint("已恢复全部默认快捷键", VisualTheme.SuccessInk);
                shortcutList.Invalidate();
            };
            hintTip.SetToolTip(resetShortcutsButton, "将所有可自定义快捷键恢复为初始默认设置");
            shortcutPage.Controls.Add(resetShortcutsButton);
        }

        private void SetShortcutHint(string text, Color color)
        {
            if (shortcutHint == null || shortcutHint.IsDisposed) return;
            string value = string.IsNullOrWhiteSpace(text) ? DefaultShortcutHint : text;
            shortcutHint.ForeColor = color;
            shortcutHint.Text = value;
            hintTip.SetToolTip(shortcutHint, value);
        }

        internal enum PillTone { Neutral, Success, Warning, Danger }

        private sealed class StatusPill : Control
        {
            private readonly float dpiScale;
            private PillTone tone = PillTone.Neutral;
            public PillTone Tone { get { return tone; } set { if (tone == value) return; tone = value; Invalidate(); } }
            public bool Active { get { return tone == PillTone.Success; } set { Tone = value ? PillTone.Success : PillTone.Neutral; } }
            private int S(int dip) { return VisualTheme.Scale(dip, dpiScale); }

            public StatusPill()
            {
                dpiScale = VisualTheme.ScreenDpiScale();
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
                e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                Color bg, dotColor, fg;
                switch (tone)
                {
                    case PillTone.Success:
                        bg = VisualTheme.SuccessFill;
                        dotColor = VisualTheme.Success;
                        fg = VisualTheme.SuccessInk;
                        break;
                    case PillTone.Warning:
                        bg = VisualTheme.WarningFill;
                        dotColor = VisualTheme.Warning;
                        fg = VisualTheme.WarningInk;
                        break;
                    case PillTone.Danger:
                        bg = VisualTheme.DangerFill;
                        dotColor = VisualTheme.Danger;
                        fg = VisualTheme.DangerInk;
                        break;
                    default:
                        bg = VisualTheme.Field;
                        dotColor = VisualTheme.Track;
                        fg = VisualTheme.Muted;
                        break;
                }
                using (GraphicsPath path = VisualTheme.Round(ClientRectangle, Height / 2))
                using (var fill = new SolidBrush(bg))
                    e.Graphics.FillPath(fill, path);
                int dotSize = Math.Max(5, S(6));
                int dotX = S(10);
                int dotY = (Height - dotSize) / 2;
                using (var dot = new SolidBrush(dotColor))
                    e.Graphics.FillEllipse(dot, dotX, dotY, dotSize, dotSize);
                int textLeft = dotX + dotSize + S(3);
                Rectangle textBounds = new Rectangle(textLeft, 0, Math.Max(1, Width - textLeft - S(4)), Height);
                TextRenderer.DrawText(e.Graphics, Text, Font, textBounds, fg, bg,
                    TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
        }

    }

    internal sealed class ShortcutList : Control
    {
        private sealed class ShortcutRow
        {
            public readonly string Label;
            public readonly ShortcutAction? Action;
            public readonly string FixedSpec;

            public ShortcutRow(string label, ShortcutAction action)
            {
                Label = label;
                Action = action;
            }

            public ShortcutRow(string label, string fixedSpec)
            {
                Label = label;
                FixedSpec = fixedSpec;
            }

            public bool Editable { get { return Action.HasValue; } }
            public string Spec { get { return Action.HasValue ? AppPreferences.FormatDisplay(Action.Value) : FixedSpec; } }
        }

        private const TextFormatFlags LineFlags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
        private readonly float dpiScale;
        private readonly int topPad;
        private readonly int bottomPad;
        private readonly int rowHeight;
        private readonly int columnGap;
        private readonly int captionHeight;
        private readonly int capHeight;
        private readonly Action shortcutsChangedHandler;
        private int S(int dip) { return VisualTheme.Scale(dip, dpiScale); }

        private static readonly ShortcutRow[] captureRows = {
            new ShortcutRow("截图", ShortcutAction.Capture),
            new ShortcutRow("全屏选区", ShortcutAction.SelectAll),
            new ShortcutRow("贴出剪贴板", ShortcutAction.Paste),
            new ShortcutRow("复制图片", ShortcutAction.Copy),
            new ShortcutRow("保存图片", ShortcutAction.Save),
            new ShortcutRow("翻译", ShortcutAction.Translate),
            new ShortcutRow("复制颜色", ShortcutAction.CopyColor),
            new ShortcutRow("颜色格式", "Shift"),
            new ShortcutRow("关闭截图", "Esc")
        };
        private static readonly ShortcutRow[] editRows = {
            new ShortcutRow("提问", ShortcutAction.Ask),
            new ShortcutRow("发送问题", "Enter"),
            new ShortcutRow("换行", "Shift + Enter"),
            new ShortcutRow("选区微调", "← ↑ → ↓"),
            new ShortcutRow("粗调", "Shift + 方向"),
            new ShortcutRow("正方形", "Shift + 拖动"),
            new ShortcutRow("撤销标注", ShortcutAction.Undo),
            new ShortcutRow("还原预览", ShortcutAction.ResetZoom)
        };

        private int hoverCol = -1;
        private int hoverRow = -1;
        private int recordingCol = -1;
        private int recordingRow = -1;
        private bool captureHookSuspended;

        public event Action<bool> RecordingChanged;
        public event Action<bool, string> Feedback;
        public bool IsRecording { get { return recordingCol >= 0 && recordingRow >= 0; } }

        public ShortcutList()
        {
            dpiScale = VisualTheme.ScreenDpiScale();
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
            BackColor = Color.Transparent;
            Font = VisualTheme.BodyFont;
            TabStop = true;
            AccessibleName = "快捷键列表";
            int bodyLineH = TextRenderer.MeasureText("缩", VisualTheme.BodyFont, Size.Empty, LineFlags).Height;
            int capLineH = TextRenderer.MeasureText("Ctrl", VisualTheme.CaptionFont, Size.Empty, LineFlags).Height;
            topPad = S(10);
            bottomPad = S(10);
            columnGap = S(18);
            captionHeight = Math.Max(S(20), bodyLineH + S(4));
            rowHeight = Math.Max(S(23), Math.Max(bodyLineH + S(4), capLineH + S(7)));
            capHeight = Math.Max(S(17), capLineH + S(3));
            shortcutsChangedHandler = () => { if (!IsDisposed) Invalidate(); };
            AppPreferences.ShortcutsChanged += shortcutsChangedHandler;
        }

        private void SuspendCaptureHook(bool suspend)
        {
            if (suspend == captureHookSuspended) return;
            captureHookSuspended = suspend;
            if (suspend) System.Threading.Interlocked.Increment(ref TrayContext.ShortcutCaptureDepth);
            else System.Threading.Interlocked.Decrement(ref TrayContext.ShortcutCaptureDepth);
        }

        private ShortcutRow RowAt(int col, int row)
        {
            ShortcutRow[] rows = col == 0 ? captureRows : (col == 1 ? editRows : null);
            if (rows == null || row < 0 || row >= rows.Length) return null;
            return rows[row];
        }

        public void CancelRecording()
        {
            bool wasRecording = IsRecording;
            recordingCol = -1;
            recordingRow = -1;
            SuspendCaptureHook(false);
            if (!wasRecording) return;
            Invalidate();
            var rc = RecordingChanged;
            if (rc != null) rc(false);
        }

        private void BeginRecording(int col, int row)
        {
            ShortcutRow target = RowAt(col, row);
            if (target == null || !target.Editable) return;
            if (recordingCol == col && recordingRow == row)
            {
                CancelRecording();
                var fb = Feedback;
                if (fb != null) fb(true, "已取消修改");
                return;
            }
            recordingCol = col;
            recordingRow = row;
            SuspendCaptureHook(true);
            Focus();
            Invalidate();
            var rc = RecordingChanged;
            if (rc != null) rc(true);
        }

        private bool HitRow(Point point, out int col, out int row)
        {
            col = -1;
            row = -1;
            int half = Width / 2;
            int targetCol = point.X < half ? 0 : 1;
            ShortcutRow[] rows = targetCol == 0 ? captureRows : editRows;
            int colLeft = targetCol == 0 ? 0 : (half + columnGap / 2);
            int colWidth = targetCol == 0 ? half : (Width - colLeft);
            if (point.X < colLeft + S(6) || point.X > colLeft + colWidth - S(6)) return false;

            int avail = Math.Max(rows.Length * S(16), Height - topPad - bottomPad - captionHeight);
            int effectiveRowH = Math.Min(rowHeight, avail / Math.Max(1, rows.Length));
            int top = topPad + captionHeight;
            int relY = point.Y - top;
            if (relY < 0 || effectiveRowH <= 0) return false;
            int idx = relY / effectiveRowH;
            if (idx < 0 || idx >= rows.Length) return false;
            col = targetCol;
            row = idx;
            return true;
        }

        private void CommitRecordedBinding(ShortcutBinding candidate)
        {
            ShortcutRow target = RowAt(recordingCol, recordingRow);
            if (target == null || !target.Editable)
            {
                CancelRecording();
                return;
            }
            ShortcutAction action = target.Action.Value;
            string error;
            if (AppPreferences.TrySetShortcut(action, candidate, out error))
            {
                CancelRecording();
                var fb = Feedback;
                if (fb != null) fb(true, AppPreferences.ActionName(action) + " 已设为 " + candidate.ToDisplayString());
            }
            else
            {
                Invalidate();
                var fb = Feedback;
                if (fb != null) fb(false, error);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int col, row;
            bool editable = HitRow(e.Location, out col, out row) && RowAt(col, row).Editable;
            if (!editable) { col = -1; row = -1; }
            Cursor = editable ? Cursors.Hand : Cursors.Default;
            if (hoverCol != col || hoverRow != row)
            {
                hoverCol = col;
                hoverRow = row;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverCol != -1 || hoverRow != -1)
            {
                hoverCol = -1;
                hoverRow = -1;
                Invalidate();
            }
            Cursor = Cursors.Default;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int col, row;
            if (HitRow(e.Location, out col, out row) && RowAt(col, row).Editable)
                BeginRecording(col, row);
            else if (IsRecording)
            {
                CancelRecording();
                var fb = Feedback;
                if (fb != null) fb(true, "已取消修改");
            }
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            CancelRecording();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (IsRecording && (msg.Msg == 0x0100 || msg.Msg == 0x0104))
            {
                Keys keyCode = keyData & Keys.KeyCode;
                if (keyCode == Keys.Escape)
                {
                    CancelRecording();
                    var fb = Feedback;
                    if (fb != null) fb(true, "已取消修改");
                    return true;
                }
                if (ShortcutBinding.IsModifierKey(keyCode))
                    return true;
                bool ctrl = (keyData & Keys.Control) != 0;
                bool shift = (keyData & Keys.Shift) != 0;
                bool alt = (keyData & Keys.Alt) != 0;
                CommitRecordedBinding(new ShortcutBinding(keyCode, ctrl, shift, alt));
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            // PrintScreen raises WM_KEYUP without a prior WM_KEYDOWN on Windows.
            if (IsRecording && e.KeyCode == Keys.Snapshot)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                CommitRecordedBinding(new ShortcutBinding(Keys.Snapshot, e.Control, e.Shift, e.Alt));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SuspendCaptureHook(false);
                if (shortcutsChangedHandler != null) AppPreferences.ShortcutsChanged -= shortcutsChangedHandler;
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (GraphicsPath card = VisualTheme.Round(ClientRectangle, VisualTheme.RadiusCard))
            using (var white = new SolidBrush(VisualTheme.Paper))
            using (var border = new Pen(VisualTheme.Border))
            {
                e.Graphics.FillPath(white, card);
                e.Graphics.DrawPath(border, card);
            }
            int half = Width / 2;
            using (var divider = new Pen(VisualTheme.Field))
                e.Graphics.DrawLine(divider, half, S(12), half, Height - S(12));
            DrawColumn(e.Graphics, 0, 0, half, "截图与取色", captureRows);
            DrawColumn(e.Graphics, 1, half + columnGap / 2, Width - half - columnGap / 2, "预览与标注", editRows);
        }

        private void DrawColumn(Graphics graphics, int colIndex, int left, int width, string caption, ShortcutRow[] rows)
        {
            int right = left + width - S(12);
            int innerLeft = left + S(14);
            TextRenderer.DrawText(graphics, caption, VisualTheme.CaptionFont, new Rectangle(innerLeft, topPad, width - S(24), captionHeight),
                VisualTheme.Muted, VisualTheme.Paper,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            int avail = Math.Max(rows.Length * S(16), Height - topPad - bottomPad - captionHeight);
            int effectiveRowH = Math.Min(rowHeight, avail / Math.Max(1, rows.Length));
            int effectiveCapH = Math.Min(capHeight, Math.Max(S(15), effectiveRowH - S(4)));
            for (int i = 0; i < rows.Length; i++)
            {
                ShortcutRow row = rows[i];
                int y = topPad + captionHeight + i * effectiveRowH;
                bool recording = recordingCol == colIndex && recordingRow == i;
                bool hovered = !recording && row.Editable && hoverCol == colIndex && hoverRow == i;
                Color rowBack = recording ? VisualTheme.AccentTint : (hovered ? VisualTheme.Hover : VisualTheme.Paper);
                if (recording || hovered)
                {
                    Rectangle highlight = new Rectangle(innerLeft - S(6), y + S(1), Math.Max(S(24), width - S(16)), effectiveRowH - S(2));
                    using (GraphicsPath rowPath = VisualTheme.Round(highlight, S(5)))
                    using (var fill = new SolidBrush(rowBack))
                    {
                        graphics.FillPath(fill, rowPath);
                        if (recording)
                        {
                            using (var ring = new Pen(VisualTheme.AccentRing))
                                graphics.DrawPath(ring, rowPath);
                        }
                    }
                }
                int keyLeft = recording
                    ? DrawRecordingBadge(graphics, y, effectiveRowH, effectiveCapH, right, rowBack)
                    : DrawKeycaps(graphics, row.Spec, y, effectiveRowH, effectiveCapH, right, rowBack, row.Editable, hovered);
                int labelWidth = Math.Max(0, keyLeft - innerLeft - S(6));
                Color labelColor = recording ? VisualTheme.Accent : (row.Editable ? VisualTheme.Ink : VisualTheme.Muted);
                TextRenderer.DrawText(graphics, row.Label, Font, new Rectangle(innerLeft, y, labelWidth, effectiveRowH),
                    labelColor, rowBack,
                    TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        private int DrawRecordingBadge(Graphics g, int rowTop, int effectiveRowH, int effectiveCapH, int right, Color rowBack)
        {
            string prompt = "请按键…";
            Size measured = TextRenderer.MeasureText(prompt, VisualTheme.CaptionFont, Size.Empty, LineFlags);
            int capWidth = Math.Max(S(54), measured.Width + S(14));
            int capTop = rowTop + (effectiveRowH - effectiveCapH) / 2;
            Rectangle badge = new Rectangle(right - capWidth, capTop, capWidth, effectiveCapH);
            using (GraphicsPath path = VisualTheme.Round(badge, S(4)))
            using (var fill = new SolidBrush(VisualTheme.Accent))
                g.FillPath(fill, path);
            TextRenderer.DrawText(g, prompt, VisualTheme.CaptionFont, badge, VisualTheme.Paper, VisualTheme.Accent,
                TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            return badge.Left;
        }

        // Draws the key capsules right-aligned to right and returns the x they start at,
        // so the action label can be clipped before it runs underneath them.
        private int DrawKeycaps(Graphics g, string spec, int rowTop, int effectiveRowH, int effectiveCapH, int right,
            Color rowBack, bool editable, bool hovered)
        {
            string[] parts = spec.Split(new[] { " + " }, StringSplitOptions.RemoveEmptyEntries);
            int capTop = rowTop + (effectiveRowH - effectiveCapH) / 2;
            int minCapW = S(22);
            int capPadW = S(10);
            int plusW = S(9);
            int gap = S(2);
            Color capBg = hovered ? VisualTheme.Paper : VisualTheme.Surface;
            Color capEdge = hovered ? VisualTheme.AccentRing : (editable ? VisualTheme.BorderStrong : VisualTheme.Border);
            Color capInk = editable ? (hovered ? VisualTheme.Accent : VisualTheme.GraphiteHover) : VisualTheme.Muted;
            for (int i = parts.Length - 1; i >= 0; i--)
            {
                string part = parts[i];
                Size measured = TextRenderer.MeasureText(part, VisualTheme.CaptionFont, Size.Empty, LineFlags);
                int capWidth = Math.Max(minCapW, measured.Width + capPadW);
                Rectangle cap = new Rectangle(right - capWidth, capTop, capWidth, effectiveCapH);
                using (GraphicsPath path = VisualTheme.Round(cap, S(4)))
                using (var fill = new SolidBrush(capBg))
                using (var edge = new Pen(capEdge))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(edge, path);
                }
                TextRenderer.DrawText(g, part, VisualTheme.CaptionFont, cap, capInk, capBg,
                    TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                right = cap.Left - gap;
                if (i > 0)
                {
                    Rectangle plusBox = new Rectangle(right - plusW, capTop, plusW, effectiveCapH);
                    TextRenderer.DrawText(g, "+", VisualTheme.CaptionFont, plusBox, VisualTheme.Track, rowBack,
                        TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    right = plusBox.Left - gap;
                }
            }
            return right;
        }
    }
}










