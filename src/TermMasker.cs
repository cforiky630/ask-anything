using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AskEverywhere
{
    // Keeps names, identifiers and product terms out of the translator.
    //
    // The bundled model is a small English-Chinese translation model: it mangles any
    // rare word it has not seen often ("DeepSeek" came back as "DeepSeark") and it
    // translates brand names word by word ("Visual Studio Code" became
    // "视像工作室代码"). Neither is a decoding setting, so the terms are swapped for
    // bracketed markers the decoder copies verbatim and put back afterwards.
    //
    // "[T1]" was measured against the bundled model: three markers in one sentence
    // survive intact, while letter based markers ("ZQKC" came back as "ZQQKC" and
    // "ZQ KC") and CJK brackets ("【1】" was turned into "5 和 3") do not.
    internal static class TermMasker
    {
        private const string MarkerHead = "[T";
        private const string MarkerTail = "]";
        private const int MaxTerms = 64;
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

        private static readonly string[] NoTerms = new string[0];

        // Applied in this order; overlapping matches are resolved by start offset and
        // then by length, so "Visual Studio Code" wins over "Code".
        private static readonly Regex[] Rules = new Regex[]
        {
            // Literal markers in the source text so they never collide with generated [Tn] markers.
            new Regex(@"\[T\d+\]", RegexOptions.Compiled, RegexTimeout),
            // `inline code`
            new Regex(@"`[^`\r\n]{1,200}`", RegexOptions.Compiled, RegexTimeout),
            // URLs and mail addresses
            new Regex(@"\bhttps?://[^\s<>""'\)\]】]+", RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout),
            new Regex(@"\b[\w.+-]+@[\w-]+(?:\.[\w-]+)+\b", RegexOptions.Compiled, RegexTimeout),
            // Windows and Unix paths
            new Regex(@"\b[A-Za-z]:\\[^\s,;:""'\)\]】]+", RegexOptions.Compiled, RegexTimeout),
            new Regex(@"(?<![\w.])/(?:[A-Za-z0-9._-]+/)+[A-Za-z0-9._-]+", RegexOptions.Compiled, RegexTimeout),
            // File names with a known extension
            new Regex(@"\b[\w-]+\.(?:exe|dll|sys|onnx|json|yaml|yml|xml|ini|cfg|toml|lock|md|txt|log|csv|png|jpe?g|gif|bmp|webp|svg|ico|pdf|docx?|xlsx?|pptx?|zip|rar|7z|tar|gz|nupkg|cs|csproj|sln|js|mjs|ts|tsx|jsx|py|rb|go|rs|java|kt|swift|c|cc|cpp|h|hpp|sh|ps1|bat|cmd|vbs|pdb|map|db|sqlite)\b",
                RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout),
            // Keyboard chords: Ctrl+T, Alt+A, Shift+Enter
            new Regex(@"\b(?:Ctrl|Control|Alt|Shift|Win|Cmd|Command|Option|Fn)(?:\+(?:Ctrl|Control|Alt|Shift|Win|Cmd|Fn|[A-Z0-9]|F\d{1,2}|Esc|Escape|Enter|Return|Tab|Space|Del|Delete|Backspace|Home|End|PgUp|PgDn|Up|Down|Left|Right))+\b",
                RegexOptions.Compiled, RegexTimeout),
            // snake_case identifiers
            new Regex(@"\b[A-Za-z][A-Za-z0-9]*(?:_[A-Za-z0-9]+)+\b", RegexOptions.Compiled, RegexTimeout),
            // camelCase and PascalCase: DeepSeek, PaddleOCR, iPhone
            new Regex(@"\b[a-z][a-z0-9]*(?:[A-Z][a-z0-9]*)+\b|\b[A-Z][a-z0-9]+(?:[A-Z][a-z0-9]*)+\b", RegexOptions.Compiled, RegexTimeout),
            // Calls and members: foo(), object.method()
            new Regex(@"\b[\w.]{1,60}\(\)", RegexOptions.Compiled, RegexTimeout),
            // Command line flags: --verbose
            new Regex(@"(?<![\w-])--?[A-Za-z][\w-]*", RegexOptions.Compiled, RegexTimeout),
            // Acronyms: API, GPU, HTTP
            new Regex(@"\b[A-Z]{2,6}\b", RegexOptions.Compiled, RegexTimeout),
            // Versions and measurements: v1.2.3, 4K, 16:9, 85%, 10 ms
            new Regex(@"\bv?\d+(?:\.\d+){1,3}(?:[-+][\w.]+)?\b", RegexOptions.Compiled, RegexTimeout),
            new Regex(@"\b\d+(?:\.\d+)?\s?(?:px|pt|em|rem|dpi|ms|ns|µs|us|KB|MB|GB|TB|KiB|MiB|GiB|GHz|MHz|fps|dB|mAh|W|V|A)\b",
                RegexOptions.Compiled, RegexTimeout),
            new Regex(@"\b\d+(?:\.\d+)?\s?(?:%|°C|℃)(?![A-Za-z0-9_])",
                RegexOptions.Compiled, RegexTimeout),
            // Longer numeric identifiers, including leading zeroes.
            new Regex(@"\b[0-9]{4,}\b", RegexOptions.Compiled, RegexTimeout),
        };

        // Words that start a sentence more often than they name a product, so a run of
        // capitalised words containing one of them is not treated as a proper noun.
        private static readonly HashSet<string> RunStopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "The", "A", "An", "And", "Or", "But", "If", "In", "On", "At", "To", "Of", "For", "From",
            "By", "With", "As", "Is", "Are", "Was", "Were", "Be", "This", "That", "These", "Those",
            "It", "Its", "He", "She", "They", "We", "You", "I", "My", "Our", "Your", "Their",
            "When", "While", "After", "Before", "Then", "Than", "There", "Here", "What", "Which",
            "Who", "Why", "How", "Use", "Open", "Close", "Click", "Press", "Run", "Read", "Note",
            "See", "Try", "Add", "Set", "Get", "Make", "Let", "Do", "Does", "Did", "Can", "Will",
            "May", "Must", "Should", "Would", "Could", "Only", "Also", "Just", "Not", "No", "Yes",
            "All", "Any", "Some", "Each", "Every", "More", "Most", "Other", "Same", "New", "Old",
        };

        private static readonly Regex CapitalRun = new Regex(
            @"\b[A-Z][A-Za-z0-9]*(?:\s+[A-Z][A-Za-z0-9]*){1,3}\b", RegexOptions.Compiled, RegexTimeout);
        private static readonly Regex CjkBeforeLatin = new Regex(@"([\u4e00-\u9fff])([A-Za-z])", RegexOptions.Compiled, RegexTimeout);
        private static readonly Regex LatinBeforeCjk = new Regex(@"([A-Za-z])([\u4e00-\u9fff])", RegexOptions.Compiled, RegexTimeout);

        // Brand and product names that no rule above can recognise on its own. Matched
        // case sensitively so that "word" inside a sentence stays a word.
        private static readonly string[] KnownTerms = new string[]
        {
            "Windows", "Windows Defender", "Task Manager", "Device Manager", "Control Panel",
            "Command Prompt", "File Explorer", "Registry Editor", "BitLocker", "Hyper-V",
            "Microsoft", "Microsoft Word", "Microsoft Excel", "Microsoft Teams", "OneDrive",
            "Azure", "Visual Studio", "Visual Studio Code", "PowerShell", "WSL",
            "GitHub", "GitLab", "Bitbucket", "Docker", "Kubernetes", "Nginx", "Apache", "Jenkins",
            "Linux", "Ubuntu", "Debian", "CentOS", "macOS", "iOS", "Android", "Chrome", "Firefox",
            "Safari", "Edge", "Electron", "WebView", "Chromium",
            "Python", "JavaScript", "TypeScript", "Node.js", "npm", "Java", "Kotlin", "Swift",
            "Rust", "Golang", "React", "Vue", "Angular", "Redis", "Kafka", "MySQL", "PostgreSQL",
            "SQLite", "MongoDB", "Elasticsearch",
            "Photoshop", "Figma", "Notion", "Slack", "Jira", "Trello",
            "DeepSeek", "OpenAI", "ChatGPT", "Copilot", "Claude", "Gemini", "Hugging Face",
            "ONNX", "PyTorch", "TensorFlow", "PaddleOCR", "Tesseract", "SentencePiece",
            "Nvidia", "Intel", "AMD", "Qualcomm", "Samsung", "iPhone", "iPad", "Apple", "Google",
            "Amazon", "Meta", "Netflix", "Spotify", "Steam", "Discord", "Telegram",
        };

        private static Regex knownTerms;
        private static Regex glossary;
        private static DateTime glossaryStamp;
        private static long glossaryVersion;
        private static readonly object gate = new object();

        public static long GlossaryVersion
        {
            get
            {
                GlossaryPattern();
                lock (gate) return glossaryVersion;
            }
        }

        // "ASK_EVERYWHERE_KEEP_TERMS=0" turns the whole protection off, mostly for
        // comparing a masked translation against the raw one.
        private static bool Enabled
        {
            get { return Environment.GetEnvironmentVariable("ASK_EVERYWHERE_KEEP_TERMS") != "0"; }
        }

        public static string Mask(string text, out string[] terms)
        {
            terms = NoTerms;
            if (!Enabled || string.IsNullOrEmpty(text)) return text;

            List<int[]> spans = new List<int[]>();
            foreach (Regex rule in Rules)
            {
                try
                {
                    foreach (Match match in rule.Matches(text))
                        AddSpan(spans, match.Index, match.Length);
                }
                catch (RegexMatchTimeoutException) { }
            }
            AddCapitalRuns(text, spans);
            AddKnownTerms(text, spans);
            AddGlossary(text, spans);
            if (spans.Count == 0) return text;

            spans.Sort(delegate(int[] a, int[] b)
            {
                return a[0] != b[0] ? a[0].CompareTo(b[0]) : b[1].CompareTo(a[1]);
            });

            var accepted = new List<int[]>(spans.Count);
            int lastEnd = 0;
            foreach (int[] span in spans)
            {
                if (span[0] < lastEnd) continue;
                if (accepted.Count >= MaxTerms) break;
                accepted.Add(span);
                lastEnd = span[0] + span[1];
            }
            if (accepted.Count == 0) return text;

            var builder = new StringBuilder(text.Length + accepted.Count * 4);
            var collected = new List<string>(accepted.Count);
            int cursor = 0;
            foreach (int[] span in accepted)
            {
                builder.Append(text, cursor, span[0] - cursor);
                collected.Add(text.Substring(span[0], span[1]));
                builder.Append(Marker(collected.Count));
                cursor = span[0] + span[1];
            }
            builder.Append(text, cursor, text.Length - cursor);
            terms = collected.ToArray();
            return builder.ToString();
        }

        // Puts the original terms back and keeps Latin words spaced from Chinese ones,
        // which is how the rest of the app already lays out mixed text.
        public static string Restore(string translated, string[] terms)
        {
            if (string.IsNullOrEmpty(translated) || terms == null || terms.Length == 0) return translated;

            translated = SpaceLatinRuns(translated);
            var builder = new StringBuilder(translated.Length + 32);
            var used = new bool[terms.Length];
            int i = 0;
            while (i < translated.Length)
            {
                if (translated[i] == '[' && i + 3 < translated.Length &&
                    translated[i + 1] == 'T' && translated[i + 2] != ']')
                {
                    int close = translated.IndexOf(']', i + 2);
                    if (close > i + 2)
                    {
                        int index;
                        string digits = translated.Substring(i + 2, close - i - 2);
                        if (digits.Length <= 4 &&
                            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out index) &&
                            index >= 1 && index <= terms.Length && !used[index - 1])
                        {
                            used[index - 1] = true;
                            AppendTerm(builder, terms[index - 1]);
                            i = close + 1;
                            if (i < translated.Length && builder.Length > 0 && NeedsSpace(builder[builder.Length - 1], translated[i]))
                                builder.Append(' ');
                            continue;
                        }
                    }
                }
                builder.Append(translated[i]);
                i++;
            }

            // A decoder that drops a marker must not silently drop the term with it.
            var missing = new List<string>();
            for (int t = 0; t < terms.Length; t++)
                if (!used[t]) missing.Add(terms[t]);
            if (missing.Count > 0)
            {
                string tail = "（" + string.Join("、", missing.ToArray()) + "）";
                int end = builder.Length;
                // Keep the term inside the sentence rather than after its full stop.
                while (end > 0 && (builder[end - 1] == '。' || builder[end - 1] == '！' ||
                                   builder[end - 1] == '？' || builder[end - 1] == '；' || builder[end - 1] == ' '))
                    end--;
                if (end > 0) builder.Insert(end, tail);
                else builder.Append(tail);
            }
            return builder.ToString();
        }

        // Markers alone carry no meaning for the translator, so a segment that is only
        // markers is answered with its own text instead of a decode.
        public static bool IsOnlyMarkers(string text)
        {
            if (string.IsNullOrEmpty(text)) return true;
            int i = 0;
            bool found = false;
            while (i < text.Length)
            {
                if (text[i] == '[' && i + 3 < text.Length && text[i + 1] == 'T')
                {
                    int close = text.IndexOf(']', i + 2);
                    if (close > i + 2)
                    {
                        string digits = text.Substring(i + 2, close - i - 2);
                        int index;
                        if (digits.Length <= 4 && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index >= 1)
                        {
                            found = true;
                            i = close + 1;
                            continue;
                        }
                    }
                }
                if (!char.IsWhiteSpace(text[i]) && text[i] != '.' && text[i] != ',' && text[i] != ';' && text[i] != ':')
                    return false;
                i++;
            }
            return found;
        }

        private static string Marker(int ordinal)
        {
            return MarkerHead + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture) + MarkerTail;
        }

        private static void AppendTerm(StringBuilder builder, string term)
        {
            if (string.IsNullOrEmpty(term)) return;
            if (builder.Length > 0 && NeedsSpace(builder[builder.Length - 1], term[0])) builder.Append(' ');
            builder.Append(term);
        }

        private static bool NeedsSpace(char left, char right)
        {
            bool leftCjk = IsCjk(left);
            bool rightCjk = IsCjk(right);
            bool leftLatin = IsLatinOrDigit(left);
            bool rightLatin = IsLatinOrDigit(right);
            return (leftCjk && rightLatin) || (leftLatin && rightCjk);
        }

        private static string SpaceLatinRuns(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            try
            {
                string s = CjkBeforeLatin.Replace(text, "$1 $2");
                s = LatinBeforeCjk.Replace(s, "$1 $2");
                return s;
            }
            catch (RegexMatchTimeoutException) { return text; }
        }

        private static bool IsCjk(char c)
        {
            return (c >= '\u3400' && c <= '\u4dbf') || (c >= '\u4e00' && c <= '\u9fff') ||
                   (c >= '\uf900' && c <= '\ufaff');
        }

        private static bool IsLatinOrDigit(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
        }

        private static void AddSpan(List<int[]> spans, int index, int length)
        {
            if (length <= 0) return;
            spans.Add(new int[] { index, length });
        }

        private static void AddCapitalRuns(string text, List<int[]> spans)
        {
            MatchCollection matches;
            try { matches = CapitalRun.Matches(text); }
            catch (RegexMatchTimeoutException) { return; }
            foreach (Match match in matches)
            {
                string[] words = match.Value.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length < 2) continue;
                bool stop = false;
                bool allUpper = true;
                foreach (string word in words)
                {
                    if (RunStopWords.Contains(word)) { stop = true; break; }
                    for (int c = 0; c < word.Length; c++)
                    {
                        if (char.IsLower(word[c])) { allUpper = false; break; }
                    }
                }
                if (!stop && !allUpper) AddSpan(spans, match.Index, match.Length);
            }
        }

        private static void AddKnownTerms(string text, List<int[]> spans)
        {
            Regex terms = KnownTermsPattern();
            if (terms == null) return;
            try
            {
                foreach (Match match in terms.Matches(text))
                    AddSpan(spans, match.Index, match.Length);
            }
            catch (RegexMatchTimeoutException) { }
        }

        private static bool IsWordChar(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
        }

        private static string BuildTermPattern(IList<string> ordered)
        {
            var pattern = new StringBuilder("(?:");
            for (int i = 0; i < ordered.Count; i++)
            {
                if (i > 0) pattern.Append('|');
                string term = ordered[i];
                char first = term[0];
                char last = term[term.Length - 1];
                string prefix = IsWordChar(first) ? @"\b" : (first == '.' ? @"(?<![\w.])" : @"(?<!\w)");
                string suffix = IsWordChar(last) ? @"\b" : @"(?![\w+#])";
                pattern.Append(prefix).Append(Regex.Escape(term)).Append(suffix);
            }
            pattern.Append(')');
            return pattern.ToString();
        }

        private static Regex KnownTermsPattern()
        {
            lock (gate)
            {
                if (knownTerms == null)
                {
                    var ordered = new List<string>(KnownTerms);
                    // Longest first so the alternation does not stop at "Visual Studio".
                    ordered.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                    knownTerms = new Regex(BuildTermPattern(ordered), RegexOptions.Compiled, RegexTimeout);
                }
                return knownTerms;
            }
        }

        // Optional user glossary: one term per line in terms.txt next to settings.json.
        // Reloaded when the file changes, so it can be edited while the app runs.
        private static void AddGlossary(string text, List<int[]> spans)
        {
            Regex terms = GlossaryPattern();
            if (terms == null) return;
            try
            {
                foreach (Match match in terms.Matches(text))
                    AddSpan(spans, match.Index, match.Length);
            }
            catch (RegexMatchTimeoutException) { }
        }

        private static Regex GlossaryPattern()
        {
            string path;
            try { path = Path.Combine(Path.GetDirectoryName(AppPreferences.FilePath), "terms.txt"); }
            catch (Exception) { return null; }
            if (!File.Exists(path))
            {
                lock (gate)
                {
                    if (glossary != null || glossaryStamp != DateTime.MinValue)
                    {
                        glossary = null;
                        glossaryStamp = DateTime.MinValue;
                        glossaryVersion++;
                    }
                }
                return null;
            }

            lock (gate)
            {
                DateTime stamp = File.GetLastWriteTimeUtc(path);
                if (stamp == glossaryStamp && (glossary != null || glossaryVersion > 0)) return glossary;

                var entries = new List<string>();
                try
                {
                    using (var reader = new StreamReader(path, Encoding.UTF8, true))
                    {
                        string raw;
                        long readBytes = 0;
                        while ((raw = reader.ReadLine()) != null && entries.Count < 2000 && readBytes < 1024 * 1024)
                        {
                            readBytes += raw.Length + 2;
                            string line = raw.Trim();
                            if (line.Length == 0 || line[0] == '#' || line.Length > 80) continue;
                            entries.Add(line);
                        }
                    }
                }
                catch (IOException) { return glossary; }
                catch (UnauthorizedAccessException) { return glossary; }

                glossaryStamp = stamp;
                glossaryVersion++;
                if (entries.Count == 0) { glossary = null; return null; }
                entries.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                glossary = new Regex(BuildTermPattern(entries), RegexOptions.IgnoreCase, RegexTimeout);
                return glossary;
            }
        }
    }
}
