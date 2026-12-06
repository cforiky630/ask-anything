using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class HotkeySmoke
{
    [STAThread]
    private static int Main()
    {
        var type = Assembly.LoadFrom("AskAnywhere.exe").GetType("AskEverywhere.HotkeyWindow", true);
        int f1Count = 0;
        int f3Count = 0;
        var hotkey = (IDisposable)Activator.CreateInstance(type, new object[] {
            new Action(() => f1Count++),
            new Action(() => f3Count++)
        });
        bool acquired = (bool)type.GetMethod("Register").Invoke(hotkey, null);
        if (!acquired) { Console.WriteLine("F1 unavailable"); hotkey.Dispose(); return 2; }
        IntPtr data = Marshal.AllocHGlobal(24);
        try
        {
            MethodInfo callback = type.GetMethod("OnKeyboard", BindingFlags.Instance | BindingFlags.NonPublic);
            Marshal.WriteInt32(data, (int)Keys.F1);
            callback.Invoke(hotkey, new object[] { 0, new IntPtr(0x100), data });
            callback.Invoke(hotkey, new object[] { 0, new IntPtr(0x101), data });
            Marshal.WriteInt32(data, (int)Keys.F3);
            callback.Invoke(hotkey, new object[] { 0, new IntPtr(0x100), data });
            callback.Invoke(hotkey, new object[] { 0, new IntPtr(0x101), data });
            Application.DoEvents();
        }
        finally { Marshal.FreeHGlobal(data); }
        hotkey.Dispose();
        IntPtr remainingHook = (IntPtr)type.GetField("hook", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(hotkey);
        Console.WriteLine("acquired=" + acquired + " f1_actions=" + f1Count + " f3_actions=" + f3Count + " released=" + (remainingHook == IntPtr.Zero));
        return f1Count == 1 && f3Count == 1 && remainingHook == IntPtr.Zero ? 0 : 1;
    }
}
