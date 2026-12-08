using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AskEverywhere
{
    internal enum ShortcutAction
    {
        Capture = 0,
        Paste = 1,
        SelectAll = 2,
        Copy = 3,
        Save = 4,
        Translate = 5,
        Ask = 6,
        CopyColor = 7,
        Undo = 8,
        ResetZoom = 9
    }

    internal struct ShortcutBinding : IEquatable<ShortcutBinding>
    {
        public readonly Keys Key;
        public readonly bool Control;
        public readonly bool Shift;
        public readonly bool Alt;

        public ShortcutBinding(Keys key, bool control, bool shift, bool alt)
        {
            Key = NormalizeKey(key);
            Control = control;
            Shift = shift;
            Alt = alt;
        }

        public bool IsEmpty { get { return Key == Keys.None; } }

        public bool Matches(KeyEventArgs e)
        {
            if (e == null || IsEmpty) return false;
            return NormalizeKey(e.KeyCode) == Key && e.Control == Control && e.Shift == Shift && e.Alt == Alt;
        }

        public bool MatchesHook(Keys keyCode, bool control, bool shift, bool alt)
        {
            if (IsEmpty) return false;
            return NormalizeKey(keyCode) == Key && control == Control && shift == Shift && alt == Alt;
        }

        public string ToCompactString()
        {
            if (IsEmpty) return "";
            var sb = new StringBuilder();
            if (Control) sb.Append("Ctrl+");
            if (Alt) sb.Append("Alt+");
            if (Shift) sb.Append("Shift+");
            sb.Append(FormatKeyName(Key));
            return sb.ToString();
        }

        public string ToDisplayString()
        {
            if (IsEmpty) return "";
            return string.Join(" + ", ToKeycapParts());
        }

        public string[] ToKeycapParts()
        {
            if (IsEmpty) return new string[0];
            var parts = new List<string>(4);
            if (Control) parts.Add("Ctrl");
            if (Alt) parts.Add("Alt");
            if (Shift) parts.Add("Shift");
            parts.Add(FormatKeyName(Key));
            return parts.ToArray();
        }

        public bool Equals(ShortcutBinding other)
        {
            return Key == other.Key && Control == other.Control && Shift == other.Shift && Alt == other.Alt;
        }

        public override bool Equals(object obj)
        {
            return obj is ShortcutBinding && Equals((ShortcutBinding)obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)Key;
                if (Control) hash ^= 0x10000;
                if (Shift) hash ^= 0x20000;
                if (Alt) hash ^= 0x40000;
                return hash;
            }
        }

        public static bool operator ==(ShortcutBinding left, ShortcutBinding right) { return left.Equals(right); }
        public static bool operator !=(ShortcutBinding left, ShortcutBinding right) { return !left.Equals(right); }

        public static Keys NormalizeKey(Keys key)
        {
            Keys code = key & Keys.KeyCode;
            if (code >= Keys.NumPad0 && code <= Keys.NumPad9)
                return (Keys)((int)Keys.D0 + ((int)code - (int)Keys.NumPad0));
            if (code == Keys.Return) return Keys.Enter;
            return code;
        }

        public static bool IsModifierKey(Keys key)
        {
            Keys code = key & Keys.KeyCode;
            return code == Keys.None ||
                code == Keys.ControlKey || code == Keys.LControlKey || code == Keys.RControlKey ||
                code == Keys.ShiftKey || code == Keys.LShiftKey || code == Keys.RShiftKey ||
                code == Keys.Menu || code == Keys.LMenu || code == Keys.RMenu ||
                code == Keys.LWin || code == Keys.RWin ||
                code == Keys.Control || code == Keys.Shift || code == Keys.Alt;
        }

        public static bool IsGlobalStandaloneKey(Keys key)
        {
            Keys code = NormalizeKey(key);
            return (code >= Keys.F1 && code <= Keys.F24) ||
                code == Keys.Snapshot || code == Keys.Pause;
        }

        public static bool Validate(ShortcutAction action, ShortcutBinding binding, out string reason)
        {
            if (binding.IsEmpty || IsModifierKey(binding.Key))
            {
                reason = "请按下主键，不能仅按修饰键。";
                return false;
            }
            if (binding.Key == Keys.Escape)
            {
                reason = "Esc 已保留用于取消与关闭。";
                return false;
            }
            if (binding.Control && binding.Alt && binding.Key == Keys.Delete)
            {
                reason = "不能使用系统保留快捷键 Ctrl + Alt + Del。";
                return false;
            }
            if (!binding.Control && !binding.Alt &&
                (binding.Key == Keys.Left || binding.Key == Keys.Up || binding.Key == Keys.Right || binding.Key == Keys.Down))
            {
                reason = "方向键已保留用于微调选区。";
                return false;
            }
            if (action == ShortcutAction.Capture || action == ShortcutAction.Paste)
            {
                if (!binding.Control && !binding.Alt && !IsGlobalStandaloneKey(binding.Key))
                {
                    reason = "全局快捷键需使用 F1–F24 等功能键，或搭配 Ctrl / Alt。";
                    return false;
                }
                reason = null;
                return true;
            }
            if (action == ShortcutAction.CopyColor)
            {
                if (!binding.Control && !binding.Alt &&
                    (binding.Shift || binding.Key == Keys.Enter || binding.Key == Keys.Space || binding.Key == Keys.Tab || binding.Key == Keys.Back))
                {
                    reason = "取色快捷键请使用普通单键（如 C），或搭配 Ctrl / Alt。";
                    return false;
                }
                reason = null;
                return true;
            }
            if (!binding.Control && !binding.Alt && !IsGlobalStandaloneKey(binding.Key))
            {
                reason = "功能快捷键需搭配 Ctrl / Alt，或使用 F1–F24 等功能键。";
                return false;
            }
            reason = null;
            return true;
        }

        public static bool TryParse(string text, out ShortcutBinding binding)
        {
            binding = default(ShortcutBinding);
            if (string.IsNullOrWhiteSpace(text)) return false;
            string trimmed = text.Trim();
            bool ctrl = false, alt = false, shift = false;
            Keys parsedKey = Keys.None;

            string[] rawParts = trimmed.Split('+');
            for (int i = 0; i < rawParts.Length; i++)
            {
                string token = rawParts[i].Trim();
                if (token.Length == 0)
                {
                    // Treat a literal trailing '+' ("Ctrl++" or "+") as Oemplus only if it is the final segment.
                    if (i == rawParts.Length - 1 && parsedKey == Keys.None)
                    {
                        parsedKey = Keys.Oemplus;
                        continue;
                    }
                    return false;
                }
                if (string.Equals(token, "Ctrl", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(token, "Control", StringComparison.OrdinalIgnoreCase))
                {
                    ctrl = true;
                    continue;
                }
                if (string.Equals(token, "Alt", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(token, "Menu", StringComparison.OrdinalIgnoreCase))
                {
                    alt = true;
                    continue;
                }
                if (string.Equals(token, "Shift", StringComparison.OrdinalIgnoreCase))
                {
                    shift = true;
                    continue;
                }
                if (parsedKey != Keys.None) return false;
                if (!TryParseKeyName(token, out parsedKey)) return false;
            }

            if (IsModifierKey(parsedKey)) return false;
            binding = new ShortcutBinding(parsedKey, ctrl, shift, alt);
            return true;
        }

        private static bool TryParseKeyName(string token, out Keys key)
        {
            key = Keys.None;
            if (token.Length == 1)
            {
                char ch = token[0];
                if (ch >= '0' && ch <= '9') { key = (Keys)((int)Keys.D0 + (ch - '0')); return true; }
                if (ch >= 'a' && ch <= 'z') ch = char.ToUpperInvariant(ch);
                if (ch >= 'A' && ch <= 'Z') { key = (Keys)((int)Keys.A + (ch - 'A')); return true; }
                if (ch == '-') { key = Keys.OemMinus; return true; }
                if (ch == '=') { key = Keys.Oemplus; return true; }
                if (ch == ',') { key = Keys.Oemcomma; return true; }
                if (ch == '.') { key = Keys.OemPeriod; return true; }
                if (ch == '/') { key = Keys.OemQuestion; return true; }
                if (ch == ';') { key = Keys.OemSemicolon; return true; }
                if (ch == '\'') { key = Keys.OemQuotes; return true; }
                if (ch == '[') { key = Keys.OemOpenBrackets; return true; }
                if (ch == ']') { key = Keys.OemCloseBrackets; return true; }
                if (ch == '\\') { key = Keys.OemPipe; return true; }
                if (ch == '`') { key = Keys.Oemtilde; return true; }
            }
            if (string.Equals(token, "Enter", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "Return", StringComparison.OrdinalIgnoreCase))
            {
                key = Keys.Enter;
                return true;
            }
            if (string.Equals(token, "PrtSc", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "PrintScreen", StringComparison.OrdinalIgnoreCase))
            {
                key = Keys.Snapshot;
                return true;
            }
            if (string.Equals(token, "Backspace", StringComparison.OrdinalIgnoreCase))
            {
                key = Keys.Back;
                return true;
            }
            if (string.Equals(token, "PageUp", StringComparison.OrdinalIgnoreCase))
            {
                key = Keys.Prior;
                return true;
            }
            if (string.Equals(token, "PageDown", StringComparison.OrdinalIgnoreCase))
            {
                key = Keys.Next;
                return true;
            }
            if (string.Equals(token, "Del", StringComparison.OrdinalIgnoreCase))
            {
                key = Keys.Delete;
                return true;
            }
            if (string.Equals(token, "Ins", StringComparison.OrdinalIgnoreCase))
            {
                key = Keys.Insert;
                return true;
            }
            if (string.Equals(token, "Esc", StringComparison.OrdinalIgnoreCase))
            {
                key = Keys.Escape;
                return true;
            }
            if (string.Equals(token, "Plus", StringComparison.OrdinalIgnoreCase))
            {
                key = Keys.Oemplus;
                return true;
            }
            Keys parsed;
            if (!Enum.TryParse<Keys>(token, true, out parsed)) return false;
            parsed = NormalizeKey(parsed);
            if (IsModifierKey(parsed)) return false;
            key = parsed;
            return true;
        }

        private static string FormatKeyName(Keys key)
        {
            Keys code = NormalizeKey(key);
            if (code >= Keys.D0 && code <= Keys.D9) return ((char)('0' + ((int)code - (int)Keys.D0))).ToString();
            if (code == Keys.Enter) return "Enter";
            if (code == Keys.Snapshot) return "PrtSc";
            if (code == Keys.Back) return "Backspace";
            if (code == Keys.Prior) return "PageUp";
            if (code == Keys.Next) return "PageDown";
            if (code == Keys.Delete) return "Del";
            if (code == Keys.Insert) return "Ins";
            if (code == Keys.Escape) return "Esc";
            if (code == Keys.OemMinus) return "-";
            if (code == Keys.Oemplus) return "=";
            if (code == Keys.Oemcomma) return ",";
            if (code == Keys.OemPeriod) return ".";
            if (code == Keys.OemQuestion) return "/";
            if (code == Keys.OemSemicolon) return ";";
            if (code == Keys.OemQuotes) return "'";
            if (code == Keys.OemOpenBrackets) return "[";
            if (code == Keys.OemCloseBrackets) return "]";
            if (code == Keys.OemPipe) return "\\";
            if (code == Keys.Oemtilde) return "`";
            if (code == Keys.Multiply) return "Num*";
            if (code == Keys.Add) return "Num+";
            if (code == Keys.Subtract) return "Num-";
            if (code == Keys.Divide) return "Num/";
            if (code == Keys.Decimal) return "Num.";
            return code.ToString();
        }
    }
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
        private const int ShortcutCount = 10;
        private static readonly ShortcutBinding[] shortcuts = CreateDefaultShortcuts();
        private static string filePath;

        public static event Action ShortcutsChanged;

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

        public static ShortcutBinding DefaultShortcut(ShortcutAction action)
        {
            switch (action)
            {
                case ShortcutAction.Capture: return new ShortcutBinding(Keys.F1, false, false, false);
                case ShortcutAction.Paste: return new ShortcutBinding(Keys.F3, false, false, false);
                case ShortcutAction.SelectAll: return new ShortcutBinding(Keys.A, true, false, false);
                case ShortcutAction.Copy: return new ShortcutBinding(Keys.C, true, false, false);
                case ShortcutAction.Save: return new ShortcutBinding(Keys.S, true, false, false);
                case ShortcutAction.Translate: return new ShortcutBinding(Keys.T, true, false, false);
                case ShortcutAction.Ask: return new ShortcutBinding(Keys.Enter, true, false, false);
                case ShortcutAction.CopyColor: return new ShortcutBinding(Keys.C, false, false, false);
                case ShortcutAction.Undo: return new ShortcutBinding(Keys.Z, true, false, false);
                case ShortcutAction.ResetZoom: return new ShortcutBinding(Keys.D0, true, false, false);
                default: return new ShortcutBinding(Keys.F1, false, false, false);
            }
        }

        public static string ActionName(ShortcutAction action)
        {
            switch (action)
            {
                case ShortcutAction.Capture: return "截图";
                case ShortcutAction.Paste: return "贴图";
                case ShortcutAction.SelectAll: return "全选窗口";
                case ShortcutAction.Copy: return "复制";
                case ShortcutAction.Save: return "保存";
                case ShortcutAction.Translate: return "翻译";
                case ShortcutAction.Ask: return "提问";
                case ShortcutAction.CopyColor: return "取色";
                case ShortcutAction.Undo: return "撤销标注";
                case ShortcutAction.ResetZoom: return "还原缩放";
                default: return "";
            }
        }

        private static string ActionConfigKey(ShortcutAction action)
        {
            switch (action)
            {
                case ShortcutAction.Capture: return "capture";
                case ShortcutAction.Paste: return "paste";
                case ShortcutAction.SelectAll: return "selectAll";
                case ShortcutAction.Copy: return "copy";
                case ShortcutAction.Save: return "save";
                case ShortcutAction.Translate: return "translate";
                case ShortcutAction.Ask: return "ask";
                case ShortcutAction.CopyColor: return "copyColor";
                case ShortcutAction.Undo: return "undo";
                case ShortcutAction.ResetZoom: return "resetZoom";
                default: return "capture";
            }
        }

        private static ShortcutBinding[] CreateDefaultShortcuts()
        {
            var result = new ShortcutBinding[ShortcutCount];
            for (int i = 0; i < ShortcutCount; i++) result[i] = DefaultShortcut((ShortcutAction)i);
            return result;
        }

        public static ShortcutBinding GetShortcut(ShortcutAction action)
        {
            int index = (int)action;
            if (index < 0 || index >= ShortcutCount) return DefaultShortcut(action);
            lock (gate) { return shortcuts[index]; }
        }

        public static string FormatCompact(ShortcutAction action)
        {
            return GetShortcut(action).ToCompactString();
        }

        public static string FormatDisplay(ShortcutAction action)
        {
            return GetShortcut(action).ToDisplayString();
        }

        public static bool Matches(ShortcutAction action, KeyEventArgs e)
        {
            return GetShortcut(action).Matches(e);
        }

        public static ShortcutAction? FindConflict(ShortcutAction target, ShortcutBinding candidate)
        {
            lock (gate)
            {
                for (int i = 0; i < ShortcutCount; i++)
                {
                    if (i != (int)target && shortcuts[i] == candidate) return (ShortcutAction)i;
                }
            }
            return null;
        }

        public static bool TrySetShortcut(ShortcutAction action, ShortcutBinding binding, out string error)
        {
            int index = (int)action;
            if (index < 0 || index >= ShortcutCount)
            {
                error = "无效的快捷键动作。";
                return false;
            }
            if (!ShortcutBinding.Validate(action, binding, out error)) return false;

            bool changed = false;
            lock (gate)
            {
                if (shortcuts[index] == binding)
                {
                    error = null;
                    return true;
                }
                for (int i = 0; i < ShortcutCount; i++)
                {
                    if (i != index && shortcuts[i] == binding)
                    {
                        error = "与「" + ActionName((ShortcutAction)i) + "」快捷键冲突，请更换或先修改对应快捷键。";
                        return false;
                    }
                }
                shortcuts[index] = binding;
                changed = true;
            }
            error = null;
            if (changed) NotifyShortcutsChanged();
            return true;
        }

        public static bool ResetShortcuts()
        {
            bool changed = false;
            lock (gate)
            {
                for (int i = 0; i < ShortcutCount; i++)
                {
                    ShortcutBinding def = DefaultShortcut((ShortcutAction)i);
                    if (shortcuts[i] != def)
                    {
                        shortcuts[i] = def;
                        changed = true;
                    }
                }
            }
            if (changed) NotifyShortcutsChanged();
            return changed;
        }

        public static bool HasCustomShortcuts()
        {
            lock (gate)
            {
                for (int i = 0; i < ShortcutCount; i++)
                {
                    if (shortcuts[i] != DefaultShortcut((ShortcutAction)i)) return true;
                }
                return false;
            }
        }

        public static void NotifyShortcutsChanged()
        {
            Action handler = ShortcutsChanged;
            if (handler != null) handler();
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
                    if (!migrated)
                    {
                        bool resetNotify = false;
                        lock (gate)
                        {
                            for (int i = 0; i < ShortcutCount; i++)
                            {
                                ShortcutBinding def = DefaultShortcut((ShortcutAction)i);
                                if (shortcuts[i] != def) { shortcuts[i] = def; resetNotify = true; }
                            }
                        }
                        if (resetNotify) NotifyShortcutsChanged();
                        return;
                    }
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
                ShortcutBinding[] loadedShortcuts = CreateDefaultShortcuts();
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

                object rawShortcuts;
                if (root.TryGetValue("shortcuts", out rawShortcuts) && rawShortcuts != null)
                {
                    var map = rawShortcuts as Dictionary<string, object>;
                    if (map == null)
                    {
                        if (migrated) throw new InvalidDataException("shortcuts");
                        warnings.Add("shortcuts");
                    }
                    else
                    {
                        // Parse and validate entries first, then apply in canonical enum order so
                        // two custom entries conflicting with each other resolve deterministically.
                        var parsed = new ShortcutBinding?[ShortcutCount];
                        for (int i = 0; i < ShortcutCount; i++)
                        {
                            var action = (ShortcutAction)i;
                            string keyName = ActionConfigKey(action);
                            object entryValue;
                            if (!map.TryGetValue(keyName, out entryValue) || entryValue == null) continue;
                            var text = entryValue as string;
                            ShortcutBinding candidate;
                            string invalidReason;
                            if (text == null ||
                                !ShortcutBinding.TryParse(text, out candidate) ||
                                !ShortcutBinding.Validate(action, candidate, out invalidReason))
                            {
                                if (migrated) throw new InvalidDataException("shortcuts." + keyName);
                                warnings.Add("shortcuts." + keyName);
                                continue;
                            }
                            parsed[i] = candidate;
                        }
                        for (int i = 0; i < ShortcutCount; i++)
                        {
                            if (!parsed[i].HasValue) continue;
                            ShortcutBinding candidate = parsed[i].Value;
                            bool conflict = false;
                            for (int j = 0; j < ShortcutCount; j++)
                            {
                                if (j == i) continue;
                                // If another action already has an accepted/earlier binding (or keeps its default when it wasn't overridden), avoid duplicate bindings.
                                ShortcutBinding other = j < i ? loadedShortcuts[j] : (parsed[j].HasValue ? parsed[j].Value : loadedShortcuts[j]);
                                if (j < i && other == candidate) { conflict = true; break; }
                                if (j > i && !parsed[j].HasValue && loadedShortcuts[j] == candidate) { conflict = true; break; }
                            }
                            if (conflict)
                            {
                                string keyName = ActionConfigKey((ShortcutAction)i);
                                if (migrated) throw new InvalidDataException("shortcuts." + keyName);
                                warnings.Add("shortcuts." + keyName);
                                continue;
                            }
                            loadedShortcuts[i] = candidate;
                        }
                    }
                }

                bool shortcutsDiffer = false;
                lock (gate)
                {
                    apiKey = loadedKey; closeAfterExport = loadedClose;
                    colorFormat = loadedFormat; annotationColor = loadedInk;
                    aliyunAccessKeyId = loadedAliyunId; aliyunAccessKeySecret = loadedAliyunSecret;
                    for (int i = 0; i < ShortcutCount; i++)
                    {
                        if (shortcuts[i] != loadedShortcuts[i]) { shortcuts[i] = loadedShortcuts[i]; shortcutsDiffer = true; }
                    }
                }
                if (shortcutsDiffer) NotifyShortcutsChanged();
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
                var shortcutPayload = new Dictionary<string, string>(ShortcutCount);
                lock (gate)
                {
                    key = apiKey; close = closeAfterExport; format = colorFormat; ink = annotationColor;
                    cloudId = aliyunAccessKeyId; cloudSecret = aliyunAccessKeySecret;
                    for (int i = 0; i < ShortcutCount; i++)
                        shortcutPayload[ActionConfigKey((ShortcutAction)i)] = shortcuts[i].ToCompactString();
                }
                var payload = new Dictionary<string, object>();
                payload["apiKey"] = key.Length == 0 ? "" : Seal(key);
                payload["closeAfterExport"] = close;
                payload["colorFormat"] = format;
                payload["annotationColor"] = ink;
                payload["aliyunAccessKeyId"] = cloudId.Length == 0 ? "" : Seal(cloudId);
                payload["aliyunAccessKeySecret"] = cloudSecret.Length == 0 ? "" : Seal(cloudSecret);
                payload["shortcuts"] = shortcutPayload;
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

