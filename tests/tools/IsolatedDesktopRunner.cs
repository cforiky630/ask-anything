using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

// A test-only desktop. Never calls SwitchDesktop and never falls back to the
// active desktop if isolation is unavailable. No keyboard/mouse automation.
internal static class IsolatedDesktopRunner
{
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size; public string Reserved,Desktop,Title;
        public int X,Y,Width,Height,CharsX,CharsY,Fill,Flags;
        public short Show,ReservedSize; public IntPtr ReservedData,Input,Output,Error;
    }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo {public IntPtr Process,Thread;public int ProcessId,ThreadId;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CreateProcess(string app,StringBuilder command,IntPtr processSecurity,IntPtr threadSecurity,bool inherit,uint flags,IntPtr environment,string directory,ref StartupInfo startup,out ProcessInfo process);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle,uint ms);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr process,out uint exit);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr process,uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    static int Main(string[] args)
    {
        Console.OutputEncoding=new UTF8Encoding(false);
        if(args.Length!=1){Console.Error.WriteLine("Expected one test executable.");return 90;}
        string name="AskEverywhereTests-"+System.Diagnostics.Process.GetCurrentProcess().Id;
        IntPtr desktop=CreateDesktop(name,
            IntPtr.Zero,IntPtr.Zero,0,0x01ff,IntPtr.Zero);
        if(desktop==IntPtr.Zero){Console.Error.WriteLine("Desktop isolation unavailable: "+new Win32Exception().Message);return 91;}
        try
        {
            var startup=new StartupInfo {Size=Marshal.SizeOf(typeof(StartupInfo)),Desktop=name,Flags=0x100,
                Input=GetStdHandle(-10),Output=GetStdHandle(-11),Error=GetStdHandle(-12)};
            ProcessInfo process;
            if(!CreateProcess(args[0],new StringBuilder("\""+args[0]+"\""),IntPtr.Zero,IntPtr.Zero,true,0x08000000,
                IntPtr.Zero,null,ref startup,out process))throw new Win32Exception();
            try
            {
                Console.WriteLine("isolated_desktop=active; desktop_not_switched=true");
                if(WaitForSingleObject(process.Process,40000)!=0){TerminateProcess(process.Process,124);WaitForSingleObject(process.Process,2000);return 124;}
                uint code;GetExitCodeProcess(process.Process,out code);return unchecked((int)code);
            }
            finally{CloseHandle(process.Thread);CloseHandle(process.Process);}
        }
        catch(Exception ex)
        {
            Console.Error.WriteLine(ex);return 93;
        }
        finally{CloseDesktop(desktop);}
    }
}
