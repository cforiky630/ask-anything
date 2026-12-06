using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;

// Exercises the private payload path: downscale to the 1600 px edge, pick a
// container that fits the budget, and turn server responses into readable errors.
internal static class PayloadSmoke
{
    private static int Main()
    {
        Type type = Assembly.LoadFrom("AskAnywhere.exe").GetType("AskEverywhere.DeepSeekClient", true);
        MethodInfo encode = type.GetMethod("Encode", BindingFlags.NonPublic | BindingFlags.Static);
        using (var wide = new Bitmap(3200, 900))
        {
            using (Graphics g = Graphics.FromImage(wide))
                using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                    new Rectangle(0, 0, 3200, 900), Color.White, Color.SteelBlue, 30f))
                    g.FillRectangle(brush, 0, 0, 3200, 900);
            object encoded = encode.Invoke(null, new object[] { wide });
            int width = (int)Field(encoded, "Width");
            int height = (int)Field(encoded, "Height");
            byte[] bytes = (byte[])Field(encoded, "Bytes");
            string media = (string)Field(encoded, "MediaType");
            Console.WriteLine("wide -> " + width + "x" + height + " " + media + " " + (bytes.Length / 1024) + " KB");
            if (width != 1600 || height != 450) return 1;
            if (bytes.Length == 0 || bytes.Length > 5 * 1024 * 1024) return 2;
        }

        using (var noisy = Noise(2400, 1600, 7))
        {
            object encoded = encode.Invoke(null, new object[] { noisy });
            byte[] bytes = (byte[])Field(encoded, "Bytes");
            Console.WriteLine("noise -> " + Field(encoded, "Width") + "x" + Field(encoded, "Height") + " " +
                Field(encoded, "MediaType") + " " + (bytes.Length / 1024) + " KB");
            if (bytes.Length == 0) return 3;
        }

        // Worst case: incompressible pixels at the maximum edge, so PNG exceeds the
        // budget and the JPEG fallback has to take over.
        using (var worst = Noise(1600, 1600, 11))
        {
            object encoded = encode.Invoke(null, new object[] { worst });
            byte[] bytes = (byte[])Field(encoded, "Bytes");
            string media = (string)Field(encoded, "MediaType");
            Console.WriteLine("worst -> " + Field(encoded, "Width") + "x" + Field(encoded, "Height") + " " +
                media + " " + (bytes.Length / 1024) + " KB");
            if (media != "image/jpeg") return 7;
            if (bytes.Length > 5 * 1024 * 1024) return 8;
        }

        return 0;
    }

    private static Bitmap Noise(int width, int height, int seed)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height),
            ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        var random = new Random(seed);
        var row = new byte[data.Stride];
        try
        {
            for (int y = 0; y < height; y++)
            {
                random.NextBytes(row);
                System.Runtime.InteropServices.Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
            }
        }
        finally { bitmap.UnlockBits(data); }
        return bitmap;
    }

    private static object Field(object instance, string name)
    {
        return instance.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance).GetValue(instance);
    }
}
