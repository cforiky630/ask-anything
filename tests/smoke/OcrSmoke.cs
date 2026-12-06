using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Tesseract;

internal static class OcrSmoke
{
    private static int Main()
    {
        using (var image = new Bitmap(500, 120))
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            using (var font = new Font("Arial", 44, FontStyle.Bold))
                g.DrawString("HELLO 123", font, Brushes.Black, 6, 15);
            byte[] bytes;
            using (var ms = new MemoryStream()) { image.Save(ms, System.Drawing.Imaging.ImageFormat.Png); bytes = ms.ToArray(); }
            using (var engine = new TesseractEngine(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tessdata"), "eng+chi_sim", EngineMode.Default))
            using (var pix = Pix.LoadFromMemory(bytes))
            using (var page = engine.Process(pix))
            {
                string result = page.GetText().Trim();
                Console.WriteLine(result);
                return result.Contains("HELLO") && result.Contains("123") ? 0 : 1;
            }
        }
    }
}
