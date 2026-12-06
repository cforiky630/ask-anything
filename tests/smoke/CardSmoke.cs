using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

// The question UI is one compact input bar. Each answer opens a card under it that
// sizes to its content, can be detached and pinned, and only closes from its X.
internal static class CardSmoke
{
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private static void Pump(int ms)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        do { Application.DoEvents(); Thread.Sleep(10); } while (watch.ElapsedMilliseconds < ms);
    }

    private static void Shot(Form form, string name)
    {
        DwmFlush();
        using (var bitmap = new Bitmap(form.Width, form.Height))
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            IntPtr dc = g.GetHdc();
            try { PrintWindow(form.Handle, dc, 2); }
            finally { g.ReleaseHdc(dc); }
        }
    }
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

    private static bool TopMost(Form form) { return (GetWindowLong(form.Handle, -20) & 0x8) != 0; }

    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type previewType = app.GetType("AskEverywhere.CapturePreviewForm", true);
        Type kindType = app.GetType("AskEverywhere.ResultKind", true);
        Rectangle work = Screen.PrimaryScreen.WorkingArea;
        Rectangle selection = new Rectangle(work.Left + 120, work.Top + 120, 360, 220);
        var image = new Bitmap(selection.Width, selection.Height);
        using (Graphics g = Graphics.FromImage(image)) g.Clear(Color.SteelBlue);
        var preview = (Form)Activator.CreateInstance(previewType, new object[] { image, selection, new Action(() => { }) });
        preview.Show();
        Pump(150);

        // 1. Opening the question shows only the input bar right under the toolbar entry.
        previewType.GetMethod("OpenQuestion").Invoke(preview, null);
        Pump(200);
        var toolbar = (Form)previewType.GetField("toolbar", Any).GetValue(preview);
        var bar = (Form)previewType.GetField("questionBar", Any).GetValue(preview);
        if (bar == null || !bar.Visible || toolbar == null) return 1;
        object card0 = previewType.GetField("attachedCard", Any).GetValue(preview);
        Console.WriteLine("toolbar=" + toolbar.Bounds + " bar=" + bar.Bounds + " card_before_answer=" + (card0 == null ? "none" : "present"));
        if (card0 != null || bar.Height > 80 || bar.Top < toolbar.Bottom) return 2;
        foreach (Control c in bar.Controls[0].Controls)
            if (c is Label) return 3;
        Shot(bar, "card-bar-empty.png");
        var input = (TextBox)bar.GetType().GetField("question", Any).GetValue(bar);
        if (!input.Focused) { Console.WriteLine("input not focused"); }
        int singleHeight = bar.Height;
        input.Text = "这张图里的表格第三列代表什么意思？请顺便解释一下第二行为什么数值比其他行高很多，以及它和标题的关系是什么样的。";
        Pump(80);
        Console.WriteLine("bar_grow " + singleHeight + " -> " + bar.Height);
        if (bar.Height <= singleHeight) return 4;
        Shot(bar, "card-bar-multiline.png");
        input.Text = "";
        Pump(50);
        if (bar.Height != singleHeight) return 5;

        // 2. An answer becomes a new card directly under the bar, sized to its text.
        MethodInfo create = previewType.GetMethod("CreateCard", Any);
        var card = (Form)create.Invoke(preview, new object[] { Enum.Parse(kindType, "Answer"), "第三列是什么意思？" });
        Type cardType = card.GetType();
        cardType.GetMethod("FinishResult").Invoke(card, new object[] { "**第三列**表示季度增长率。\n\n- 第二行偏高：一次性收入\n- 其余行稳定" });
        Pump(250);
        Console.WriteLine("card=" + card.Bounds + " bar=" + bar.Bounds);
        if (!card.Visible || card.Left != bar.Left || card.Top != bar.Bottom + 8) return 6;
        if (card.Height > 200) { Console.WriteLine("short answer left a tall card"); return 7; }
        if (!TopMost(card)) return 8;
        Shot(card, "card-answer.png");
        int shortHeight = card.Height;
        cardType.GetMethod("FinishResult").Invoke(card, new object[] { string.Join("\n", new string[14]).Replace("\n", "一行比较长的回答内容，用于测试卡片随内容增高。\n") });
        Pump(250);
        Console.WriteLine("card_grow " + shortHeight + " -> " + card.Height);
        if (card.Height <= shortHeight) return 9;
        Shot(card, "card-answer-long.png");

        // 2b. When content overflows MaxHeight, the themed scrollbar appears and scrolls.
        cardType.GetProperty("MaxHeight").SetValue(card, 240, null);
        Pump(150);
        var scroll = (Control)cardType.GetField("scroll", Any).GetValue(card);
        var view = (RichTextBox)cardType.GetField("view", Any).GetValue(card);
        if (!scroll.Visible || card.Height > 240) { Console.WriteLine("scrollbar did not appear on overflow"); return 20; }
        int topBefore = view.GetPositionFromCharIndex(0).Y;
        scroll.GetType().GetMethod("ScrollBy").Invoke(scroll, new object[] { 120 });
        Pump(50);
        int topAfter = view.GetPositionFromCharIndex(0).Y;
        Console.WriteLine("scroll_top " + topBefore + " -> " + topAfter);
        if (topAfter >= topBefore) { Console.WriteLine("content did not scroll"); return 21; }
        Shot(card, "card-answer-scrolled.png");

        // 3. Clicking somewhere else or toggling the question bar off must not close the card.
        preview.Activate();
        Pump(80);
        previewType.GetMethod("ToggleQuestion").Invoke(preview, null);
        Pump(80);
        if (bar.Visible || card.IsDisposed || !card.Visible) return 10;
        previewType.GetMethod("ToggleQuestion").Invoke(preview, null);
        Pump(80);
        if (!bar.Visible || card.IsDisposed || !card.Visible) return 10;

        // 4. Pin toggles topmost; unpinning detaches the card from the topmost owner.
        cardType.GetMethod("SetPinned").Invoke(card, new object[] { false });
        Pump(50);
        if ((bool)cardType.GetProperty("Pinned").GetValue(card, null)) return 11;
        cardType.GetMethod("SetPinned").Invoke(card, new object[] { true });
        Pump(50);
        if (!(bool)cardType.GetProperty("Pinned").GetValue(card, null)) return 12;

        // 5. Detaching frees the slot; a new answer gets a new card, the detached one stays.
        cardType.GetMethod("Detach").Invoke(card, null);
        Pump(50);
        if (previewType.GetField("attachedCard", Any).GetValue(preview) != null || card.Owner != null) return 13;
        Point detachedAt = card.Location;
        preview.Location = new Point(preview.Left + 40, preview.Top + 30);
        Pump(50);
        if (card.Location != detachedAt) return 14;
        var second = (Form)create.Invoke(preview, new object[] { Enum.Parse(kindType, "Answer"), "回答图中问题" });
        second.GetType().GetMethod("SetStatus").Invoke(second, new object[] { "正在回答…" });
        Pump(150);
        Console.WriteLine("pending_card=" + second.Bounds);
        if (second.Height > 90 || second.Top != bar.Bottom + 8) return 15;
        Shot(second, "card-pending.png");
        var third = (Form)create.Invoke(preview, new object[] { Enum.Parse(kindType, "Extraction"), "识别文字" });
        cardType.GetMethod("SetExtractedText").Invoke(third, new object[] { "测试复制不跳动" });
        Pump(80);
        if (!second.IsDisposed) { Console.WriteLine("previous attached card should make room"); return 16; }
        // Header buttons on the extraction card must be laid out on the right side, not at (0,0),
        // and the ask button must never disappear even after detaching or clicking the card.
        foreach (string name in new[] { "ask", "pin", "detach", "copy", "close" })
        {
            var btn = (Control)cardType.GetField(name, Any).GetValue(third);
            if (btn == null || btn.Left < 200 || btn.Top != 6) { Console.WriteLine("misplaced button " + name + "=" + (btn == null ? "null" : btn.Bounds.ToString())); return 22; }
        }
        int heightBeforeCopy = third.Height;
        cardType.GetMethod("CopyResult").Invoke(third, null);
        Pump(50);
        if (third.Height != heightBeforeCopy) { Console.WriteLine("card height jumped on copy: " + heightBeforeCopy + " -> " + third.Height); return 23; }
        cardType.GetMethod("Detach").Invoke(third, null);
        Pump(50);
        var askOnExtracted = (Control)cardType.GetField("ask", Any).GetValue(third);
        if (!askOnExtracted.Visible) { Console.WriteLine("ask button disappeared on extraction card"); return 24; }
        askOnExtracted.GetType().GetMethod("OnClick", Any).Invoke(askOnExtracted, new object[] { EventArgs.Empty });
        Pump(50);
        bool inTextMode = (bool)previewType.GetField("textMode", Any).GetValue(preview);
        string barCue = (string)bar.GetType().GetProperty("Cue", Any).GetValue(bar, null);
        if (!bar.Visible || !inTextMode || !barCue.Contains("文字")) { Console.WriteLine("failed to switch to text Q&A mode: " + barCue); return 25; }
        Type clientType = app.GetType("AskEverywhere.DeepSeekClient", true);
        const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        string textPrompt = (string)clientType.GetMethod("BuildTextPrompt", StaticAny).Invoke(null, new object[] { "测试复制不跳动", "", "翻译成英文" });
        if (!textPrompt.Contains("【识别文本】") || !textPrompt.Contains("测试复制不跳动") || !textPrompt.Contains("翻译成英文")) return 26;
        string imgPrompt = (string)clientType.GetMethod("BuildImagePrompt", StaticAny).Invoke(null, new object[] { "" });
        if (!imgPrompt.Contains("截图")) return 27;
        third.Close();

        // 6. The X closes a card; closing the preview keeps detached cards.
        preview.Close();
        preview.Dispose();
        Pump(100);
        if (!bar.IsDisposed) return 17;
        if (card.IsDisposed || !card.Visible) { Console.WriteLine("detached card closed with preview"); return 18; }
        var close = (Control)cardType.GetField("close", Any).GetValue(card);
        close.GetType().GetMethod("OnClick", Any).Invoke(close, new object[] { EventArgs.Empty });
        Pump(50);
        if (!card.IsDisposed) return 19;
        Console.WriteLine("card smoke ok");
        return 0;
    }
}
