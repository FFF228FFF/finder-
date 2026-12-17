using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ArtFinder.Tools;

namespace ArtFinder
{
    /// <summary>
    /// Загружает фильтр-листы и блокирует рекламные запросы в WebView2.
    ///
    /// Источники (github.com/uBlockOrigin/uAssets):
    ///   1. filters.txt              — основной список uBlock Origin
    ///   2. badware.txt              — вредоносные/навязчивые ресурсы
    ///   3. annoyances-others.txt    — прочий раздражающий контент
    ///
    /// Жёсткий хардкод известных adult-рекламных сетей работает независимо от загрузки.
    /// </summary>
    internal sealed class AdBlocker
    {
        private static readonly string CacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ArtFinder", "adblock");

        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);

        private static readonly (string local, string url)[] FilterSources =
        {
            ("ublock_filters.txt",
             "https://raw.githubusercontent.com/uBlockOrigin/uAssets/master/filters/filters.txt"),
            ("ublock_badware.txt",
             "https://raw.githubusercontent.com/uBlockOrigin/uAssets/master/filters/badware.txt"),
            ("ublock_annoyances.txt",
             "https://raw.githubusercontent.com/uBlockOrigin/uAssets/master/filters/annoyances-others.txt"),
        };

        // Хардкод — работает сразу, до загрузки списков
        private static readonly HashSet<string> HardcodedDomains = new(StringComparer.OrdinalIgnoreCase)
        {
            "exoclick.com", "syndication.exoclick.com", "ads.exoclick.com",
            "static.exoclick.com", "d1z76rl0rp8j4v.cloudfront.net",
            "trafficjunky.net", "trafficjunky.com",
            "juicyads.com", "ads.juicyads.com",
            "rv.e621.net",
            "ero-advertising.com", "adspaces.ero-advertising.com",
            "adspyglass.com",
            "plugrush.com",
            "adultforce.com",
            "fap-traffic.com",
            "popads.net", "popadvert.com",
            "propellerads.com", "propellerclick.com",
            "trafficstars.com",
            "adxpansion.com",
            "fuckingfast.net",
            "adnxs.com",
            "googletagmanager.com", "google-analytics.com",
            "doubleclick.net", "googlesyndication.com",
        };

        private sealed class RuleSet
        {
            public readonly HashSet<string> Domains = new(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, List<Regex>> PathRules = new(StringComparer.OrdinalIgnoreCase);
            public int PathRuleCount;
        }

        private volatile RuleSet? _rules;

        public bool IsLoaded  => _rules != null;
        public int  RuleCount => _rules is { } r ? r.Domains.Count + r.PathRuleCount : 0;

        public async Task InitAsync(HttpClient http)
        {
            Directory.CreateDirectory(CacheDir);

            // Параллельная загрузка всех трёх списков через общий HttpClient
            var tasks = FilterSources.Select(async src =>
            {
                string localPath = Path.Combine(CacheDir, src.local);
                return await EnsureCachedAsync(http, localPath, src.url) ? localPath : null;
            });

            var ready = (await Task.WhenAll(tasks)).Where(p => p != null).Cast<string>().ToList();
            if (ready.Count == 0)
                throw new InvalidOperationException("Ни один фильтр-лист не удалось загрузить");

            // Разбор ~1 МБ текста и сборка регулярок — вне UI-потока
            var rules = await Task.Run(() =>
            {
                var set = new RuleSet();
                foreach (var path in ready) ParseFile(path, set);
                return set;
            });
            _rules = rules;
        }

        /// <summary>
        /// Проверяет уже разобранный Uri без повторной аллокации объекта Uri на каждый запрос браузера.
        /// </summary>
        public bool ShouldBlock(Uri uri)
        {
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                return false;

            string host = uri.Host;
            if (string.IsNullOrEmpty(host))
                return false;

            // 1. Хардкод (мгновенно, регистронезависимо)
            if (IsBlockedByHardcode(host))
                return true;

            // 2. Загруженные списки
            var rules = _rules;
            if (rules == null) return false;

            string? fullUrl = null;
            for (string h = host; ; )
            {
                if (rules.Domains.Contains(h)) return true;
                if (rules.PathRules.TryGetValue(h, out var list))
                {
                    fullUrl ??= uri.AbsoluteUri;
                    foreach (var rx in list)
                    {
                        try { if (rx.IsMatch(fullUrl)) return true; }
                        catch (RegexMatchTimeoutException) { /* патологический шаблон — пропускаем */ }
                    }
                }
                int dot = h.IndexOf('.');
                if (dot < 0 || dot == h.Length - 1) return false;
                h = h[(dot + 1)..];
            }
        }

        private static bool IsBlockedByHardcode(string host)
        {
            if (HardcodedDomains.Contains(host)) return true;
            int dot = host.IndexOf('.');
            while (dot >= 0 && dot < host.Length - 1)
            {
                if (HardcodedDomains.Contains(host[(dot + 1)..])) return true;
                dot = host.IndexOf('.', dot + 1);
            }
            return false;
        }

        private static async Task<bool> EnsureCachedAsync(HttpClient http, string localPath, string url)
        {
            if (File.Exists(localPath) &&
                DateTime.UtcNow - File.GetLastWriteTimeUtc(localPath) < CacheTtl)
                return true;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                if (!resp.IsSuccessStatusCode) return File.Exists(localPath);

                await using var net = await resp.Content.ReadAsStreamAsync();
                await AtomicFile.WriteStreamAsync(localPath, net, overwrite: true);
                return true;
            }
            catch
            {
                return File.Exists(localPath);
            }
        }

        private static void ParseFile(string path, RuleSet set)
        {
            if (!File.Exists(path)) return;

            foreach (var rawLine in File.ReadLines(path))
            {
                string line = rawLine.Trim();

                if (line.Length == 0
                    || line[0] == '!'
                    || line.StartsWith("@@", StringComparison.Ordinal)
                    || line.Contains("##", StringComparison.Ordinal)
                    || line.Contains("#@#", StringComparison.Ordinal)
                    || line.Contains("#?#", StringComparison.Ordinal)
                    || line.Contains("+js(", StringComparison.Ordinal))
                    continue;

                int dollar = line.IndexOf('$');
                if (dollar > 0 && !HasOnlySafeOptions(line[(dollar + 1)..]))
                    continue;
                string cleanLine = dollar > 0 ? line[..dollar] : line;

                if (cleanLine.StartsWith("||", StringComparison.Ordinal) && cleanLine.EndsWith('^'))
                {
                    string domain = cleanLine[2..^1];
                    if (IsValidDomain(domain)) set.Domains.Add(domain);
                    continue;
                }

                if (cleanLine.StartsWith('|'))
                {
                    var rule = ToRegex(cleanLine);
                    if (rule == null) continue;
                    var (host, rx) = rule.Value;
                    if (!set.PathRules.TryGetValue(host, out var list))
                        set.PathRules[host] = list = new List<Regex>();
                    list.Add(rx);
                    set.PathRuleCount++;
                }
            }
        }

        private static readonly HashSet<string> SafeOptions = new(StringComparer.OrdinalIgnoreCase)
        {
            "script", "image", "stylesheet", "css", "xhr", "xmlhttprequest",
            "subdocument", "frame", "media", "font", "object", "ping", "beacon",
            "websocket", "other", "all", "important", "doc", "document",
            "third-party", "3p",
        };

        private static bool HasOnlySafeOptions(string options)
        {
            foreach (var opt in options.Split(','))
                if (!SafeOptions.Contains(opt.Trim())) return false;
            return true;
        }

        private static readonly Regex HostRegex = new(
            @"^[a-z0-9-]+(\.[a-z0-9-]+)+$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly char[] HostStopChars = { '/', '^', '*', ':', '?', '|' };

        private static string RuleHost(string rest)
        {
            int end = rest.IndexOfAny(HostStopChars);
            return end < 0 ? rest : rest[..end];
        }

        private static (string host, Regex rx)? ToRegex(string pattern)
        {
            try
            {
                bool endAnchor = pattern.Length > 2 && pattern.EndsWith('|') && !pattern.EndsWith("||", StringComparison.Ordinal);
                if (endAnchor) pattern = pattern[..^1];

                string p, host;
                if (pattern.StartsWith("||", StringComparison.Ordinal))
                {
                    string rest = pattern[2..];
                    host = RuleHost(rest);
                    if (!HostRegex.IsMatch(host)) return null;
                    p = @"^[a-z][a-z0-9+.\-]*://(?:[a-z0-9\-]+\.)*" + EscapeBody(rest);
                }
                else
                {
                    string rest = pattern[1..];
                    int scheme = rest.IndexOf("://", StringComparison.Ordinal);
                    if (scheme <= 0) return null;
                    host = RuleHost(rest[(scheme + 3)..]);
                    if (!HostRegex.IsMatch(host)) return null;
                    p = "^" + EscapeBody(rest);
                }
                if (endAnchor) p += "$";

                var rx = new Regex(p,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(50));
                return (host, rx);
            }
            catch { return null; }
        }

        private static string EscapeBody(string s) =>
            Regex.Escape(s)
                .Replace(@"\*", ".*")
                .Replace(@"\^", @"(?:[/?&:=]|$)");

        private static bool IsValidDomain(string s) => HostRegex.IsMatch(s);
    }
}
