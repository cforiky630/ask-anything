using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;

internal static class ClippedScalerSmoke
{
    static Color SourcePixel(int x,int y){return Color.FromArgb(x*9,y*11,(x+y)*6);}
    static int Main()
    {
        Type scaler=Assembly.LoadFrom("AskAnywhere.exe").GetType("AskEverywhere.Scaler",true);
        var compose=scaler.GetMethod("Compose",new[]{typeof(IntPtr),typeof(int),typeof(Rectangle),typeof(IntPtr),typeof(int),typeof(Rectangle),typeof(Rectangle),typeof(bool)});
        int checkedPixels=0;
        using(var source=new Bitmap(23,19,PixelFormat.Format32bppArgb))
        {
            for(int y=0;y<19;y++)for(int x=0;x<23;x++)source.SetPixel(x,y,SourcePixel(x,y));
            var src=source.LockBits(new Rectangle(0,0,23,19),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
            try
            {
                foreach(bool nearest in new[]{true,false})
                foreach(Size scale in new[]{new Size(46,38),new Size(138,114),new Size(32,26),new Size(23,19)})
                {
                    Rectangle scaled=new Rectangle(-7,-5,scale.Width,scale.Height);
                    var target=new Rectangle(0,0,Math.Min(25,scaled.Right),Math.Min(21,scaled.Bottom));
                    using(var image=new Bitmap(target.Width,target.Height,PixelFormat.Format32bppArgb))
                    {
                        var bits=image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
                        try{compose.Invoke(null,new object[]{src.Scan0,src.Stride,new Rectangle(0,0,23,19),bits.Scan0,bits.Stride,target,scaled,nearest});}
                        finally{image.UnlockBits(bits);}
                        for(int y=0;y<image.Height;y++)for(int x=0;x<image.Width;x++)
                        {
                            double sx=(x-scaled.X+.5)*23/scale.Width,sy=(y-scaled.Y+.5)*19/scale.Height;
                            Color expected;
                            if(nearest)expected=SourcePixel(Math.Min(22,(int)sx),Math.Min(18,(int)sy));
                            else
                            {
                                sx=Math.Max(0,Math.Min(22,sx-.5));sy=Math.Max(0,Math.Min(18,sy-.5));
                                int x0=(int)sx,y0=(int)sy,x1=Math.Min(22,x0+1),y1=Math.Min(18,y0+1);
                                Color a=SourcePixel(x0,y0),b=SourcePixel(x1,y0),c=SourcePixel(x0,y1),d=SourcePixel(x1,y1);
                                double fx=sx-x0,fy=sy-y0;
                                expected=Color.FromArgb((int)((a.R+(b.R-a.R)*fx)*(1-fy)+(c.R+(d.R-c.R)*fx)*fy),
                                    (int)((a.G+(b.G-a.G)*fx)*(1-fy)+(c.G+(d.G-c.G)*fx)*fy),
                                    (int)((a.B+(b.B-a.B)*fx)*(1-fy)+(c.B+(d.B-c.B)*fx)*fy));
                            }
                            Color actual=image.GetPixel(x,y);
                            if(Math.Abs(expected.R-actual.R)>1||Math.Abs(expected.G-actual.G)>1||Math.Abs(expected.B-actual.B)>1)
                                throw new Exception("clipped sample mismatch at "+x+","+y+" nearest="+nearest);
                            checkedPixels++;
                        }
                    }
                }
            }
            finally{source.UnlockBits(src);}
        }
        Console.WriteLine("clipped_scaler_pixels="+checkedPixels);return 0;
    }
}
