using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.Reflection;
using System.Windows.Forms;

internal static class RegionProbe
{
    [STAThread]
    private static int Main()
    {
        Point cursor = Cursor.Position;
        var type = Assembly.LoadFrom("AskAnywhere.exe").GetType("AskEverywhere.RegionPreselector", true);
        var captureWatch = Stopwatch.StartNew();
        var regions = (List<Rectangle>)type.GetMethod("CaptureWindows").Invoke(null, new object[] { cursor });
        captureWatch.Stop();
        Console.WriteLine("cursor=" + cursor + " regions=" + regions.Count + " window_probe_ms=" + captureWatch.ElapsedMilliseconds);
        for (int i = 0; i < regions.Count; i++)
            if (regions[i].Contains(cursor)) Console.WriteLine("hit[" + i + "]=" + regions[i]);
        var target = (IntPtr)type.GetMethod("WindowAt").Invoke(null, new object[] { cursor });
        var expected = (Rectangle)type.GetMethod("BoundsOf").Invoke(null, new object[] { target });
        Rectangle firstHit = Rectangle.Empty;
        foreach (Rectangle region in regions) if (region.Contains(cursor)) { firstHit = region; break; }
        Console.WriteLine("expected=" + expected + " first_hit=" + firstHit);
        if (!expected.IsEmpty && firstHit != expected) return 1;
        var watch = Stopwatch.StartNew();
        var controls = (List<Rectangle>)type.GetMethod("CaptureControls").Invoke(null, new object[] { target });
        watch.Stop();
        Console.WriteLine("controls=" + controls.Count + " elapsed_ms=" + watch.ElapsedMilliseconds);
        int shown = 0;
        foreach (Rectangle control in controls)
            if (control.Contains(cursor) && shown++ < 8) Console.WriteLine("control_hit=" + control);
        return 0;
    }
}
