using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace AskEverywhere
{
    internal static class RegionPreselector
    {
        private delegate bool WindowVisitor(IntPtr window, IntPtr parameter);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr parameter);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("dwmapi.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
        [DllImport("dwmapi.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect value, int size);
        private const int DwmwaExtendedFrameBounds = 9;
        [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }

        public static IntPtr WindowAt(Point point)
        {
            IntPtr hit = WindowFromPoint(point);
            return hit == IntPtr.Zero ? IntPtr.Zero : GetAncestor(hit, 2); // GA_ROOT
        }

        public static Rectangle BoundsOf(IntPtr window)
        {
            Rectangle bounds;
            return TryGetWindowBounds(window, out bounds) ? bounds : Rectangle.Empty;
        }

        private static bool TryGetWindowBounds(IntPtr window, out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            if (window == IntPtr.Zero) return false;
            NativeRect native;
            try
            {
                if (DwmGetWindowAttribute(window, DwmwaExtendedFrameBounds, out native, Marshal.SizeOf(typeof(NativeRect))) == 0 &&
                    native.Right > native.Left && native.Bottom > native.Top)
                {
                    bounds = Rectangle.FromLTRB(native.Left, native.Top, native.Right, native.Bottom);
                    return true;
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            if (!GetWindowRect(window, out native) || native.Right <= native.Left || native.Bottom <= native.Top)
                return false;
            bounds = Rectangle.FromLTRB(native.Left, native.Top, native.Right, native.Bottom);
            return true;
        }

        // What is left of "target" once every "hole" is cut out. Used to stop the
        // selection from snapping to a window that is covered at the cursor: a window
        // only wins where its own pixels are still on top.
        public static List<Rectangle> VisibleParts(Rectangle target, IList<Rectangle> holes, int maxParts)
        {
            var parts = new List<Rectangle>();
            if (target.Width <= 0 || target.Height <= 0) return parts;
            parts.Add(target);
            if (holes == null) return parts;
            foreach (Rectangle hole in holes)
            {
                if (parts.Count == 0) break;
                var next = new List<Rectangle>(parts.Count + 3);
                foreach (Rectangle part in parts)
                {
                    if (!part.IntersectsWith(hole)) { next.Add(part); continue; }
                    Rectangle overlap = Rectangle.Intersect(part, hole);
                    if (overlap.Top > part.Top)
                        next.Add(Rectangle.FromLTRB(part.Left, part.Top, part.Right, overlap.Top));
                    if (overlap.Bottom < part.Bottom)
                        next.Add(Rectangle.FromLTRB(part.Left, overlap.Bottom, part.Right, part.Bottom));
                    if (overlap.Left > part.Left)
                        next.Add(Rectangle.FromLTRB(part.Left, overlap.Top, overlap.Left, overlap.Bottom));
                    if (overlap.Right < part.Right)
                        next.Add(Rectangle.FromLTRB(overlap.Right, overlap.Top, part.Right, overlap.Bottom));
                }
                parts = next;
                if (parts.Count > maxParts) break;
            }
            return parts;
        }

        public static bool Covers(IEnumerable<Rectangle> parts, Point point)
        {
            foreach (Rectangle part in parts)
                if (part.Width > 0 && part.Height > 0 && part.Contains(point)) return true;
            return false;
        }

        public static List<Rectangle> CaptureWindows(Point cursor)
        {
            var regions = new List<Rectangle>();
            uint ownProcess;
            using (Process current = Process.GetCurrentProcess()) { ownProcess = (uint)current.Id; }
            Screen[] screens = Screen.AllScreens;
            IntPtr initialWindow = WindowAt(cursor);
            EnumWindows((window, unused) => {
                if (!IsWindowVisible(window)) return true;
                uint processId;
                GetWindowThreadProcessId(window, out processId);
                if (processId == ownProcess) return true;
                int cloaked;
                if (DwmGetWindowAttribute(window, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
                Rectangle region;
                if (!TryGetWindowBounds(window, out region)) return true;
                if (region.Width < 16 || region.Height < 16) return true;
                // EnumWindows includes hit-test-transparent windows. Keep
                // windows that WindowFromPoint can actually reach.
                if (window == initialWindow || HasVisibleHit(window, region, screens)) regions.Add(region);
                return true;
            }, IntPtr.Zero);
            return regions;
        }

        private static bool HasVisibleHit(IntPtr window, Rectangle bounds, Screen[] screens)
        {
            foreach (Screen screen in screens)
            {
                Rectangle visible = Rectangle.Intersect(bounds, screen.Bounds);
                if (visible.Width < 16 || visible.Height < 16) continue;
                for (int y = 1; y <= 5; y++)
                    for (int x = 1; x <= 5; x++)
                    {
                        Point point = new Point(visible.Left + visible.Width * x / 6,
                            visible.Top + visible.Height * y / 6);
                        if (WindowAt(point) == window) return true;
                    }
            }
            return false;
        }

        // Run on a worker after the overlays appear. FromHandle addresses
        // the underlying app directly, so the overlay cannot mask it.
        public static List<Rectangle> CaptureControls(IntPtr window)
        {
            return CaptureControls(window, CancellationToken.None);
        }

        public static List<Rectangle> CaptureControls(IntPtr window, CancellationToken cancel)
        {
            var regions = new List<Rectangle>();
            if (window == IntPtr.Zero || cancel.IsCancellationRequested) return regions;
            try
            {
                AutomationElement root = AutomationElement.FromHandle(window);
                if (root == null) return regions;
                var pending = new Queue<AutomationElement>();
                pending.Enqueue(root);
                TreeWalker walker = TreeWalker.ControlViewWalker;
                int visited = 0;
                while (pending.Count > 0 && visited++ < 300)
                {
                    if (cancel.IsCancellationRequested) break;
                    AutomationElement element = pending.Dequeue();
                    try
                    {
                        if (!element.Current.IsOffscreen)
                        {
                            System.Windows.Rect r = element.Current.BoundingRectangle;
                            if (IsValidControlBounds(r))
                                regions.Add(Rectangle.FromLTRB((int)Math.Floor(r.Left), (int)Math.Floor(r.Top),
                                    (int)Math.Ceiling(r.Right), (int)Math.Ceiling(r.Bottom)));
                        }
                        AutomationElement child = walker.GetFirstChild(element);
                        while (child != null && !cancel.IsCancellationRequested && visited + pending.Count < 300)
                        {
                            pending.Enqueue(child);
                            child = walker.GetNextSibling(child);
                        }
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            return regions;
        }

        private static bool IsValidControlBounds(System.Windows.Rect r)
        {
            if (r.IsEmpty || double.IsNaN(r.Left) || double.IsNaN(r.Top) || double.IsNaN(r.Right) || double.IsNaN(r.Bottom))
                return false;
            if (double.IsInfinity(r.Left) || double.IsInfinity(r.Top) || double.IsInfinity(r.Right) || double.IsInfinity(r.Bottom))
                return false;
            return r.Width >= 16 && r.Height >= 16 &&
                   r.Left >= -32768 && r.Top >= -32768 && r.Right <= 65536 && r.Bottom <= 65536;
        }
    }
}
