using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;

internal static class BlockSmoke
{
    private static int Main()
    {
        using (var image = new Bitmap(800, 400))
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.FromArgb(236, 238, 242));
            g.FillRectangle(Brushes.White, 20, 20, 760, 150);
            g.FillRectangle(Brushes.White, 20, 220, 760, 150);
            using (var font = new Font("Arial", 30, FontStyle.Bold))
            {
                g.DrawString("FIRST QUESTION", font, Brushes.Black, 30, 40);
                g.DrawString("SECOND ANSWER", font, Brushes.Black, 30, 240);
            }
            var type = Assembly.LoadFrom("AskAnywhere.exe").GetType("AskEverywhere.VisualBlockDetector", true);
            var regions = (List<Rectangle>)type.GetMethod("Capture").Invoke(null, new object[] { (Bitmap)image.Clone(), Point.Empty });
            Console.WriteLine("blocks=" + regions.Count);
            foreach (Rectangle r in regions) Console.WriteLine(r);
            bool firstCard = false, secondCard = false;
            foreach (Rectangle r in regions)
            {
                if (r.Width > 500 && r.Contains(700, 100)) firstCard = true;
                if (r.Width > 500 && r.Contains(700, 300)) secondCard = true;
            }
            return firstCard && secondCard ? 0 : 1;
        }
    }
}
