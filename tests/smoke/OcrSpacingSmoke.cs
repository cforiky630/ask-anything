using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class OcrSpacingSmoke
{
    [STAThread]
    private static int Main(string[] args)
    {
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        MethodInfo read = app.GetType("AskEverywhere.LocalOcr", true).GetMethod("ReadAsync");
        const string source = "正常中文连续书写\n北京 上海  广州\n保留 PNG 文件名\nHello world  again\n    var x = 1;\nconst name  = value;";
        string actual = Read(read, source, "Microsoft YaHei UI", 25);
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine(actual);
        if (args.Length == 1 && args[0] == "--fallback")
            return actual.Contains("正常中文连续书写") && actual.Contains("北京 上海") &&
                actual.Contains("保留 PNG 文件名") && actual.Contains("Hello world") ? 0 : 3;
        if (actual != source) return 1;
        const string code = "const first = value;\n    const item = value;\nconst name  = value;";
        string actualCode = Read(read, code, "Consolas", 28);
        Console.WriteLine(actualCode);
        if (actualCode != code) return 2;
        return 0;
    }

    private static string Read(MethodInfo read, string source, string fontName, int size)
    {
        string[] lines = source.Split('\n');
        using (var image = new Bitmap(650, 18 + 36 * lines.Length, PixelFormat.Format32bppArgb))
        using (Graphics graphics = Graphics.FromImage(image))
        using (var font = new Font(fontName, size, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            graphics.Clear(Color.White);
            for (int i = 0; i < lines.Length; i++)
                TextRenderer.DrawText(graphics, lines[i], font, new Point(10, 7 + i * 36), Color.Black,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            var task = (Task)read.Invoke(null, new object[] { image });
            task.GetAwaiter().GetResult();
            object result = task.GetType().GetProperty("Result").GetValue(task, null);
            return (string)result.GetType().GetField("Text").GetValue(result);
        }
    }
}
