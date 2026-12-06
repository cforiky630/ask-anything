using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

internal static class SettingsMigrationSmoke
{
    const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    static Type preferences;
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static readonly byte[] OldKey = { 0x4A,0x91,0x2F,0xE8,0x63,0xBD,0x05,0x7C,0x1E,0xA4,0x58,0xD2,0x39,0x8F,0xC6,0x11,0x77,0x30,0xB5,0xE1,0x92,0x4D,0x08,0xFA,0x6E,0x23,0xC9,0x54,0x87,0xDF,0x16,0xAC };
    static string Root;
    static int count;
    static object Call(string name, params object[] args) { return preferences.GetMethod(name, Static).Invoke(null, args); }
    static object Get(string name) { return preferences.GetProperty(name, Static).GetValue(null, null); }
    static void Check(bool condition, string name) { if (!condition) throw new Exception(name); count++; Console.WriteLine("ok " + name); }
    static string Target(string scenario)
    {
        string target = Path.Combine(Root, scenario, "user", "settings.json");
        preferences.GetField("filePath", Static).SetValue(null, target);
        return target;
    }
    static string Portable(string scenario, string key)
    {
        string path = Path.Combine(Root, scenario, "application", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, Json.Serialize(new { apiKey = key, closeAfterExport = false, colorFormat = 2, annotationColor = unchecked((int)0xFF3478A2) }));
        return path;
    }
    static string OldSeal(string value)
    {
        using (var aes = Aes.Create())
        {
            aes.Key = OldKey; aes.GenerateIV();
            using (var enc = aes.CreateEncryptor())
            {
                byte[] bytes = Encoding.UTF8.GetBytes(value);
                byte[] cipher = enc.TransformFinalBlock(bytes, 0, bytes.Length);
                byte[] combined = new byte[16 + cipher.Length];
                Buffer.BlockCopy(aes.IV, 0, combined, 0, 16); Buffer.BlockCopy(cipher, 0, combined, 16, cipher.Length);
                return "v2:" + Convert.ToBase64String(combined);
            }
        }
    }
    static void Read(string portable) { Call("LoadSettings", portable); }
    static Dictionary<string, object> ReadJson(string path) { return (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllText(path)); }
    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        preferences = Assembly.LoadFrom("AskAnywhere.exe").GetType("AskEverywhere.AppPreferences", true);
        string isolated = Environment.GetEnvironmentVariable("ASK_EVERYWHERE_DATA_DIR");
        if (string.IsNullOrEmpty(isolated)) throw new Exception("Run through tests/run.ps1 to isolate settings.");
        Check((string)Get("FilePath") == Path.Combine(isolated, "settings.json"), "runner isolation");
        Root = Path.Combine(isolated, "migration-" + Guid.NewGuid().ToString("N"));

        const string dummy = "sk-synthetic-migration-test";
        string target = Target("aes");
        string source = Portable("aes", OldSeal(dummy));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(source), "terms.txt"), "MyPrivateTerm\n");
        Read(source);
        Check((string)Get("ApiKey") == dummy, "portable AES decoded");
        Check(!(bool)Get("CloseAfterExport") && (int)Get("ColorFormat") == 2 && (int)Get("AnnotationColor") == unchecked((int)0xFF3478A2), "all preferences preserved");
        Check(File.Exists(target) && !File.Exists(source), "old settings removed only after migration");
        var payload = ReadJson(target);
        string sealedKey = (string)payload["apiKey"];
        Check(sealedKey.StartsWith("dpapi:") && !File.ReadAllText(target).Contains(dummy), "new key uses DPAPI");
        string recovered = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(sealedKey.Substring(6)), null, DataProtectionScope.CurrentUser));
        Check(recovered == dummy, "independent DPAPI round trip");
        Check(File.ReadAllText(Path.Combine(Path.GetDirectoryName(target), "terms.txt")) == "MyPrivateTerm\n", "glossary migrated");
        Call("SetApiKey", ""); Read(Path.Combine(Root, "different-build", "settings.json"));
        Check((string)Get("ApiKey") == dummy, "data survives application folder replacement");

        target = Target("legacy-dpapi");
        string oldDpapi = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(dummy), null, DataProtectionScope.CurrentUser));
        source = Portable("legacy-dpapi", oldDpapi); Read(source);
        Check((string)Get("ApiKey") == dummy && ((string)ReadJson(target)["apiKey"]).StartsWith("dpapi:"), "legacy DPAPI supported");

        target = Target("empty"); source = Portable("empty", ""); Read(source);
        Check(File.Exists(target) && !File.Exists(source) && (string)Get("ApiKey") == "", "empty key migration");

        target = Target("precedence"); source = Portable("precedence", OldSeal(dummy));
        Directory.CreateDirectory(Path.GetDirectoryName(target)); File.WriteAllText(target, "{\"closeAfterExport\":true,\"apiKey\":\"\"}"); Read(source);
        Check((string)Get("ApiKey") == "" && (bool)Get("CloseAfterExport") && File.Exists(source), "existing user settings win");

        target = Target("bad-source"); source = Portable("bad-source", "v2:invalid");
        Call("SetApiKey", "sentinel"); Read(source);
        Check(File.Exists(source) && !File.Exists(target) && (string)Get("ApiKey") == "sentinel" && Get("LoadNotice") != null, "corrupt migration preserves source and memory");

        target = Target("blocked"); source = Portable("blocked", OldSeal(dummy));
        string blocked = Path.Combine(Root, "blocked", "blocker"); File.WriteAllText(blocked, "not a directory");
        preferences.GetField("filePath", Static).SetValue(null, Path.Combine(blocked, "settings.json")); Read(source);
        Check(File.Exists(source) && (string)Get("ApiKey") == dummy && ((string)Get("LoadNotice")).Contains("迁移保存失败"), "failed write preserves original");

        target = Target("corrupt-target"); source = Portable("corrupt-target", OldSeal(dummy));
        Directory.CreateDirectory(Path.GetDirectoryName(target)); File.WriteAllText(target, "{invalid");
        Call("SetApiKey", "unchanged"); Read(source);
        Check(File.ReadAllText(target) == "{invalid" && File.Exists(source) && (string)Get("ApiKey") == "unchanged", "corrupt target is not silently replaced");
        Console.WriteLine("settings_migration_checks=" + count);
        return 0;
    }
}
