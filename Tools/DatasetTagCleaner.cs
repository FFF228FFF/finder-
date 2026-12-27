using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ArtFinder.Tools
{
    /// <summary>
    /// Частотный анализатор и пакетный очиститель .txt-описаний готового датасета:
    /// помогает в пару кликов найти и вырезать «постоянные» черты внешности персонажа (> 65–70 %),
    /// чтобы они запекались в триггерворд, а также дочистить старые датасеты LoRA-фильтром.
    /// </summary>
    internal static class DatasetTagCleaner
    {
        // Сюжетные/структурные теги, которые часто встречаются (> 70 %), но описывают сцену/состав кадра,
        // поэтому кнопка «Отметить внешность > 70 %» не выделяет их автоматически (пользователь может отметить вручную).
        private static readonly HashSet<string> SceneAndCountTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "solo", "duo", "trio", "group", "crowd", "1girl", "1boy", "2girls", "2boys", "multiple girls", "multiple boys",
            "nude", "naked", "clothed", "clothing", "fully clothed", "partially clothed", "topless", "bottomless",
            "looking at viewer", "looking away", "looking back", "smile", "open mouth", "blush",
            "standing", "sitting", "lying", "kneeling", "simple background", "white background", "transparent background",
            "indoors", "outdoors", "day", "night"
        };

        public sealed record TagFrequencyItem(
            string Tag,
            int Count,
            int TotalFiles,
            double Ratio,
            bool IsSceneOrCountTag)
        {
            public int Percent => TotalFiles > 0 ? (int)Math.Round(Ratio * 100.0) : 0;
        }

        public sealed record AnalysisResult(
            int TotalFiles,
            List<TagFrequencyItem> Tags,
            HashSet<string> AllUniqueTags);

        public sealed record CleanOptions(
            string Folder,
            bool Recursive,
            string MainTag,
            LoraFilterOptions LoraFilter,
            HashSet<string> CustomTagsToRemove);

        public sealed class CleanResult
        {
            public int TotalFiles, UpdatedFiles, UnchangedFiles, RemovedTagInstances, Errors;
        }

        public static List<string> SplitCaptionTags(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new List<string>();
            IEnumerable<string> raw = text.Contains(',')
                ? text.Split(',', StringSplitOptions.RemoveEmptyEntries)
                : text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            var list = new List<string>();
            foreach (var r in raw)
            {
                string norm = LoraTagFilter.NormalizeSpaces(r);
                if (norm.Length > 0) list.Add(norm);
            }
            return list;
        }

        private static HashSet<string> ParseMainTriggerSet(string? mainTag)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(mainTag)) return set;
            foreach (var part in mainTag.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string norm = LoraTagFilter.NormalizeSpaces(part);
                if (norm.Length > 0) set.Add(norm);
            }
            return set;
        }

        public static AnalysisResult AnalyzeFolder(string folder, string? mainTag, bool recursive)
        {
            if (!Directory.Exists(folder))
                throw new DirectoryNotFoundException($"Папка не найдена: {folder}");

            var triggers = ParseMainTriggerSet(mainTag);
            var searchOpt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            var txtFiles = Directory.EnumerateFiles(folder, "*.txt", searchOpt).ToList();

            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var allUnique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int validFiles = 0;

            foreach (var file in txtFiles)
            {
                try
                {
                    var (text, _) = TextCodec.Decode(File.ReadAllBytes(file));
                    var tags = SplitCaptionTags(text);
                    validFiles++;

                    var seenInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var t in tags)
                    {
                        if (triggers.Contains(t)) continue;
                        allUnique.Add(t);
                        if (seenInFile.Add(t))
                        {
                            counts[t] = counts.TryGetValue(t, out int c) ? c + 1 : 1;
                        }
                    }
                }
                catch { }
            }

            var items = counts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new TagFrequencyItem(
                    kv.Key,
                    kv.Value,
                    validFiles,
                    validFiles > 0 ? (double)kv.Value / validFiles : 0,
                    SceneAndCountTags.Contains(kv.Key)))
                .ToList();

            return new AnalysisResult(validFiles, items, allUnique);
        }

        public static CleanResult CleanFolder(CleanOptions o, IJobReporter job)
        {
            if (!Directory.Exists(o.Folder))
                throw new DirectoryNotFoundException($"Папка не найдена: {o.Folder}");

            var triggers = ParseMainTriggerSet(o.MainTag);
            var searchOpt = o.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            var txtFiles = Directory.EnumerateFiles(o.Folder, "*.txt", searchOpt)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var res = new CleanResult { TotalFiles = txtFiles.Count };
            job.Log($"Найдено файлов описаний (.txt): {txtFiles.Count}");

            for (int i = 0; i < txtFiles.Count; i++)
            {
                job.Token.ThrowIfCancellationRequested();
                string path = txtFiles[i];
                try
                {
                    var (originalText, _) = TextCodec.Decode(File.ReadAllBytes(path));
                    var rawTags = SplitCaptionTags(originalText)
                        .Where(t => !triggers.Contains(t))
                        .ToList();

                    var (afterLora, removedByLora) = LoraTagFilter.CleanTagSequence(rawTags, o.LoraFilter);

                    int removedCustom = 0;
                    List<string> finalTags;
                    if (o.CustomTagsToRemove.Count > 0)
                    {
                        finalTags = new List<string>(afterLora.Count);
                        foreach (var t in afterLora)
                        {
                            if (o.CustomTagsToRemove.Contains(t)) removedCustom++;
                            else finalTags.Add(t);
                        }
                    }
                    else
                    {
                        finalTags = afterLora;
                    }

                    string newCaption = Caption.Build(o.MainTag, finalTags);
                    int removedHere = removedByLora.Count + removedCustom;

                    if (!string.Equals(originalText.Trim(), newCaption, StringComparison.Ordinal))
                    {
                        AtomicFile.WriteBytes(path, TextCodec.Utf8NoBom.GetBytes(newCaption), overwrite: true);
                        res.UpdatedFiles++;
                        res.RemovedTagInstances += removedHere;
                    }
                    else
                    {
                        res.UnchangedFiles++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    res.Errors++;
                    job.Log($"  ОШИБКА {Path.GetFileName(path)}: {ex.Message}");
                }
                finally
                {
                    job.Report(i + 1, txtFiles.Count, $"{i + 1} из {txtFiles.Count}");
                }
            }

            job.Log($"\nГотово. Обновлено .txt: {res.UpdatedFiles}, без изменений: {res.UnchangedFiles}, " +
                    $"удалено вхождений тегов: {res.RemovedTagInstances}, ошибок: {res.Errors}");
            return res;
        }
    }
}
