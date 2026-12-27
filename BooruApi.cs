using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using ArtFinder.Tools;

namespace ArtFinder
{
    internal sealed class BooruApiException : Exception
    {
        public HttpStatusCode? StatusCode { get; }
        public bool IsAuthError { get; }

        public BooruApiException(string message, HttpStatusCode? statusCode = null, bool isAuthError = false, Exception? inner = null)
            : base(message, inner)
        {
            StatusCode = statusCode;
            IsAuthError = isAuthError;
        }
    }

    internal sealed record BooruPost(
        long Id,
        string? FileUrl,
        string Tags,
        bool IsVideo,
        bool IsHiddenOrDeleted,
        string? Md5 = null,
        IReadOnlyDictionary<string, TagCategory>? TagCategories = null);

    /// <summary>
    /// Актуальные протоколы API, авторизации и разбора ответов для e621.net и rule34.xxx (api.rule34.xxx).
    /// </summary>
    internal static class BooruApi
    {
        public const string AppVersion = "3.3.1";

        public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".webm", ".mp4", ".m4v", ".mov", ".mkv", ".avi", ".swf", ".flv" };

        public static string NormalizeUrl(string url) =>
            url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;

        public static bool IsVideoUrl(string? url) =>
            !string.IsNullOrEmpty(url) &&
            Uri.TryCreate(NormalizeUrl(url), UriKind.Absolute, out var u) &&
            VideoExtensions.Contains(Path.GetExtension(u.AbsolutePath));

        private static readonly Regex Md5HexRegex = new(@"^(?:sample_)?([0-9a-f]{32})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static string? TryExtractMd5FromUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(NormalizeUrl(url), UriKind.Absolute, out var u))
                return null;
            string stem = Path.GetFileNameWithoutExtension(u.AbsolutePath);
            var m = Md5HexRegex.Match(stem);
            return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
        }

        public static bool IsVideoExtension(string? ext)
        {
            if (string.IsNullOrWhiteSpace(ext)) return false;
            string clean = ext.StartsWith('.') ? ext : "." + ext;
            return VideoExtensions.Contains(clean);
        }

        // ════════════════════════════════════════════════════════════════
        //  E621.NET API (актуальная схема JSON массив / files.original + обратная совместимость)
        // ════════════════════════════════════════════════════════════════
        public static string BuildE621UserAgent(string? login)
        {
            string who = string.IsNullOrWhiteSpace(login) ? "Anonymous" : login.Trim();
            return $"ArtFinder/{AppVersion} (by {who} on e621)";
        }

        public static (string Login, string ApiKey) NormalizeE621Credentials(string? rawLogin, string? rawApiKey)
        {
            string login = (rawLogin ?? "").Trim();
            string key = (rawApiKey ?? "").Trim();

            // Если пользователь случайно вставил пару "login:api_key" в одно поле
            if (string.IsNullOrEmpty(key) && login.Contains(':'))
            {
                int idx = login.IndexOf(':');
                key = login[(idx + 1)..].Trim();
                login = login[..idx].Trim();
            }
            else if (string.IsNullOrEmpty(login) && key.Contains(':'))
            {
                int idx = key.IndexOf(':');
                login = key[..idx].Trim();
                key = key[(idx + 1)..].Trim();
            }

            return (login, key);
        }

        public static bool HasE621Credentials(string? login, string? apiKey) =>
            !string.IsNullOrWhiteSpace(login) && !string.IsNullOrWhiteSpace(apiKey);

        public static string BuildE621BasicAuth(string? login, string? apiKey)
        {
            var (l, k) = NormalizeE621Credentials(login, apiKey);
            if (string.IsNullOrEmpty(l) || string.IsNullOrEmpty(k)) return "";
            return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{l}:{k}"));
        }

        public static BooruPost ParseE621SinglePost(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new BooruApiException("e621 API вернул пустой ответ");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            CheckE621ErrorObject(root);

            JsonElement postEl;
            if (root.ValueKind == JsonValueKind.Object)
            {
                // Поддержка и новой схемы (объект поста в корне), и старой ({"post": {...}})
                postEl = root.TryGetProperty("post", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object
                    ? wrapped
                    : root;
            }
            else if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                postEl = root[0];
            }
            else
            {
                throw new BooruApiException("e621 API: неожиданный формат ответа поста");
            }

            return ParseE621PostElement(postEl);
        }

        public static List<BooruPost> ParseE621PostList(string json)
        {
            var result = new List<BooruPost>();
            if (string.IsNullOrWhiteSpace(json)) return result;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            CheckE621ErrorObject(root);

            JsonElement arrayEl;
            if (root.ValueKind == JsonValueKind.Array)
            {
                // Новая актуальная схема /posts.json — корневой массив [...]
                arrayEl = root;
            }
            else if (root.ValueKind == JsonValueKind.Object &&
                     root.TryGetProperty("posts", out var wrapped) &&
                     wrapped.ValueKind == JsonValueKind.Array)
            {
                // Старая схема {"posts": [...]}
                arrayEl = wrapped;
            }
            else
            {
                throw new BooruApiException("e621 API: неожиданный формат списка постов");
            }

            foreach (var item in arrayEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                    result.Add(ParseE621PostElement(item));
            }
            return result;
        }

        private static void CheckE621ErrorObject(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object) return;
            if (root.TryGetProperty("success", out var succ) && succ.ValueKind == JsonValueKind.False)
            {
                string msg = TryGetString(root, "message")
                          ?? TryGetString(root, "reason")
                          ?? "ошибка запроса к e621 API";
                bool isAuth = msg.Contains("Auth", StringComparison.OrdinalIgnoreCase) ||
                              msg.Contains("Access denied", StringComparison.OrdinalIgnoreCase);
                if (isAuth)
                {
                    throw new BooruApiException(
                        "Ошибка авторизации e621: неверный логин или API-ключ (проверьте «⚙ API» или очистите поля).",
                        HttpStatusCode.Unauthorized, isAuthError: true);
                }
                throw new BooruApiException($"e621 API: {msg}");
            }
        }

        public static BooruPost ParseE621PostElement(JsonElement post)
        {
            long id = 0;
            if (post.TryGetProperty("id", out var idProp))
            {
                if (idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out var n)) id = n;
                else if (idProp.ValueKind == JsonValueKind.String && long.TryParse(idProp.GetString(), out var s)) id = s;
            }

            string? fileUrl = ExtractE621FileUrl(post, out string? ext, out string? md5, out bool videoFlag);
            bool isVideo = videoFlag || IsVideoExtension(ext) || IsVideoUrl(fileUrl);

            bool deleted = post.TryGetProperty("flags", out var flags) &&
                           flags.ValueKind == JsonValueKind.Object &&
                           flags.TryGetProperty("deleted", out var del) &&
                           del.ValueKind == JsonValueKind.True;

            bool isHiddenOrDeleted = deleted || (string.IsNullOrEmpty(fileUrl) && !isVideo);
            string tags = ExtractE621Tags(post, out var categories);
            if (categories != null) TagCategoryCache.Ingest(categories);
            md5 = NormalizeMd5(md5) ?? TryExtractMd5FromUrl(fileUrl);

            return new BooruPost(id, fileUrl, tags, isVideo, isHiddenOrDeleted, md5, categories);
        }

        private static string? NormalizeMd5(string? raw) =>
            !string.IsNullOrWhiteSpace(raw) && raw.Trim().Length == 32 ? raw.Trim().ToLowerInvariant() : null;

        public static string? ExtractE621FileUrl(JsonElement post, out string? ext, out string? md5, out bool isVideo)
        {
            ext = null;
            md5 = null;
            isVideo = false;

            // 1. Новая схема: post.files.{ meta.ext/md5, original.url, video.has / video.original.url }
            if (post.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Object)
            {
                if (files.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
                {
                    ext = TryGetString(meta, "ext");
                    md5 = TryGetString(meta, "md5");
                }

                if (files.TryGetProperty("video", out var video) && video.ValueKind == JsonValueKind.Object)
                {
                    if (video.TryGetProperty("has", out var hasProp) && hasProp.ValueKind == JsonValueKind.True)
                        isVideo = true;
                }

                if (files.TryGetProperty("original", out var orig) && orig.ValueKind == JsonValueKind.Object)
                {
                    string? url = TryGetString(orig, "url");
                    if (!string.IsNullOrWhiteSpace(url)) return NormalizeUrl(url);
                }

                if (isVideo &&
                    files.TryGetProperty("video", out var vidObj) &&
                    vidObj.ValueKind == JsonValueKind.Object &&
                    vidObj.TryGetProperty("original", out var vidOrig) &&
                    vidOrig.ValueKind == JsonValueKind.Object)
                {
                    string? vUrl = TryGetString(vidOrig, "url");
                    if (!string.IsNullOrWhiteSpace(vUrl)) return NormalizeUrl(vUrl);
                }
            }

            // 2. Старая схема: post.file.{ ext, md5, url }
            if (post.TryGetProperty("file", out var legacyFile) && legacyFile.ValueKind == JsonValueKind.Object)
            {
                ext ??= TryGetString(legacyFile, "ext");
                md5 ??= TryGetString(legacyFile, "md5");
                string? url = TryGetString(legacyFile, "url");
                if (!string.IsNullOrWhiteSpace(url)) return NormalizeUrl(url);
            }

            return null;
        }

        public static string ExtractE621Tags(JsonElement post) =>
            ExtractE621Tags(post, out _);

        public static string ExtractE621Tags(JsonElement post, out Dictionary<string, TagCategory>? categories)
        {
            categories = null;
            if (!post.TryGetProperty("tags", out var tags)) return "";

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var sb = new StringBuilder();

            void AppendTag(string? t)
            {
                if (!string.IsNullOrWhiteSpace(t) && seen.Add(t))
                {
                    if (sb.Length > 0) sb.Append("\n\n");
                    sb.Append(t);
                }
            }

            // 1. Новая схема: плоский массив строк ["tag1", "tag2", ...]
            if (tags.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tags.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                        AppendTag(item.GetString());
                }
                return sb.ToString();
            }

            // 2. Старая схема: объект категорий {"general": [...], "artist": [...]}
            if (tags.ValueKind == JsonValueKind.Object)
            {
                categories = new Dictionary<string, TagCategory>(StringComparer.OrdinalIgnoreCase);
                foreach (var cat in tags.EnumerateObject())
                {
                    if (cat.Value.ValueKind != JsonValueKind.Array) continue;
                    TagCategory mapped = MapCategoryName(cat.Name);
                    foreach (var item in cat.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? tv = item.GetString();
                            AppendTag(tv);
                            if (!string.IsNullOrWhiteSpace(tv) && mapped != TagCategory.Unknown)
                                categories[TagCategoryCache.NormalizeKey(tv)] = mapped;
                        }
                    }
                }
            }

            return sb.ToString();
        }

        public static TagCategory MapCategoryName(string? name) =>
            (name ?? "").Trim().ToLowerInvariant() switch
            {
                "0" or "general" or "tag" => TagCategory.General,
                "1" or "artist" => TagCategory.Artist,
                "2" or "contributor" => TagCategory.Contributor,
                "3" or "copyright" => TagCategory.Copyright,
                "4" or "character" => TagCategory.Character,
                "5" or "species" => TagCategory.Species,
                "6" or "invalid" => TagCategory.Invalid,
                "7" or "meta" or "metadata" => TagCategory.Meta,
                "8" or "lore" => TagCategory.Lore,
                _ => TagCategory.Unknown
            };

        public static TagCategory MapRule34TypeId(int typeId) =>
            typeId switch
            {
                0 => TagCategory.General,
                1 => TagCategory.Artist,
                3 => TagCategory.Copyright,
                4 => TagCategory.Character,
                5 => TagCategory.Meta,
                _ => TagCategory.General
            };

        public static string DescribeE621HttpError(HttpStatusCode code, string? body, bool hasAuth)
        {
            if (code == HttpStatusCode.Unauthorized)
                return "Ошибка авторизации e621 (401): неверный логин или API-ключ. Проверьте «⚙ API» или очистите поля.";

            if (code == HttpStatusCode.Forbidden)
                return hasAuth
                    ? "Доступ запрещён e621 (403): проверьте корректность API-ключа в «⚙ API»."
                    : "Доступ запрещён e621 (403): пост или запрос требует авторизации в «⚙ API».";

            if (code == HttpStatusCode.Gone)
                return "e621 API (410): достигнут предел глубины нумерации страниц.";

            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    string? msg = TryGetString(doc.RootElement, "message") ?? TryGetString(doc.RootElement, "reason");
                    if (!string.IsNullOrWhiteSpace(msg))
                        return $"e621 API ({(int)code}): {msg}";
                }
                catch { }
            }

            return $"e621 API: HTTP {(int)code} {code}";
        }

        // ════════════════════════════════════════════════════════════════
        //  RULE34.XXX / API.RULE34.XXX (официальный DAPI + HTML-резерв)
        // ════════════════════════════════════════════════════════════════
        private static readonly Regex R34UserIdParamRegex = new(@"(?:^|[?&;\s])user_id=([^&\s]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex R34ApiKeyParamRegex = new(@"(?:^|[?&;\s])api_key=([^&\s]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// Разбирает User ID и API Key rule34, в том числе если пользователь вставил готовую строку
        /// вида "&amp;api_key=xxx&amp;user_id=12345" со страницы настроек аккаунта rule34.xxx.
        /// </summary>
        public static (string UserId, string ApiKey) NormalizeRule34Credentials(string? rawUserId, string? rawApiKey)
        {
            string u = (rawUserId ?? "").Trim();
            string k = (rawApiKey ?? "").Trim();

            string combined = $"{u} {k}";
            if (combined.Contains("api_key=", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("user_id=", StringComparison.OrdinalIgnoreCase))
            {
                var mu = R34UserIdParamRegex.Match(combined);
                var mk = R34ApiKeyParamRegex.Match(combined);
                if (mu.Success) u = Uri.UnescapeDataString(mu.Groups[1].Value.Trim());
                if (mk.Success) k = Uri.UnescapeDataString(mk.Groups[1].Value.Trim());
            }

            return (u, k);
        }

        public static bool HasRule34Credentials(string? userId, string? apiKey)
        {
            var (u, k) = NormalizeRule34Credentials(userId, apiKey);
            return !string.IsNullOrEmpty(u) && !string.IsNullOrEmpty(k);
        }

        public static string BuildRule34PostApiUrl(string postId, string userId, string apiKey)
        {
            var (u, k) = NormalizeRule34Credentials(userId, apiKey);
            return $"https://api.rule34.xxx/index.php?page=dapi&s=post&q=index&json=1&fields=tag_info" +
                   $"&id={Uri.EscapeDataString(postId.Trim())}" +
                   $"&user_id={Uri.EscapeDataString(u)}&api_key={Uri.EscapeDataString(k)}";
        }

        public static string BuildRule34ListApiUrl(string tags, int pageIndex, int limit, string userId, string apiKey)
        {
            var (u, k) = NormalizeRule34Credentials(userId, apiKey);
            string cleanTags = (tags ?? "").Trim();
            if (cleanTags.Equals("all", StringComparison.OrdinalIgnoreCase)) cleanTags = "";

            var sb = new StringBuilder("https://api.rule34.xxx/index.php?page=dapi&s=post&q=index&json=1&fields=tag_info");
            sb.Append("&limit=").Append(Math.Clamp(limit, 1, 1000));
            sb.Append("&pid=").Append(Math.Max(0, pageIndex));
            if (cleanTags.Length > 0)
                sb.Append("&tags=").Append(Uri.EscapeDataString(cleanTags));
            sb.Append("&user_id=").Append(Uri.EscapeDataString(u));
            sb.Append("&api_key=").Append(Uri.EscapeDataString(k));
            return sb.ToString();
        }

        public static string FormatSpaceSeparatedTags(string? spaceSeparated) =>
            string.IsNullOrWhiteSpace(spaceSeparated)
                ? ""
                : string.Join("\n\n", spaceSeparated.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        private static readonly Regex XmlErrorAttrRegex = new(@"\b(?:reason|message)\s*=\s*[""']([^""']+)[""']", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex XmlErrorTagRegex = new(@"<error[^>]*>([\s\S]*?)</error>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static List<BooruPost> ParseRule34ApiPosts(string? body)
        {
            var result = new List<BooruPost>();
            if (string.IsNullOrWhiteSpace(body))
                return result; // На пустых страницах пагинации api.rule34.xxx возвращает пустое тело ""

            string trimmed = body.Trim();

            // Иногда при ошибке ключа или сбое поиска сервер возвращает XML даже с json=1
            if (trimmed.StartsWith('<'))
            {
                if (trimmed.StartsWith("<posts", StringComparison.OrdinalIgnoreCase) &&
                    trimmed.Contains("count=\"0\"", StringComparison.OrdinalIgnoreCase))
                    return result;

                string errMsg = "";
                var tagMatch = XmlErrorTagRegex.Match(trimmed);
                if (tagMatch.Success) errMsg = WebUtility.HtmlDecode(tagMatch.Groups[1].Value).Trim();
                else
                {
                    var attrMatch = XmlErrorAttrRegex.Match(trimmed);
                    if (attrMatch.Success) errMsg = WebUtility.HtmlDecode(attrMatch.Groups[1].Value).Trim();
                }

                if (errMsg.Length > 0)
                    ThrowRule34ApiError(errMsg);

                throw new BooruApiException("api.rule34.xxx вернул HTML/XML вместо JSON (возможна защита сайта или неверный ключ).");
            }

            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.String)
            {
                ThrowRule34ApiError(root.GetString() ?? "неизвестная ошибка API");
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                // Проверка ошибки вида {"success": "false", "message": "search down"} или {"message": "Missing authentication..."}
                if ((root.TryGetProperty("success", out var succ) &&
                     (succ.ValueKind == JsonValueKind.False ||
                      (succ.ValueKind == JsonValueKind.String && succ.GetString()?.Equals("false", StringComparison.OrdinalIgnoreCase) == true)))
                    || root.TryGetProperty("error", out _))
                {
                    string msg = TryGetString(root, "message")
                              ?? TryGetString(root, "error")
                              ?? "ошибка запроса к api.rule34.xxx";
                    ThrowRule34ApiError(msg);
                }

                if (root.TryGetProperty("id", out _) || root.TryGetProperty("file_url", out _))
                {
                    result.Add(ParseRule34PostElement(root));
                    return result;
                }

                if (root.TryGetProperty("post", out var postArr) && postArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in postArr.EnumerateArray())
                        if (el.ValueKind == JsonValueKind.Object) result.Add(ParseRule34PostElement(el));
                    return result;
                }
            }

            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in root.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Object)
                        result.Add(ParseRule34PostElement(el));
                }
                return result;
            }

            throw new BooruApiException("api.rule34.xxx: неожиданный формат JSON-ответа");
        }

        private static void ThrowRule34ApiError(string rawMessage)
        {
            bool isAuth = rawMessage.Contains("Missing authentication", StringComparison.OrdinalIgnoreCase) ||
                          rawMessage.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                          rawMessage.Contains("api_key", StringComparison.OrdinalIgnoreCase) ||
                          rawMessage.Contains("Access denied", StringComparison.OrdinalIgnoreCase);
            if (isAuth)
            {
                throw new BooruApiException(
                    "Ошибка авторизации rule34 API: неверный User ID или API Key (проверьте «⚙ API» или очистите поля для работы через браузер).",
                    HttpStatusCode.Unauthorized, isAuthError: true);
            }
            throw new BooruApiException($"rule34 API: {rawMessage}");
        }

        private static BooruPost ParseRule34PostElement(JsonElement el)
        {
            long id = 0;
            if (el.TryGetProperty("id", out var idProp))
            {
                if (idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out var n)) id = n;
                else if (idProp.ValueKind == JsonValueKind.String && long.TryParse(idProp.GetString(), out var s)) id = s;
            }

            string? fileUrl = TryGetString(el, "file_url");
            if (!string.IsNullOrWhiteSpace(fileUrl)) fileUrl = NormalizeUrl(fileUrl);
            else fileUrl = null;

            string rawTags = TryGetString(el, "tags") ?? "";
            bool isVideo = IsVideoUrl(fileUrl);
            bool isHidden = string.IsNullOrEmpty(fileUrl) && !isVideo;
            string? md5 = NormalizeMd5(TryGetString(el, "hash") ?? TryGetString(el, "md5")) ?? TryExtractMd5FromUrl(fileUrl);
            var categories = ParseRule34TagInfo(el);
            if (categories != null) TagCategoryCache.Ingest(categories);

            return new BooruPost(id, fileUrl, FormatSpaceSeparatedTags(rawTags), isVideo, isHidden, md5, categories);
        }

        private static Dictionary<string, TagCategory>? ParseRule34TagInfo(JsonElement postEl)
        {
            if (!postEl.TryGetProperty("tag_info", out var ti)) return null;
            var map = new Dictionary<string, TagCategory>(StringComparer.OrdinalIgnoreCase);

            static TagCategory ReadTypeProp(JsonElement item)
            {
                if (!item.TryGetProperty("type", out var tp)) return TagCategory.Unknown;
                if (tp.ValueKind == JsonValueKind.Number && tp.TryGetInt32(out int num))
                    return MapRule34TypeId(num);
                if (tp.ValueKind == JsonValueKind.String)
                {
                    string? s = tp.GetString();
                    if (int.TryParse(s, out int n)) return MapRule34TypeId(n);
                    return MapCategoryName(s);
                }
                return TagCategory.Unknown;
            }

            if (ti.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in ti.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    TagCategory cat = ReadTypeProp(prop.Value);
                    string tagName = TryGetString(prop.Value, "name") ?? TryGetString(prop.Value, "tag") ?? prop.Name;
                    if (!string.IsNullOrWhiteSpace(tagName) && cat != TagCategory.Unknown)
                        map[TagCategoryCache.NormalizeKey(tagName)] = cat;
                }
            }
            else if (ti.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ti.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string? tagName = TryGetString(item, "tag") ?? TryGetString(item, "name");
                    TagCategory cat = ReadTypeProp(item);
                    if (!string.IsNullOrWhiteSpace(tagName) && cat != TagCategory.Unknown)
                        map[TagCategoryCache.NormalizeKey(tagName)] = cat;
                }
            }

            return map.Count > 0 ? map : null;
        }

        // ── HTML-резерв для rule34 без API-ключей ──
        private static readonly Regex Rule34IdRegex = new(@"[?&]id=(\d+)", RegexOptions.Compiled);

        private static readonly Regex R34ThumbLinkRegex = new(
            @"<a\b[^>]*\bhref\s*=\s*[""']([^""']*?\bs=view\b[^""']*)[""']",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex R34OriginalAnchorRegex = new(
            @"<a\b[^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*>\s*Original\b[^<]*</a>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex R34MainImgTagRegex = new(
            @"<img\b[^>]*\bid\s*=\s*[""']image[""'][^>]*>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex R34VideoSourceRegex = new(
            @"<(?:video|source)\b[^>]*\bsrc\s*=\s*[""']([^""']+)[""']",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex R34SrcAttrRegex = new(
            @"\bsrc\s*=\s*[""']([^""']+)[""']",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex R34TextareaTagsRegex = new(
            @"<textarea\b[^>]*(?:\bid\s*=\s*[""']tags[""']|\bname\s*=\s*[""']tags[""'])[^>]*>([\s\S]*?)</textarea>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex R34SidebarTagTypedRegex = new(
            @"<li\b[^>]*\bclass\s*=\s*[""'][^""']*\btag-type-([a-z0-9_-]+)[^""']*[""'][^>]*>[\s\S]*?<a\b[^>]*\bhref\s*=\s*[""']([^""']*?\btags=[^""']+)[""']",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static bool IsAntiBotChallengeHtml(string? html)
        {
            if (string.IsNullOrWhiteSpace(html)) return false;
            return html.Contains("Rule34.xxx CAPTCHA", StringComparison.OrdinalIgnoreCase) ||
                   html.Contains("Just a moment...", StringComparison.OrdinalIgnoreCase) ||
                   html.Contains("cf-browser-verification", StringComparison.OrdinalIgnoreCase) ||
                   html.Contains("_cf_chl_opt", StringComparison.OrdinalIgnoreCase);
        }

        public static List<string> ParseRule34ListHtml(string html)
        {
            var ids = new List<string>();
            if (string.IsNullOrWhiteSpace(html)) return ids;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in R34ThumbLinkRegex.Matches(html))
            {
                string href = WebUtility.HtmlDecode(m.Groups[1].Value);
                var idMatch = Rule34IdRegex.Match(href);
                if (idMatch.Success && seen.Add(idMatch.Groups[1].Value))
                    ids.Add(idMatch.Groups[1].Value);
            }
            return ids;
        }

        public static (string? Img, string Tags) ParseRule34PostHtml(string html, string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(html)) return (null, "");

            var baseUri = new Uri(baseUrl);
            string? Resolve(string raw)
            {
                string decoded = WebUtility.HtmlDecode(raw).Trim();
                return Uri.TryCreate(baseUri, decoded, out var abs) ? abs.AbsoluteUri : null;
            }

            string? imgUrl = null;
            var origMatch = R34OriginalAnchorRegex.Match(html);
            if (origMatch.Success)
            {
                imgUrl = Resolve(origMatch.Groups[1].Value);
            }
            if (string.IsNullOrEmpty(imgUrl))
            {
                var imgTag = R34MainImgTagRegex.Match(html);
                if (imgTag.Success)
                {
                    var src = R34SrcAttrRegex.Match(imgTag.Value);
                    if (src.Success) imgUrl = Resolve(src.Groups[1].Value);
                }
            }
            if (string.IsNullOrEmpty(imgUrl))
            {
                var vidSrc = R34VideoSourceRegex.Match(html);
                if (vidSrc.Success) imgUrl = Resolve(vidSrc.Groups[1].Value);
            }

            string tags = "";
            var taMatch = R34TextareaTagsRegex.Match(html);
            if (taMatch.Success)
            {
                tags = WebUtility.HtmlDecode(taMatch.Groups[1].Value).Trim();
            }

            // Всегда извлекаем категории тегов из боковой панели #tag-sidebar в кеш категорий
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var sidebarCats = new Dictionary<string, TagCategory>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in R34SidebarTagTypedRegex.Matches(html))
            {
                string typeStr = m.Groups[1].Value;
                string href = WebUtility.HtmlDecode(m.Groups[2].Value);
                if (!Uri.TryCreate(baseUri, href, out var u)) continue;
                var q = HttpUtility.ParseQueryString(u.Query);
                if (q["s"] != "list") continue;
                string? tg = q["tags"];
                if (!string.IsNullOrEmpty(tg) && tg != "all" && tg != "video")
                {
                    if (seen.Add(tg)) list.Add(tg);
                    TagCategory cat = MapCategoryName(typeStr);
                    if (cat != TagCategory.Unknown)
                        sidebarCats[TagCategoryCache.NormalizeKey(tg)] = cat;
                }
            }
            if (sidebarCats.Count > 0) TagCategoryCache.Ingest(sidebarCats);
            if (string.IsNullOrEmpty(tags)) tags = string.Join(' ', list);

            return (imgUrl, tags);
        }

        private static string? TryGetString(JsonElement obj, string propName)
        {
            if (obj.ValueKind == JsonValueKind.Object &&
                obj.TryGetProperty(propName, out var p) &&
                p.ValueKind == JsonValueKind.String)
            {
                return p.GetString();
            }
            return null;
        }
    }
}
