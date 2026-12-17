using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ArtFinder.Tools;
using Microsoft.Web.WebView2.Core;

namespace ArtFinder
{
    public partial class MainWindow : Window
    {
        private const double DefaultLockedSize = 512;
        private const string BrowserUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

        // ──────── Состояние ────────
        private string _currentSite = "e621";
        private string _savePath = "";
        private string _mainTag = "";
        private bool _lockCropSize = false;
        private double _lockedW = DefaultLockedSize, _lockedH = DefaultLockedSize; // в пикселях картинки

        // Учётные данные
        private string _e621Login = "";
        private string _e621ApiKey = "";
        private string _cachedBase64Auth = "";

        // Блокировщик рекламы (списки uBlock Origin + хардкод известных сетей)
        private readonly AdBlocker _adBlocker = new();
        private CoreWebView2Environment? _webViewEnv;

        private string _currentImageFileName = "";
        private string _currentTags = "";
        // Кеш отфильтрованных тегов текущего поста, чтобы ввод главного тега не гонял TagFilter заново
        private string? _partitionedSourceTags;
        private List<string> _cachedAllowedTags = new();
        private List<string> _cachedRemovedTags = new();

        private byte[] _currentOriginalBytes = Array.Empty<byte>();
        private string _currentOriginalExt = "";

        private int _loadVersion;
        private CancellationTokenSource? _loadCts;
        private bool _isSavingArt;
        private bool _allowImmediateClose;

        // Кроп
        private bool _isDragging = false;
        private bool _isResizing = false;
        private Point _dragOffset;

        // Regex
        private static readonly Regex E621PostRegex = new(@"e621\.net/posts/(\d+)", RegexOptions.Compiled);
        private static readonly Regex Rule34IdRegex = new(@"[?&]id=(\d+)", RegexOptions.Compiled);

        // HttpClient — один на всё приложение, пул рассчитан на параллельную закачку с CDN
        private static readonly HttpClient _http;
        static MainWindow()
        {
            _http = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
                MaxConnectionsPerServer = 8,
                AutomaticDecompression = DecompressionMethods.All
            })
            { Timeout = TimeSpan.FromSeconds(60) };
        }

        public MainWindow()
        {
            InitializeComponent();
            LoadSettings();
            ApplyWindowPlacement();
            ApplyToolSettings();
            TxtMainTag.Text = _mainTag;
            UpdateSavePathLabel();
            SyncLockSizeButton();
            UpdateTagsPreview();

            SourceInitialized += (s, e) => WindowTheme.ApplyDark(this);

            _saveSettingsTimer.Tick += (s, e) => { _saveSettingsTimer.Stop(); SaveSettings(); };
            Closing += OnWindowClosing;

            // Прогрев списков запрещённых тегов в фоне заранее
            _ = Task.Run(TagFilter.Warmup);

            InitWebView();
        }

        private readonly DispatcherTimer _saveSettingsTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

        private async void OnWindowClosing(object? sender, CancelEventArgs e)
        {
            _saveSettingsTimer.Stop();
            SaveSettings();

            if (_allowImmediateClose || _activeJobTask == null || _activeJobTask.IsCompleted)
            {
                _jobCts?.Cancel();
                return;
            }

            // Дожидаемся завершения текущей атомарной записи фоновой задачи перед выходом
            e.Cancel = true;
            _jobCts?.Cancel();
            SetStatus("⏳ Завершение фоновой записи…");
            try
            {
                await Task.WhenAny(_activeJobTask, Task.Delay(3000));
            }
            catch { }

            _allowImmediateClose = true;
            Close();
        }

        // ════════════════════════════════════════════════
        //  WEBVIEW2
        // ════════════════════════════════════════════════
        private async void InitWebView()
        {
            try
            {
                WebView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0x0B, 0x0B, 0x10);

                _webViewEnv = await CoreWebView2Environment.CreateAsync();
                await WebView.EnsureCoreWebView2Async(_webViewEnv);

                WebView.CoreWebView2.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;

                WebView.CoreWebView2.AddWebResourceRequestedFilter("http://*", CoreWebView2WebResourceContext.All);
                WebView.CoreWebView2.AddWebResourceRequestedFilter("https://*", CoreWebView2WebResourceContext.All);
                WebView.CoreWebView2.WebResourceRequested += OnWebResourceRequested;
                WebView.SourceChanged += OnSourceChanged;
                WebView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
                WebView.CoreWebView2.HistoryChanged += (_, _) => UpdateNavButtons();
                UpdateNavButtons();

                UpdateHttpAuth();
                NavigateTo("e621");

                _ = InitAdBlockerAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка браузера: {ex.Message}", "Ошибка",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task InitAdBlockerAsync()
        {
            try
            {
                SetStatus("⏳ Загрузка фильтров рекламы...");
                await _adBlocker.InitAsync(_http);
                SetStatus($"✅ AdBlock: {_adBlocker.RuleCount:N0} правил загружено");
                ClearStatusLater(2500);
            }
            catch (Exception ex)
            {
                SetStatus($"⚠ Фильтры недоступны: {ex.Message} (хардкод активен)", error: true);
                ClearStatusLater(3000);
            }
        }

        private void OnWebResourceRequested(object? s, CoreWebView2WebResourceRequestedEventArgs args)
        {
            try
            {
                if (_webViewEnv == null || !Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri))
                    return;

                if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                    return;

                bool isE621Host = uri.Host.Equals("e621.net", StringComparison.OrdinalIgnoreCase);
                bool isSiteApi = uri.Host.Equals("api.rule34.xxx", StringComparison.OrdinalIgnoreCase) ||
                                 (isE621Host && uri.AbsolutePath.StartsWith("/posts", StringComparison.OrdinalIgnoreCase));

                if (!isSiteApi && _adBlocker.ShouldBlock(uri))
                {
                    args.Response = _webViewEnv.CreateWebResourceResponse(
                        Stream.Null, 403, "Forbidden", "Content-Type: text/plain");
                    return;
                }

                // Basic Auth отправляется строго на сам e621.net по HTTPS для страниц/API сайта (без статики и чужих поддоменов)
                if (_currentSite == "e621" &&
                    isE621Host &&
                    uri.Scheme == Uri.UriSchemeHttps &&
                    !string.IsNullOrEmpty(_cachedBase64Auth) &&
                    (args.ResourceContext is CoreWebView2WebResourceContext.Document
                        or CoreWebView2WebResourceContext.XmlHttpRequest
                        or CoreWebView2WebResourceContext.Fetch))
                {
                    args.Request.Headers.SetHeader("Authorization", $"Basic {_cachedBase64Auth}");
                }
            }
            catch { }
        }

        private void OnSourceChanged(object? s, CoreWebView2SourceChangedEventArgs e)
        {
            string url = WebView.Source?.ToString() ?? "";
            if (!TxtAddress.IsKeyboardFocused) TxtAddress.Text = url;
            UpdateSaverSearch(url);

            string? site = SiteOf(url);
            if (site != null && site != _currentSite)
            {
                _currentSite = site;
                ClearArt();
                UpdateSiteButtons();
            }

            if (_currentSite == "e621")
            {
                var m = E621PostRegex.Match(url);
                if (m.Success) _ = LoadE621Async(m.Groups[1].Value);
            }
        }

        private void OnNavigationCompleted(object? s, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!e.IsSuccess || _currentSite != "rule34") return;

            string url = WebView.Source?.ToString() ?? "";
            if (!url.Contains("page=post", StringComparison.OrdinalIgnoreCase) ||
                !url.Contains("s=view", StringComparison.OrdinalIgnoreCase))
                return;

            var m = Rule34IdRegex.Match(url);
            if (m.Success) _ = LoadRule34Async(m.Groups[1].Value);
        }

        // ════════════════════════════════════════════════
        //  ПЕРЕКЛЮЧЕНИЕ САЙТОВ И НАВИГАЦИЯ
        // ════════════════════════════════════════════════
        private void NavigateTo(string site)
        {
            _currentSite = site;
            ClearArt();
            UpdateSiteButtons();

            WebView.CoreWebView2?.Navigate(
                site == "e621" ? "https://e621.net" : "https://rule34.xxx");
        }

        private void UpdateSiteButtons()
        {
            BtnE621.Style = (Style)FindResource(_currentSite == "e621" ? "BlueBtn" : "BaseBtn");
            BtnRule34.Style = (Style)FindResource(_currentSite == "rule34" ? "BlueBtn" : "BaseBtn");
        }

        private static string? SiteOf(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
            static bool Is(string host, string domain) =>
                host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
            if (Is(u.Host, "e621.net")) return "e621";
            if (Is(u.Host, "rule34.xxx")) return "rule34";
            return null;
        }

        private void UpdateNavButtons()
        {
            bool ready = WebView.CoreWebView2 != null;
            BtnBack.IsEnabled = ready && WebView.CanGoBack;
            BtnForward.IsEnabled = ready && WebView.CanGoForward;
        }

        private void BtnE621_Click(object s, RoutedEventArgs e) => NavigateTo("e621");
        private void BtnRule34_Click(object s, RoutedEventArgs e) => NavigateTo("rule34");
        private void BtnBack_Click(object s, RoutedEventArgs e) { if (WebView.CanGoBack) WebView.GoBack(); }
        private void BtnForward_Click(object s, RoutedEventArgs e) { if (WebView.CanGoForward) WebView.GoForward(); }
        private void BtnRefresh_Click(object s, RoutedEventArgs e) => WebView.Reload();

        // ── Адресная строка ──
        private static readonly Regex BareHostRegex =
            new(@"^[\w-]+(\.[\w-]+)*\.[a-z]{2,}(:\d+)?(/\S*)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private void TxtAddress_KeyDown(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                TxtAddress.Text = WebView.Source?.ToString() ?? "";
                WebView.Focus();
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Enter || WebView.CoreWebView2 == null) return;
            e.Handled = true;

            string text = TxtAddress.Text.Trim();
            if (text.Length == 0) return;

            string target;
            if (text.Contains("://", StringComparison.Ordinal)) target = text;
            else if (!text.Contains(' ') && BareHostRegex.IsMatch(text)) target = "https://" + text;
            else
            {
                string tags = Uri.EscapeDataString(Regex.Replace(text, @"\s+", " "));
                target = _currentSite == "rule34"
                    ? $"https://rule34.xxx/index.php?page=post&s=list&tags={tags}"
                    : $"https://e621.net/posts?tags={tags}";
            }

            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                SetStatus("⚠ Некорректный адрес.", error: true);
                return;
            }
            WebView.CoreWebView2.Navigate(uri.AbsoluteUri);
            WebView.Focus();
        }

        private void TxtAddress_GotKeyboardFocus(object s, KeyboardFocusChangedEventArgs e) =>
            Dispatcher.BeginInvoke(new Action(TxtAddress.SelectAll), DispatcherPriority.Input);

        // ════════════════════════════════════════════════
        //  ЗАГРУЗКА АРТА — e621
        // ════════════════════════════════════════════════
        private (int version, CancellationToken token) BeginLoad()
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = new CancellationTokenSource();
            return (++_loadVersion, _loadCts.Token);
        }

        private void CancelLoad()
        {
            _loadCts?.Cancel();
            _loadVersion++;
        }

        private async Task LoadE621Async(string postId)
        {
            var (version, token) = BeginLoad();
            try
            {
                SetStatus("⏳ Загрузка...");

                var (status, json) = await FetchE621JsonAsync($"https://e621.net/posts/{postId}.json", token,
                    onFallback: () => { if (version == _loadVersion) SetStatus("⏳ Загрузка через браузер..."); });
                if (version != _loadVersion) return;
                if (json == null)
                {
                    SetStatus($"❌ e621 API: {status}", error: true);
                    return;
                }

                using var doc = JsonDocument.Parse(json);
                var post = doc.RootElement.GetProperty("post");

                string? imgUrl = E621FileUrl(post);
                if (string.IsNullOrEmpty(imgUrl))
                {
                    SetStatus("❌ Файл недоступен (возможно, заблокирован без авторизации)", error: true);
                    return;
                }

                await LoadAndShowArtAsync(version, token, imgUrl, E621Tags(post), postId);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (version == _loadVersion) SetStatus($"❌ e621: {DescribeError(ex)}", error: true);
            }
        }

        private HttpRequestMessage CreateE621Request(string url)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent",
                $"ArtFinder/3.0 (by {(!string.IsNullOrEmpty(_e621Login) ? _e621Login : "Anonymous")} on e621)");
            if (!string.IsNullOrEmpty(_cachedBase64Auth))
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", _cachedBase64Auth);
            return req;
        }

        private async Task<(string Status, string? Json)> FetchE621JsonAsync(
            string url, CancellationToken token, Action? onFallback = null)
        {
            try
            {
                using var resp = await SendWithRetryAsync(() => CreateE621Request(url), token);
                if (!resp.IsSuccessStatusCode) return ($"{(int)resp.StatusCode} {resp.ReasonPhrase}", null);
                return ("200", await resp.Content.ReadAsStringAsync(token));
            }
            catch (HttpRequestException) when (!token.IsCancellationRequested && CanFetchViaWebView(url))
            {
                onFallback?.Invoke();
                var (status, _, body) = await Dispatcher.InvokeAsync(() => WebViewFetchAsync(url, checkImageHeaders: false)).Task.Unwrap();
                token.ThrowIfCancellationRequested();
                return status == 200 ? ("200", Encoding.UTF8.GetString(body)) : (status.ToString(), null);
            }
        }

        private static string? E621FileUrl(JsonElement post) =>
            post.TryGetProperty("file", out var file) && file.TryGetProperty("url", out var u) &&
            u.ValueKind == JsonValueKind.String ? u.GetString() : null;

        private static string E621Tags(JsonElement post)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var sb = new StringBuilder();
            if (post.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
                foreach (var cat in tags.EnumerateObject())
                    foreach (var t in cat.Value.EnumerateArray())
                    {
                        string? tag = t.GetString();
                        if (tag != null && seen.Add(tag))
                        { if (sb.Length > 0) sb.Append("\n\n"); sb.Append(tag); }
                    }
            return sb.ToString();
        }

        private async Task LoadAndShowArtAsync(int version, CancellationToken token,
                                               string imgUrl, string tags, string postId)
        {
            if (IsVideoUrl(imgUrl))
            {
                ClearArt();
                SetStatus($"⚠ Пост {postId} — видео ({Path.GetExtension(new Uri(NormalizeUrl(imgUrl)).AbsolutePath).TrimStart('.')}). Поддерживаются только изображения.", error: true);
                return;
            }

            var (bitmap, bytes) = await LoadImageAsync(imgUrl, token);
            if (version != _loadVersion) return;

            string path = new Uri(NormalizeUrl(imgUrl)).AbsolutePath;
            _currentImageFileName = Path.GetFileNameWithoutExtension(path);
            _currentOriginalExt = Path.GetExtension(path).ToLowerInvariant();
            _currentOriginalBytes = bytes;
            _currentTags = tags;
            ShowArt(bitmap, postId);
        }

        // ════════════════════════════════════════════════
        //  ЗАГРУЗКА АРТА — rule34
        // ════════════════════════════════════════════════
        private async Task LoadRule34Async(string postId)
        {
            if (WebView.CoreWebView2 == null) return;
            var (version, token) = BeginLoad();
            try
            {
                SetStatus("⏳ Загрузка...");

                string json = await WebView.CoreWebView2.ExecuteScriptAsync(Rule34ExtractScript);
                if (version != _loadVersion) return;
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                string imgUrl = root.TryGetProperty("img", out var imgProp) ? (imgProp.GetString() ?? "") : "";
                string tagStr = root.TryGetProperty("tags", out var tagsProp) ? (tagsProp.GetString() ?? "") : "";

                if (string.IsNullOrEmpty(imgUrl))
                {
                    SetStatus("❌ rule34: не удалось найти изображение на странице поста", error: true);
                    return;
                }

                await LoadAndShowArtAsync(version, token, imgUrl, Rule34Tags(tagStr), postId);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (version == _loadVersion) SetStatus($"❌ rule34: {DescribeError(ex)}", error: true);
            }
        }

        private const string Rule34ExtractFn = """
        function r34Extract(doc, base) {
            function abs(h) { try { return h ? new URL(h, base).href : ''; } catch (e) { return ''; } }
            function pickImageUrl() {
                var anchors = doc.querySelectorAll('a');
                for (var i = 0; i < anchors.length; i++) {
                    var t = (anchors[i].textContent || '').trim();
                    var h = anchors[i].getAttribute('href');
                    if ((t === 'Original image' || t === 'Original video' || t.indexOf('Original') === 0) && h) return abs(h);
                }
                var img = doc.getElementById('image');
                if (img && img.tagName === 'IMG' && img.getAttribute('src')) return abs(img.getAttribute('src'));
                var vid = doc.querySelector('video');
                if (vid) {
                    var s = vid.currentSrc || vid.getAttribute('src');
                    if (!s) { var src = vid.querySelector('source'); if (src) s = src.getAttribute('src'); }
                    if (s) return abs(s);
                }
                return '';
            }
            function pickTags() {
                var el = doc.querySelector('textarea#tags, textarea[name="tags"]');
                var v = el ? (el.value || el.textContent || '').trim() : '';
                if (v) return v;
                var out = [], seen = {};
                var anchors = doc.querySelectorAll('#tag-sidebar li a[href*="tags="]');
                for (var i = 0; i < anchors.length; i++) {
                    try {
                        var u = new URL(anchors[i].getAttribute('href'), base);
                        if (u.searchParams.get('s') !== 'list') continue;
                        var tg = u.searchParams.get('tags');
                        if (tg && tg !== 'all' && tg !== 'video' && !seen[tg]) { seen[tg] = 1; out.push(tg); }
                    } catch (e) { }
                }
                return out.join(' ');
            }
            return { img: pickImageUrl(), tags: pickTags() };
        }
        """;

        private const string Rule34ExtractScript =
            "(function () {" + Rule34ExtractFn + " return r34Extract(document, location.href); })();";

        private static string Rule34Tags(string spaceSeparated) =>
            string.Join("\n\n", spaceSeparated.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        // ════════════════════════════════════════════════
        //  ЗАГРУЗКА И ДЕКОДИРОВАНИЕ ИЗОБРАЖЕНИЙ
        // ════════════════════════════════════════════════
        private static string NormalizeUrl(string url) =>
            url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;

        private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".webm", ".mp4", ".m4v", ".mov", ".mkv", ".avi", ".swf", ".flv" };

        private static bool IsVideoUrl(string url) =>
            Uri.TryCreate(NormalizeUrl(url), UriKind.Absolute, out var u) &&
            VideoExtensions.Contains(Path.GetExtension(u.AbsolutePath));

        private const long MaxImageBytes = 100L * 1024 * 1024;

        private async Task<(BitmapImage bitmap, byte[] bytes)> LoadImageAsync(string url, CancellationToken token)
        {
            byte[] bytes = await DownloadImageWithFallbackAsync(url, token);
            // Декодируем тяжёлые PNG/JPEG в фоновом потоке, чтобы не блокировать UI-поток окна
            var bitmap = await Task.Run(() => DecodeImage(bytes), token);
            return (bitmap, bytes);
        }

        private static HttpRequestMessage CreateCdnImageRequest(string url)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (url.Contains("e621.net", StringComparison.OrdinalIgnoreCase))
                req.Headers.Referrer = new Uri("https://e621.net/");
            else if (url.Contains("rule34.xxx", StringComparison.OrdinalIgnoreCase) ||
                     url.Contains("booru.org", StringComparison.OrdinalIgnoreCase))
                req.Headers.Referrer = new Uri("https://rule34.xxx/");
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            return req;
        }

        private async Task<byte[]> DownloadImageWithFallbackAsync(string url, CancellationToken token)
        {
            url = NormalizeUrl(url);
            try
            {
                return await DownloadImageBytesAsync(url, token);
            }
            catch (HttpRequestException) when (!token.IsCancellationRequested)
            {
                if (!await CanFetchViaWebViewSafeAsync(url)) throw;
                var (status, mediaType, body) = await Dispatcher.InvokeAsync(() => WebViewFetchAsync(url, checkImageHeaders: true)).Task.Unwrap();
                token.ThrowIfCancellationRequested();
                if (status != 200) throw new HttpRequestException($"изображение: HTTP {status}");
                CheckImageResponse(mediaType, body.Length);
                return body;
            }
        }

        // Потоковое скачивание сразу во временный .part-файл на диск без аллокации byte[] в LOH
        private async Task DownloadImageToFileWithFallbackAsync(string url, string dstPath, CancellationToken token)
        {
            url = NormalizeUrl(url);
            try
            {
                using var resp = await SendWithRetryAsync(() => CreateCdnImageRequest(url), token);
                resp.EnsureSuccessStatusCode();
                CheckImageResponse(resp.Content.Headers.ContentType?.MediaType, resp.Content.Headers.ContentLength);

                await using var net = await resp.Content.ReadAsStreamAsync(token);
                await using var limited = new MaxLengthReadStream(net, MaxImageBytes);
                await AtomicFile.WriteStreamAsync(dstPath, limited, overwrite: true, token);
            }
            catch (HttpRequestException) when (!token.IsCancellationRequested)
            {
                if (!await CanFetchViaWebViewSafeAsync(url)) throw;
                var (status, mediaType, body) = await Dispatcher.InvokeAsync(() => WebViewFetchAsync(url, checkImageHeaders: true)).Task.Unwrap();
                token.ThrowIfCancellationRequested();
                if (status != 200) throw new HttpRequestException($"изображение: HTTP {status}");
                CheckImageResponse(mediaType, body.Length);
                await AtomicFile.WriteBytesAsync(dstPath, body, overwrite: true);
            }
        }

        private static async Task<byte[]> DownloadImageBytesAsync(string url, CancellationToken token)
        {
            using var resp = await SendWithRetryAsync(() => CreateCdnImageRequest(url), token);
            resp.EnsureSuccessStatusCode();
            long? contentLen = resp.Content.Headers.ContentLength;
            CheckImageResponse(resp.Content.Headers.ContentType?.MediaType, contentLen);

            await using var net = await resp.Content.ReadAsStreamAsync(token);
            if (contentLen is > 0 and <= MaxImageBytes)
            {
                // Точный размер известен — читаем напрямую в один массив без второго копирования MemoryStream.ToArray()
                byte[] buffer = new byte[(int)contentLen.Value];
                int offset = 0;
                while (offset < buffer.Length)
                {
                    int read = await net.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), token);
                    if (read == 0) break;
                    offset += read;
                }
                return offset == buffer.Length ? buffer : buffer[..offset];
            }

            await using var limited = new MaxLengthReadStream(net, MaxImageBytes);
            using var mem = new MemoryStream(512 * 1024);
            await limited.CopyToAsync(mem, token);
            return mem.ToArray();
        }

        // Защищает потоковое чтение chunked-ответов без Content-Length от превышения лимита в 100 МБ
        private sealed class MaxLengthReadStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _maxBytes;
            private long _totalRead;

            public MaxLengthReadStream(Stream inner, long maxBytes)
            {
                _inner = inner;
                _maxBytes = maxBytes;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _totalRead; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = _inner.Read(buffer, offset, count);
                CheckCount(n);
                return n;
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int n = await _inner.ReadAsync(buffer, cancellationToken);
                CheckCount(n);
                return n;
            }

            private void CheckCount(int read)
            {
                _totalRead += read;
                if (_totalRead > _maxBytes)
                    throw new NotSupportedException($"файл слишком большой (более {_maxBytes / 1024 / 1024} МБ)");
            }
        }

        private static void CheckImageResponse(string? mediaType, long? length)
        {
            if (!string.IsNullOrEmpty(mediaType) &&
                !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException($"сервер вернул {mediaType}, а не изображение");
            if (length > MaxImageBytes)
                throw new NotSupportedException($"файл слишком большой ({length / 1024 / 1024} МБ)");
        }

        private static BitmapImage DecodeImage(byte[] bytes)
        {
            using var mem = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = mem;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }

        // ════════════════════════════════════════════════
        //  СЕТЬ: повторы (включая 429 / 5xx) и запасной путь через WebView2
        // ════════════════════════════════════════════════
        private const int MaxAttempts = 4;

        private static bool IsTransientStatus(HttpStatusCode code) =>
            code is HttpStatusCode.TooManyRequests
                or HttpStatusCode.RequestTimeout
                or HttpStatusCode.InternalServerError
                or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout;

        private static TimeSpan GetRetryDelay(HttpResponseMessage? resp, int attempt)
        {
            if (resp?.Headers.RetryAfter is { } ra)
            {
                if (ra.Delta is { } delta && delta > TimeSpan.Zero)
                    return TimeSpan.FromMilliseconds(Math.Min(delta.TotalMilliseconds, 15_000));
                if (ra.Date is { } date)
                {
                    var diff = date - DateTimeOffset.UtcNow;
                    if (diff > TimeSpan.Zero)
                        return TimeSpan.FromMilliseconds(Math.Min(diff.TotalMilliseconds, 15_000));
                }
            }
            // Экспоненциальная пауза: 500 мс, 1200 мс, 2500 мс
            int ms = attempt switch { 1 => 500, 2 => 1200, _ => 2500 };
            return TimeSpan.FromMilliseconds(ms);
        }

        private static async Task<HttpResponseMessage> SendWithRetryAsync(
            Func<HttpRequestMessage> makeRequest, CancellationToken token)
        {
            for (int attempt = 1; ; attempt++)
            {
                using var req = makeRequest();
                HttpResponseMessage? resp = null;
                try
                {
                    resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
                    if (attempt < MaxAttempts && IsTransientStatus(resp.StatusCode) && !token.IsCancellationRequested)
                    {
                        var delay = GetRetryDelay(resp, attempt);
                        resp.Dispose();
                        await Task.Delay(delay, token);
                        continue;
                    }
                    return resp;
                }
                catch (HttpRequestException) when (attempt < MaxAttempts && !token.IsCancellationRequested)
                {
                    resp?.Dispose();
                    await Task.Delay(GetRetryDelay(null, attempt), token);
                }
                catch
                {
                    resp?.Dispose();
                    throw;
                }
            }
        }

        private Task<bool> CanFetchViaWebViewSafeAsync(string url) =>
            Dispatcher.CheckAccess()
                ? Task.FromResult(CanFetchViaWebView(url))
                : Dispatcher.InvokeAsync(() => CanFetchViaWebView(url)).Task;

        private bool CanFetchViaWebView(string url) =>
            WebView.CoreWebView2 != null &&
            Uri.TryCreate(url, UriKind.Absolute, out var target) &&
            (target.Host.Equals("e621.net", StringComparison.OrdinalIgnoreCase) ||
             target.Host.EndsWith(".e621.net", StringComparison.OrdinalIgnoreCase)) &&
            Uri.TryCreate(WebView.CoreWebView2.Source, UriKind.Absolute, out var page) &&
            page.Host.Equals("e621.net", StringComparison.OrdinalIgnoreCase);

        // Проверяет заголовки и размер прямо в JS до вычитывания всего тела в память
        private async Task<(int status, string mediaType, byte[] body)> WebViewFetchAsync(string url, bool checkImageHeaders)
        {
            string guardJs = checkImageHeaders
                ? $"const ct = (r.headers.get('content-type') || '').split(';')[0].trim();" +
                  $"const cl = parseInt(r.headers.get('content-length') || '0', 10);" +
                  $"if (r.ok && ct && !ct.toLowerCase().startsWith('image/') && ct.toLowerCase() !== 'application/octet-stream') " +
                  $"  return {{ status: 415, type: ct, data: '' }};" +
                  $"if (cl > {MaxImageBytes}) throw new Error('файл слишком большой');"
                : "const ct = (r.headers.get('content-type') || '').split(';')[0].trim();";

            string script = "(async () => {" +
                $"const r = await fetch({JsonSerializer.Serialize(url)});" +
                guardJs +
                "if (!r.ok) return { status: r.status, type: ct, data: '' };" +
                "const b = new Uint8Array(await r.arrayBuffer());" +
                $"if (b.length > {MaxImageBytes}) throw new Error('файл слишком большой');" +
                "let chunks = [];" +
                "for (let i = 0; i < b.length; i += 0x8000) chunks.push(String.fromCharCode.apply(null, b.subarray(i, i + 0x8000)));" +
                "return { status: r.status, type: ct, data: btoa(chunks.join('')) };" +
                "})()";

            var value = await EvaluateInPageAsync(script);
            int status = value.GetProperty("status").GetInt32();
            string mediaType = value.GetProperty("type").GetString() ?? "";
            string b64 = value.GetProperty("data").GetString() ?? "";
            if (status == 415)
                throw new NotSupportedException($"сервер вернул {mediaType}, а не изображение");

            return (status, mediaType, b64.Length > 0 ? Convert.FromBase64String(b64) : Array.Empty<byte>());
        }

        private async Task<JsonElement> EvaluateInPageAsync(string expression)
        {
            if (WebView.CoreWebView2 == null) throw new HttpRequestException("браузер ещё не готов");
            string args = JsonSerializer.Serialize(new { expression, awaitPromise = true, returnByValue = true });
            for (int attempt = 1; ; attempt++)
            {
                string result = await WebView.CoreWebView2.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args);
                using var doc = JsonDocument.Parse(result);
                var root = doc.RootElement;
                if (root.TryGetProperty("exceptionDetails", out var exc))
                {
                    if (attempt < 2) { await Task.Delay(500); continue; }
                    string text = exc.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d)
                        ? d.GetString() ?? "" : exc.GetProperty("text").GetString() ?? "";
                    throw new HttpRequestException($"браузер: {text.Split('\n')[0]}");
                }
                return root.GetProperty("result").GetProperty("value").Clone();
            }
        }

        private static string DescribeError(Exception ex)
        {
            var msgs = new List<string>();
            for (var e = ex; e != null; e = e.InnerException)
            {
                string m = e.Message.Replace(", see inner exception.", "")
                                    .Replace("See the inner exception for details.", "").Trim();
                if (m.Length > 0 && !msgs.Contains(m)) msgs.Add(m);
            }
            return string.Join(" → ", msgs);
        }

        private void ShowArt(BitmapImage bitmap, string postId)
        {
            ArtImage.Source = bitmap;

            TxtCropHint.Visibility = Visibility.Collapsed;
            CropRect.Visibility = Visibility.Visible;
            UpdateResizeHandleVisibility();
            TxtImageSize.Text = $"Арт: {bitmap.PixelWidth} × {bitmap.PixelHeight} px";
            WorkArea.ToolTip = CropHelpText;
            SetArtControlsEnabled(true);
            UpdateTagsPreview();

            bool clamped = SetupCropAfterLoad();

            string msg = $"✅ {postId} загружен";
            if (AlreadySaved(_currentImageFileName, _currentOriginalExt)) msg += "  · уже есть в папке сохранения";
            if (clamped) msg += "  · арт меньше зафиксированной рамки, рамка уменьшена";
            SetStatus(msg);
        }

        private const string CropHelpText =
            "Перетаскивание или клик — переместить рамку, колесо мыши — размер.\n" +
            "Стрелки — сдвиг на 1 px (Shift — на 10 px), Ctrl+стрелки — размер.";

        private void ClearArt()
        {
            CancelLoad();
            EndCropDrag();
            ArtImage.Source = null;
            _cropPx = new Rect();
            _currentOriginalBytes = Array.Empty<byte>();
            _currentOriginalExt = "";
            _currentImageFileName = "";
            _currentTags = "";
            _partitionedSourceTags = null;
            _cachedAllowedTags.Clear();
            _cachedRemovedTags.Clear();
            CropRect.Visibility = Visibility.Collapsed;
            ResizeHandle.Visibility = Visibility.Collapsed;
            TxtCropHint.Visibility = Visibility.Visible;
            TxtImageSize.Text = "";
            WorkArea.ToolTip = null;
            SetArtControlsEnabled(false);
            TxtCropW.Text = TxtCropH.Text = "";
            UpdateTagsPreview();
            SetStatus("");
            HideOverlays();
        }

        private void SetArtControlsEnabled(bool on)
        {
            BtnSaveCrop.IsEnabled = on && !_isSavingArt;
            BtnSaveOriginal.IsEnabled = on && !_isSavingArt;
            TxtCropW.IsEnabled = on;
            TxtCropH.IsEnabled = on;
        }

        private bool AlreadySaved(string baseName, string ext)
        {
            if (string.IsNullOrEmpty(_savePath) || string.IsNullOrEmpty(baseName)) return false;
            try
            {
                return (ext.Length > 0 && File.Exists(Path.Combine(_savePath, baseName + ext))) ||
                       File.Exists(Path.Combine(_savePath, baseName + ".png")) ||
                       File.Exists(Path.Combine(_savePath, baseName + "_crop.png"));
            }
            catch { return false; }
        }

        private void UpdateTagsPreview()
        {
            if (string.IsNullOrEmpty(_currentTags))
            {
                TxtTagsPreview.Text = ArtImage.Source == null ? "(теги не загружены)" : "(нет тегов)";
                TxtTagsRemoved.Visibility = Visibility.Collapsed;
                TagsExpander.Header = "Теги текущего арта";
                return;
            }

            // Пересчитываем фильтрацию тегов поста только когда сменился сам пост, а не на каждую букву в поле главного тега
            if (!string.Equals(_partitionedSourceTags, _currentTags, StringComparison.Ordinal))
            {
                (_cachedAllowedTags, _cachedRemovedTags) = TagFilter.Partition(_currentTags);
                _partitionedSourceTags = _currentTags;
            }

            string caption = Caption.Build(_mainTag, _cachedAllowedTags);
            int count = caption.Length == 0 ? 0 : caption.Split(", ").Length;

            TxtTagsPreview.Text = caption.Length > 0 ? caption : "(нет тегов)";
            TagsExpander.Header = $"Теги текущего арта ({count})";
            if (_cachedRemovedTags.Count > 0)
            {
                TxtTagsRemoved.Text = $"Исключены фильтром Civitai ({_cachedRemovedTags.Count}): " +
                                      string.Join(", ", _cachedRemovedTags);
                TxtTagsRemoved.Visibility = Visibility.Visible;
            }
            else
            {
                TxtTagsRemoved.Visibility = Visibility.Collapsed;
            }
        }

        // ════════════════════════════════════════════════
        //  КРОП
        // ════════════════════════════════════════════════
        private Rect _cropPx;

        private const double MinCropScreen = 24;
        private const double MinCropPx = 8;
        private const double MaxMinCropPx = 64;

        private static double MinCropSize(double k) =>
            Math.Max(MinCropPx, Math.Min(Math.Ceiling(MinCropScreen / k), MaxMinCropPx));

        private Rect GetImageRect()
        {
            if (ArtImage.Source is not BitmapSource src || WorkArea.ActualWidth == 0 || WorkArea.ActualHeight == 0)
                return new Rect();
            if (src.PixelWidth == 0 || src.PixelHeight == 0)
                return new Rect();

            double ratio = Math.Min(WorkArea.ActualWidth / src.Width,
                                    WorkArea.ActualHeight / src.Height);
            double w = src.Width * ratio;
            double h = src.Height * ratio;
            return new Rect((WorkArea.ActualWidth - w) / 2,
                            (WorkArea.ActualHeight - h) / 2, w, h);
        }

        private Size SourcePixels() =>
            ArtImage.Source is BitmapSource b ? new Size(b.PixelWidth, b.PixelHeight) : new Size();

        private double ViewScale(Rect img)
        {
            var px = SourcePixels();
            return px.Width > 0 ? img.Width / px.Width : 0;
        }

        private Rect CropViewRect(Rect img, double k) =>
            new(img.X + _cropPx.X * k, img.Y + _cropPx.Y * k, _cropPx.Width * k, _cropPx.Height * k);

        private bool SetupCropAfterLoad()
        {
            var px = SourcePixels();
            if (px.Width == 0) return false;

            double w, h;
            if (_lockCropSize) { w = _lockedW; h = _lockedH; }
            else w = h = Math.Max(1, Math.Round(Math.Min(px.Width, px.Height) / 2));
            bool clamped = w > px.Width || h > px.Height;
            w = Math.Min(w, px.Width);
            h = Math.Min(h, px.Height);
            _cropPx = new Rect(Math.Round((px.Width - w) / 2), Math.Round((px.Height - h) / 2), w, h);
            ApplyCropToView();
            return clamped;
        }

        private void RightPanel_SizeChanged(object s, SizeChangedEventArgs e)
        {
            double header = RightPanel.RowDefinitions[0].ActualHeight;
            double cropMin = RightPanel.RowDefinitions[1].MinHeight;
            ControlsScroll.MaxHeight = Math.Max(80, RightPanel.ActualHeight - header - cropMin);
        }

        private void WorkArea_SizeChanged(object s, SizeChangedEventArgs e)
        {
            if (ArtImage.Source != null) ApplyCropToView();
        }

        private void ApplyCropToView()
        {
            Rect img = GetImageRect();
            double k = ViewScale(img);
            if (k == 0) return;

            Rect v = CropViewRect(img, k);
            Canvas.SetLeft(CropRect, v.X);
            Canvas.SetTop(CropRect, v.Y);
            CropRect.Width = v.Width;
            CropRect.Height = v.Height;
            UpdateHandlePosition();
            UpdateOverlays();
            ShowCropSizeFields(force: false);
        }

        private void ShowCropSizeFields(bool force)
        {
            if (ArtImage.Source == null) { TxtCropW.Text = TxtCropH.Text = ""; return; }
            if (force || !TxtCropW.IsKeyboardFocused) TxtCropW.Text = _cropPx.Width.ToString("F0");
            if (force || !TxtCropH.IsKeyboardFocused) TxtCropH.Text = _cropPx.Height.ToString("F0");
        }

        private void MoveCropTo(double x, double y)
        {
            var px = SourcePixels();
            if (px.Width == 0) return;
            _cropPx.X = Math.Clamp(Math.Round(x), 0, Math.Max(0, px.Width - _cropPx.Width));
            _cropPx.Y = Math.Clamp(Math.Round(y), 0, Math.Max(0, px.Height - _cropPx.Height));
            ApplyCropToView();
        }

        private void SetCropSize(double w, double h)
        {
            var px = SourcePixels();
            if (px.Width == 0) return;
            w = Math.Clamp(Math.Round(w), 1, px.Width);
            h = Math.Clamp(Math.Round(h), 1, px.Height);
            double cx = _cropPx.X + _cropPx.Width / 2, cy = _cropPx.Y + _cropPx.Height / 2;
            _cropPx = new Rect(Math.Clamp(Math.Round(cx - w / 2), 0, px.Width - w),
                               Math.Clamp(Math.Round(cy - h / 2), 0, px.Height - h), w, h);
            ApplyCropToView();
        }

        private void UpdateHandlePosition()
        {
            double w = double.IsNaN(CropRect.Width) ? 0 : CropRect.Width;
            double h = double.IsNaN(CropRect.Height) ? 0 : CropRect.Height;
            double l = Canvas.GetLeft(CropRect); if (double.IsNaN(l)) l = 0;
            double t = Canvas.GetTop(CropRect); if (double.IsNaN(t)) t = 0;
            Canvas.SetLeft(ResizeHandle, l + w - 7);
            Canvas.SetTop(ResizeHandle, t + h - 7);
        }

        private void UpdateResizeHandleVisibility() =>
            ResizeHandle.Visibility = ArtImage.Source != null && !_lockCropSize
                ? Visibility.Visible : Visibility.Collapsed;

        private void UpdateOverlays()
        {
            Rect img = GetImageRect();
            if (img.Width == 0) { HideOverlays(); return; }

            double cL = Canvas.GetLeft(CropRect); if (double.IsNaN(cL)) cL = 0;
            double cT = Canvas.GetTop(CropRect); if (double.IsNaN(cT)) cT = 0;
            double cW = double.IsNaN(CropRect.Width) ? 0 : CropRect.Width;
            double cH = double.IsNaN(CropRect.Height) ? 0 : CropRect.Height;

            SetOverlay(OverlayTop, img.X, img.Y, img.Width, cT - img.Y);
            SetOverlay(OverlayBottom, img.X, cT + cH, img.Width, img.Bottom - (cT + cH));
            SetOverlay(OverlayLeft, img.X, cT, cL - img.X, cH);
            SetOverlay(OverlayRight, cL + cW, cT, img.Right - (cL + cW), cH);
        }

        private static void SetOverlay(System.Windows.Shapes.Rectangle r,
                                       double x, double y, double w, double h)
        {
            Canvas.SetLeft(r, x); Canvas.SetTop(r, y);
            r.Width = Math.Max(0, w);
            r.Height = Math.Max(0, h);
        }

        private void HideOverlays()
        {
            foreach (var r in new[] { OverlayTop, OverlayBottom, OverlayLeft, OverlayRight })
            { r.Width = 0; r.Height = 0; }
        }

        // ── Мышь ──
        private void EndCropDrag()
        {
            _isDragging = false;
            _isResizing = false;
            if (CropCanvas.IsMouseCaptured) CropCanvas.ReleaseMouseCapture();
            if (ResizeHandle.IsMouseCaptured) ResizeHandle.ReleaseMouseCapture();
        }

        private void CropCanvas_MouseDown(object s, MouseButtonEventArgs e)
        {
            if (ArtImage.Source == null) return;
            WorkArea.Focus();
            Rect img = GetImageRect();
            double k = ViewScale(img);
            if (k == 0) return;

            Point p = e.GetPosition(CropCanvas);
            Rect view = CropViewRect(img, k);
            Rect grab = view;
            grab.Inflate(6, 6);
            if (!grab.Contains(p))
            {
                MoveCropTo((p.X - img.X) / k - _cropPx.Width / 2,
                           (p.Y - img.Y) / k - _cropPx.Height / 2);
                view = CropViewRect(img, k);
            }

            _dragOffset = new Point(p.X - view.X, p.Y - view.Y);
            _isDragging = CropCanvas.CaptureMouse();
            e.Handled = true;
        }

        private void CropCanvas_MouseMove(object s, MouseEventArgs e)
        {
            if (!_isDragging) return;
            if (e.LeftButton != MouseButtonState.Pressed) { EndCropDrag(); return; }
            Rect img = GetImageRect();
            double k = ViewScale(img);
            if (k == 0) return;

            Point p = e.GetPosition(CropCanvas);
            MoveCropTo((p.X - _dragOffset.X - img.X) / k, (p.Y - _dragOffset.Y - img.Y) / k);
        }

        private void CropCanvas_MouseUp(object s, MouseButtonEventArgs e) => EndCropDrag();
        private void CropCanvas_LostMouseCapture(object s, MouseEventArgs e) => _isDragging = false;

        private void ResizeHandle_MouseDown(object s, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (_lockCropSize || ArtImage.Source == null) return;
            WorkArea.Focus();
            _isResizing = ResizeHandle.CaptureMouse();
        }

        private void ResizeHandle_MouseMove(object s, MouseEventArgs e)
        {
            if (!_isResizing) return;
            if (e.LeftButton != MouseButtonState.Pressed) { EndCropDrag(); return; }
            Rect img = GetImageRect();
            double k = ViewScale(img);
            if (k == 0) return;
            var px = SourcePixels();

            Point p = e.GetPosition(CropCanvas);
            double minPx = MinCropSize(k);
            double w = Math.Round((p.X - (img.X + _cropPx.X * k)) / k);
            double h = Math.Round((p.Y - (img.Y + _cropPx.Y * k)) / k);
            _cropPx.Width = Math.Min(Math.Max(minPx, w), px.Width - _cropPx.X);
            _cropPx.Height = Math.Min(Math.Max(minPx, h), px.Height - _cropPx.Y);
            ApplyCropToView();
        }

        private void ResizeHandle_MouseUp(object s, MouseButtonEventArgs e)
        {
            EndCropDrag();
            e.Handled = true;
        }

        private void ResizeHandle_LostMouseCapture(object s, MouseEventArgs e) => _isResizing = false;

        private void WorkArea_MouseWheel(object s, MouseWheelEventArgs e)
        {
            if (ArtImage.Source == null || _lockCropSize || _isDragging || _isResizing) return;
            e.Handled = true;
            double k = ViewScale(GetImageRect());
            if (k == 0) return;
            var px = SourcePixels();

            double f = e.Delta > 0 ? 1.1 : 1 / 1.1;
            double min = Math.Min(MinCropSize(k), Math.Min(px.Width, px.Height));
            double w = _cropPx.Width * f, h = _cropPx.Height * f;
            double grow = Math.Max(1, Math.Max(min / w, min / h));
            double fit = Math.Min(1, Math.Min(px.Width / (w * grow), px.Height / (h * grow)));
            SetCropSize(w * grow * fit, h * grow * fit);
        }

        private void WorkArea_PreviewKeyDown(object s, KeyEventArgs e)
        {
            if (ArtImage.Source == null) return;
            int dx = 0, dy = 0;
            switch (e.Key)
            {
                case Key.Left: dx = -1; break;
                case Key.Right: dx = 1; break;
                case Key.Up: dy = -1; break;
                case Key.Down: dy = 1; break;
                default: return;
            }
            e.Handled = true;
            int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;

            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                if (_lockCropSize) return;
                var px = SourcePixels();
                _cropPx.Width = Math.Clamp(_cropPx.Width + dx * step, 1, px.Width - _cropPx.X);
                _cropPx.Height = Math.Clamp(_cropPx.Height + dy * step, 1, px.Height - _cropPx.Y);
                ApplyCropToView();
            }
            else MoveCropTo(_cropPx.X + dx * step, _cropPx.Y + dy * step);
        }

        // ── Точный размер рамки ──
        private void CropSizeBox_PreviewTextInput(object s, TextCompositionEventArgs e) =>
            e.Handled = !e.Text.All(char.IsAsciiDigit);

        private void CropSizeBox_KeyDown(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) ApplyCropSizeFields();
            else if (e.Key == Key.Escape) ShowCropSizeFields(force: true);
            else return;
            e.Handled = true;
            WorkArea.Focus();
        }

        private void CropSizeBox_LostKeyboardFocus(object s, KeyboardFocusChangedEventArgs e) => ApplyCropSizeFields();

        private void ApplyCropSizeFields()
        {
            if (ArtImage.Source == null) return;
            if (int.TryParse(TxtCropW.Text, out int w) && int.TryParse(TxtCropH.Text, out int h) &&
                w > 0 && h > 0 && (w != (int)_cropPx.Width || h != (int)_cropPx.Height))
            {
                SetCropSize(w, h);
                if (_lockCropSize)
                {
                    _lockedW = _cropPx.Width;
                    _lockedH = _cropPx.Height;
                    SyncLockSizeButton();
                    SaveSettings();
                }
            }
            ShowCropSizeFields(force: true);
        }

        // ════════════════════════════════════════════════
        //  КНОПКИ ПРАВОЙ ПАНЕЛИ И ХОТКЕИ
        // ════════════════════════════════════════════════
        private void BtnLockSize_Click(object s, RoutedEventArgs e)
        {
            _lockCropSize = !_lockCropSize;
            if (_lockCropSize && _cropPx.Width > 0)
            {
                _lockedW = _cropPx.Width;
                _lockedH = _cropPx.Height;
            }
            SyncLockSizeButton();
            SaveSettings();
        }

        private void SyncLockSizeButton()
        {
            if (_lockCropSize)
            {
                BtnLockSize.Content = $"✔ Зафиксировано ({_lockedW:F0}×{_lockedH:F0} px)";
                BtnLockSize.Style = (Style)FindResource("YellowBtn");
            }
            else
            {
                BtnLockSize.Content = "Фиксировать размер рамки";
                BtnLockSize.Style = (Style)FindResource("BaseBtn");
            }
            UpdateResizeHandleVisibility();
        }

        private void TxtMainTag_TextChanged(object s, TextChangedEventArgs e)
        {
            _mainTag = TxtMainTag.Text;
            UpdateTagsPreview();
            _saveSettingsTimer.Stop();
            _saveSettingsTimer.Start();
        }

        private void TxtSavePath_MouseLeftButtonUp(object s, MouseButtonEventArgs e)
        {
            if (string.IsNullOrEmpty(_savePath) || !Directory.Exists(_savePath)) return;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                { FileName = _savePath, UseShellExecute = true });
            }
            catch (Exception ex) { SetStatus($"⚠ Не удалось открыть папку: {ex.Message}", error: true); }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private static bool IsDown(ModifierKeys mod, int vk) =>
            Keyboard.Modifiers.HasFlag(mod) || (GetAsyncKeyState(vk) & 0x8000) != 0;
        private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;

        private void Window_PreviewKeyDown(object s, KeyEventArgs e)
        {
            bool ctrl = IsDown(ModifierKeys.Control, VK_CONTROL);
            bool alt = IsDown(ModifierKeys.Alt, VK_MENU);

            if (e.Key == Key.F5 && !ctrl && !alt)
            {
                WebView.Reload();
                e.Handled = true;
                return;
            }

            if (alt && !ctrl)
            {
                Key sysKey = e.Key == Key.System ? e.SystemKey : e.Key;
                if (sysKey == Key.Left && WebView.CanGoBack)
                {
                    WebView.GoBack();
                    e.Handled = true;
                    return;
                }
                if (sysKey == Key.Right && WebView.CanGoForward)
                {
                    WebView.GoForward();
                    e.Handled = true;
                    return;
                }
            }

            if (!ctrl || alt) return;
            switch (e.Key)
            {
                case Key.S:
                    bool original = IsDown(ModifierKeys.Shift, VK_SHIFT);
                    if (!_isSavingArt && (original ? BtnSaveOriginal : BtnSaveCrop).IsEnabled)
                        SaveArt(crop: !original);
                    e.Handled = true;
                    break;
                case Key.L:
                    TxtAddress.Focus();
                    TxtAddress.SelectAll();
                    e.Handled = true;
                    break;
            }
        }

        private void BtnChoosePath_Click(object s, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Выберите папку сохранения" };
            if (dlg.ShowDialog() == true)
            {
                _savePath = dlg.FolderName;
                UpdateSavePathLabel();
                SaveSettings();
            }
        }

        private void BtnApiSettings_Click(object s, RoutedEventArgs e)
        {
            var dlg = new ApiSettingsWindow(_e621Login, _e621ApiKey) { Owner = this };

            if (dlg.ShowDialog() == true)
            {
                _e621Login = dlg.E621Login;
                _e621ApiKey = dlg.E621ApiKey;
                SaveSettings();
                UpdateHttpAuth();
                if (_currentSite == "e621") WebView.Reload();
            }
        }

        private void BtnSaveCrop_Click(object s, RoutedEventArgs e) => SaveArt(crop: true);
        private void BtnSaveOriginal_Click(object s, RoutedEventArgs e) => SaveArt(crop: false);

        // ════════════════════════════════════════════════
        //  СОХРАНЕНИЕ (АТОМАРНОЕ И БЕЗ ГОНОК)
        // ════════════════════════════════════════════════
        private async void SaveArt(bool crop)
        {
            if (_isSavingArt) return;
            if (ArtImage.Source is not BitmapSource src)
            { SetStatus("⚠ Арт не загружен.", error: true); return; }
            if (string.IsNullOrEmpty(_savePath))
            { SetStatus("⚠ Выберите папку.", error: true); return; }
            if (string.IsNullOrEmpty(_currentImageFileName))
            { SetStatus("⚠ Имя файла неизвестно.", error: true); return; }

            string baseName = crop ? _currentImageFileName + "_crop" : _currentImageFileName;
            string saveDir = _savePath;
            string mainTag = _mainTag;
            string tags = _currentTags;
            byte[] originalBytes = _currentOriginalBytes;
            string originalExt = _currentOriginalExt;

            _isSavingArt = true;
            BtnSaveCrop.IsEnabled = false;
            BtnSaveOriginal.IsEnabled = false;

            try
            {
                Directory.CreateDirectory(saveDir);

                string imgPath;
                bool overwritten;
                if (!crop && originalBytes.Length > 0 && originalExt.Length > 0)
                {
                    imgPath = Path.Combine(saveDir, baseName + originalExt);
                    overwritten = File.Exists(imgPath);
                    await AtomicFile.WriteBytesAsync(imgPath, originalBytes, overwrite: true);
                }
                else
                {
                    BitmapSource imgToSave = src;
                    if (crop)
                    {
                        int x = Math.Clamp((int)_cropPx.X, 0, src.PixelWidth - 1);
                        int y = Math.Clamp((int)_cropPx.Y, 0, src.PixelHeight - 1);
                        int w = Math.Clamp((int)_cropPx.Width, 1, src.PixelWidth - x);
                        int h = Math.Clamp((int)_cropPx.Height, 1, src.PixelHeight - y);
                        imgToSave = new CroppedBitmap(src, new Int32Rect(x, y, w, h));
                    }
                    if (imgToSave.CanFreeze) imgToSave.Freeze();

                    imgPath = Path.Combine(saveDir, baseName + ".png");
                    overwritten = File.Exists(imgPath);
                    await Task.Run(() =>
                    {
                        AtomicFile.Write(imgPath, fs =>
                        {
                            var enc = new PngBitmapEncoder();
                            enc.Frames.Add(BitmapFrame.Create(imgToSave));
                            enc.Save(fs);
                        }, overwrite: true);
                    });
                }

                int removed = await WriteCaptionAsync(Path.Combine(saveDir, baseName + ".txt"), tags, mainTag);

                var notes = new List<string>();
                if (overwritten) notes.Add("файл перезаписан");
                if (removed > 0) notes.Add($"исключено запрещённых тегов: {removed}");
                string saved = crop ? "✔ Кроп сохранён" : "✔ Оригинал сохранён";
                SetStatus(notes.Count > 0 ? $"{saved} ({string.Join("; ", notes)})" : saved);
                ClearStatusLater(notes.Count > 0 ? 4000 : 2500);
            }
            catch (Exception ex)
            {
                SetStatus($"❌ {ex.Message}", error: true);
            }
            finally
            {
                _isSavingArt = false;
                bool hasArt = ArtImage.Source != null;
                BtnSaveCrop.IsEnabled = hasArt;
                BtnSaveOriginal.IsEnabled = hasArt;
            }
        }

        private static async Task<int> WriteCaptionAsync(string path, string tags, string mainTag)
        {
            var (allowed, removed) = TagFilter.Partition(tags);
            string caption = Caption.Build(mainTag, allowed);
            await AtomicFile.WriteTextAsync(path, caption, TextCodec.Utf8NoBom, overwrite: true);
            return removed.Count;
        }

        // ════════════════════════════════════════════════
        //  АВТОРИЗАЦИЯ И DPAPI-ШИФРОВАНИЕ КЛЮЧА
        // ════════════════════════════════════════════════
        private void UpdateHttpAuth()
        {
            if (!string.IsNullOrEmpty(_e621Login) && !string.IsNullOrEmpty(_e621ApiKey))
            {
                _cachedBase64Auth = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes($"{_e621Login}:{_e621ApiKey}"));
            }
            else
            {
                _cachedBase64Auth = "";
            }
        }

        private static string ProtectSecret(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            try
            {
                byte[] encrypted = ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
                return Convert.ToBase64String(encrypted);
            }
            catch
            {
                return "";
            }
        }

        private static string UnprotectSecret(string encryptedBase64)
        {
            if (string.IsNullOrEmpty(encryptedBase64)) return "";
            try
            {
                byte[] plain = ProtectedData.Unprotect(
                    Convert.FromBase64String(encryptedBase64), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plain);
            }
            catch
            {
                return "";
            }
        }

        // ════════════════════════════════════════════════
        //  ВСПОМОГАТЕЛЬНЫЕ И НАСТРОЙКИ
        // ════════════════════════════════════════════════
        private void UpdateSavePathLabel()
        {
            bool has = !string.IsNullOrEmpty(_savePath);
            TxtSavePath.Text = has ? _savePath : "(папка не выбрана)";
            TxtSavePath.ToolTip = has ? "Открыть папку в проводнике" : null;
            TxtSavePath.Cursor = has ? Cursors.Hand : null;
            TxtMirrorFolder.Text = has ? _savePath : "";
        }

        private int _statusVersion;

        private void SetStatus(string msg, bool error = false)
        {
            _statusVersion++;
            TxtStatus.Foreground = (Brush)FindResource(
                error ? "StatusError" : msg.StartsWith("⏳", StringComparison.Ordinal) ? "TextMuted" : "StatusOk");
            TxtStatus.Text = msg;
            TxtStatus.ToolTip = string.IsNullOrEmpty(msg) ? null : msg;
        }

        private async void ClearStatusLater(int delayMs)
        {
            int version = _statusVersion;
            await Task.Delay(delayMs);
            if (version != _statusVersion) return;
            TxtStatus.Text = "";
            TxtStatus.ToolTip = null;
        }

        private string SettingsPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ArtFinder", "settings.json");

        private void SaveSettings()
        {
            try
            {
                string json = JsonSerializer.Serialize(new
                {
                    savePath = _savePath,
                    mainTag = _mainTag,
                    lockCropSize = _lockCropSize,
                    lockedW = _lockedW,
                    lockedH = _lockedH,
                    e621Login = _e621Login,
                    e621ApiKeyProtected = ProtectSecret(_e621ApiKey),
                    window = CaptureWindowPlacement(),
                    tools = CaptureToolSettings()
                }, new JsonSerializerOptions { WriteIndented = true });

                AtomicFile.WriteBytes(SettingsPath, TextCodec.Utf8NoBom.GetBytes(json), overwrite: true);
            }
            catch (Exception ex)
            {
                SetStatus($"⚠ Не удалось сохранить настройки: {ex.Message}", error: true);
            }
        }

        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return;
                using var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
                var r = doc.RootElement;
                string G(string k, string def = "") =>
                    r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? def) : def;

                _savePath = G("savePath");
                _mainTag = G("mainTag");
                _lockCropSize = r.TryGetProperty("lockCropSize", out var v3) && v3.ValueKind == JsonValueKind.True;
                _lockedW = r.TryGetProperty("lockedW", out var v4) && v4.TryGetDouble(out var lw) && lw > 0 ? lw : DefaultLockedSize;
                _lockedH = r.TryGetProperty("lockedH", out var v5) && v5.TryGetDouble(out var lh) && lh > 0 ? lh : DefaultLockedSize;
                _e621Login = G("e621Login");

                string protectedKey = G("e621ApiKeyProtected");
                if (!string.IsNullOrEmpty(protectedKey))
                {
                    _e621ApiKey = UnprotectSecret(protectedKey);
                }
                else
                {
                    // Прозрачная миграция открытого ключа из старого формата settings.json
                    _e621ApiKey = G("e621ApiKey");
                }
                UpdateHttpAuth();

                if (r.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Object)
                    _toolSettings = tools.Clone();

                if (r.TryGetProperty("window", out var w) && w.ValueKind == JsonValueKind.Object)
                {
                    double D(string k) => w.TryGetProperty(k, out var v) && v.TryGetDouble(out var d) ? d : double.NaN;
                    _placement = new WindowPlacement(D("left"), D("top"), D("width"), D("height"),
                        w.TryGetProperty("maximized", out var m) && m.ValueKind == JsonValueKind.True,
                        D("split"));
                }
            }
            catch { }
        }

        // ── Размер и положение окна, ширина панелей ──
        private sealed record WindowPlacement(double Left, double Top, double Width, double Height,
                                              bool Maximized, double Split);

        private WindowPlacement? _placement;

        private object CaptureWindowPlacement()
        {
            Rect b = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
            double l = ColLeft.ActualWidth, rw = ColRight.ActualWidth;
            if (b.IsEmpty || double.IsNaN(b.Width) || b.Width <= 0)
                return _placement is null ? new { } : (object)new
                {
                    left = _placement.Left, top = _placement.Top, width = _placement.Width,
                    height = _placement.Height, maximized = _placement.Maximized, split = _placement.Split
                };
            return new
            {
                left = b.Left, top = b.Top, width = b.Width, height = b.Height,
                maximized = WindowState == WindowState.Maximized,
                split = l + rw > 0 ? Math.Round(l / (l + rw), 4) : 0.6875
            };
        }

        private void ApplyWindowPlacement()
        {
            if (_placement is not { } p) return;

            if (p.Split is > 0.1 and < 0.95)
            {
                ColLeft.Width = new GridLength(p.Split, GridUnitType.Star);
                ColRight.Width = new GridLength(1 - p.Split, GridUnitType.Star);
            }

            if (double.IsNaN(p.Width) || double.IsNaN(p.Height) || double.IsNaN(p.Left) || double.IsNaN(p.Top)) return;
            var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                                  SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            var wnd = new Rect(p.Left, p.Top, Math.Max(MinWidth, p.Width), Math.Max(MinHeight, p.Height));
            var visible = Rect.Intersect(screen, wnd);
            if (visible.IsEmpty || visible.Width < 200 || visible.Height < 100) return;

            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = wnd.Left; Top = wnd.Top; Width = wnd.Width; Height = wnd.Height;
            if (p.Maximized) WindowState = WindowState.Maximized;
        }
    }
}
