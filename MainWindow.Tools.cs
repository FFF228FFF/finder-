using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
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
using Microsoft.Web.WebView2.Core;

namespace ArtFinder
{
    // Вкладки правой панели: «Скачать всё» (без лимитов, с кросс-сайтовой дедупликацией и LoRA-фильтром),
    // «Чистка LoRA» (частотный анализатор и пакетная очистка .txt) и «Зеркало» датасета.
    public partial class MainWindow
    {
        // ════════════════════════════════════════════════
        //  ВКЛАДКИ И ОПЦИИ LORA-ФИЛЬТРА
        // ════════════════════════════════════════════════
        private void Tab_Checked(object s, RoutedEventArgs e)
        {
            if (RightPanel == null || PanelSaver == null || PanelCleaner == null || PanelMirror == null) return;
            RightPanel.Visibility = TabCrop.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelSaver.Visibility = TabSaver.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelCleaner.Visibility = TabCleaner.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelMirror.Visibility = TabMirror.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private LoraFilterOptions CurrentLoraFilterOptions() => new(
            Enabled: ChkLoraFilterEnabled?.IsChecked != false,
            StripArtistAndCredits: ChkLoraArtist?.IsChecked != false,
            StripMetaAndQuality: ChkLoraMeta?.IsChecked != false,
            StripCopyright: ChkLoraCopyright?.IsChecked != false,
            StripCharacterNames: ChkLoraCharacter?.IsChecked != false,
            CollapseTextNoise: ChkLoraTaxonomy?.IsChecked != false,
            CollapseSpeciesTaxonomy: ChkLoraTaxonomy?.IsChecked != false);

        private void LoraFilterOption_Changed(object s, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            UpdateTagsPreview();
            _saveSettingsTimer.Stop();
            _saveSettingsTimer.Start();
        }

        private void ChkSaverBothSites_Changed(object s, RoutedEventArgs e)
        {
            if (TxtSaverSearch == null) return;
            UpdateSaverSearch(WebView?.Source?.ToString() ?? "");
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
            BtnCleanerAnalyze.IsEnabled = !busy;
            BtnCleanerSelectFreq.IsEnabled = !busy;
            BtnCleanerClearSel.IsEnabled = !busy;
            BtnCleanerRun.IsEnabled = !busy;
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
        //  ЧИСТКА LORA И ЧАСТОТНЫЙ АНАЛИЗАТОР ТЕГОВ ПАПКИ
        // ════════════════════════════════════════════════
        private const string CleanerJobName = "Чистка LoRA";

        private sealed class CleanerTagRow : INotifyPropertyChanged
        {
            private bool _isSelected;

            public CleanerTagRow(DatasetTagCleaner.TagFrequencyItem item)
            {
                Tag = item.Tag;
                Count = item.Count;
                Percent = item.Percent;
                Ratio = item.Ratio;
                IsSceneOrCountTag = item.IsSceneOrCountTag;
                DisplayLabel = $"{item.Tag}  —  {item.Percent}% ({item.Count})" +
                               (item.IsSceneOrCountTag ? "  [сцена/состав]" : "");
            }

            public string Tag { get; }
            public int Count { get; }
            public int Percent { get; }
            public double Ratio { get; }
            public bool IsSceneOrCountTag { get; }
            public string DisplayLabel { get; }

            public bool IsSelected
            {
                get => _isSelected;
                set
                {
                    if (_isSelected == value) return;
                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }

            public event PropertyChangedEventHandler? PropertyChanged;
        }

        private readonly List<CleanerTagRow> _allCleanerRows = new();

        private void ApplyCleanerListFilter()
        {
            if (LstCleanerTags == null || TxtCleanerPlaceholder == null) return;

            string filter = (TxtCleanerFilter?.Text ?? "").Trim();
            if (_allCleanerRows.Count == 0)
            {
                LstCleanerTags.ItemsSource = null;
                TxtCleanerPlaceholder.Visibility = Visibility.Visible;
                return;
            }

            TxtCleanerPlaceholder.Visibility = Visibility.Collapsed;
            if (filter.Length == 0)
            {
                LstCleanerTags.ItemsSource = _allCleanerRows;
            }
            else
            {
                LstCleanerTags.ItemsSource = _allCleanerRows
                    .Where(r => r.Tag.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
        }

        private void TxtCleanerFilter_TextChanged(object s, TextChangedEventArgs e) =>
            ApplyCleanerListFilter();

        private async Task<DatasetTagCleaner.AnalysisResult?> RunFolderAnalysisToUiAsync(string folder, bool recursive)
        {
            string mainTag = _mainTag;
            var res = await Task.Run(() => DatasetTagCleaner.AnalyzeFolder(folder, mainTag, recursive));
            _allCleanerRows.Clear();
            foreach (var item in res.Tags)
                _allCleanerRows.Add(new CleanerTagRow(item));

            ApplyCleanerListFilter();
            return res;
        }

        private async void BtnCleanerAnalyze_Click(object s, RoutedEventArgs e)
        {
            if (_jobCts != null) return;
            string? folder = ResolveToolFolder();
            if (folder == null) return;

            try
            {
                BtnCleanerAnalyze.IsEnabled = false;
                SetStatus("⏳ Анализ частоты тегов папки…");
                var res = await RunFolderAnalysisToUiAsync(folder, ChkCleanerRecursive.IsChecked == true);
                if (res == null) return;

                LogCleaner.Clear();
                AppendLog(LogCleaner, $"Папка: {folder}\r\nПроанализировано файлов .txt: {res.TotalFiles}, уникальных тегов: {res.Tags.Count}\r\n");
                SetStatus($"✔ Анализ завершён: {res.TotalFiles} файлов .txt, {res.Tags.Count} уникальных тегов");
            }
            catch (Exception ex)
            {
                SetStatus($"❌ Анализ папки: {ex.Message}", error: true);
            }
            finally
            {
                UpdateToolButtons();
            }
        }

        private async void BtnCleanerSelectFreq_Click(object s, RoutedEventArgs e)
        {
            if (_jobCts != null) return;
            if (_allCleanerRows.Count == 0)
            {
                string? folder = ResolveToolFolder();
                if (folder == null) return;
                try
                {
                    await RunFolderAnalysisToUiAsync(folder, ChkCleanerRecursive.IsChecked == true);
                }
                catch (Exception ex)
                {
                    SetStatus($"❌ Анализ папки: {ex.Message}", error: true);
                    return;
                }
            }

            int selected = 0;
            foreach (var row in _allCleanerRows)
            {
                if (row.Ratio >= 0.65 && !row.IsSceneOrCountTag)
                {
                    row.IsSelected = true;
                    selected++;
                }
            }

            SetStatus(selected > 0
                ? $"✔ Отмечено постоянных признаков внешности (≥ 65%): {selected}"
                : "ℹ Тегов внешности с частотой ≥ 65% не найдено (отметьте нужные теги вручную)");
        }

        private void BtnCleanerClearSel_Click(object s, RoutedEventArgs e)
        {
            foreach (var row in _allCleanerRows)
                row.IsSelected = false;
            SetStatus("Отметки сброшены.");
            ClearStatusLater(2000);
        }

        private async void BtnCleanerRun_Click(object s, RoutedEventArgs e)
        {
            if (_jobCts != null) return;
            string? folder = ResolveToolFolder();
            if (folder == null) return;

            var customRemove = _allCleanerRows
                .Where(r => r.IsSelected)
                .Select(r => r.Tag)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var loraOpts = CurrentLoraFilterOptions();
            bool recursive = ChkCleanerRecursive.IsChecked == true;
            string mainTag = _mainTag;

            SaveSettings();
            var job = BeginJob(CleanerJobName, LogCleaner);
            job.Log($"Папка: {folder}");
            if (customRemove.Count > 0)
                job.Log($"Дополнительно вырезаются отмеченные признаки персонажа ({customRemove.Count}): {string.Join(", ", customRemove)}");

            try
            {
                var task = Task.Run(async () =>
                {
                    if (loraOpts.Enabled)
                    {
                        job.Report(0, 0, "подгрузка категорий тегов…");
                        var scan = DatasetTagCleaner.AnalyzeFolder(folder, mainTag, recursive);
                        if (scan.AllUniqueTags.Count > 0)
                        {
                            await TagCategoryCache.ResolveMissingFromE621Async(
                                _http, scan.AllUniqueTags, BooruApi.BuildE621UserAgent(_e621Login), job.Token);
                        }
                    }

                    var cleanOpt = new DatasetTagCleaner.CleanOptions(folder, recursive, mainTag, loraOpts, customRemove);
                    return DatasetTagCleaner.CleanFolder(cleanOpt, job);
                }, job.Token);

                _activeJobTask = task;
                var r = await task;

                await RunFolderAnalysisToUiAsync(folder, recursive);

                string msg = $"Чистка LoRA: обновлено {r.UpdatedFiles} из {r.TotalFiles} .txt, удалено вхождений тегов {r.RemovedTagInstances}, ошибок {r.Errors}";
                SetStatus((r.Errors > 0 ? "⚠ " : "✔ ") + msg, error: r.Errors > 0);
            }
            catch (OperationCanceledException)
            {
                job.Log("\nОстановлено пользователем.");
                SetStatus("Чистка LoRA остановлена.");
            }
            catch (Exception ex)
            {
                job.Log($"\nОШИБКА: {ex.Message}");
                SetStatus($"❌ Чистка LoRA: {ex.Message}", error: true);
            }
            finally
            {
                EndJob();
            }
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
        //  СКАЧАТЬ ВСЁ (БЕЗ ЛИМИТОВ, ОДИН ИЛИ ОБА САЙТА ПАРАЛЛЕЛЬНО + ДЕДУПЛИКАЦИЯ)
        // ════════════════════════════════════════════════
        private const string SaverJobName = "Скачать всё";
        private const int Rule34PageSize = 42;
        private const int CdnParallelism = 4;

        internal sealed record SearchInfo(string Site, string Tags, int Start);

        private sealed record SaverOptions(
            SearchInfo Search,
            bool BothSites,
            bool DedupByContentAndTags,
            bool FromCurrent,
            bool SkipExisting,
            int Limit,
            SaverPostFilterOptions PostFilter,
            LoraFilterOptions LoraFilter,
            string Folder,
            string MainTag,
            string MirrorSuffix,
            string Rule34UserId,
            string Rule34ApiKey,
            string? Rule34CookieHeader);

        private sealed class SaverStats
        {
            public int Saved, Duplicates, Skipped, FilteredOut, Hidden, Existing, Errors;
            public int ReservedSlots;
        }

        internal static SearchInfo? ParseSearch(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
            var q = HttpUtility.ParseQueryString(u.Query);
            switch (SiteOf(url))
            {
                case "e621":
                {
                    if (!u.AbsolutePath.StartsWith("/posts", StringComparison.OrdinalIgnoreCase)) return null;
                    bool postPage = Regex.IsMatch(u.AbsolutePath, @"^/posts/\d+");
                    if (postPage && q["q"] == null) return null;
                    string tags = ((postPage ? q["q"] : q["tags"]) ?? "").Trim();
                    int page = !postPage && int.TryParse(q["page"], out var p) && p > 0 ? p : 1;
                    return new SearchInfo("e621", tags, page);
                }
                case "rule34":
                {
                    if (!string.Equals(q["page"], "post", StringComparison.OrdinalIgnoreCase)) return null;
                    string? mode = q["s"];
                    if (!string.Equals(mode, "list", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrWhiteSpace(q["tags"])) return null;
                    }
                    string tags = (q["tags"] ?? "").Trim();
                    if (tags.Equals("all", StringComparison.OrdinalIgnoreCase)) tags = "";
                    int pid = string.Equals(mode, "list", StringComparison.OrdinalIgnoreCase) &&
                              int.TryParse(q["pid"], out var o) && o > 0 ? o : 0;
                    return new SearchInfo("rule34", tags, pid);
                }
            }
            return null;
        }

        private static int SearchPageNo(SearchInfo s) => s.Site == "e621" ? s.Start : s.Start / Rule34PageSize + 1;

        private void UpdateSaverSearch(string url)
        {
            bool both = ChkSaverBothSites?.IsChecked == true;
            var s = ParseSearch(url);

            if (s != null && TxtSaverTags != null && !TxtSaverTags.IsKeyboardFocused && _jobCts == null)
            {
                TxtSaverTags.Text = s.Tags;
            }

            if (both)
            {
                string manualTags = (TxtSaverTags?.Text ?? "").Trim();
                TxtSaverSearch.Text = $"Режим: e621 + rule34 одновременно  ·  теги: {(manualTags.Length > 0 ? manualTags : "(из поля ниже)")}";
                return;
            }

            if (s == null)
            {
                TxtSaverSearch.Text = $"Сайт: {_currentSite}  ·  откройте страницу поиска слева или введите теги ниже";
                return;
            }
            int page = SearchPageNo(s);
            TxtSaverSearch.Text = $"{s.Site}  ·  теги: {(s.Tags.Length > 0 ? s.Tags : "(все посты)")}" +
                                  (page > 1 ? $"  ·  страница {page}" : "");
        }

        private void UpdateSaverStats(SaverStats st)
        {
            int skippedTotal = Volatile.Read(ref st.Skipped) +
                               Volatile.Read(ref st.FilteredOut) +
                               Volatile.Read(ref st.Hidden) +
                               Volatile.Read(ref st.Existing);
            TxtSaverStats.Text = $"Сохранено: {Volatile.Read(ref st.Saved)}  ·  " +
                                 $"Дубликаты: {Volatile.Read(ref st.Duplicates)}  ·  " +
                                 $"Пропущено: {skippedTotal}  ·  " +
                                 $"Ошибок: {Volatile.Read(ref st.Errors)}";
        }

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

        // Если запущено параллельное скачивание e621 + rule34 БЕЗ API-ключей rule34,
        // а браузер слева открыт на e621 — переключаем вкладку браузера на поиск rule34,
        // чтобы e621 работал напрямую по JSON API, а rule34 параллельно читал через открытый браузер.
        private async Task EnsureRule34TabForDualSiteBrowserModeAsync(string tags, JobContext job, CancellationToken ct)
        {
            if (WebView.CoreWebView2 == null) return;
            string currentUrl = WebView.Source?.ToString() ?? "";
            if (SiteOf(currentUrl) == "rule34") return;

            string encodedTags = Uri.EscapeDataString(tags.Length > 0 ? tags : "all");
            string targetUrl = $"https://rule34.xxx/index.php?page=post&s=list&tags={encodedTags}";
            job.Log("[rule34] Ключи API не заданы — открываю поиск rule34.xxx в браузере слева для параллельной работы…");

            var navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            {
                WebView.CoreWebView2.NavigationCompleted -= Handler;
                navTcs.TrySetResult(args.IsSuccess);
            }

            WebView.CoreWebView2.NavigationCompleted += Handler;
            try
            {
                WebView.CoreWebView2.Navigate(targetUrl);
                using var reg = ct.Register(() => navTcs.TrySetCanceled(ct));
                await Task.WhenAny(navTcs.Task, Task.Delay(10_000, ct));
            }
            finally
            {
                if (WebView.CoreWebView2 != null)
                    WebView.CoreWebView2.NavigationCompleted -= Handler;
            }
        }

        private async void BtnSaverStart_Click(object s, RoutedEventArgs e)
        {
            if (_jobCts != null) return;
            if (string.IsNullOrEmpty(_savePath))
            {
                SetStatus("⚠ Выберите папку сохранения на вкладке «Кроп».", error: true);
                return;
            }

            bool bothSites = ChkSaverBothSites.IsChecked == true;
            var openSearch = ParseSearch(WebView.Source?.ToString() ?? "");
            string manualTags = Regex.Replace((TxtSaverTags.Text ?? "").Trim(), @"\s+", " ");
            if (manualTags.Equals("all", StringComparison.OrdinalIgnoreCase)) manualTags = "";

            SearchInfo search;
            if (bothSites)
            {
                string effectiveTags = manualTags.Length > 0 ? manualTags : (openSearch?.Tags ?? "");
                search = new SearchInfo("both", effectiveTags, 1);
            }
            else if (openSearch != null)
            {
                bool sameTags = string.Equals(manualTags, openSearch.Tags, StringComparison.OrdinalIgnoreCase) || manualTags.Length == 0;
                search = sameTags ? openSearch : new SearchInfo(openSearch.Site, manualTags, openSearch.Site == "e621" ? 1 : 0);
            }
            else if (manualTags.Length > 0)
            {
                search = new SearchInfo(_currentSite, manualTags, _currentSite == "e621" ? 1 : 0);
            }
            else
            {
                SetStatus("⚠ Откройте страницу поиска слева или введите теги для скачивания.", error: true);
                return;
            }

            int limit = int.TryParse(TxtSaverLimit.Text, out var l) && l > 0 ? l : 0;

            string mirrorSuffix = DatasetMirror.IsValidSuffix(TxtMirrorSuffix.Text.Trim())
                ? TxtMirrorSuffix.Text.Trim()
                : DatasetMirror.DefaultSuffix;

            var postFilter = new SaverPostFilterOptions(
                SkipComicsAndSpeechBubbles: ChkSaverSkipComics.IsChecked == true,
                SkipSketchesMonochrome3D: ChkSaverSkipSketches.IsChecked == true);

            var loraFilter = CurrentLoraFilterOptions();

            var job = BeginJob(SaverJobName, LogSaver);
            var st = new SaverStats();
            UpdateSaverStats(st);

            try
            {
                if (bothSites && !BooruApi.HasRule34Credentials(_r34UserId, _r34ApiKey))
                {
                    await EnsureRule34TabForDualSiteBrowserModeAsync(search.Tags, job, job.Token);
                }

                string? r34Cookies = (bothSites || search.Site == "rule34") ? await TryGetRule34CookieHeaderAsync() : null;
                var opt = new SaverOptions(
                    search,
                    bothSites,
                    ChkSaverDedup.IsChecked == true,
                    ChkSaverFromCurrent.IsChecked == true && !bothSites,
                    ChkSaverSkipExisting.IsChecked == true,
                    limit,
                    postFilter,
                    loraFilter,
                    _savePath,
                    _mainTag,
                    mirrorSuffix,
                    _r34UserId,
                    _r34ApiKey,
                    r34Cookies);

                SaveSettings();

                var task = RunSaverAsync(opt, job, st);
                _activeJobTask = task;
                await task;
                UpdateSaverStats(st);

                int skippedTotal = st.Skipped + st.FilteredOut + st.Hidden + st.Existing;
                SetStatus($"✔ Скачать всё: сохранено {st.Saved}, дубликатов {st.Duplicates}, пропущено {skippedTotal}, ошибок {st.Errors}",
                          error: false);
            }
            catch (OperationCanceledException) when (job.Token.IsCancellationRequested)
            {
                job.Log("\nОстановлено пользователем.");
                SetStatus($"Скачивание остановлено: сохранено {st.Saved}, отсеяно дубликатов {st.Duplicates}");
            }
            catch (Exception ex)
            {
                job.Log($"\nОШИБКА: {DescribeError(ex)}");
                SetStatus($"❌ Скачать всё: {DescribeError(ex)}", error: true);
            }
            finally
            {
                string filteredNote = st.FilteredOut > 0 ? $", отфильтровано по типу поста {st.FilteredOut}" : "";
                string hiddenNote = st.Hidden > 0 ? $", скрыто без авторизации {st.Hidden}" : "";
                job.Log($"\nИтого: сохранено уникальных {st.Saved}, дубликатов отсеяно {st.Duplicates}, уже было по имени {st.Existing}, видео {st.Skipped}{filteredNote}{hiddenNote}, ошибок {st.Errors}");
                UpdateSaverStats(st);
                EndJob();
            }
        }

        private async Task RunSaverAsync(SaverOptions o, JobContext job, SaverStats st)
        {
            var ct = job.Token;
            string sitesDesc = o.BothSites ? "e621.net + rule34.xxx (параллельно)" : o.Search.Site;
            job.Log($"Источник: {sitesDesc}, теги: «{(o.Search.Tags.Length > 0 ? o.Search.Tags : "все посты")}»" +
                    (o.Limit > 0 ? $", количество: {o.Limit}" : " (все доступные)"));
            job.Log($"Папка: {o.Folder}");

            Directory.CreateDirectory(o.Folder);

            using var dedup = o.DedupByContentAndTags ? new DatasetDeduplicator() : null;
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

            if (dedup != null)
            {
                job.Report(0, o.Limit, "расчёт контрольных сумм датасета…");
                int indexed = await Task.Run(() =>
                    dedup.IndexExistingFolder(o.Folder, o.MainTag, o.MirrorSuffix, ct), ct);
                if (indexed > 0)
                    job.Log($"Индекс дедупликации: проиндексировано {indexed} существующих артов в папке (хеши картинок + тегов).");
            }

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

            async Task<bool> ProcessPostAsync(string siteTag, string id, int pageNo, Func<Task<BooruPost>> resolve)
            {
                ct.ThrowIfCancellationRequested();
                if (IsLimitReached()) return false;

                string prefix = o.BothSites ? $"  [{siteTag}] #{id}" : $"  {id}";
                bool slotReserved = false;
                try
                {
                    var post = await resolve();
                    if (post.IsVideo)
                    {
                        Interlocked.Increment(ref st.Skipped);
                        job.Log($"{prefix} — видео, пропуск");
                    }
                    else if (string.IsNullOrEmpty(post.FileUrl))
                    {
                        Interlocked.Increment(ref st.Hidden);
                        job.Log($"{prefix} — файл скрыт без авторизации или удалён, пропуск");
                    }
                    else
                    {
                        // Входной фильтр постов (комиксы / бабблы / скетчи / монохром / 3D)
                        string? skipReason = null;
                        if (o.PostFilter.SkipComicsAndSpeechBubbles || o.PostFilter.SkipSketchesMonochrome3D)
                        {
                            var rawTagParts = post.Tags.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
                            skipReason = LoraTagFilter.CheckPostSkipReason(rawTagParts, o.PostFilter);
                        }

                        if (skipReason != null)
                        {
                            Interlocked.Increment(ref st.FilteredOut);
                            job.Log($"{prefix} — пропуск ({skipReason})");
                        }
                        else
                        {
                            string path = new Uri(BooruApi.NormalizeUrl(post.FileUrl)).AbsolutePath;
                            string ext = Path.GetExtension(path).ToLowerInvariant();
                            string baseName = Path.GetFileNameWithoutExtension(path);
                            string fileName = baseName + ext;

                            // 1. Быстрый пропуск по совпадению имени файла на диске
                            if (o.SkipExisting && existingFiles.ContainsKey(fileName))
                            {
                                Interlocked.Increment(ref st.Existing);
                                job.Log($"{prefix} — уже сохранён ({fileName})");
                            }
                            else
                            {
                                // 2. Предпроверка контрольных сумм ДО скачивания картинки по сети (по MD5 из API/URL и хешу тегов)
                                var tagSig = dedup != null
                                    ? DatasetDeduplicator.ComputeTagSignatureFromBooruTags(post.Tags, o.MainTag)
                                    : new DatasetDeduplicator.TagSignature("", Array.Empty<uint>());

                                string? preDup = dedup?.CheckDuplicateBeforeDownload(post.Md5, tagSig);
                                if (preDup != null)
                                {
                                    Interlocked.Increment(ref st.Duplicates);
                                    job.Log($"{prefix} — дубликат до загрузки ({preDup}), пропуск");
                                }
                                else if (!TryReserveSlot())
                                {
                                    return false;
                                }
                                else
                                {
                                    slotReserved = true;

                                    // Если имя файла занято ДРУГИМ уникальным артом, добавляем суффикс сайта и ID, чтобы не затереть чужой файл
                                    if (!existingFiles.TryAdd(fileName, 0))
                                    {
                                        if (o.SkipExisting && dedup == null)
                                        {
                                            ReleaseSlot();
                                            slotReserved = false;
                                            Interlocked.Increment(ref st.Existing);
                                            job.Log($"{prefix} — уже сохранён");
                                            return o.Limit == 0 || Volatile.Read(ref st.Saved) < o.Limit;
                                        }
                                        baseName = $"{baseName}_{siteTag}_{id}";
                                        fileName = baseName + ext;
                                        existingFiles.TryAdd(fileName, 0);
                                    }

                                    string imgPath = Path.Combine(o.Folder, fileName);
                                    var (tempPart, actualMd5) = await DownloadImageToTempPartWithMd5Async(
                                        post.FileUrl, imgPath, o.Rule34CookieHeader, ct);

                                    try
                                    {
                                        // 3. Финальная сверка после загрузки: точный MD5 потока + визуальный dHash + контрольная сумма тегов
                                        string? postDup = null;
                                        if (dedup != null)
                                        {
                                            ulong? visualHash = await dedup.ComputeVisualDHashAsync(tempPart);
                                            postDup = dedup.TryRegisterOrFindDuplicate($"{siteTag}#{id}", actualMd5, visualHash, tagSig);
                                        }

                                        if (postDup != null)
                                        {
                                            existingFiles.TryRemove(fileName, out _);
                                            ReleaseSlot();
                                            slotReserved = false;
                                            Interlocked.Increment(ref st.Duplicates);
                                            job.Log($"{prefix} — дубликат ({postDup}), отброшен");
                                        }
                                        else
                                        {
                                            File.Move(tempPart, imgPath, overwrite: true);
                                            int removed = await WriteCaptionAsync(
                                                Path.Combine(o.Folder, baseName + ".txt"),
                                                post.Tags, o.MainTag, o.LoraFilter, post.TagCategories);
                                            existingFiles.TryAdd(baseName + ".txt", 0);
                                            Interlocked.Increment(ref st.Saved);
                                            slotReserved = false;
                                            job.Log($"{prefix} — сохранён" + (removed > 0 ? $" (очищено мусорных тегов: {removed})" : ""));
                                        }
                                    }
                                    finally
                                    {
                                        try { if (File.Exists(tempPart)) File.Delete(tempPart); } catch { }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (BooruApiException apiEx) when (apiEx.IsAuthError)
                {
                    if (slotReserved) ReleaseSlot();
                    throw;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    if (slotReserved) ReleaseSlot();
                    Interlocked.Increment(ref st.Errors);
                    job.Log($"{prefix} — ошибка: {DescribeError(ex)}");
                }

                int savedNow = Volatile.Read(ref st.Saved);
                int dupNow = Volatile.Read(ref st.Duplicates);
                string dupText = dupNow > 0 ? $" · дубликатов {dupNow}" : "";
                job.Report(savedNow, o.Limit, $"сохранено {savedNow}" +
                                              (o.Limit > 0 ? $" из {o.Limit}" : "") + dupText);
                return o.Limit == 0 || savedNow < o.Limit;
            }

            if (o.BothSites)
            {
                var e6Opt = o with { Search = new SearchInfo("e621", o.Search.Tags, 1), FromCurrent = false };
                var r34Opt = o with { Search = new SearchInfo("rule34", o.Search.Tags, 0), FromCurrent = false };

                Exception? e6Err = null, r34Err = null;

                var e6Task = Task.Run(async () =>
                {
                    try { await RunE621SaverAsync(e6Opt, job, st, (id, p, res) => ProcessPostAsync("e621", id, p, res)); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        e6Err = ex;
                        job.Log($"[e621] Остановлен из-за ошибки: {DescribeError(ex)}");
                    }
                }, ct);

                var r34Task = Task.Run(async () =>
                {
                    try
                    {
                        if (BooruApi.HasRule34Credentials(r34Opt.Rule34UserId, r34Opt.Rule34ApiKey))
                            await RunRule34ApiSaverAsync(r34Opt, job, st, (id, p, res) => ProcessPostAsync("rule34", id, p, res));
                        else
                            await RunRule34BrowserSaverAsync(r34Opt, job, st, (id, p, res) => ProcessPostAsync("rule34", id, p, res));
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        r34Err = ex;
                        job.Log($"[rule34] Остановлен из-за ошибки: {DescribeError(ex)}");
                    }
                }, ct);

                await Task.WhenAll(e6Task, r34Task);

                if (e6Err != null && r34Err != null && st.Saved == 0)
                    throw new AggregateException(e6Err, r34Err);
            }
            else if (o.Search.Site == "e621")
            {
                await RunE621SaverAsync(o, job, st, (id, p, res) => ProcessPostAsync("e621", id, p, res));
            }
            else if (BooruApi.HasRule34Credentials(o.Rule34UserId, o.Rule34ApiKey))
            {
                await RunRule34ApiSaverAsync(o, job, st, (id, p, res) => ProcessPostAsync("rule34", id, p, res));
            }
            else
            {
                await RunRule34BrowserSaverAsync(o, job, st, (id, p, res) => ProcessPostAsync("rule34", id, p, res));
            }
        }

        private delegate Task<bool> PostHandler(string id, int pageNo, Func<Task<BooruPost>> resolve);

        private async Task DownloadBatchParallelAsync(
            IReadOnlyList<BooruPost> posts,
            int currentPage,
            SaverOptions o,
            SaverStats st,
            PostHandler handle,
            CancellationToken ct)
        {
            using var pageCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var parallelOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = CdnParallelism,
                CancellationToken = pageCts.Token
            };

            try
            {
                await Parallel.ForEachAsync(posts, parallelOpts, async (item, _) =>
                {
                    if (o.Limit > 0 && Volatile.Read(ref st.Saved) >= o.Limit)
                    {
                        await pageCts.CancelAsync();
                        return;
                    }

                    bool more = await handle(item.Id.ToString(), currentPage, () => Task.FromResult(item));
                    if (!more) await pageCts.CancelAsync();
                });
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Достигнуто запрошенное пользователем количество o.Limit
            }

            _ = Dispatcher.InvokeAsync(() => UpdateSaverStats(st));
        }

        // ── e621: актуальный JSON API (массив постов) + батч-подгрузка категорий тегов + параллельная закачка ──
        private async Task RunE621SaverAsync(SaverOptions o, JobContext job, SaverStats st, PostHandler handle)
        {
            var ct = job.Token;
            string pfx = o.BothSites ? "[e621] " : "";
            bool numeric = o.Search.Tags.Contains("order:", StringComparison.OrdinalIgnoreCase);
            int pageNo = o.FromCurrent ? o.Search.Start : 1;
            string pageParam = pageNo.ToString();
            int batchSize = 75;
            bool first = true;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (o.Limit > 0 && Volatile.Read(ref st.Saved) >= o.Limit) return;
                if (!first) await Task.Delay(1050, ct);
                first = false;

                string url = $"https://e621.net/posts.json?limit={batchSize}&page={pageParam}&tags={Uri.EscapeDataString(o.Search.Tags)}";
                job.Log($"{pfx}Страница {pageNo}…");

                string json;
                try
                {
                    json = await FetchE621JsonAsync(url, ct);
                }
                catch (BooruApiException apiEx) when (apiEx.StatusCode == HttpStatusCode.Gone)
                {
                    job.Log($"{pfx}Достигнута последняя доступная страница поиска e621.");
                    return;
                }

                var pagePosts = BooruApi.ParseE621PostList(json);
                if (pagePosts.Count == 0)
                {
                    job.Log($"{pfx}Больше постов нет — поиск пройден до конца.");
                    return;
                }

                if (o.LoraFilter.Enabled)
                {
                    var allPageTags = pagePosts
                        .Where(p => !p.IsVideo && !string.IsNullOrEmpty(p.FileUrl))
                        .SelectMany(p => p.Tags.Split("\n\n", StringSplitOptions.RemoveEmptyEntries));
                    await TagCategoryCache.ResolveMissingFromE621Async(
                        _http, allPageTags, BooruApi.BuildE621UserAgent(_e621Login), ct);
                }

                long minId = pagePosts.Min(p => p.Id);
                await DownloadBatchParallelAsync(pagePosts, pageNo, o, st, handle, ct);

                if (o.Limit > 0 && Volatile.Read(ref st.Saved) >= o.Limit)
                {
                    job.Log($"{pfx}Скачано заданное количество артов ({o.Limit}).");
                    return;
                }

                pageNo++;
                if (numeric)
                {
                    pageParam = pageNo.ToString();
                }
                else
                {
                    if (minId <= 0) return;
                    pageParam = "b" + minId;
                    batchSize = 320;
                }
            }
        }

        // ── rule34 (С КЛЮЧАМИ): официальный JSON API api.rule34.xxx (с fields=tag_info) + параллельная закачка ──
        private async Task RunRule34ApiSaverAsync(SaverOptions o, JobContext job, SaverStats st, PostHandler handle)
        {
            var ct = job.Token;
            string pfx = o.BothSites ? "[rule34] " : "";
            int startOffset = o.FromCurrent ? o.Search.Start : 0;
            int batchSize = startOffset > 0 ? Rule34PageSize : 100;
            int apiPage = startOffset > 0 ? startOffset / Rule34PageSize : 0;
            bool first = true;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (o.Limit > 0 && Volatile.Read(ref st.Saved) >= o.Limit) return;
                if (!first) await Task.Delay(500, ct);
                first = false;

                int displayPageNo = apiPage + 1;
                job.Log($"{pfx}Страница API {displayPageNo}…");

                string apiUrl = BooruApi.BuildRule34ListApiUrl(o.Search.Tags, apiPage, batchSize, o.Rule34UserId, o.Rule34ApiKey);
                var pagePosts = await FetchRule34ApiPostsAsync(apiUrl, ct);
                if (pagePosts.Count == 0)
                {
                    job.Log($"{pfx}Больше постов нет — поиск пройден до конца.");
                    return;
                }

                await DownloadBatchParallelAsync(pagePosts, displayPageNo, o, st, handle, ct);

                if (o.Limit > 0 && Volatile.Read(ref st.Saved) >= o.Limit)
                {
                    job.Log($"{pfx}Скачано заданное количество артов ({o.Limit}).");
                    return;
                }

                if (pagePosts.Count < batchSize)
                {
                    job.Log($"{pfx}Это была последняя страница.");
                    return;
                }
                apiPage++;
            }
        }

        // ── rule34 (БЕЗ КЛЮЧЕЙ): чтение через сессию браузера + скачивание картинок с резервом через Chromium CDP ──
        private async Task RunRule34BrowserSaverAsync(SaverOptions o, JobContext job, SaverStats st, PostHandler handle)
        {
            var ct = job.Token;
            string pfx = o.BothSites ? "[rule34] " : "";
            int pid = o.FromCurrent ? o.Search.Start : 0;
            string tags = o.Search.Tags.Length > 0 ? o.Search.Tags : "all";
            bool forceWebView = false;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (o.Limit > 0 && Volatile.Read(ref st.Saved) >= o.Limit) return;
                int pageNo = pid / Rule34PageSize + 1;
                job.Log($"{pfx}Страница {pageNo}…");
                string listUrl = $"https://rule34.xxx/index.php?page=post&s=list&tags={Uri.EscapeDataString(tags)}&pid={pid}";

                List<string> ids;
                if (!forceWebView)
                {
                    var (directIds, blocked) = await TryFetchRule34ListDirectAsync(listUrl, o.Rule34CookieHeader, ct);
                    if (!blocked && directIds != null)
                    {
                        ids = directIds;
                    }
                    else
                    {
                        forceWebView = true;
                        ids = await Dispatcher.InvokeAsync(() => Rule34ListViaWebViewAsync(listUrl)).Task.Unwrap();
                    }
                }
                else
                {
                    ids = await Dispatcher.InvokeAsync(() => Rule34ListViaWebViewAsync(listUrl)).Task.Unwrap();
                }

                ct.ThrowIfCancellationRequested();
                if (ids.Count == 0)
                {
                    job.Log($"{pfx}Больше постов нет — поиск пройден до конца.");
                    return;
                }

                foreach (var id in ids)
                {
                    ct.ThrowIfCancellationRequested();
                    if (o.Limit > 0 && Volatile.Read(ref st.Saved) >= o.Limit) return;

                    bool more = await handle(id, pageNo, async () =>
                    {
                        await Task.Delay(200, ct);
                        string postUrl = $"https://rule34.xxx/index.php?page=post&s=view&id={id}";
                        string? img = null;
                        string tagStr = "";
                        IReadOnlyDictionary<string, TagCategory>? postCats = null;

                        if (!forceWebView)
                        {
                            var (directPost, blocked) = await TryFetchRule34PostDirectAsync(postUrl, o.Rule34CookieHeader, ct);
                            if (!blocked && !string.IsNullOrEmpty(directPost.Img))
                            {
                                (img, tagStr) = directPost;
                            }
                            else if (blocked)
                            {
                                forceWebView = true;
                            }
                        }

                        if (string.IsNullOrEmpty(img))
                        {
                            (img, tagStr, postCats) = await Dispatcher.InvokeAsync(() => Rule34PostViaWebViewAsync(postUrl)).Task.Unwrap();
                        }

                        long numId = long.TryParse(id, out var parsedId) ? parsedId : 0;
                        bool isVid = BooruApi.IsVideoUrl(img);
                        string? md5 = BooruApi.TryExtractMd5FromUrl(img);
                        return new BooruPost(numId, img, BooruApi.FormatSpaceSeparatedTags(tagStr), isVid, string.IsNullOrEmpty(img) && !isVid, md5, postCats);
                    });

                    _ = Dispatcher.InvokeAsync(() => UpdateSaverStats(st));
                    if (!more)
                    {
                        job.Log($"{pfx}Скачано заданное количество артов ({o.Limit}).");
                        return;
                    }
                }

                if (ids.Count < Rule34PageSize)
                {
                    job.Log($"{pfx}Это была последняя страница.");
                    return;
                }
                pid += Rule34PageSize;
                await Task.Delay(350, ct);
            }
        }

        private async Task<(string? Html, bool Blocked)> TryFetchRule34HtmlAsync(string url, string? cookieHeader, CancellationToken ct)
        {
            try
            {
                using var resp = await SendWithRetryAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Referrer = new Uri("https://rule34.xxx/");
                    req.Headers.TryAddWithoutValidation("User-Agent", _webViewUserAgent);
                    if (!string.IsNullOrEmpty(cookieHeader))
                        req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                    return req;
                }, ct);

                if (resp.StatusCode == HttpStatusCode.Forbidden)
                    return (null, Blocked: true);
                if (!resp.IsSuccessStatusCode)
                    return (null, Blocked: false);

                string html = await resp.Content.ReadAsStringAsync(ct);
                if (BooruApi.IsAntiBotChallengeHtml(html))
                    return (null, Blocked: true);

                return (html, Blocked: false);
            }
            catch (HttpRequestException)
            {
                return (null, Blocked: false);
            }
        }

        private async Task<(List<string>? Ids, bool Blocked)> TryFetchRule34ListDirectAsync(string url, string? cookieHeader, CancellationToken ct)
        {
            var (html, blocked) = await TryFetchRule34HtmlAsync(url, cookieHeader, ct);
            if (blocked || string.IsNullOrEmpty(html)) return (null, blocked);
            return (BooruApi.ParseRule34ListHtml(html), false);
        }

        private async Task<((string? Img, string Tags) Post, bool Blocked)> TryFetchRule34PostDirectAsync(string url, string? cookieHeader, CancellationToken ct)
        {
            var (html, blocked) = await TryFetchRule34HtmlAsync(url, cookieHeader, ct);
            if (blocked || string.IsNullOrEmpty(html)) return ((null, ""), blocked);
            return (BooruApi.ParseRule34PostHtml(html, url), false);
        }

        private void EnsureRule34Page()
        {
            if (SiteOf(WebView.Source?.ToString() ?? "") != "rule34")
                throw new InvalidOperationException(
                    "без API-ключей скачивание с rule34 идёт через вкладку браузера — оставьте слева открытым rule34.xxx или укажите User ID и API Key в «⚙ API»");
        }

        private async Task<List<string>> Rule34ListViaWebViewAsync(string url)
        {
            EnsureRule34Page();
            string script = "(async () => {" +
                $"const url = {JsonSerializer.Serialize(url)};" +
                "const r = await fetch(url, { credentials: 'include' });" +
                "if (!r.ok) throw new Error('страница поиска: HTTP ' + r.status);" +
                "const html = await r.text();" +
                "if (html.indexOf('Rule34.xxx CAPTCHA') !== -1) throw new Error('сайт запросил проверку в браузере (пройдите её во вкладке слева или укажите ключи в «⚙ API»)');" +
                "const doc = new DOMParser().parseFromString(html, 'text/html');" +
                "const ids = [], seen = {};" +
                "doc.querySelectorAll('.thumb a[href*=\"s=view\"], a[id^=\"p\"][href*=\"s=view\"]').forEach(a => {" +
                "  const m = /[?&]id=(\\d+)/.exec(a.getAttribute('href') || '');" +
                "  if (m && !seen[m[1]]) { seen[m[1]] = 1; ids.push(m[1]); }" +
                "});" +
                "return ids; })()";
            var value = await EvaluateInPageAsync(script);
            return value.EnumerateArray().Select(v => v.GetString() ?? "").Where(v => v.Length > 0).ToList();
        }

        private async Task<(string? Img, string Tags, IReadOnlyDictionary<string, TagCategory>? Cats)> Rule34PostViaWebViewAsync(string url)
        {
            EnsureRule34Page();
            string script = "(async () => {" + Rule34ExtractFn +
                $"const url = {JsonSerializer.Serialize(url)};" +
                "const r = await fetch(url, { credentials: 'include' });" +
                "if (!r.ok) throw new Error('страница поста: HTTP ' + r.status);" +
                "const html = await r.text();" +
                "if (html.indexOf('Rule34.xxx CAPTCHA') !== -1) throw new Error('сайт запросил проверку в браузере (пройдите её во вкладке слева или укажите ключи в «⚙ API»)');" +
                "const doc = new DOMParser().parseFromString(html, 'text/html');" +
                "return r34Extract(doc, url); })()";
            var v = await EvaluateInPageAsync(script);
            string img = v.TryGetProperty("img", out var i) ? i.GetString() ?? "" : "";
            string tags = v.TryGetProperty("tags", out var t) ? t.GetString() ?? "" : "";
            var cats = ParseDomExtractedCategories(v);
            if (cats != null) TagCategoryCache.Ingest(cats);
            return (img.Length > 0 ? img : null, tags, cats);
        }

        // ════════════════════════════════════════════════
        //  НАСТРОЙКИ ВКЛАДОК
        // ════════════════════════════════════════════════
        private JsonElement? _toolSettings;

        private object CaptureToolSettings() => new
        {
            saverBothSites = ChkSaverBothSites.IsChecked == true,
            saverDedup = ChkSaverDedup.IsChecked == true,
            saverSkipComics = ChkSaverSkipComics.IsChecked == true,
            saverSkipSketches = ChkSaverSkipSketches.IsChecked == true,
            saverFromCurrent = ChkSaverFromCurrent.IsChecked == true,
            saverSkipExisting = ChkSaverSkipExisting.IsChecked == true,
            saverLimit = TxtSaverLimit.Text.Trim(),
            loraEnabled = ChkLoraFilterEnabled.IsChecked == true,
            loraArtist = ChkLoraArtist.IsChecked == true,
            loraMeta = ChkLoraMeta.IsChecked == true,
            loraCopyright = ChkLoraCopyright.IsChecked == true,
            loraCharacter = ChkLoraCharacter.IsChecked == true,
            loraTaxonomy = ChkLoraTaxonomy.IsChecked == true,
            cleanerRecursive = ChkCleanerRecursive.IsChecked == true,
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

            ChkSaverBothSites.IsChecked = B("saverBothSites") ?? false;
            ChkSaverDedup.IsChecked = B("saverDedup") ?? true;
            ChkSaverSkipComics.IsChecked = B("saverSkipComics") ?? true;
            ChkSaverSkipSketches.IsChecked = B("saverSkipSketches") ?? false;
            ChkSaverFromCurrent.IsChecked = B("saverFromCurrent") ?? true;
            ChkSaverSkipExisting.IsChecked = B("saverSkipExisting") ?? true;
            TxtSaverLimit.Text = S("saverLimit") ?? "";

            ChkLoraFilterEnabled.IsChecked = B("loraEnabled") ?? true;
            ChkLoraArtist.IsChecked = B("loraArtist") ?? true;
            ChkLoraMeta.IsChecked = B("loraMeta") ?? true;
            ChkLoraCopyright.IsChecked = B("loraCopyright") ?? true;
            ChkLoraCharacter.IsChecked = B("loraCharacter") ?? true;
            ChkLoraTaxonomy.IsChecked = B("loraTaxonomy") ?? true;

            ChkCleanerRecursive.IsChecked = B("cleanerRecursive") ?? false;

            string suffix = S("mirrorSuffix") ?? "";
            TxtMirrorSuffix.Text = DatasetMirror.IsValidSuffix(suffix) ? suffix : DatasetMirror.DefaultSuffix;
            ChkMirrorRecursive.IsChecked = B("mirrorRecursive") ?? false;
            ChkMirrorSwap.IsChecked = B("mirrorSwap") ?? false;
        }
    }
}
