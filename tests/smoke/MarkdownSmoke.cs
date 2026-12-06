using System;
using System.Collections;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Windows.Forms;

// Markdown, HTML, simple tables (pipe / HTML / TSV) and F3 clipboard pasting for
// both copied images and formatted text.
internal static class MarkdownSmoke
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type type = app.GetType("AskEverywhere.MarkdownView", true);
        using (var host = new Form { Size = new Size(420, 360) })
        {
            var view = (RichTextBox)Activator.CreateInstance(type);
            view.Size = new Size(380, 320);
            host.Controls.Add(view);
            host.Show();
            Application.DoEvents();

            const string md =
                "# 标题\n" +
                "**粗体** 和 *斜体* 与 `code`\n" +
                "- 项目一\n" +
                "1. 第一\n" +
                "> 引用\n" +
                "```\n" +
                "var x = 1;\n" +
                "```\n" +
                "[链接](https://example.com)\n" +
                "---\n" +
                "| 指标 | 当前值 | 状态 |\n" +
                "| :--- | :---: | ---: |\n" +
                "| 留存率 | **94.2%** | `正常` |\n";
            type.GetMethod("SetMarkdown").Invoke(view, new object[] { md });
            Application.DoEvents();
            string text = view.Text;
            Console.WriteLine("--- rendered ---");
            Console.WriteLine(text);
            string[] required = { "标题", "粗体", "斜体", "code", "项目一", "第一", "引用", "var x = 1;", "链接", "────", "指标", "留存率", "94.2%", "正常" };
            foreach (string must in required)
                if (!text.Contains(must)) { Console.WriteLine("missing: " + must); return 1; }
            if (text.Contains("**") || text.Contains("`code`")) { Console.WriteLine("markers left behind"); return 2; }
            if ((string)type.GetProperty("Markdown").GetValue(view, null) != md) return 3;

            // HTML fragment with headings, inline tags and <table>
            const string html =
                "<h2>季度汇总</h2>" +
                "<p>支持 <strong>HTML</strong> 与 <code>F3</code> 贴出</p>" +
                "<table><tr><th>模块</th><th>快捷键</th></tr><tr><td>截图</td><td>F1</td></tr><tr><td>贴出</td><td>F3</td></tr></table>";
            type.GetMethod("SetMarkdown").Invoke(view, new object[] { html });
            Application.DoEvents();
            string htmlRendered = view.Text;
            foreach (string must in new[] { "季度汇总", "HTML", "F3", "模块", "快捷键", "截图", "F1" })
                if (!htmlRendered.Contains(must)) { Console.WriteLine("html missing: " + must); return 6; }

            // TSV simple table
            const string tsv = "姓名\t部门\t得分\n张三\t研发\t98\n李四\t设计\t95";
            type.GetMethod("SetMarkdown").Invoke(view, new object[] { tsv });
            Application.DoEvents();
            string tsvRendered = view.Text;
            foreach (string must in new[] { "姓名", "部门", "张三", "98", "李四" })
                if (!tsvRendered.Contains(must)) { Console.WriteLine("tsv missing: " + must); return 7; }

            type.GetMethod("SetMarkdown").Invoke(view, new object[] { "" });
            type.GetMethod("AppendMarkdown").Invoke(view, new object[] { "## 流式" });
            type.GetMethod("AppendMarkdown").Invoke(view, new object[] { "\n结果 **42**，代码 `x+1`" });
            type.GetMethod("Flush").Invoke(view, null);
            Application.DoEvents();
            string streamed = view.Text;
            Console.WriteLine("--- streamed ---");
            Console.WriteLine(streamed);
            if (!streamed.Contains("流式") || !streamed.Contains("42") || !streamed.Contains("x+1")) return 4;
            if (streamed.Contains("**")) return 5;
            host.Close();
        }

        // Verify F3 PasteClipboard for both copied images and copied Markdown/HTML/tables
        Type contextType = app.GetType("AskEverywhere.TrayContext", true);
        var context = (ApplicationContext)Activator.CreateInstance(contextType);
        try
        {
            var previews = (IList)contextType.GetField("previews", Any).GetValue(context);
            using (var sample = new Bitmap(220, 140, PixelFormat.Format32bppArgb))
            {
                Clipboard.SetDataObject(sample, true, 3, 50);
                contextType.GetMethod("PasteClipboard", Any).Invoke(context, null);
                Application.DoEvents();
                if (previews.Count != 1) { Console.WriteLine("expected 1 pasted preview, got " + previews.Count); return 8; }
                var pastedPreview = (Form)previews[0];
                if (pastedPreview.Size != sample.Size) { Console.WriteLine("pasted preview size mismatch: " + pastedPreview.Size); return 9; }
            }

            const string clipMd = "# 剪贴板笔记\n\n| 项目 | 数值 |\n| --- | --- |\n| 延迟 | **1.1 ms** |";
            Clipboard.SetDataObject(clipMd, true, 3, 50);
            contextType.GetMethod("PasteClipboard", Any).Invoke(context, null);
            for (int i = 0; i < 6; i++) { System.Threading.Thread.Sleep(15); Application.DoEvents(); }
            if (previews.Count != 2) { Console.WriteLine("expected 2 pasted previews, got " + previews.Count); return 10; }
            var textPreview = (Form)previews[1];
            if (textPreview.Width < 180 || textPreview.Height < 80) { Console.WriteLine("pasted text preview too small: " + textPreview.Bounds); return 11; }

            // Test UTF-8 CF_HTML on the clipboard (regression for GBK mojibake on Chinese Windows)
            string htmlBody = "<html><body><!--StartFragment--><h3>中文富文本标题</h3><p>包含<strong>加粗中文</strong>与<code>删除线测试</code></p><!--EndFragment--></body></html>";
            string cfHeader = "Version:0.9\r\nStartHTML:0000000097\r\nEndHTML:0000000260\r\nStartFragment:0000000133\r\nEndFragment:0000000224\r\n";
            byte[] utf8Html = System.Text.Encoding.UTF8.GetBytes(cfHeader + htmlBody + "\0");
            var dataObj = new DataObject();
            dataObj.SetData(DataFormats.UnicodeText, "中文富文本标题\n包含加粗中文与删除线测试");
            dataObj.SetData(DataFormats.Html, new System.IO.MemoryStream(utf8Html));
            Clipboard.SetDataObject(dataObj, true, 3, 50);
            contextType.GetMethod("PasteClipboard", Any).Invoke(context, null);
            for (int i = 0; i < 6; i++) { System.Threading.Thread.Sleep(15); Application.DoEvents(); }
            if (previews.Count != 3) { Console.WriteLine("expected 3 pasted previews, got " + previews.Count); return 12; }
            var htmlPreview = (Form)previews[2];
            string cardResult = (string)htmlPreview.GetType().GetProperty("SourceText", Any).GetValue(htmlPreview, null);
            Console.WriteLine("cf_html_result=" + cardResult);
            if (!cardResult.Contains("中文富文本标题") || !cardResult.Contains("加粗中文") || !cardResult.Contains("删除线测试"))
            {
                Console.WriteLine("UTF-8 CF_HTML mojibake: " + cardResult);
                return 13;
            }
        }
        finally
        {
            context.ExitThread();
        }

        Console.WriteLine("markdown & paste ok");
        return 0;
    }
}
