using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ArtFinder
{
    // Отсев тегов, запрещённых Civitai для обучения и генерации.
    // Списки взяты из открытого кода Civitai (src/utils/metadata/lists) и
    // встроены в сборку как Resources/BlockedTags.txt.
    internal static class TagFilter
    {
        private const int MaxCacheEntries = 50_000;

        private const RegexOptions Opts =
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        private static readonly HashSet<string> Phrases = new(StringComparer.Ordinal);
        private static readonly int MaxPhraseWords;
        private static readonly Regex? YoungNouns, YoungPartial, YoungAdjectives, Harmful;
        private static readonly Regex MinorAge = new(@"\b(\d{1,2}) ?(?:yo|y o|years? old|year old)\b", Opts);
        private static readonly ConcurrentDictionary<string, bool> Cache = new(StringComparer.Ordinal);

        static TagFilter()
        {
            var sections = new Dictionary<string, List<string>>();
            List<string>? cur = null;
            using var stream = typeof(TagFilter).Assembly
                .GetManifestResourceStream("ArtFinder.Resources.BlockedTags.txt");
            if (stream == null) return;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                if (line[0] == '[' && line[^1] == ']')
                {
                    cur = new List<string>();
                    sections[line[1..^1]] = cur;
                }
                else cur?.Add(line);
            }

            if (sections.TryGetValue("phrases", out var phrases))
            {
                foreach (var p in phrases)
                {
                    string n = Normalize(p);
                    if (n.Length == 0) continue;
                    Phrases.Add(n);
                    MaxPhraseWords = Math.Max(MaxPhraseWords, n.Split(' ').Length);
                }
            }

            YoungNouns = Build(sections, "young-nouns", wordBounded: true);
            YoungPartial = Build(sections, "young-partial", wordBounded: true);
            YoungAdjectives = Build(sections, "young-adjectives", wordBounded: true);
            Harmful = Build(sections, "harmful", wordBounded: false);
        }

        private static Regex? Build(Dictionary<string, List<string>> sections, string name, bool wordBounded)
        {
            if (!sections.TryGetValue(name, out var list) || list.Count == 0) return null;
            string alt = string.Join("|", list.Select(p => "(?:" + p + ")"));
            return new Regex(wordBounded ? @"\b(?:" + alt + @")\b" : alt, Opts);
        }

        public static void Warmup() => IsBlocked("warmup");

        // За один проход разделяет теги поста на разрешённые и исключённые,
        // а также проверяет стыки соседних тегов на запрещённые комбинации (Harmful).
        public static (List<string> Allowed, List<string> Removed) Partition(string rawTags)
        {
            var allowed = new List<string>();
            var removed = new List<string>();
            if (string.IsNullOrEmpty(rawTags)) return (allowed, removed);

            foreach (var tag in rawTags.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (IsBlocked(tag)) removed.Add(tag);
                else allowed.Add(tag);
            }

            // Дополнительная проверка всей подписи целиком: если два отдельных тега
            // в сумме образуют запрещённую комбинацию из секции [harmful], исключаем виновные теги.
            if (Harmful != null && allowed.Count > 1)
            {
                RemoveCrossTagHarmfulMatches(allowed, removed);
            }

            return (allowed, removed);
        }

        private static void RemoveCrossTagHarmfulMatches(List<string> allowed, List<string> removed)
        {
            if (Harmful == null) return;

            var normTags = new string[allowed.Count];
            var offsets = new (int Start, int End)[allowed.Count];
            var sb = new StringBuilder(allowed.Count * 12);

            for (int i = 0; i < allowed.Count; i++)
            {
                if (sb.Length > 0) sb.Append(", ");
                int start = sb.Length;
                string n = Normalize(allowed[i]);
                normTags[i] = n;
                sb.Append(n);
                offsets[i] = (start, sb.Length);
            }

            string combined = sb.ToString();
            var matches = Harmful.Matches(combined);
            if (matches.Count == 0) return;

            var dropIndices = new HashSet<int>();
            foreach (Match m in matches)
            {
                int mStart = m.Index;
                int mEnd = m.Index + m.Length;
                for (int i = 0; i < offsets.Length; i++)
                {
                    if (offsets[i].End > mStart && offsets[i].Start < mEnd)
                        dropIndices.Add(i);
                }
            }

            if (dropIndices.Count == 0) return;

            var filtered = new List<string>(allowed.Count - dropIndices.Count);
            for (int i = 0; i < allowed.Count; i++)
            {
                if (dropIndices.Contains(i)) removed.Add(allowed[i]);
                else filtered.Add(allowed[i]);
            }
            allowed.Clear();
            allowed.AddRange(filtered);
        }

        public static bool IsBlocked(string tag)
        {
            if (Cache.TryGetValue(tag, out bool cached)) return cached;
            if (Cache.Count >= MaxCacheEntries) Cache.Clear();
            return Cache.GetOrAdd(tag, Check);
        }

        private static bool Check(string tag)
        {
            string n = Normalize(tag);
            if (n.Length == 0) return false;

            if (Phrases.Contains(n)) return true;
            if (MaxPhraseWords > 0)
            {
                var words = n.Split(' ');
                for (int i = 0; i < words.Length; i++)
                    for (int len = 1; len <= MaxPhraseWords && i + len <= words.Length; len++)
                        if (Phrases.Contains(len == 1 ? words[i] : string.Join(' ', words, i, len)))
                            return true;
            }

            if (YoungNouns?.IsMatch(n) == true) return true;
            if (YoungAdjectives?.IsMatch(n) == true && YoungPartial?.IsMatch(n) == true) return true;
            if (Harmful?.IsMatch(n) == true) return true;

            foreach (Match age in MinorAge.Matches(n))
            {
                if (int.TryParse(age.Groups[1].Value, out int years) && years < 18)
                    return true;
            }
            return false;
        }

        // Нижний регистр; всё, кроме букв, цифр и суррогатов эмодзи, становится одиночным пробелом.
        private static string Normalize(string s)
        {
            var sb = new StringBuilder(s.Length);
            bool space = false;
            foreach (char c in s)
            {
                if (char.IsLetterOrDigit(c) || char.IsSurrogate(c))
                {
                    if (space && sb.Length > 0) sb.Append(' ');
                    space = false;
                    sb.Append(char.ToLowerInvariant(c));
                }
                else space = true;
            }
            return sb.ToString();
        }
    }
}
