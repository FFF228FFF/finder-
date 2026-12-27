using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ArtFinder.Tools
{
    /// <summary>
    /// Автоматическая кросс-сайтовая дедупликация датасета (e621 + rule34 + локальные файлы с любыми ID/именами).
    ///
    /// Три уровня проверки:
    ///   1. Предпроверка ДО скачивания по известному MD5 файла из API/URL и каноническому хешу тегов.
    ///   2. Точная проверка байтового MD5 скачанного файла (ловит 100% идентичные файлы даже с разными ID и именами).
    ///   3. Перцептивно-теговая проверка (64-битный визуальный dHash изображения + совпадение канонического хеша
    ///      или ядра тегов/автора) — ловит один и тот же арт, пережатый между PNG и JPEG на разных сайтах,
    ///      не отбрасывая при этом разные страницы одного комикса или существенные alt-версии с другими тегами.
    /// </summary>
    internal sealed class DatasetDeduplicator : IDisposable
    {
        // Максимальное расстояние Хэмминга (из 64 бит dHash), при котором два кадра считаются визуально одним изображением
        private const int MaxVisualHammingDistance = 4;
        // Минимальная доля совпадения канонических тегов для признания визуально идентичной пережатой картинки дубликатом
        private const double MinTagOverlapForVisualMatch = 0.65;

        // Технические мета-теги сайтов, которые часто отличаются у одного и того же арта на e621 и rule34
        private static readonly HashSet<string> IgnoredMetaTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "hi res", "absurd res", "superabsurd res", "low res", "thumbnail",
            "digital media (artwork)", "digital painting (artwork)", "digital drawing (artwork)",
            "conditional dnp", "avoid posting", "tagme", "check myother",
            "2018", "2019", "2020", "2021", "2022", "2023", "2024", "2025", "2026", "2027", "2028"
        };

        private static readonly Regex WhitespaceOrUnderscoreRegex = new(@"[\s_]+", RegexOptions.Compiled);

        private static readonly string CacheFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ArtFinder", "dedup-index.json");

        public sealed record TagSignature(string Sha256Hex, uint[] SortedTokens)
        {
            public bool IsEmpty => SortedTokens.Length == 0;
        }

        private sealed record Entry(
            string SourceLabel,
            string ImageMd5,
            ulong? VisualDHash,
            TagSignature Tags);

        private sealed record CachedDiskHash(
            long Size,
            long LastWriteUtcTicks,
            string Md5,
            ulong? DHash);

        private readonly object _gate = new();
        private readonly Dictionary<string, Entry> _byMd5 = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<Entry>> _byTagHash = new(StringComparer.Ordinal);
        private readonly List<Entry> _visualEntries = new();

        // Фоновый STA-воркер для расчёта визуального dHash скачанных файлов без нагрузки на UI-поток
        private Channel<(string FilePath, TaskCompletionSource<ulong?> Tcs)>? _dhashChannel;
        private Thread? _dhashWorker;

        public Task<ulong?> ComputeVisualDHashAsync(string filePath)
        {
            Channel<(string FilePath, TaskCompletionSource<ulong?> Tcs)> ch;
            lock (_gate)
            {
                if (_dhashChannel == null)
                {
                    _dhashChannel = Channel.CreateUnbounded<(string, TaskCompletionSource<ulong?>)>();
                    var localCh = _dhashChannel;
                    _dhashWorker = new Thread(() =>
                    {
                        while (localCh.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                        {
                            while (localCh.Reader.TryRead(out var item))
                            {
                                item.Tcs.TrySetResult(TryComputeVisualDHashFromFile(item.FilePath));
                            }
                        }
                    })
                    {
                        IsBackground = true,
                        Name = "ArtFinder dHash STA Worker"
                    };
                    _dhashWorker.SetApartmentState(ApartmentState.STA);
                    _dhashWorker.Start();
                }
                ch = _dhashChannel;
            }

            var tcs = new TaskCompletionSource<ulong?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!ch.Writer.TryWrite((filePath, tcs)))
                tcs.TrySetResult(null);
            return tcs.Task;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _dhashChannel?.Writer.TryComplete();
                _dhashChannel = null;
            }
        }

        public int IndexedCount
        {
            get { lock (_gate) return _byMd5.Count; }
        }

        // ════════════════════════════════════════════════════════════════
        //  КАНОНИЧЕСКАЯ КОНТРОЛЬНАЯ СУММА ТЕГОВ
        // ════════════════════════════════════════════════════════════════
        public static TagSignature ComputeTagSignatureFromBooruTags(string rawBooruTags, string? mainTagToIgnore = null)
        {
            if (string.IsNullOrWhiteSpace(rawBooruTags))
                return new TagSignature("", Array.Empty<uint>());

            var parts = rawBooruTags.Contains("\n\n", StringComparison.Ordinal)
                ? rawBooruTags.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                : rawBooruTags.Split(',', StringSplitOptions.RemoveEmptyEntries);

            return BuildSignature(parts, mainTagToIgnore);
        }

        public static TagSignature ComputeTagSignatureFromCaptionText(string captionText, string? mainTagToIgnore = null)
        {
            if (string.IsNullOrWhiteSpace(captionText))
                return new TagSignature("", Array.Empty<uint>());

            // Поддерживаем и формат Civitai через запятую, и старый формат через перевод строки
            IEnumerable<string> parts = captionText.Contains(',')
                ? captionText.Split(',', StringSplitOptions.RemoveEmptyEntries)
                : captionText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            return BuildSignature(parts, mainTagToIgnore);
        }

        private static TagSignature BuildSignature(IEnumerable<string> rawTags, string? mainTagToIgnore)
        {
            var ignoreSet = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(mainTagToIgnore))
            {
                foreach (var mt in mainTagToIgnore.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    string normMain = NormalizeSingleTag(mt);
                    if (normMain.Length > 0) ignoreSet.Add(normMain);
                }
            }

            var canonical = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var raw in rawTags)
            {
                string t = NormalizeSingleTag(raw);
                if (t.Length == 0 || ignoreSet.Contains(t) || IgnoredMetaTags.Contains(t))
                    continue;
                if (seen.Add(t))
                    canonical.Add(t);
            }

            if (canonical.Count == 0)
                return new TagSignature("", Array.Empty<uint>());

            canonical.Sort(StringComparer.Ordinal);

            string joined = string.Join('\n', canonical);
            string sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined))).ToLowerInvariant();

            var tokens = new uint[canonical.Count];
            for (int i = 0; i < canonical.Count; i++)
                tokens[i] = Fnv1a32(canonical[i]);
            Array.Sort(tokens);

            return new TagSignature(sha256, tokens);
        }

        private static string NormalizeSingleTag(string raw) =>
            WhitespaceOrUnderscoreRegex.Replace(raw.Trim(), " ").ToLowerInvariant();

        private static uint Fnv1a32(string s)
        {
            uint hash = 2166136261u;
            foreach (char c in s)
            {
                hash ^= c;
                hash *= 16777619u;
            }
            return hash;
        }

        public static double ComputeTagOverlap(TagSignature a, TagSignature b)
        {
            if (a.IsEmpty || b.IsEmpty) return 0;
            if (string.Equals(a.Sha256Hex, b.Sha256Hex, StringComparison.Ordinal)) return 1.0;

            uint[] ta = a.SortedTokens;
            uint[] tb = b.SortedTokens;
            int i = 0, j = 0, common = 0;
            while (i < ta.Length && j < tb.Length)
            {
                if (ta[i] == tb[j])
                {
                    common++;
                    i++;
                    j++;
                }
                else if (ta[i] < tb[j]) i++;
                else j++;
            }

            int minLen = Math.Min(ta.Length, tb.Length);
            return minLen > 0 ? (double)common / minLen : 0;
        }

        // ════════════════════════════════════════════════════════════════
        //  ХЕШИ ИЗОБРАЖЕНИЯ (MD5 БАЙТОВ + 64-БИТНЫЙ ВИЗУАЛЬНЫЙ DHASH)
        // ════════════════════════════════════════════════════════════════
        public static string ComputeMd5Hex(byte[] bytes) =>
            Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();

        public static string ComputeFileMd5Hex(string filePath)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            return Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();
        }

        /// <summary>
        /// Вычисляет 64-битный градиентный перцептивный хеш (dHash 9x8 яркости).
        /// Устойчив к пережатию PNG ↔ JPEG и изменению разрешения.
        /// Вызывается в STA-потоке или через пул индексации; при неподдерживаемом формате возвращает null.
        /// </summary>
        public static ulong? TryComputeVisualDHashFromBytes(byte[] imageBytes)
        {
            try
            {
                using var mem = new MemoryStream(imageBytes, writable: false);
                return ComputeDHashCore(mem);
            }
            catch
            {
                return null;
            }
        }

        public static ulong? TryComputeVisualDHashFromFile(string filePath)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                return ComputeDHashCore(fs);
            }
            catch
            {
                return null;
            }
        }

        private static ulong? ComputeDHashCore(Stream stream)
        {
            var dec = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            BitmapSource src = dec.Frames[0];
            if (src.PixelWidth < 2 || src.PixelHeight < 2) return null;

            // Масштабируем до сетки 9x8 и переводим в 8-битную яркость Gray8
            double sx = 9.0 / src.PixelWidth;
            double sy = 8.0 / src.PixelHeight;
            var scaled = new TransformedBitmap(src, new ScaleTransform(sx, sy));
            var gray = new FormatConvertedBitmap(scaled, PixelFormats.Gray8, null, 0);

            byte[] pixels = new byte[9 * 8];
            gray.CopyPixels(pixels, stride: 9, offset: 0);

            ulong hash = 0;
            int bit = 0;
            for (int y = 0; y < 8; y++)
            {
                int row = y * 9;
                for (int x = 0; x < 8; x++)
                {
                    if (pixels[row + x] > pixels[row + x + 1])
                        hash |= 1UL << bit;
                    bit++;
                }
            }
            return hash;
        }

        public static int HammingDistance(ulong a, ulong b) =>
            BitOperations.PopCount(a ^ b);

        // ════════════════════════════════════════════════════════════════
        //  ИНДЕКСАЦИЯ СУЩЕСТВУЮЩЕЙ ПАПКИ ДАТАСЕТА (С КЕШЕМ В %APPDATA%)
        // ════════════════════════════════════════════════════════════════
        public int IndexExistingFolder(string folder, string? mainTag, string mirrorSuffix, CancellationToken ct)
        {
            if (!Directory.Exists(folder)) return 0;

            var diskCache = LoadDiskCache();
            var updatedCache = new ConcurrentDictionary<string, CachedDiskHash>(diskCache, StringComparer.OrdinalIgnoreCase);
            bool cacheDirty = false;

            var allFiles = Directory.EnumerateFiles(folder).ToList();
            var captionByStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var imageFiles = new List<string>();

            foreach (var f in allFiles)
            {
                ct.ThrowIfCancellationRequested();
                string ext = Path.GetExtension(f);
                string stem = Path.GetFileNameWithoutExtension(f);

                // Пропускаем отзеркаленные копии _flip, чтобы они не дублировали индекс оригиналов
                if (!string.IsNullOrEmpty(mirrorSuffix) &&
                    stem.EndsWith(mirrorSuffix, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (DatasetMirror.ImageExts.Contains(ext))
                {
                    imageFiles.Add(f);
                }
                else if (ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".caption", StringComparison.OrdinalIgnoreCase))
                {
                    captionByStem[stem] = f;
                }
            }

            if (imageFiles.Count == 0) return 0;

            var queue = new ConcurrentQueue<string>(imageFiles);
            int workerCount = Math.Clamp(Environment.ProcessorCount, 1, Math.Min(6, imageFiles.Count));
            var workers = new Thread[workerCount];

            for (int w = 0; w < workerCount; w++)
            {
                var thread = new Thread(() =>
                {
                    while (!ct.IsCancellationRequested && queue.TryDequeue(out string? imgPath))
                    {
                        try
                        {
                            var fi = new FileInfo(imgPath);
                            if (!fi.Exists) continue;

                            string md5;
                            ulong? dhash;
                            if (updatedCache.TryGetValue(imgPath, out var cached) &&
                                cached.Size == fi.Length &&
                                cached.LastWriteUtcTicks == fi.LastWriteTimeUtc.Ticks &&
                                !string.IsNullOrEmpty(cached.Md5))
                            {
                                md5 = cached.Md5;
                                dhash = cached.DHash;
                            }
                            else
                            {
                                md5 = ComputeFileMd5Hex(imgPath);
                                dhash = TryComputeVisualDHashFromFile(imgPath);
                                updatedCache[imgPath] = new CachedDiskHash(fi.Length, fi.LastWriteTimeUtc.Ticks, md5, dhash);
                                Volatile.Write(ref cacheDirty, true);
                            }

                            string stem = Path.GetFileNameWithoutExtension(imgPath);
                            TagSignature tagSig = new("", Array.Empty<uint>());
                            if (captionByStem.TryGetValue(stem, out string? capPath) && File.Exists(capPath))
                            {
                                var (txt, _) = TextCodec.Decode(File.ReadAllBytes(capPath));
                                tagSig = ComputeTagSignatureFromCaptionText(txt, mainTag);
                            }

                            RegisterInternal(Path.GetFileName(imgPath), md5, dhash, tagSig);
                        }
                        catch
                        {
                            // Повреждённый локальный файл не должен срывать скачивание новых артов
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = $"ArtFinder Dedup Indexer #{w + 1}"
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                workers[w] = thread;
            }

            foreach (var t in workers) t.Join();
            ct.ThrowIfCancellationRequested();

            if (cacheDirty) SaveDiskCache(updatedCache);
            return IndexedCount;
        }

        // ════════════════════════════════════════════════════════════════
        //  ПРОВЕРКА И АТОМАРНАЯ РЕГИСТРАЦИЯ ПРИ СКАЧИВАНИИ
        // ════════════════════════════════════════════════════════════════

        /// <summary>
        /// Быстрая предпроверка ДО скачивания картинки по сети (по известному MD5 из API/URL).
        /// Возвращает описание найденного дубликата или null, если арт уникален.
        /// </summary>
        public string? CheckDuplicateBeforeDownload(string? knownImageMd5, TagSignature tags)
        {
            if (string.IsNullOrWhiteSpace(knownImageMd5))
                return null;

            lock (_gate)
            {
                if (_byMd5.TryGetValue(knownImageMd5, out var existing))
                {
                    bool sameTags = !tags.IsEmpty && !existing.Tags.IsEmpty &&
                                    string.Equals(tags.Sha256Hex, existing.Tags.Sha256Hex, StringComparison.Ordinal);
                    return sameTags
                        ? $"совпали хеш картинки и хеш тегов с «{existing.SourceLabel}»"
                        : $"совпал MD5 изображения с «{existing.SourceLabel}»";
                }
            }
            return null;
        }

        /// <summary>
        /// Атомарно проверяет только что скачанный файл по MD5 байтов, визуальному dHash и контрольной сумме тегов.
        /// Если изображение уникально — сразу регистрирует его в индексе (защита от гонок при параллельной закачке e621 + rule34)
        /// и возвращает null. Если дубликат — возвращает причину совпадения.
        /// </summary>
        public string? TryRegisterOrFindDuplicate(
            string sourceLabel,
            string imageMd5,
            ulong? visualDHash,
            TagSignature tags)
        {
            lock (_gate)
            {
                // 1. Точное совпадение контрольной суммы байтов изображения
                if (_byMd5.TryGetValue(imageMd5, out var exact))
                {
                    bool sameTags = !tags.IsEmpty && !exact.Tags.IsEmpty &&
                                    string.Equals(tags.Sha256Hex, exact.Tags.Sha256Hex, StringComparison.Ordinal);
                    return sameTags
                        ? $"совпали хеш картинки и тегов с «{exact.SourceLabel}»"
                        : $"совпал MD5 изображения с «{exact.SourceLabel}»";
                }

                // 2. Пережатый межсайтовый дубликат (разный ID и формат файла PNG/JPG,
                //    но визуально тот же кадр dHash И совпадает контрольная сумма/ядро тегов и автора)
                if (visualDHash is { } vh && !tags.IsEmpty)
                {
                    // Быстрый путь: точное совпадение контрольной суммы тегов
                    if (_byTagHash.TryGetValue(tags.Sha256Hex, out var sameTagEntries))
                    {
                        foreach (var cand in sameTagEntries)
                        {
                            if (cand.VisualDHash is { } cvh && HammingDistance(vh, cvh) <= MaxVisualHammingDistance)
                                return $"совпали визуальный хеш картинки и контрольная сумма тегов с «{cand.SourceLabel}»";
                        }
                    }

                    // Расширенный путь: визуально идентичный кадр + высокое пересечение тегов (>= 65%)
                    foreach (var cand in _visualEntries)
                    {
                        if (cand.VisualDHash is not { } cvh || cand.Tags.IsEmpty) continue;
                        if (HammingDistance(vh, cvh) <= MaxVisualHammingDistance)
                        {
                            double overlap = ComputeTagOverlap(tags, cand.Tags);
                            if (overlap >= MinTagOverlapForVisualMatch)
                                return $"совпали визуальный хеш картинки и теги ({overlap:P0}) с «{cand.SourceLabel}»";
                        }
                    }
                }

                RegisterNoLock(sourceLabel, imageMd5, visualDHash, tags);
                return null;
            }
        }

        private void RegisterInternal(string sourceLabel, string imageMd5, ulong? visualDHash, TagSignature tags)
        {
            lock (_gate) RegisterNoLock(sourceLabel, imageMd5, visualDHash, tags);
        }

        private void RegisterNoLock(string sourceLabel, string imageMd5, ulong? visualDHash, TagSignature tags)
        {
            if (string.IsNullOrEmpty(imageMd5) || _byMd5.ContainsKey(imageMd5)) return;

            var entry = new Entry(sourceLabel, imageMd5, visualDHash, tags);
            _byMd5[imageMd5] = entry;

            if (!tags.IsEmpty)
            {
                if (!_byTagHash.TryGetValue(tags.Sha256Hex, out var list))
                    _byTagHash[tags.Sha256Hex] = list = new List<Entry>(1);
                list.Add(entry);
            }

            if (visualDHash.HasValue)
                _visualEntries.Add(entry);
        }

        private static Dictionary<string, CachedDiskHash> LoadDiskCache()
        {
            var result = new Dictionary<string, CachedDiskHash>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(CacheFilePath)) return result;
                var loaded = JsonSerializer.Deserialize<Dictionary<string, CachedDiskHash>>(File.ReadAllText(CacheFilePath));
                if (loaded != null)
                {
                    foreach (var kv in loaded) result[kv.Key] = kv.Value;
                }
            }
            catch { }
            return result;
        }

        private static void SaveDiskCache(ConcurrentDictionary<string, CachedDiskHash> cache)
        {
            try
            {
                var dict = cache.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                string json = JsonSerializer.Serialize(dict);
                AtomicFile.WriteBytes(CacheFilePath, TextCodec.Utf8NoBom.GetBytes(json), overwrite: true);
            }
            catch { }
        }
    }
}
