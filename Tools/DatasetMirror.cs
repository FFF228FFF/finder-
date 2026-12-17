using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ArtFinder.Tools
{
    // Расширяет датасет отзеркаленными по горизонтали копиями.
    // Индексирует целевую папку за один проход в памяти и обрабатывает изображения
    // параллельно пулом фоновых STA-потоков по числу ядер процессора.
    internal static class DatasetMirror
    {
        public static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff" };

        private static readonly HashSet<string> CaptionExts = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".caption", ".tags", ".json" };

        // В .json не лезем: это не теги, а произвольные метаданные
        private static readonly HashSet<string> SwappableExts = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".caption", ".tags" };

        public const string DefaultSuffix = "_flip";

        public sealed record Options(string Folder, string Suffix, bool Recursive, bool SwapLeftRight);

        public sealed class Result
        {
            public int Images, Captions, Swapped, Skipped, Errors, NoCaption;
        }

        private readonly record struct DirStemKey(string Dir, string Stem);

        private sealed class DirStemComparer : IEqualityComparer<DirStemKey>
        {
            public static readonly DirStemComparer Instance = new();
            public bool Equals(DirStemKey x, DirStemKey y) =>
                StringComparer.OrdinalIgnoreCase.Equals(x.Dir, y.Dir) &&
                StringComparer.OrdinalIgnoreCase.Equals(x.Stem, y.Stem);

            public int GetHashCode(DirStemKey obj) =>
                HashCode.Combine(
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Dir),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Stem));
        }

        public static bool IsValidSuffix(string s) =>
            s.Length > 0 && s.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

        public static Result Run(Options o, IJobReporter job)
        {
            if (!Directory.Exists(o.Folder))
                throw new DirectoryNotFoundException($"Папка не найдена: {o.Folder}");
            if (!IsValidSuffix(o.Suffix))
                throw new ArgumentException("Укажите корректный непустой суффикс (например _flip)");

            job.Token.ThrowIfCancellationRequested();

            // Один проход по файловой системе: сразу собираем индекс всех файлов, картинок и подписей
            var searchOpt = o.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            var existingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var imageStems = new HashSet<DirStemKey>(DirStemComparer.Instance);
            var captionsByKey = new Dictionary<DirStemKey, List<string>>(DirStemComparer.Instance);
            var images = new List<string>();

            foreach (var file in Directory.EnumerateFiles(o.Folder, "*", searchOpt))
            {
                job.Token.ThrowIfCancellationRequested();
                existingFiles.Add(file);

                string ext = Path.GetExtension(file);
                string dir = Path.GetDirectoryName(file) ?? o.Folder;
                string stem = Path.GetFileNameWithoutExtension(file);

                if (ImageExts.Contains(ext))
                {
                    images.Add(file);
                    imageStems.Add(new DirStemKey(dir, stem));
                }
                else if (CaptionExts.Contains(ext))
                {
                    var key = new DirStemKey(dir, stem);
                    if (!captionsByKey.TryGetValue(key, out var list))
                        captionsByKey[key] = list = new List<string>(2);
                    list.Add(file);
                }
            }

            images.Sort(StringComparer.OrdinalIgnoreCase);

            var r = new Result();
            int total = images.Count;
            job.Log($"Найдено изображений: {total}");
            if (total == 0)
            {
                job.Report(0, 0, "нет изображений");
                return r;
            }

            var queue = new ConcurrentQueue<int>(Enumerable.Range(0, total));
            // Резервируем целевые пути в потокобезопасном словаре (например, если рядом есть foo.webp и foo.png)
            var reservedTargets = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            int processed = 0;
            int workerCount = Math.Clamp(Environment.ProcessorCount, 1, Math.Min(8, total));
            Exception? fatalError = null;

            var workers = new Thread[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        while (!job.Token.IsCancellationRequested && queue.TryDequeue(out int idx))
                        {
                            ProcessSingleImage(idx, total, images[idx], o, existingFiles, imageStems,
                                               captionsByKey, reservedTargets, r, job, ref processed);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref fatalError, ex, null);
                    }
                })
                {
                    IsBackground = true,
                    Name = $"ArtFinder Mirror #{w + 1}"
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                workers[w] = thread;
            }

            foreach (var t in workers) t.Join();

            job.Token.ThrowIfCancellationRequested();
            if (fatalError != null) ExceptionDispatchInfo.Capture(fatalError).Throw();

            job.Log($"\nГотово. Создано изображений: {r.Images}, описаний: {r.Captions}" +
                    (o.SwapLeftRight ? $" (с заменой left↔right: {r.Swapped})" : "") +
                    $", пропущено (уже есть): {r.Skipped}, без описания: {r.NoCaption}, ошибок: {r.Errors}");
            return r;
        }

        private static void ProcessSingleImage(
            int index,
            int total,
            string img,
            Options o,
            HashSet<string> existingFiles,
            HashSet<DirStemKey> imageStems,
            Dictionary<DirStemKey, List<string>> captionsByKey,
            ConcurrentDictionary<string, byte> reservedTargets,
            Result r,
            IJobReporter job,
            ref int processed)
        {
            string dir = Path.GetDirectoryName(img)!;
            string stem = Path.GetFileNameWithoutExtension(img);
            string name = Path.GetFileName(img);

            try
            {
                // Уже отзеркаленные копии (повторный запуск) пропускаем за O(1) по индексу в памяти
                if (stem.EndsWith(o.Suffix, StringComparison.Ordinal))
                {
                    string baseStem = stem[..^o.Suffix.Length];
                    if (baseStem.Length > 0 && imageStems.Contains(new DirStemKey(dir, baseStem)))
                    {
                        Interlocked.Increment(ref r.Skipped);
                        return;
                    }
                }

                // WebP Windows умеет читать, но не записывать — копия сохраняется в PNG
                string ext = Path.GetExtension(img);
                string outExt = ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) ? ".png" : ext;
                string dst = Path.Combine(dir, stem + o.Suffix + outExt);

                if (existingFiles.Contains(dst) || !reservedTargets.TryAdd(dst, 0))
                {
                    Interlocked.Increment(ref r.Skipped);
                }
                else
                {
                    MirrorImage(img, dst);
                    Interlocked.Increment(ref r.Images);
                    job.Log($"[{index + 1}/{total}] {name} -> {Path.GetFileName(dst)}" +
                            (outExt != ext ? "  (WebP сохранён как PNG)" : ""));
                }

                if (captionsByKey.TryGetValue(new DirStemKey(dir, stem), out var caps) && caps.Count > 0)
                {
                    foreach (var cap in caps)
                    {
                        string capExt = Path.GetExtension(cap);
                        string cdst = Path.Combine(dir, stem + o.Suffix + capExt);
                        if (existingFiles.Contains(cdst) || !reservedTargets.TryAdd(cdst, 0))
                            continue;

                        if (o.SwapLeftRight && SwappableExts.Contains(capExt) && CopySwapped(cap, cdst))
                            Interlocked.Increment(ref r.Swapped);
                        else if (!File.Exists(cdst))
                            File.Copy(cap, cdst, overwrite: false);

                        Interlocked.Increment(ref r.Captions);
                    }
                }
                else
                {
                    Interlocked.Increment(ref r.NoCaption);
                    job.Log($"  ! нет файла-описания для {name}");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref r.Errors);
                string msg = ex is NotSupportedException or FileFormatException or System.Runtime.InteropServices.COMException
                    ? "не удалось прочитать изображение (файл повреждён или формат не поддерживается)"
                    : ex.Message;
                job.Log($"  ОШИБКА {name}: {msg}");
            }
            finally
            {
                int done = Interlocked.Increment(ref processed);
                job.Report(done, total, $"{done} из {total}");
            }
        }

        // ── Отражение картинки ──
        private static void MirrorImage(string src, string dst)
        {
            BitmapFrame frame;
            System.Collections.ObjectModel.ReadOnlyCollection<ColorContext>? icc = null;
            int orientation;

            using (var fs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
            {
                var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                frame = dec.Frames[0];
                orientation = ReadOrientation(frame);
                try { icc = frame.ColorContexts; } catch { /* у формата нет цветового профиля */ }
            }

            var tg = new TransformGroup();
            AddOrientation(tg, orientation);
            tg.Children.Add(new ScaleTransform(-1, 1));
            BitmapSource result = new TransformedBitmap(frame, tg);

            string ext = Path.GetExtension(dst).ToLowerInvariant();
            BitmapEncoder enc = ext switch
            {
                ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 95 },
                ".bmp" => new BmpBitmapEncoder(),
                ".tif" or ".tiff" => new TiffBitmapEncoder(),
                _ => new PngBitmapEncoder(),
            };
            if (enc is JpegBitmapEncoder &&
                result.Format != PixelFormats.Bgr24 && result.Format != PixelFormats.Gray8 &&
                result.Format != PixelFormats.Cmyk32 && result.Format != PixelFormats.Bgr32)
            {
                result = new FormatConvertedBitmap(result, PixelFormats.Bgr24, null, 0);
            }

            enc.Frames.Add(BitmapFrame.Create(result, null, null, icc));
            AtomicFile.Write(dst, fs => enc.Save(fs), overwrite: false);
        }

        private static int ReadOrientation(BitmapFrame frame)
        {
            if (frame.Metadata is not BitmapMetadata md) return 1;
            foreach (var q in new[] { "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}" })
            {
                try
                {
                    if (md.ContainsQuery(q) && md.GetQuery(q) is ushort v && v is >= 1 and <= 8) return v;
                }
                catch { /* запрос не поддерживается этим форматом */ }
            }
            return 1;
        }

        private static void AddOrientation(TransformGroup tg, int o)
        {
            switch (o)
            {
                case 2: tg.Children.Add(new ScaleTransform(-1, 1)); break;
                case 3: tg.Children.Add(new RotateTransform(180)); break;
                case 4: tg.Children.Add(new ScaleTransform(1, -1)); break;
                case 5: tg.Children.Add(new ScaleTransform(-1, 1)); tg.Children.Add(new RotateTransform(270)); break;
                case 6: tg.Children.Add(new RotateTransform(90)); break;
                case 7: tg.Children.Add(new ScaleTransform(-1, 1)); tg.Children.Add(new RotateTransform(90)); break;
                case 8: tg.Children.Add(new RotateTransform(270)); break;
            }
        }

        // ── left ↔ right в описании ──
        private static readonly Regex LeftRight =
            new(@"(?<![A-Za-z])(left|right)(?![A-Za-z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string SwapLeftRight(string text) => LeftRight.Replace(text, m =>
        {
            string w = m.Value;
            string swapped = w.Equals("left", StringComparison.OrdinalIgnoreCase) ? "right" : "left";
            if (w.All(char.IsUpper)) return swapped.ToUpperInvariant();
            if (char.IsUpper(w[0])) return char.ToUpperInvariant(swapped[0]) + swapped[1..];
            return swapped;
        });

        private static bool CopySwapped(string src, string dst)
        {
            var (text, _) = TextCodec.Decode(File.ReadAllBytes(src));
            string swapped = SwapLeftRight(text);
            if (swapped == text) return false;
            AtomicFile.WriteBytes(dst, TextCodec.Utf8NoBom.GetBytes(swapped), overwrite: false);
            return true;
        }
    }
}
