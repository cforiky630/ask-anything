using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace AskEverywhere
{
    // User data lives independently of the application folder. The old portable
    // AES format is read only during migration; new secrets are user-bound DPAPI.
    internal static class AppPreferences
    {
        private const string FileName = "settings.json";
        private const string LegacyFolderName = "AskEverywhere";
        private const string PortablePrefix = "v2:";
        private const string ProtectedPrefix = "dpapi:";
        private static readonly byte[] PortableKey = new byte[] {
            0x4A, 0x91, 0x2F, 0xE8, 0x63, 0xBD, 0x05, 0x7C,
            0x1E, 0xA4, 0x58, 0xD2, 0x39, 0x8F, 0xC6, 0x11,
            0x77, 0x30, 0xB5, 0xE1, 0x92, 0x4D, 0x08, 0xFA,
            0x6E, 0x23, 0xC9, 0x54, 0x87, 0xDF, 0x16, 0xAC
        };
        private static readonly object gate = new object();
        private static readonly object saveGate = new object();
        private static string apiKey = "";
        private static string aliyunAccessKeyId = "", aliyunAccessKeySecret = "";
        private static bool closeAfterExport = true;
        // 0 = #RRGGBB, 1 = rgb(r, g, b), 2 = hsl(h, s%, l%). Snipaste keeps the picked
        // format across sessions too, so the overlay starts where the user left it.
        private static int colorFormat;
        // Annotation ink, remembered so the next screenshot starts with the same pen.
        private static int annotationColor = unchecked((int)0xFFE83D30);
        private static string filePath;

        public static string FilePath
        {
            get
            {
                // Resolved on demand so the settings window can show the path before
                // (or without) a successful load.
                if (filePath == null) filePath = Path.Combine(SettingsFolder(), FileName);
                return filePath;
            }
        }

        public static string LoadNotice { get; private set; }

        public static string ApiKey { get { lock (gate) { return apiKey; } } }
        public static bool CloseAfterExport { get { lock (gate) { return closeAfterExport; } } }
        public static string AliyunAccessKeyId { get { lock (gate) { return aliyunAccessKeyId; } } }
        public static string AliyunAccessKeySecret { get { lock (gate) { return aliyunAccessKeySecret; } } }
        public static void SetAliyunKeys(string id, string secret)
        {
            lock (gate) { aliyunAccessKeyId = (id ?? "").Trim(); aliyunAccessKeySecret = (secret ?? "").Trim(); }
        }
        public static string[] GetAliyunKeys()
        {
            lock (gate) return new[] { aliyunAccessKeyId, aliyunAccessKeySecret };
        }

        public static void SetApiKey(string value)
        {
            lock (gate) { apiKey = value == null ? "" : value; }
        }

        public static void SetCloseAfterExport(bool value)
        {
            lock (gate) { closeAfterExport = value; }
        }

        public static int ColorFormat { get { lock (gate) { return colorFormat; } } }

        public static void SetColorFormat(int value)
        {
            lock (gate) { colorFormat = value < 0 || value > 2 ? 0 : value; }
        }

        public static int AnnotationColor { get { lock (gate) { return annotationColor; } } }

        public static void SetAnnotationColor(int argb)
        {
            lock (gate) { annotationColor = argb; }
        }

        public static void Load()
        {
            LoadSettings(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FileName));
        }

        private static string ReadStringValue(Dictionary<string, object> root, string field)
        {
            object raw;
            if (!root.TryGetValue(field, out raw) || raw == null) return "";
            return Convert.ToString(raw);
        }

        private static string UnsealField(Dictionary<string, object> root, string field, bool strict,
            ref bool upgradeProtection, List<string> warnings)
        {
            string raw = ReadStringValue(root, field);
            if (raw.Length == 0) return "";
            if (raw.StartsWith(PortablePrefix, StringComparison.Ordinal)) upgradeProtection = true;
            try
            {
                return Unseal(raw);
            }
            catch (Exception ex)
            {
                if (strict) throw;
                warnings.Add(field + " (" + ex.Message + ")");
                return "";
            }
        }

        private static void LoadSettings(string portablePath)
        {
            LoadNotice = null;
            try
            {
                string sourcePath = FilePath;
                bool targetExists = File.Exists(sourcePath);
                bool migrated = !targetExists && !string.IsNullOrEmpty(portablePath) && File.Exists(portablePath) &&
                    !string.Equals(Path.GetFullPath(portablePath), Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase);
                if (!targetExists)
                {
                    if (!migrated) return;
                    sourcePath = portablePath;
                }
                var serializer = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024, RecursionLimit = 32 };
                var root = serializer.DeserializeObject(File.ReadAllText(sourcePath)) as Dictionary<string, object>;
                if (root == null) throw new InvalidDataException("设置文件必须是 JSON 对象。");

                var warnings = new List<string>();
                bool loadedClose = true;
                string loadedKey = "";
                string loadedAliyunId = "", loadedAliyunSecret = "";
                int loadedFormat = 0;
                int loadedInk = unchecked((int)0xFFE83D30);
                bool upgradeProtection = false;

                object flag;
                if (root.TryGetValue("closeAfterExport", out flag) && flag != null)
                {
                    try { loadedClose = Convert.ToBoolean(flag); }
                    catch (Exception) { if (migrated) throw; warnings.Add("closeAfterExport"); }
                }

                loadedKey = UnsealField(root, "apiKey", migrated, ref upgradeProtection, warnings);
                loadedAliyunId = UnsealField(root, "aliyunAccessKeyId", migrated, ref upgradeProtection, warnings);
                loadedAliyunSecret = UnsealField(root, "aliyunAccessKeySecret", migrated, ref upgradeProtection, warnings);

                object format;
                if (root.TryGetValue("colorFormat", out format) && format != null)
                {
                    try { loadedFormat = Math.Max(0, Math.Min(2, Convert.ToInt32(format))); }
                    catch (Exception) { if (migrated) throw; warnings.Add("colorFormat"); }
                }
                object ink;
                if (root.TryGetValue("annotationColor", out ink) && ink != null)
                {
                    try { loadedInk = Convert.ToInt32(ink); }
                    catch (Exception) { if (migrated) throw; warnings.Add("annotationColor"); }
                }

                lock (gate)
                {
                    apiKey = loadedKey; closeAfterExport = loadedClose;
                    colorFormat = loadedFormat; annotationColor = loadedInk;
                    aliyunAccessKeyId = loadedAliyunId; aliyunAccessKeySecret = loadedAliyunSecret;
                }
                if (warnings.Count > 0)
                    LoadNotice = "部分设置项损坏，已使用默认值：" + string.Join("、", warnings.ToArray());

                if (migrated || upgradeProtection)
                {
                    string error;
                    if (!Save(out error))
                    {
                        LoadNotice = "设置已读取，但迁移保存失败，原文件已保留：" + error;
                        return;
                    }
                    // Never remove the only copy until the destination can be read and
                    // its new user-bound keys can be decrypted successfully.
                    var saved = serializer.DeserializeObject(File.ReadAllText(FilePath)) as Dictionary<string, object>;
                    if (saved == null ||
                        Unseal(ReadStringValue(saved, "apiKey")) != loadedKey ||
                        Unseal(ReadStringValue(saved, "aliyunAccessKeyId")) != loadedAliyunId ||
                        Unseal(ReadStringValue(saved, "aliyunAccessKeySecret")) != loadedAliyunSecret)
                        throw new InvalidDataException("迁移后的设置校验失败，原文件已保留。");
                    if (migrated && !string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(FilePath), StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            MigrateGlossary(Path.GetDirectoryName(sourcePath));
                            File.Delete(sourcePath);
                        }
                        catch (Exception ex) { LoadNotice = "设置已迁移，旧文件或词表未能清理：" + ex.Message; }
                    }
                }
            }
            catch (Exception ex)
            {
                LoadNotice = "设置读取失败：" + ex.Message;
            }
        }

        // Returns false with the reason when the key cannot be sealed or the file
        // cannot be written; the caller shows that instead of pretending success.
        public static bool Save(out string error)
        {
            error = null;
            string temporary = null;
            try
            {
                string key;
                bool close;
                int format;
                int ink;
                string cloudId, cloudSecret;
                lock (gate)
                {
                    key = apiKey; close = closeAfterExport; format = colorFormat; ink = annotationColor;
                    cloudId = aliyunAccessKeyId; cloudSecret = aliyunAccessKeySecret;
                }
                var payload = new Dictionary<string, object>();
                payload["apiKey"] = key.Length == 0 ? "" : Seal(key);
                payload["closeAfterExport"] = close;
                payload["colorFormat"] = format;
                payload["annotationColor"] = ink;
                payload["aliyunAccessKeyId"] = cloudId.Length == 0 ? "" : Seal(cloudId);
                payload["aliyunAccessKeySecret"] = cloudSecret.Length == 0 ? "" : Seal(cloudSecret);
                string json = new JavaScriptSerializer().Serialize(payload);
                string targetPath = FilePath;
                string folder = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                temporary = Path.Combine(string.IsNullOrEmpty(folder) ? "." : folder,
                    Path.GetFileName(targetPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
                lock (saveGate)
                {
                    File.WriteAllText(temporary, json, new UTF8Encoding(false));
                    if (File.Exists(targetPath)) File.Replace(temporary, targetPath, null);
                    else File.Move(temporary, targetPath);
                    temporary = null;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (temporary != null)
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (Exception) { }
                }
            }
        }

        private static string SettingsFolder()
        {
            // The runner sets this only for isolated test processes.
            string isolated = Environment.GetEnvironmentVariable("ASK_EVERYWHERE_DATA_DIR");
            if (!string.IsNullOrEmpty(isolated)) return Path.GetFullPath(isolated);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) throw new IOException("无法找到当前用户的本地数据目录。");
            return Path.Combine(local, LegacyFolderName);
        }

        private static void MigrateGlossary(string sourceFolder)
        {
            string source = Path.Combine(sourceFolder, "terms.txt");
            string destination = Path.Combine(Path.GetDirectoryName(FilePath), "terms.txt");
            if (!File.Exists(source) || string.Equals(source, destination, StringComparison.OrdinalIgnoreCase)) return;
            // A user glossary already in the data directory wins over a bundled copy.
            if (!File.Exists(destination)) File.Copy(source, destination);
        }

        private static string Seal(string value)
        {
            byte[] clear = Encoding.UTF8.GetBytes(value);
            try { return ProtectedPrefix + Convert.ToBase64String(ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser)); }
            finally { Array.Clear(clear, 0, clear.Length); }
        }

        private static string Unseal(string sealedText)
        {
            if (string.IsNullOrEmpty(sealedText)) return "";
            if (sealedText.StartsWith(PortablePrefix, StringComparison.Ordinal))
            {
                byte[] combined = Convert.FromBase64String(sealedText.Substring(PortablePrefix.Length));
                if (combined.Length < 32) throw new InvalidDataException("加密凭据格式损坏。");
                using (var aes = Aes.Create())
                {
                    aes.Key = PortableKey;
                    byte[] iv = new byte[16];
                    Buffer.BlockCopy(combined, 0, iv, 0, 16);
                    aes.IV = iv;
                    using (ICryptoTransform dec = aes.CreateDecryptor())
                    {
                        byte[] clear = dec.TransformFinalBlock(combined, 16, combined.Length - 16);
                        try { return Encoding.UTF8.GetString(clear); }
                        finally { Array.Clear(clear, 0, clear.Length); }
                    }
                }
            }
            if (sealedText.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
                sealedText = sealedText.Substring(ProtectedPrefix.Length);
            byte[] sealedBytes = Convert.FromBase64String(sealedText);
            byte[] legacyClear = ProtectedData.Unprotect(sealedBytes, null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(legacyClear); }
            finally { Array.Clear(legacyClear, 0, legacyClear.Length); }
        }
    }
}

