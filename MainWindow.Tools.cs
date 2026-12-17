using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ArtFinder.Tools;

namespace ArtFinder
{
    // Вкладки правой панели: пакетное скачивание («Скачать всё») и «Зеркало» датасета.
    public partial class MainWindow
    {
        // ════════════════════════════════════════════════
        //  ВКЛАДКИ
        // ════════════════════════════════════════════════
        private void Tab_Checked(object s, RoutedEventArgs e)
        {
            if (RightPanel == null || PanelSaver == null || PanelMirror == null) return;
            RightPanel.Visibility = TabCrop.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelSaver.Visibility = TabSaver.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelMirror.Visibility = TabMirror.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private void DigitsOnly_PreviewTextInput(object s, TextCompositionEventArgs e) =>
            e.Handled = !e.Text.All(char.IsAsciiDigit);

        // ════════════════════════════════════════════════
        //  ФОНОВЫЕ ЗАДАЧИ
        // ════════════════════════════════════════════════
        private sealed class JobContext : IJobReporter
        {
            private readonly ConcurrentQueue<string> _lines = new();
            private readonly object _lock = new();
            private int _done, _total;
            private string? _text;

            public JobContext(CancellationToken token) => Token = token;
            public CancellationToken Token { get; }
            public void Log(string line) => _lines.Enqueue(line);

            public void Report(int done, int total, string? text = null)
            {
                lock (_lock) { _done = done; _total = total; if (text != null) _text = text; }
            }

            public (int Done, int Total, string? Text) Snapshot()
            {
                lock (_lock) return (_done, _total, _text);
            }

            public string DrainLog()
            {
                var sb = new StringBuilder();
                while (_lines.TryDequeue(out var l)) sb.Append(l).Append(Environment.NewLine);
                return sb.ToString();
            }
        }

        private CancellationTokenSource? _jobCts;
        private JobContext? _job;
        private Task? _activeJobTask;
        private string _jobName = "";
        private TextBox? _jobLog;
        private bool _jobStopping;
        private DispatcherTimer? _jobTimer;

        private JobContext BeginJob(string name, TextBox log)
        {
            _jobCts = new CancellationTokenSource();
            _job = new JobContext(_jobCts.Token);
            _jobName = name;
            _jobLog = log;
            _jobStopping = false;
            log.Clear();
            SetStatus("");

            if (_jobTimer == null)
            {
                _jobTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                _jobTimer.Tick += (_, _) => FlushJob();
            }
            _jobTimer.Start();

            TxtHotkeys.Visibility = Visibility.Collapsed;
            JobPanel.Visibility = Visibility.Visible;
            JobProgress.IsIndeterminate = true;
            TxtJob.Text = name + "…";
            UpdateToolButtons();
            return _job;
        }

        private void FlushJob()
        {
            if (_job == null) return;
            string text = _job.DrainLog();
            if (text.Length > 0 && _jobLog != null) AppendLog(_jobLog, text);

            var (done, total, info) = _job.Snapshot();
            if (total > 0)
            {
                JobProgress.IsIndeterminate = false;
                JobProgress.Maximum = total;
                JobProgress.Value = Math.Min(done, total);
            }
            else
            {
                JobProgress.IsIndeterminate = true;
            }
            TxtJob.Text = (info == null ? _jobName : $"{_jobName}: {info}") + (_jobStopping ? " — останавливаюсь…" : "");
        }

        private void EndJob()
        {
            FlushJob();
            _jobTimer?.Stop();
            _jobCts?.Dispose();
            _jobCts = null;
            _job = null;
            _activeJobTask = null;
            _jobLog = null;
            JobPanel.Visibility = Visibility.Collapsed;
            TxtHotkeys.Visibility = Visibility.Visible;
            UpdateToolButtons();
        }

        private const int MaxLogChars = 60_000;
        private const int TrimmedLogChars = 40_000;

        private static void AppendLog(TextBox box, string text)
        {
            box.AppendText(text);
            if (box.Text.Length > MaxLogChars)
            {
                string current = box.Text;
                int cut = current.Length - TrimmedLogChars;
                int nl = current.IndexOf('\n', cut);
                box.Text = nl >= 0 && nl + 1 < current.Length ? current[(nl + 1)..] : current[cut..];
                box.CaretIndex = box.Text.Length;
            }
            box.ScrollToEnd();
        }

        private void UpdateToolButtons()
        {
            bool busy = _jobCts != null;
            BtnSaverStart.IsEnabled = !busy;
            BtnSaverStop.IsEnabled = busy && _jobName == SaverJobName && !_jobStopping;
            BtnMirrorRun.IsEnabled = !busy;
            BtnJobStop.IsEnabled = busy && !_jobStopping;
        }

        private void BtnJobStop_Click(object s, RoutedEventArgs e)
        {
            if (_jobCts == null || _jobStopping) return;
            _jobStopping = true;
            _jobCts.Cancel();
            UpdateToolButtons();
            FlushJob();
        }

        private string? ResolveToolFolder()
        {
            string path = _savePath;
            if (string.IsNullOrEmpty(path))
            {
                SetStatus("⚠ Выберите папку сохранения («Обзор…» или вкладка «Кроп»).", error: true);
                return null;
            }
            if (!Directory.Exists(path))
            {
                SetStatus($"⚠ Папка не найдена: {path}", error: true);
                return null;
            }
            return path;
        }

        // ════════════════════════════════════════════════
        //  ЗЕРКАЛО ДАТАСЕТА
        // ════════════════════════════════════════════════
        private const string MirrorJobName = "Зеркало";

        private async void BtnMirrorRun_Click(object s, RoutedEventArgs e)
        {
            if (_jobCts != null) return;
            string? folder = ResolveToolFolder();
            if (folder == null) return;
            string suffix = TxtMirrorSuffix.Text.Trim();
            if (!DatasetMirror.IsValidSuffix(suffix))
            {
                SetStatus("⚠ Укажите корректный непустой суффикс имени (например _flip).", error: true);
                return;
            }

            var opt = new DatasetMirror.Options(folder, suffix,
                ChkMirrorRecursive.IsChecked == true, ChkMirrorSwap.IsChecked == true);
            SaveSettings();
            var job = BeginJob(MirrorJobName, LogMirror);
            job.Log($"Папка: {folder}");
            try
            {
                var task = Task.Run(() => DatasetMirror.Run(opt, job));
                _activeJobTask = task;
                var r = await task;
                string msg = $"Зеркало: создано изображений {r.Images}, описаний {r.Captions}, " +
                             $"пропущено {r.Skipped}, без описания {r.NoCaption}, ошибок {r.Errors}";
                SetStatus((r.Errors > 0 ? "⚠ " : "✔ ") + msg, error: r.Errors > 0);
            }
            catch (OperationCanceledException)
            {
                job.Log("\nОстановлено пользователем.");
                SetStatus("Зеркало остановлено.");
            }
            catch (Exception ex)
            {
                job.Log($"\nОШИБКА: {ex.Message}");
                SetStatus($"❌ Зеркало: {ex.Message}", error: true);
            }
            finally { EndJob(); }
        }

        // ════════════════════════════════════════════════
        //  СКАЧАТЬ ВСЁ
        // ════════════════════════════════════════════════
        private const string SaverJobName = "Скачать всё";
        private const int Rule34PageSize = 42;
        private const int E621CdnParallelism = 4;

        private sealed record SearchInfo(string Site, string Tags, int Start);

        private sealed record SaverOptions(
            SearchInfo Search,
            bool FromCurrent,
            bool SkipExisting,
            int Limit,
            string Folder,
            string MainTag,
            string? Rule34CookieHeader);

        private sealed class SaverStats
        {
            public int Saved, Skipped, Existing, Errors, ErrorsInRow;
            public int ReservedSlots;
        }

        private static SearchInfo? ParseSearch(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
            var q = HttpUtility.ParseQueryString(u.Query);
            switch (SiteOf(url))
            {
                case "e621":
                {
                    if (!u.AbsolutePath.StartsWith("/posts", StringComparison.OrdinalIgnoreCase)) return null;
                    bool postPage = Regex.IsMatch(u.AbsolutePath, @"^/posts/\d+");
                    string tags = ((postPage ? q["q"] : q["tags"]) ?? "").Trim();
                    int page = !postPage && int.TryParse(q["page"], out var p) && p > 0 ? p : 1;
                    return new SearchInfo("e621", tags, page);
                }
                case "rule34":
                {
                    if (!string.Equals(q["page"], "post", StringComparison.OrdinalIgnoreCase)) return null;
                    string tags = (q["tags"] ?? "").Trim();
                    if (tags == "all") tags = "";
                    int pid = q["s"] == "list" && int.TryParse(q["pid"], out var o) && o > 0 ? o : 0;
                    return new SearchInfo("rule34", tags, pid);
                }
            }
            return null;
        }

        private static int SearchPageNo(SearchInfo s) => s.Site == "e621" ? s.Start : s.Start / Rule34PageSize + 1;

        private void UpdateSaverSearch(string url)
        {
            var s = ParseSearch(url);
            if (s == null)
            {
                TxtSaverSearch.Text = "Откройте страницу поиска на e621 или rule34";
                return;
            }
            int page = SearchPageNo(s);
            TxtSaverSearch.Text = $"{s.Site}  ·  теги: {(s.Tags.Length > 0 ? s.Tags : "(все посты)")}" +
                                  (page > 1 ? $"  ·  страница {page}" : "");
        }

        private void UpdateSaverStats(SaverStats st) =>
            TxtSaverStats.Text = $"Сохранено: {Volatile.Read(ref st.Saved)}  ·  " +
                                 $"Пропущено: {Volatile.Read(ref st.Skipped) + Volatile.Read(ref st.Existing)}  ·  " +
                                 $"Ошибок: {Volatile.Read(ref st.Errors)}";

        private async Task<string?> TryGetRule34CookieHeaderAsync()
        {
            if (WebView.CoreWebView2 == null) return null;
            try
            {
                var cookies = await WebView.CoreWebView2.CookieManager.GetCookiesAsync("https://rule34.xxx");
                if (cookies == null || cookies.Count == 0) return null;
                return string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
            }
            catch
            {
                return null;
            }
        }

        private async void BtnSaverStart_Click(object s, RoutedEventArgs e)
        {
            if (_jobCts != null) return;
            var search = ParseSearch(WebView.Source?.ToString() ?? "");
            if (search == null)
            {
                SetStatus("⚠ Слева должна быть открыта страница поиска e621 или rule34.", error: true);
                return;
            }
            if (string.IsNullOrEmpty(_savePath))
            {
                SetStatus("⚠ Выберите папку сохранения на вкладке «Кроп».", error: true);
                return;
            }
            int limit = int.TryParse(TxtSaverLimit.Text, out var l) && l > 0 ? l : 0;
            if (search.Tags.Length == 0 && limit == 0)
            {
                SetStatus("⚠ Поиск без тегов — это все посты сайта. Задайте теги или ограничение «Не больше».", error: true);
                return;
            }

            string? r34Cookies = search.Site == "rule34" ? await TryGetRule34CookieHeaderAsync() : null;
            var opt = new SaverOptions(
                search,
                ChkSaverFromCurrent.IsChecked == true,
                ChkSaverSkipExisting.IsChecked == true,
                limit,
                _savePath,
                _mainTag,
                r34Cookies);

            SaveSettings();
            var job = BeginJob(SaverJobName, LogSaver);
            var st = new SaverStats();
            UpdateSaverStats(st);
            try
            {
                var task = RunSaverAsync(opt, job, st);
                _activeJobTask = task;
                await task;
                UpdateSaverStats(st);
                SetStatus($"✔ Скачать всё: сохранено {st.Saved}, пропущено {st.Skipped + st.Existing}, ошибок {st.Errors}",
                          error: false);
            }
            catch (OperationCanceledException) when (job.Token.IsCancellationRequested)
            {
                job.Log("\nОстановлено пользователем.");
                SetStatus($"Скачивание остановлено: сохранено {st.Saved}");
            }
            catch (Exception ex)
            {
                job.Log($"\nОШИБКА: {DescribeError(ex)}");
                SetStatus($"❌ Скачать всё: {DescribeError(ex)}", error: true);
            }
            finally
            {
                job.Log($"\nИтого: сохранено {st.Saved}, уже было {st.Existing}, пропущено (видео) {st.Skipped}, ошибок {st.Errors}");
                UpdateSaverStats(st);
                EndJob();
            }
        }

        private async Task RunSaverAsync(SaverOptions o, JobContext job, SaverStats st)
        {
            var ct = job.Token;
            job.Log($"Сайт: {o.Search.Site}, теги: «{(o.Search.Tags.Length > 0 ? o.Search.Tags : "все посты")}»" +
                    (o.Limit > 0 ? $", не больше {o.Limit}" : ""));
            job.Log($"Папка: {o.Folder}");
            job.Report(0, o.Limit, "индексация папки…");

            // Один раз читаем список существующих файлов в память вместо тысяч File.Exists на диске
            Directory.CreateDirectory(o.Folder);
            var existingFiles = await Task.Run(() =>
            {
                var dict = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
                if (Directory.Exists(o.Folder))
                {
                    foreach (var f in Directory.EnumerateFiles(o.Folder))
                        dict.TryAdd(Path.GetFileName(f), 0);
                }
                return dict;
            }, ct);

            job.Report(0, o.Limit, "получаю список…");

            bool TryReserveSlot()
            {
                if (o.Limit <= 0) return true;
                while (true)
                {
                    int cur = Volatile.Read(ref st.ReservedSlots);
                    if (cur >= o.Limit) return false;
                    if (Interlocked.CompareExchange(ref st.ReservedSlots, cur + 1, cur) == cur)
                        return true;
                }
            }

            void ReleaseSlot()
            {
                if (o.Limit > 0) Interlocked.Decrement(ref st.ReservedSlots);
            }

            bool IsLimitReached() => o.Limit > 0 && Volatile.Read(ref st.Saved) >= o.Limit;

            async Task<bool> ProcessPostAsync(string id, int pageNo, Func<Task<(string? Url, string Tags)>> resolve)
            {
                ct.ThrowIfCancellationRequested();
                if (IsLimitReached()) return false;

                bool slotReserved = false;
                try
                {
                    var (fileUrl, tags) = await resolve();
                    if (string.IsNullOrEmpty(fileUrl))
                    {
                        Interlocked.Increment(ref st.Errors);
                        job.Log($"  {id} — файл недоступен (удалён или скрыт без авторизации)");
                    }
                    else if (IsVideoUrl(fileUrl))
                    {
                        Interlocked.Increment(ref st.Skipped);
                        job.Log($"  {id} — видео, пропуск");
                    }
                    else
                    {
                        string path = new Uri(NormalizeUrl(fileUrl)).AbsolutePath;
                        string baseName = Path.GetFileNameWithoutExtension(path);
                        string fileName = baseName + Path.GetExtension(path).ToLowerInvariant();
                        string imgPath = Path.Combine(o.Folder, fileName);

                        if (o.SkipExisting && existingFiles.ContainsKey(fileName))
                        {
                            Interlocked.Increment(ref st.Existing);
                            job.Log($"  {id} — уже сохранён");
                        }
                        else if (!TryReserveSlot())
                        {
                            return false;
                        }
                        else
                        {
                            slotReserved = true;
                            if (!existingFiles.TryAdd(fileName, 0) && o.SkipExisting)
                            {
                                ReleaseSlot();
                                slotReserved = false;
                                Interlocked.Increment(ref st.Existing);
                                job.Log($"  {id} — уже сохранён");
                            }
                            else
                            {
                                // Прямой стриминг сетевого потока во временный .part-файл без буфера byte[] в LOH
                                await DownloadImageToFileWithFallbackAsync(fileUrl, imgPath, ct);
                                int removed = await WriteCaptionAsync(Path.Combine(o.Folder, baseName + ".txt"), tags, o.MainTag);
                                existingFiles.TryAdd(baseName + ".txt", 0);
                                Interlocked.Increment(ref st.Saved);
                                slotReserved = false; // слот успешно превратился в сохранённый файл
                                job.Log($"  {id} — сохранён" + (removed > 0 ? $" (исключено запрещённых тегов: {removed})" : ""));
                            }
                        }
                    }
                    Interlocked.Exchange(ref st.ErrorsInRow, 0);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    if (slotReserved) ReleaseSlot();
                    Interlocked.Increment(ref st.Errors);
                    job.Log($"  {id} — ошибка: {DescribeError(ex)}");
                    if (Interlocked.Increment(ref st.ErrorsInRow) >= 10)
                        throw new InvalidOperationException("10 ошибок подряд — проверьте соединение с сайтом и папку сохранения");
                }

                int savedNow = Volatile.Read(ref st.Saved);
                job.Report(savedNow, o.Limit, $"стр. {pageNo} · сохранено {savedNow}" +
                                              (o.Limit > 0 ? $" из {o.Limit}" : ""));
                return o.Limit == 0 || savedNow < o.Limit;
            }

            if (o.Search.Site == "e621") await RunE621SaverAsync(o, job, st, ProcessPostAsync);
            else await RunRule34SaverAsync(o, job, st, ProcessPostAsync);
        }

        private delegate Task<bool> PostHandler(string id, int pageNo, Func<Task<(string? Url, string Tags)>> resolve);

        private async Task RunE621SaverAsync(SaverOptions o, JobContext job, SaverStats st, PostHandler handle)
        {
            var ct = job.Token;
            bool numeric = o.Search.Tags.Contains("order:", StringComparison.OrdinalIgnoreCase);
            int pageNo = o.FromCurrent ? o.Search.Start : 1;
            string pageParam = pageNo.ToString();
            int limit = 75;
            bool first = true;

            while (true)
            {
                if (!first) await Task.Delay(700, ct); // лимит API e621: не чаще ~2 запросов в секунду
                first = false;
                string url = $"https://e621.net/posts.json?limit={limit}&page={pageParam}&tags={Uri.EscapeDataString(o.Search.Tags)}";
                job.Log($"Страница {pageNo}…");
                var (status, json) = await FetchE621JsonAsync(url, ct);
                if (json == null) throw new HttpRequestException($"e621 API: {status}");

                var pagePosts = new List<(long Id, string? FileUrl, string Tags)>();
                long minId = long.MaxValue;
                using (var doc = JsonDocument.Parse(json))
                {
                    var posts = doc.RootElement.GetProperty("posts");
                    if (posts.GetArrayLength() == 0)
                    {
                        job.Log("Больше постов нет — поиск пройден до конца.");
                        return;
                    }

                    foreach (var p in posts.EnumerateArray())
                    {
                        long id = p.GetProperty("id").GetInt64();
                        minId = Math.Min(minId, id);
                        pagePosts.Add((id, E621FileUrl(p), E621Tags(p)));
                    }
                }

                // Скачиваем сами файлы с CDN параллельно в 4 потока, сохраняя паузу между запросами к API
                using var pageCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var parallelOpts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = E621CdnParallelism,
                    CancellationToken = pageCts.Token
                };

                int currentPage = pageNo;
                try
                {
                    await Parallel.ForEachAsync(pagePosts, parallelOpts, async (item, loopCt) =>
                    {
                        if (o.Limit > 0 && Volatile.Read(ref st.Saved) >= o.Limit)
                        {
                            await pageCts.CancelAsync();
                            return;
                        }

                        bool more = await handle(item.Id.ToString(), currentPage,
                            () => Task.FromResult((item.FileUrl, item.Tags)));
                        if (!more) await pageCts.CancelAsync();
                    });
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Достигнут лимит o.Limit внутри страницы
                }

                _ = Dispatcher.InvokeAsync(() => UpdateSaverStats(st));

                if (o.Limit > 0 && Volatile.Read(ref st.Saved) >= o.Limit)
                {
                    job.Log("Достигнуто ограничение «Не больше».");
                    return;
                }

                pageNo++;
                if (numeric)
                {
                    if (pageNo > 750) { job.Log("e621 не отдаёт страницы дальше 750-й."); return; }
                    pageParam = pageNo.ToString();
                }
                else
                {
                    pageParam = "b" + minId;
                    limit = 320;
                }
            }
        }

        // ── Прямой фоновый парсер rule34 (с cookies из браузера) + резерв через WebView2 ──
        private static readonly Regex R34ThumbLinkRegex = new(
            @"<a\b[^>]*\bhref\s*=\s*[""']([^""']*?\bs=view\b[^""']*)[""']",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex R34OriginalAnchorRegex = new(
            @"<a\b[^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*>\s*Original\b[^<]*</a>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex R34MainImgTagRegex = new(
            @"<img\b[^>]*\bid\s*=\s*[""']image[""'][^>]*>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex R34SrcAttrRegex = new(
            @"\bsrc\s*=\s*[""']([^""']+)[""']",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex R34TextareaTagsRegex = new(
            @"<textarea\b[^>]*(?:\bid\s*=\s*[""']tags[""']|\bname\s*=\s*[""']tags[""'])[^>]*>([\s\S]*?)</textarea>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex R34SidebarTagHrefRegex = new(
            @"<li\b[^>]*\bclass\s*=\s*[""'][^""']*\btag-type-[^""']*[""'][^>]*>[\s\S]*?<a\b[^>]*\bhref\s*=\s*[""']([^""']*?\btags=[^""']+)[""']",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private async Task RunRule34SaverAsync(SaverOptions o, JobContext job, SaverStats st, PostHandler handle)
        {
            var ct = job.Token;
            int pid = o.FromCurrent ? o.Search.Start : 0;
            string tags = o.Search.Tags.Length > 0 ? o.Search.Tags : "all";

            while (true)
            {
                int pageNo = pid / Rule34PageSize + 1;
                job.Log($"Страница {pageNo}…");
                string listUrl = $"https://rule34.xxx/index.php?page=post&s=list&tags={Uri.EscapeDataString(tags)}&pid={pid}";
                var ids = await FetchRule34ListAsync(listUrl, o.Rule34CookieHeader, ct);
                ct.ThrowIfCancellationRequested();
                if (ids.Count == 0) { job.Log("Больше постов нет — поиск пройден до конца."); return; }

                foreach (var id in ids)
                {
                    bool more = await handle(id, pageNo, async () =>
                    {
                        await Task.Delay(200, ct);
                        string postUrl = $"https://rule34.xxx/index.php?page=post&s=view&id={id}";
                        var (img, tagStr) = await FetchRule34PostAsync(postUrl, o.Rule34CookieHeader, ct);
                        return (img, Rule34Tags(tagStr));
                    });
                    _ = Dispatcher.InvokeAsync(() => UpdateSaverStats(st));
                    if (!more) { job.Log("Достигнуто ограничение «Не больше»."); return; }
                }

                if (ids.Count < Rule34PageSize) { job.Log("Это была последняя страница."); return; }
                pid += Rule34PageSize;
                await Task.Delay(350, ct);
            }
        }

        private async Task<string?> TryFetchRule34HtmlAsync(string url, string? cookieHeader, CancellationToken ct)
        {
            try
            {
                using var resp = await SendWithRetryAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Referrer = new Uri("https://rule34.xxx/");
                    req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
                    if (!string.IsNullOrEmpty(cookieHeader))
                        req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                    return req;
                }, ct);

                if (!resp.IsSuccessStatusCode) return null;
                return await resp.Content.ReadAsStringAsync(ct);
            }
            catch (HttpRequestException)
            {
                return null;
            }
        }

        private async Task<List<string>> FetchRule34ListAsync(string url, string? cookieHeader, CancellationToken ct)
        {
            string? html = await TryFetchRule34HtmlAsync(url, cookieHeader, ct);
            if (!string.IsNullOrEmpty(html))
            {
                var ids = ParseRule34ListHtml(html);
                if (ids.Count > 0 || !html.Contains("Just a moment...", StringComparison.OrdinalIgnoreCase))
                    return ids;
            }

            return await Dispatcher.InvokeAsync(() => Rule34ListViaWebViewAsync(url)).Task.Unwrap();
        }

        private async Task<(string? Img, string Tags)> FetchRule34PostAsync(string url, string? cookieHeader, CancellationToken ct)
        {
            string? html = await TryFetchRule34HtmlAsync(url, cookieHeader, ct);
            if (!string.IsNullOrEmpty(html))
            {
                var parsed = ParseRule34PostHtml(html, url);
                if (!string.IsNullOrEmpty(parsed.Img))
                    return parsed;
            }

            return await Dispatcher.InvokeAsync(() => Rule34PostViaWebViewAsync(url)).Task.Unwrap();
        }

        private static List<string> ParseRule34ListHtml(string html)
        {
            var ids = new List<string>();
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

        private static (string? Img, string Tags) ParseRule34PostHtml(string html, string baseUrl)
        {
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

            string tags = "";
            var taMatch = R34TextareaTagsRegex.Match(html);
            if (taMatch.Success)
            {
                tags = WebUtility.HtmlDecode(taMatch.Groups[1].Value).Trim();
            }
            if (string.IsNullOrEmpty(tags))
            {
                var list = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (Match m in R34SidebarTagHrefRegex.Matches(html))
                {
                    string href = WebUtility.HtmlDecode(m.Groups[1].Value);
                    if (!Uri.TryCreate(baseUri, href, out var u)) continue;
                    var q = HttpUtility.ParseQueryString(u.Query);
                    if (q["s"] != "list") continue;
                    string? tg = q["tags"];
                    if (!string.IsNullOrEmpty(tg) && tg != "all" && tg != "video" && seen.Add(tg))
                        list.Add(tg);
                }
                tags = string.Join(' ', list);
            }

            return (imgUrl, tags);
        }

        private void EnsureRule34Page()
        {
            if (SiteOf(WebView.Source?.ToString() ?? "") != "rule34")
                throw new InvalidOperationException(
                    "прямой запрос к rule34 заблокирован защитой сайта, а браузер слева ушёл с rule34.xxx");
        }

        private async Task<List<string>> Rule34ListViaWebViewAsync(string url)
        {
            EnsureRule34Page();
            string script = "(async () => {" +
                $"const url = {JsonSerializer.Serialize(url)};" +
                "const r = await fetch(url, { credentials: 'include' });" +
                "if (!r.ok) throw new Error('страница поиска: HTTP ' + r.status);" +
                "const doc = new DOMParser().parseFromString(await r.text(), 'text/html');" +
                "const ids = [], seen = {};" +
                "doc.querySelectorAll('.thumb a[href*=\"s=view\"], a[id^=\"p\"][href*=\"s=view\"]').forEach(a => {" +
                "  const m = /[?&]id=(\\d+)/.exec(a.getAttribute('href') || '');" +
                "  if (m && !seen[m[1]]) { seen[m[1]] = 1; ids.push(m[1]); }" +
                "});" +
                "return ids; })()";
            var value = await EvaluateInPageAsync(script);
            return value.EnumerateArray().Select(v => v.GetString() ?? "").Where(v => v.Length > 0).ToList();
        }

        private async Task<(string? Img, string Tags)> Rule34PostViaWebViewAsync(string url)
        {
            EnsureRule34Page();
            string script = "(async () => {" + Rule34ExtractFn +
                $"const url = {JsonSerializer.Serialize(url)};" +
                "const r = await fetch(url, { credentials: 'include' });" +
                "if (!r.ok) throw new Error('страница поста: HTTP ' + r.status);" +
                "const doc = new DOMParser().parseFromString(await r.text(), 'text/html');" +
                "return r34Extract(doc, url); })()";
            var v = await EvaluateInPageAsync(script);
            string img = v.TryGetProperty("img", out var i) ? i.GetString() ?? "" : "";
            string tags = v.TryGetProperty("tags", out var t) ? t.GetString() ?? "" : "";
            return (img.Length > 0 ? img : null, tags);
        }

        // ════════════════════════════════════════════════
        //  НАСТРОЙКИ ВКЛАДОК
        // ════════════════════════════════════════════════
        private JsonElement? _toolSettings;

        private object CaptureToolSettings() => new
        {
            saverFromCurrent = ChkSaverFromCurrent.IsChecked == true,
            saverSkipExisting = ChkSaverSkipExisting.IsChecked == true,
            saverLimit = TxtSaverLimit.Text.Trim(),
            mirrorSuffix = TxtMirrorSuffix.Text.Trim(),
            mirrorRecursive = ChkMirrorRecursive.IsChecked == true,
            mirrorSwap = ChkMirrorSwap.IsChecked == true,
        };

        private void ApplyToolSettings()
        {
            if (_toolSettings is not { } t) return;
            bool? B(string k) => t.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.GetBoolean() : null;
            string? S(string k) => t.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            ChkSaverFromCurrent.IsChecked = B("saverFromCurrent") ?? true;
            ChkSaverSkipExisting.IsChecked = B("saverSkipExisting") ?? true;
            TxtSaverLimit.Text = S("saverLimit") ?? "";
            string suffix = S("mirrorSuffix") ?? "";
            TxtMirrorSuffix.Text = DatasetMirror.IsValidSuffix(suffix) ? suffix : DatasetMirror.DefaultSuffix;
            ChkMirrorRecursive.IsChecked = B("mirrorRecursive") ?? false;
            ChkMirrorSwap.IsChecked = B("mirrorSwap") ?? false;
        }
    }
}
