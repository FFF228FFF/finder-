using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ArtFinder.Tools
{
    internal enum TagCategory
    {
        Unknown = -1,
        General = 0,
        Artist = 1,
        Contributor = 2,
        Copyright = 3,
        Character = 4,
        Species = 5,
        Invalid = 6,
        Meta = 7,
        Lore = 8
    }

    internal sealed record LoraFilterOptions(
        bool Enabled = true,
        bool StripArtistAndCredits = true,
        bool StripMetaAndQuality = true,
        bool StripCopyright = true,
        bool StripCharacterNames = true,
        bool CollapseTextNoise = true,
        bool CollapseSpeciesTaxonomy = true)
    {
        public static readonly LoraFilterOptions Default = new();
    }

    internal sealed record SaverPostFilterOptions(
        bool SkipComicsAndSpeechBubbles = false,
        bool SkipSketchesMonochrome3D = false);

    /// <summary>
    /// Локальный потокобезопасный кеш категорий тегов (artist / copyright / character / species / meta),
    /// пополняемый из e621 (/tags.json), rule34 API (fields=tag_info) и DOM страниц.
    /// </summary>
    internal static class TagCategoryCache
    {
        private static readonly string CachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ArtFinder", "tag-categories.json");

        private static readonly ConcurrentDictionary<string, TagCategory> Map = new(StringComparer.OrdinalIgnoreCase);
        private static int _loaded;
        private static int _dirtyCount;

        public static string NormalizeKey(string tag) =>
            Regex.Replace(tag.Trim(), @"\s+", "_").ToLowerInvariant();

        private static void EnsureLoaded()
        {
            if (Interlocked.CompareExchange(ref _loaded, 1, 0) != 0) return;
            try
            {
                if (!File.Exists(CachePath)) return;
                var data = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(CachePath));
                if (data == null) return;
                foreach (var kv in data)
                    Map[kv.Key] = (TagCategory)kv.Value;
            }
            catch { }
        }

        public static TagCategory Get(string tag)
        {
            EnsureLoaded();
            string key = NormalizeKey(tag);
            return Map.TryGetValue(key, out var cat) ? cat : TagCategory.Unknown;
        }

        public static void Ingest(IReadOnlyDictionary<string, TagCategory>? categories)
        {
            if (categories == null || categories.Count == 0) return;
            EnsureLoaded();
            int added = 0;
            foreach (var kv in categories)
            {
                if (kv.Value == TagCategory.Unknown) continue;
                string key = NormalizeKey(kv.Key);
                if (key.Length == 0) continue;
                if (!Map.TryGetValue(key, out var old) || old != kv.Value)
                {
                    Map[key] = kv.Value;
                    added++;
                }
            }
            if (added > 0 && Interlocked.Add(ref _dirtyCount, added) >= 50)
            {
                SaveToDisk();
            }
        }

        public static void SaveToDisk()
        {
            EnsureLoaded();
            Interlocked.Exchange(ref _dirtyCount, 0);
            try
            {
                var serializable = Map.ToDictionary(kv => kv.Key, kv => (int)kv.Value, StringComparer.OrdinalIgnoreCase);
                string json = JsonSerializer.Serialize(serializable);
                AtomicFile.WriteBytes(CachePath, TextCodec.Utf8NoBom.GetBytes(json), overwrite: true);
            }
            catch { }
        }

        /// <summary>
        /// Пакетно подгружает категории неизвестных тегов через e621.net/tags.json?search[name]=...
        /// </summary>
        public static async Task ResolveMissingFromE621Async(
            HttpClient http,
            IEnumerable<string> rawTags,
            string userAgent,
            CancellationToken ct = default)
        {
            EnsureLoaded();
            var missing = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var t in rawTags)
            {
                string key = NormalizeKey(t);
                // Запятые в search[name] являются разделителем списка в e621, такие редкие теги пропускаем
                if (key.Length == 0 || key.Contains(',') || Map.ContainsKey(key) || !seen.Add(key))
                    continue;
                missing.Add(key);
            }

            if (missing.Count == 0) return;

            // Формируем чанки до ~180 тегов и до ~1600 символов URL
            int idx = 0;
            bool anyFetched = false;
            while (idx < missing.Count)
            {
                ct.ThrowIfCancellationRequested();
                var batch = new List<string>();
                int charLen = 0;
                while (idx < missing.Count && batch.Count < 180)
                {
                    string encoded = Uri.EscapeDataString(missing[idx]);
                    if (batch.Count > 0 && charLen + encoded.Length > 1600) break;
                    batch.Add(missing[idx]);
                    charLen += encoded.Length + 3;
                    idx++;
                }

                string namesParam = Uri.EscapeDataString(string.Join(',', batch));
                string url = $"https://e621.net/tags.json?limit=320&search[hide_empty]=false&search[name]={namesParam}";
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                    using var resp = await http.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode) break;

                    string json = await resp.Content.ReadAsStringAsync(ct);
                    var resolved = ParseE621TagsEndpoint(json);
                    foreach (var kv in resolved)
                        Map[kv.Key] = kv.Value;

                    // Теги, которых сервер не вернул в списке, помечаем как General, чтобы не запрашивать повторно
                    foreach (var asked in batch)
                        Map.TryAdd(asked, TagCategory.General);

                    anyFetched = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    break;
                }
            }

            if (anyFetched) SaveToDisk();
        }

        public static Dictionary<string, TagCategory> ParseE621TagsEndpoint(string json)
        {
            var res = new Dictionary<string, TagCategory>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(json)) return res;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return res;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("name", out var np) || np.ValueKind != JsonValueKind.String) continue;
                if (!item.TryGetProperty("category", out var cp) || !cp.TryGetInt32(out int catId)) continue;

                string? name = np.GetString();
                if (string.IsNullOrWhiteSpace(name)) continue;

                TagCategory cat = catId switch
                {
                    0 => TagCategory.General,
                    1 => TagCategory.Artist,
                    2 => TagCategory.Contributor,
                    3 => TagCategory.Copyright,
                    4 => TagCategory.Character,
                    5 => TagCategory.Species,
                    6 => TagCategory.Invalid,
                    7 => TagCategory.Meta,
                    8 => TagCategory.Lore,
                    _ => TagCategory.General
                };
                res[NormalizeKey(name)] = cat;
            }
            return res;
        }
    }

    /// <summary>
    /// Фильтрация мусорных тегов и постов для подготовки датасетов персонажей (NoobAI / Illustrious / SDXL).
    /// Без цензурных стоп-листов Civitai.
    /// </summary>
    internal static class LoraTagFilter
    {
        private static readonly Regex SpaceNormRegex = new(@"[\s_]+", RegexOptions.Compiled);
        private static readonly Regex YearTagRegex = new(@"^(19[7-9]\d|20[0-3]\d)$", RegexOptions.Compiled);
        private static readonly Regex RatioTagRegex = new(@"^\d{1,2}:\d{1,2}$", RegexOptions.Compiled);

        // 1. Авторы, подписи, вотермарки, ссылки и донатные площадки
        private static readonly HashSet<string> CreditAndWatermarkTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "watermark", "watermarked", "signature", "signed", "artist name", "character name",
            "copyright name", "web address", "url", "qr code", "patreon", "patreon logo",
            "patreon username", "subscribestar", "subscribestar logo", "ko-fi", "fanbox",
            "pixiv fanbox", "gumroad", "boosty", "onlyfans", "twitter username", "twitter logo",
            "x logo", "furaffinity", "deviantart", "pixiv id", "tumblr", "bluesky",
            "commission", "commissioned", "ych", "your character here", "art trade", "request",
            "gift art", "adoptable", "conditional dnp", "avoid posting", "sound warning"
        };

        // 2. Мета-теги разрешения, субъективного качества и софта
        private static readonly HashSet<string> MetaAndQualityTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "hi res", "highres", "high res", "absurd res", "absurdres", "superabsurd res",
            "incredibly absurdres", "low res", "lowres", "thumbnail", "wallpaper",
            "masterpiece", "best quality", "amazing quality", "great quality", "high quality",
            "good quality", "normal quality", "worst quality", "bad quality", "very aesthetic",
            "very awa", "aesthetic", "detailed", "ultra detailed", "highly detailed",
            "digital media (artwork)", "digital drawing (artwork)", "digital painting (artwork)",
            "digital art", "traditional media (artwork)", "microsoft paint (artwork)",
            "ms paint (artwork)", "photoshop (artwork)", "clip studio paint (artwork)",
            "procreate (artwork)", "krita (artwork)", "paint tool sai (artwork)", "sai (artwork)",
            "medibang paint (artwork)", "ibispaint (artwork)",
            "tagme", "check myother", "source request", "artist request", "what", "idiot"
        };

        // 3. Текстовый мета-шум (удаляется полностью) и языковые теги текста (схлопываются в "text")
        private static readonly HashSet<string> TextMetaNoiseTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "english description", "spanish description", "japanese description", "russian description",
            "translation request", "check translation", "translated", "partially translated",
            "poorly translated", "hard translated", "commentary", "artist commentary",
            "english commentary", "japanese commentary", "spanish commentary", "russian commentary",
            "alt text", "sample text", "lorem ipsum"
        };

        private static readonly HashSet<string> LanguageTextTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "english text", "spanish text", "japanese text", "russian text", "french text",
            "german text", "chinese text", "korean text", "portuguese text", "italian text",
            "polish text", "ukrainian text", "arabic text", "latin text", "cyrillics"
        };

        // 4. Биологическая «матрёшка» e621: абстрактные надклассы и родительские семейства
        private static readonly HashSet<string> AbstractBioClasses = new(StringComparer.OrdinalIgnoreCase)
        {
            "organism", "animal", "chordate", "vertebrate", "tetrapod", "amniote",
            "mammal", "placental", "eutherian", "therian", "carnivoran", "ungulate",
            "artiodactyl", "perissodactyl", "synapsid", "sauropsid", "arthropod", "hexapod",
            "invertebrate"
        };

        // Группы: (родительские зонтичные таксоны) -> (конкретные виды этого семейства)
        private static readonly (HashSet<string> Broad, HashSet<string> Specific)[] TaxonomyFamilies =
        {
            // Псовые
            (Set("canid", "canis", "canine", "true dog", "domestic dog", "pinscher", "spitz", "hound", "terrier", "retriever", "mastiff", "shepherd dog"),
             Set("wolf", "arctic wolf", "timber wolf", "maned wolf", "dire wolf", "warewolf", "werewolf",
                 "fox", "red fox", "arctic fox", "fennec", "fennec fox", "kitsune", "silver fox", "gray fox", "corsac fox",
                 "coyote", "jackal", "dingo", "painted dog", "african wild dog", "lycaon", "tanuki", "raccoon dog",
                 "dobermann", "doberman", "german shepherd", "husky", "siberian husky", "malamute", "alaskan malamute",
                 "shiba inu", "akita", "corgi", "welsh corgi", "border collie", "collie", "dalmatian",
                 "golden retriever", "labrador", "poodle", "bulldog", "french bulldog", "pit bull", "rottweiler",
                 "beagle", "chihuahua", "dachshund", "greyhound", "borzoi", "saluki", "samoyed", "pomeranian")),

            // Кошачьи
            (Set("felid", "felis", "feline", "pantherine", "felinae", "domestic cat"),
             Set("cat", "black cat", "white cat", "orange cat", "calico", "tabby", "tortoiseshell",
                 "siamese", "maine coon", "persian cat", "sphynx", "scottish fold", "ragdoll",
                 "lion", "tiger", "white tiger", "leopard", "snow leopard", "black panther", "panther",
                 "jaguar", "cheetah", "cougar", "puma", "mountain lion", "lynx", "bobcat", "caracal",
                 "serval", "ocelot", "margay", "pallas's cat", "manul", "sabertooth")),

            // Лошадиные
            (Set("equid", "equine"),
             Set("horse", "pony", "earth pony", "unicorn", "pegasus", "alicorn", "zebra", "donkey", "mule")),

            // Птицы
            (Set("avian", "bird", "cuculiform", "new world ground cuckoo", "accipitriform", "falconiform",
                 "strigiform", "passerine", "corvid", "waterfowl", "anatidae", "galliform", "psittaciform", "columbiform", "sphenisciform"),
             Set("crow", "raven", "magpie", "blue jay", "eagle", "bald eagle", "hawk", "falcon", "osprey", "vulture",
                 "owl", "barn owl", "snowy owl", "parrot", "macaw", "cockatoo", "cockatiel", "budgerigar",
                 "duck", "mallard", "goose", "swan", "chicken", "rooster", "hen", "turkey", "peacock", "pheasant",
                 "penguin", "seagull", "gull", "albatross", "pelican", "heron", "crane", "stork", "flamingo",
                 "pigeon", "dove", "sparrow", "robin", "cardinal", "canary", "hummingbird", "toucan",
                 "roadrunner", "ostrich", "emu", "cassowary", "kiwi", "gryphon", "griffin", "phoenix", "harpy")),

            // Куньи, скунсовые, енотовые, медвежьи
            (Set("musteloid", "mustelid", "musteline", "lutrine", "mephitid", "procyonid", "ursid", "ailurid"),
             Set("otter", "river otter", "sea otter", "ferret", "weasel", "stoat", "ermine", "mink", "marten",
                 "sable", "badger", "honey badger", "wolverine", "skunk", "striped skunk", "spotted skunk",
                 "raccoon", "coati", "kinkajou", "red panda", "bear", "brown bear", "grizzly bear",
                 "polar bear", "black bear", "giant panda", "panda")),

            // Оленьи, полорогие, свиные, верблюжьи, жирафовые
            (Set("cervid", "bovid", "bovine", "caprine", "ovine", "suid", "porcine", "camelid", "giraffid"),
             Set("deer", "white-tailed deer", "roe deer", "fallow deer", "reindeer", "caribou", "moose", "elk", "stag", "doe", "fawn",
                 "cow", "cattle", "bull", "calf", "bison", "buffalo", "yak", "goat", "sheep", "ram", "lamb",
                 "antelope", "gazelle", "impala", "oryx", "ibex", "chamois",
                 "pig", "boar", "wild boar", "hog", "camel", "llama", "alpaca", "giraffe", "okapi")),

            // Зайцевые и грызуны
            (Set("lagomorph", "leporid", "rodent", "murid", "murine", "cricetid", "sciurid", "castorid", "chinchillid"),
             Set("rabbit", "bunny", "hare", "jackrabbit", "pika",
                 "mouse", "rat", "hamster", "gerbil", "vole", "lemming",
                 "squirrel", "flying squirrel", "chipmunk", "marmot", "groundhog", "prairie dog",
                 "beaver", "porcupine", "chinchilla", "guinea pig", "capybara")),

            // Рептилии, драконы, амфибии, акулы, китообразные, рукокрылые, сумчатые
            (Set("reptile", "scalie", "squamate", "lacertilian", "ophidian", "serpent", "crocodilian", "testudine",
                 "amphibian", "anuran", "caudatan", "chondrichthyan", "elasmobranch", "selachian",
                 "cetacean", "odontocete", "delphinid", "chiropteran", "marsupial", "macropod", "didelphid", "hyaenid"),
             Set("dragon", "western dragon", "eastern dragon", "wyvern", "kobold", "drake",
                 "lizard", "gecko", "leopard gecko", "iguana", "chameleon", "monitor lizard", "komodo dragon", "skink", "agamas",
                 "snake", "cobra", "viper", "python", "boa", "rattlesnake", "naga",
                 "crocodile", "alligator", "caiman", "gharial", "turtle", "tortoise", "sea turtle",
                 "dinosaur", "tyrannosaurus", "velociraptor", "raptor", "triceratops",
                 "frog", "toad", "salamander", "newt", "axolotl",
                 "shark", "great white shark", "hammerhead shark", "tiger shark", "whale shark", "manta ray", "stingray",
                 "dolphin", "orca", "killer whale", "whale", "beluga", "narwhal", "porpoise",
                 "bat", "fruit bat", "flying fox", "vampire bat",
                 "kangaroo", "wallaby", "koala", "opossum", "possum", "tasmanian devil", "thylacine",
                 "hyena", "spotted hyena", "striped hyena", "aardwolf"))
        };

        // Посты-комиксы / многопанельники / бабблы (для входного фильтра «Скачать всё»)
        private static readonly HashSet<string> ComicAndBubblePostTags = Set(
            "comic", "multi panel", "two panel image", "three panel image", "four panel image",
            "five panel image", "six panel image", "4koma", "multiple images", "collage",
            "speech bubble", "thought bubble", "dialogue", "meme", "image macro", "screencap"
        );

        // Посты-скетчи / монохром / 3D (для входного фильтра «Скачать всё»)
        private static readonly HashSet<string> SketchMonochrome3DPostTags = Set(
            "sketch", "colored sketch", "rough sketch", "doodle", "unfinished", "wip", "work in progress",
            "monochrome", "greyscale", "grayscale", "lineart", "line art",
            "3d (artwork)", "3d", "blender (artwork)", "source filmmaker", "sfm", "mmd", "mikumikudance", "vrchat", "koikatsu"
        );

        private static HashSet<string> Set(params string[] items) =>
            new(items, StringComparer.OrdinalIgnoreCase);

        public static string NormalizeSpaces(string raw) =>
            SpaceNormRegex.Replace(raw.Trim(), " ").ToLowerInvariant();

        /// <summary>
        /// Проверяет, должен ли сам пост быть пропущен на входе «Скачать всё» (комиксы/бабблы или скетчи/монохром/3D).
        /// Возвращает текстовую причину пропуска или null, если пост подходит.
        /// </summary>
        public static string? CheckPostSkipReason(
            IEnumerable<string> rawTags,
            SaverPostFilterOptions filter)
        {
            var tagList = rawTags.Select(t => t.Trim()).Where(t => t.Length > 0).ToList();

            if (filter.SkipComicsAndSpeechBubbles)
            {
                foreach (var t in tagList)
                {
                    string norm = NormalizeSpaces(t);
                    if (ComicAndBubblePostTags.Contains(norm) ||
                        norm.EndsWith(" panel", StringComparison.Ordinal) ||
                        norm.EndsWith(" panels", StringComparison.Ordinal))
                        return $"комикс/бабблы ({norm})";
                }
            }

            if (filter.SkipSketchesMonochrome3D)
            {
                foreach (var t in tagList)
                {
                    string norm = NormalizeSpaces(t);
                    if (SketchMonochrome3DPostTags.Contains(norm))
                        return $"скетч/монохром/3D ({norm})";
                }
            }

            return null;
        }

        /// <summary>
        /// Очищает список тегов поста от мусора для обучения LoRA персонажа в соответствии с выбранными опциями.
        /// </summary>
        public static (List<string> Kept, List<string> Removed) CleanBooruTags(
            string rawTagsJoined,
            LoraFilterOptions? options = null,
            IReadOnlyDictionary<string, TagCategory>? postCategories = null)
        {
            if (string.IsNullOrWhiteSpace(rawTagsJoined))
                return (new List<string>(), new List<string>());

            var parts = rawTagsJoined.Contains("\n\n", StringComparison.Ordinal)
                ? rawTagsJoined.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                : rawTagsJoined.Split(',', StringSplitOptions.RemoveEmptyEntries);

            return CleanTagSequence(parts, options ?? LoraFilterOptions.Default, postCategories);
        }

        public static (List<string> Kept, List<string> Removed) CleanTagSequence(
            IEnumerable<string> rawTags,
            LoraFilterOptions options,
            IReadOnlyDictionary<string, TagCategory>? postCategories = null)
        {
            var kept = new List<string>();
            var removed = new List<string>();
            var seenNorm = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!options.Enabled)
            {
                foreach (var raw in rawTags)
                {
                    string clean = NormalizeSpaces(raw);
                    if (clean.Length > 0 && seenNorm.Add(clean))
                        kept.Add(clean);
                }
                return (kept, removed);
            }

            bool addGenericTextTag = false;

            foreach (var raw in rawTags)
            {
                string norm = NormalizeSpaces(raw);
                if (norm.Length == 0) continue;

                TagCategory cat = LookupCategory(raw, postCategories);

                if (cat == TagCategory.Invalid)
                {
                    removed.Add(norm);
                    continue;
                }

                if (options.StripArtistAndCredits && IsArtistOrCredit(norm, cat))
                {
                    removed.Add(norm);
                    continue;
                }

                if (options.StripMetaAndQuality && IsMetaOrQuality(norm, cat))
                {
                    removed.Add(norm);
                    continue;
                }

                if (options.StripCopyright && IsCopyright(norm, cat))
                {
                    removed.Add(norm);
                    continue;
                }

                if (options.StripCharacterNames && IsCharacter(norm, cat))
                {
                    removed.Add(norm);
                    continue;
                }

                if (options.CollapseTextNoise)
                {
                    if (TextMetaNoiseTags.Contains(norm))
                    {
                        removed.Add(norm);
                        continue;
                    }
                    if (LanguageTextTags.Contains(norm))
                    {
                        removed.Add(norm);
                        addGenericTextTag = true;
                        continue;
                    }
                }

                if (seenNorm.Add(norm))
                    kept.Add(norm);
            }

            if (addGenericTextTag && seenNorm.Add("text"))
                kept.Add("text");

            if (options.CollapseSpeciesTaxonomy && kept.Count > 1)
                PruneRedundantSpeciesTaxonomy(kept, removed, postCategories);

            return (kept, removed);
        }

        private static TagCategory LookupCategory(string rawTag, IReadOnlyDictionary<string, TagCategory>? postCategories)
        {
            if (postCategories != null)
            {
                string key = TagCategoryCache.NormalizeKey(rawTag);
                if (postCategories.TryGetValue(key, out var c) && c != TagCategory.Unknown)
                    return c;
                if (postCategories.TryGetValue(rawTag.Trim(), out var c2) && c2 != TagCategory.Unknown)
                    return c2;
            }
            return TagCategoryCache.Get(rawTag);
        }

        private static bool IsArtistOrCredit(string norm, TagCategory cat)
        {
            if (cat is TagCategory.Artist or TagCategory.Contributor) return true;
            if (CreditAndWatermarkTags.Contains(norm)) return true;
            if (norm.EndsWith(" (artist)", StringComparison.Ordinal) ||
                norm.EndsWith(" artist", StringComparison.Ordinal) ||
                norm.StartsWith("artist:", StringComparison.Ordinal) ||
                norm.StartsWith("studio ", StringComparison.Ordinal) ||
                norm.StartsWith("by ", StringComparison.Ordinal))
                return true;
            return false;
        }

        private static bool IsMetaOrQuality(string norm, TagCategory cat)
        {
            if (cat == TagCategory.Meta) return true;
            if (MetaAndQualityTags.Contains(norm)) return true;
            if (YearTagRegex.IsMatch(norm) || RatioTagRegex.IsMatch(norm)) return true;
            if (norm.EndsWith(" (artwork)", StringComparison.Ordinal) &&
                !norm.Equals("3d (artwork)", StringComparison.Ordinal) &&
                !norm.Equals("blender (artwork)", StringComparison.Ordinal))
                return true;
            return false;
        }

        private static bool IsCopyright(string norm, TagCategory cat)
        {
            if (cat == TagCategory.Copyright) return true;
            if (norm.EndsWith(" (series)", StringComparison.Ordinal) ||
                norm.EndsWith(" (franchise)", StringComparison.Ordinal) ||
                norm.EndsWith(" (company)", StringComparison.Ordinal) ||
                norm.EndsWith(" (disney)", StringComparison.Ordinal))
                return true;
            return false;
        }

        private static bool IsCharacter(string norm, TagCategory cat)
        {
            if (cat == TagCategory.Character) return true;
            if (norm.EndsWith(" (character)", StringComparison.Ordinal)) return true;
            return false;
        }

        private static void PruneRedundantSpeciesTaxonomy(
            List<string> kept,
            List<string> removed,
            IReadOnlyDictionary<string, TagCategory>? postCategories)
        {
            var present = new HashSet<string>(kept, StringComparer.OrdinalIgnoreCase);
            var toDrop = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Внутри каждого семейства: если есть конкретный вид (например dobermann / wolf),
            //    удаляем зонтичные ступени этого семейства (canid, canis, canine, domestic dog, pinscher).
            //    Если конкретного вида нет, но есть несколько зонтичных ступеней (canid + canis + canine),
            //    оставляем только один самый понятный (последний/основной, напр. canine или bird).
            bool hasAnyConcreteOrFamilySpecies = false;

            foreach (var (broad, specific) in TaxonomyFamilies)
            {
                bool hasSpecific = present.Overlaps(specific);
                var presentBroad = kept.Where(t => broad.Contains(t)).ToList();

                if (hasSpecific)
                {
                    hasAnyConcreteOrFamilySpecies = true;
                    foreach (var b in presentBroad) toDrop.Add(b);
                }
                else if (presentBroad.Count > 0)
                {
                    hasAnyConcreteOrFamilySpecies = true;
                    // Если нет узкого вида, но есть куча синонимов семейства (canid, canis, canine), оставляем один наиболее ходовой
                    string survivor = PickBestBroadSurvivor(presentBroad);
                    foreach (var b in presentBroad)
                    {
                        if (!b.Equals(survivor, StringComparison.OrdinalIgnoreCase))
                            toDrop.Add(b);
                    }
                }
            }

            // Также проверяем, есть ли любой тег с категорией Species, не вошедший в наши таблицы
            if (!hasAnyConcreteOrFamilySpecies)
            {
                hasAnyConcreteOrFamilySpecies = kept.Any(t =>
                    !AbstractBioClasses.Contains(t) &&
                    LookupCategory(t, postCategories) == TagCategory.Species);
            }

            // 2. Абстрактные надклассы (mammal, chordate, vertebrate, animal и т.п.) убираем,
            //    если в посте уже остался хотя бы один конкретный или семейственный вид (либо anthro/feral + вид).
            if (hasAnyConcreteOrFamilySpecies)
            {
                foreach (var t in kept)
                {
                    if (AbstractBioClasses.Contains(t))
                        toDrop.Add(t);
                }
            }

            if (toDrop.Count == 0) return;

            var survivors = new List<string>(kept.Count - toDrop.Count);
            foreach (var t in kept)
            {
                if (toDrop.Contains(t)) removed.Add(t);
                else survivors.Add(t);
            }
            kept.Clear();
            kept.AddRange(survivors);
        }

        private static readonly string[] PreferredBroadOrder =
        {
            "canine", "feline", "equine", "bird", "avian", "rodent", "reptile", "scalie", "cetacean", "marsupial"
        };

        private static string PickBestBroadSurvivor(List<string> candidates)
        {
            foreach (var pref in PreferredBroadOrder)
            {
                var match = candidates.FirstOrDefault(c => c.Equals(pref, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }
            return candidates[^1];
        }
    }
}
