using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

// Round-trips the settings file and verifies the SettingsForm UI and toolbar status.
internal static class SettingsSmoke
{
    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Assembly app = Assembly.LoadFrom("AskAnywhere.exe");
        Type type = app.GetType("AskEverywhere.AppPreferences", true);
        MethodInfo load = type.GetMethod("Load", BindingFlags.Public | BindingFlags.Static);
        MethodInfo save = type.GetMethod("Save", BindingFlags.Public | BindingFlags.Static);
        MethodInfo setKey = type.GetMethod("SetApiKey", BindingFlags.Public | BindingFlags.Static);
        MethodInfo setClose = type.GetMethod("SetCloseAfterExport", BindingFlags.Public | BindingFlags.Static);
        PropertyInfo apiKey = type.GetProperty("ApiKey", BindingFlags.Public | BindingFlags.Static);
        PropertyInfo closeAfterExport = type.GetProperty("CloseAfterExport", BindingFlags.Public | BindingFlags.Static);
        PropertyInfo filePath = type.GetProperty("FilePath", BindingFlags.Public | BindingFlags.Static);

        load.Invoke(null, null);
        string path = (string)filePath.GetValue(null, null);
        Console.WriteLine("settings=" + path);
        byte[] backup = File.Exists(path) ? File.ReadAllBytes(path) : null;

        const string secret = "sk-smoke-0123456789abcdef";
        try
        {
            setKey.Invoke(null, new object[] { secret });
            setClose.Invoke(null, new object[] { false });
            object[] saveArgs = { null };
            bool saved = (bool)save.Invoke(null, saveArgs);
            Console.WriteLine("saved=" + saved + " error=" + saveArgs[0]);
            if (!saved) return 1;

            string text = File.ReadAllText(path);
            if (text.Contains(secret)) { Console.WriteLine("key stored in clear text"); return 2; }
            Console.WriteLine("file=" + text);

            setKey.Invoke(null, new object[] { "" });
            setClose.Invoke(null, new object[] { true });
            load.Invoke(null, null);
            string reloaded = (string)apiKey.GetValue(null, null);
            bool close = (bool)closeAfterExport.GetValue(null, null);
            Console.WriteLine("reloaded_key=" + reloaded + " close_after_export=" + close);
            if (reloaded != secret || close) return 3;

            Type settingsType = app.GetType("AskEverywhere.SettingsForm", true);
            using (var form = (Form)Activator.CreateInstance(settingsType))
            {
                form.Show();
                Application.DoEvents();
                Size generalSize = form.Size;
                var statusPill = (Control)settingsType.GetField("keyStatus", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
                if (statusPill.Text != "已配置") { Console.WriteLine("expected 已配置, got " + statusPill.Text); return 4; }
                settingsType.GetMethod("SelectPage", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, new object[] { true });
                Application.DoEvents();
                if (form.Size != generalSize) { Console.WriteLine("settings size jumped on tab switch: " + generalSize + " -> " + form.Size); return 5; }
                settingsType.GetMethod("SelectPage", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, new object[] { false });
                Application.DoEvents();
                if (form.Size != generalSize) return 6;
                form.Close();
            }
            return 0;
        }
        finally
        {
            if (backup != null) File.WriteAllBytes(path, backup);
            else if (File.Exists(path)) File.Delete(path);
        }
    }
}
