using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ArtFinder.Tools;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Xunit;

namespace ArtFinder.Tests
{
    public class ArtFinderTests
    {
        // ════════════════════════════════════════════════════════════════
        //  1. ТЕСТЫ АКТУАЛЬНОГО И СТАРОГО API E621.NET
        // ════════════════════════════════════════════════════════════════
        [Fact]
        public void ParseE621PostList_ParsesNew2026RootArrayAndFilesSchema()
        {
            const string json = """
            [
              {
                "id": 6960120,
                "files": {
                  "meta": { "md5": "df240599", "ext": "jpg", "size": 53212, "duration": null },
                  "original": { "width": 720, "height": 748, "url": "https://static1.e621.net/data/df/24/df240599.jpg" }
                },
                "flags": { "deleted": false },
                "tags": ["anthro", "avian", "coyote"]
              },
              {
                "id": 6960126,
                "files": {
                  "meta": { "md5": "ff5e37ee", "ext": "mp4", "size": 623912, "duration": 1.5 },
                  "original": { "width": 1080, "height": 1124, "url": null },
                  "video": { "has": true }
                },
                "tags": ["animated", "video"]
              },
              {
                "id": 6960127,
                "files": {
                  "meta": { "md5": "aaaa1111", "ext": "png", "size": 1000 },
                  "original": { "width": 500, "height": 500, "url": null }
                },
                "tags": ["solo"]
              }
            ]
            """;

            var posts = BooruApi.ParseE621PostList(json);
            Assert.Equal(3, posts.Count);

            Assert.Equal(6960120, posts[0].Id);
            Assert.Equal("https://static1.e621.net/data/df/24/df240599.jpg", posts[0].FileUrl);
            Assert.False(posts[0].IsVideo);
            Assert.False(posts[0].IsHiddenOrDeleted);
            Assert.Equal("anthro\n\navian\n\ncoyote", posts[0].Tags);

            // Видео распознаётся даже если original.url == null
            Assert.Equal(6960126, posts[1].Id);
            Assert.True(posts[1].IsVideo);
            Assert.False(posts[1].IsHiddenOrDeleted);

            // Скрытый без авторизации пост помечается как IsHiddenOrDeleted, а не видео
            Assert.Equal(6960127, posts[2].Id);
            Assert.Null(posts[2].FileUrl);
            Assert.False(posts[2].IsVideo);
            Assert.True(posts[2].IsHiddenOrDeleted);
        }

        [Fact]
        public void ParseE621SinglePost_SupportsBothNewRootObjectAndLegacyWrappedSchema()
        {
            const string newJson = """
            {
              "id": 101,
              "files": {
                "meta": { "ext": "png" },
                "original": { "url": "https://static1.e621.net/data/aa/bb/test.png" }
              },
              "tags": ["wolf", "forest", "wolf"]
            }
            """;
            var p1 = BooruApi.ParseE621SinglePost(newJson);
            Assert.Equal(101, p1.Id);
            Assert.Equal("https://static1.e621.net/data/aa/bb/test.png", p1.FileUrl);
            Assert.Equal("wolf\n\nforest", p1.Tags);

            const string legacyJson = """
            {
              "post": {
                "id": 202,
                "file": { "ext": "jpg", "url": "https://static1.e621.net/data/cc/dd/old.jpg" },
                "tags": {
                  "general": ["canine", "solo"],
                  "artist": ["some_artist"]
                }
              }
            }
            """;
            var p2 = BooruApi.ParseE621SinglePost(legacyJson);
            Assert.Equal(202, p2.Id);
            Assert.Equal("https://static1.e621.net/data/cc/dd/old.jpg", p2.FileUrl);
            Assert.Equal("canine\n\nsolo\n\nsome_artist", p2.Tags);
        }

        [Fact]
        public void ParseE621_ThrowsAuthExceptionOnAuthenticationFailurePayload()
        {
            const string errJson = """{"success": false, "message": "SessionLoader::AuthenticationFailure", "code": null}""";
            var ex = Assert.Throws<BooruApiException>(() => BooruApi.ParseE621PostList(errJson));
            Assert.True(ex.IsAuthError);
        }

        [Fact]
        public void NormalizeE621Credentials_SplitsCombinedLoginAndKey()
        {
            var (login, key) = BooruApi.NormalizeE621Credentials("my_user:secret_api_key_123", "");
            Assert.Equal("my_user", login);
            Assert.Equal("secret_api_key_123", key);
            Assert.NotEmpty(BooruApi.BuildE621BasicAuth(login, key));
        }

        // ════════════════════════════════════════════════════════════════
        //  2. ТЕСТЫ ОФИЦИАЛЬНОГО API RULE34.XXX (DAPI) И HTML-ПАРСЕРА
        // ════════════════════════════════════════════════════════════════
        [Fact]
        public void NormalizeRule34Credentials_ExtractsFromPastedAccountOptionsQueryString()
        {
            var (uid, key) = BooruApi.NormalizeRule34Credentials(
                "&api_key=abcdef0123456789&user_id=987654", "");
            Assert.Equal("987654", uid);
            Assert.Equal("abcdef0123456789", key);
            Assert.True(BooruApi.HasRule34Credentials(uid, key));

            string url = BooruApi.BuildRule34ListApiUrl("all", pageIndex: 2, limit: 42, uid, key);
            Assert.Contains("page=dapi&s=post&q=index&json=1&fields=tag_info", url);
            Assert.Contains("pid=2", url);
            Assert.Contains("limit=42", url);
            Assert.DoesNotContain("tags=all", url);
            Assert.Contains("user_id=987654", url);
            Assert.Contains("api_key=abcdef0123456789", url);
        }

        [Fact]
        public void ParseRule34ApiPosts_HandlesValidJsonEmptyPagesAndAuthErrors()
        {
            // Пустое тело на конце пагинации не должно кидать JsonException
            Assert.Empty(BooruApi.ParseRule34ApiPosts(""));
            Assert.Empty(BooruApi.ParseRule34ApiPosts("   "));
            Assert.Empty(BooruApi.ParseRule34ApiPosts("[]"));

            const string validJson = """
            [
              {
                "id": 991122,
                "file_url": "https://api-cdn.rule34.xxx/images/1234/sample_hash.png",
                "tags": "1girl solo blue_eyes"
              },
              {
                "id": "991123",
                "file_url": "https://api-cdn.rule34.xxx/images/1234/anim.mp4",
                "tags": "animated video"
              }
            ]
            """;
            var posts = BooruApi.ParseRule34ApiPosts(validJson);
            Assert.Equal(2, posts.Count);
            Assert.Equal(991122, posts[0].Id);
            Assert.False(posts[0].IsVideo);
            Assert.Equal("1girl\n\nsolo\n\nblue_eyes", posts[0].Tags);

            Assert.Equal(991123, posts[1].Id);
            Assert.True(posts[1].IsVideo);

            // Строковая ошибка авторизации от api.rule34.xxx
            var authEx = Assert.Throws<BooruApiException>(() =>
                BooruApi.ParseRule34ApiPosts("\"Missing authentication. Go to api.rule34.xxx for more information\""));
            Assert.True(authEx.IsAuthError);

            // XML-ошибка авторизации
            var xmlAuthEx = Assert.Throws<BooruApiException>(() =>
                BooruApi.ParseRule34ApiPosts("<error>Missing authentication</error>"));
            Assert.True(xmlAuthEx.IsAuthError);
        }

        [Fact]
        public void ParseRule34HtmlAndSearchUrls_HandlesListPostAndChallengePages()
        {
            const string captchaHtml = "<html><head><title>Rule34.xxx CAPTCHA</title></head><body></body></html>";
            Assert.True(BooruApi.IsAntiBotChallengeHtml(captchaHtml));

            const string listHtml = """
            <div class="content">
              <span class="thumb"><a id="p111" href="index.php?page=post&amp;s=view&amp;id=111"><img src="t1.jpg"/></a></span>
              <span class="thumb"><a id="p222" href="index.php?page=post&amp;s=view&amp;id=222"><img src="t2.jpg"/></a></span>
            </div>
            """;
            var ids = BooruApi.ParseRule34ListHtml(listHtml);
            Assert.Equal(new[] { "111", "222" }, ids);

            const string postHtml = """
            <html><body>
              <textarea id="tags" name="tags">solo 1girl &amp; smile</textarea>
              <a href="https://wimg.rule34.xxx/images/10/abc.png?111">Original image</a>
            </body></html>
            """;
            var (img, tags) = BooruApi.ParseRule34PostHtml(postHtml, "https://rule34.xxx/index.php?page=post&s=view&id=111");
            Assert.Equal("https://wimg.rule34.xxx/images/10/abc.png?111", img);
            Assert.Equal("solo 1girl & smile", tags);

            // ParseSearch не должен принимать одиночный пост rule34 s=view за поиск по всем постам сайта
            Assert.Null(MainWindow.ParseSearch("https://rule34.xxx/index.php?page=post&s=view&id=111"));
            var r34Search = MainWindow.ParseSearch("https://rule34.xxx/index.php?page=post&s=list&tags=cat_ears&pid=84");
            Assert.NotNull(r34Search);
            Assert.Equal("rule34", r34Search!.Site);
            Assert.Equal("cat_ears", r34Search.Tags);
            Assert.Equal(84, r34Search.Start);

            Assert.Null(MainWindow.ParseSearch("https://e621.net/posts/6960120"));
            var e6Search = MainWindow.ParseSearch("https://e621.net/posts/6960120?q=wolf+rating:s");
            Assert.NotNull(e6Search);
            Assert.Equal("wolf rating:s", e6Search!.Tags);
        }

        // ════════════════════════════════════════════════════════════════
        //  3. ТЕСТЫ ФИЛЬТРАЦИИ LORA-ТЕГОВ (БЕЗ ЦЕНЗУРЫ CIVITAI), ЧИСТКИ ПАПКИ И MIRROR
        // ════════════════════════════════════════════════════════════════
        [Fact]
        public void LoraTagFilter_StripsCreditsMetaCopyrightCharactersAndTaxonomy_WithoutCivitaiCensorship()
        {
            var postCats = new System.Collections.Generic.Dictionary<string, TagCategory>(StringComparer.OrdinalIgnoreCase)
            {
                ["miles_df"] = TagCategory.Artist,
                ["zootopia"] = TagCategory.Copyright,
                ["nick_wilde"] = TagCategory.Character,
                ["dobermann"] = TagCategory.Species
            };

            string rawTags = string.Join("\n\n", new[]
            {
                // Авторы и подписи (должны удалиться)
                "miles_df", "patreon", "watermark", "signature", "commission",
                // Мета, годы, разрешение, качество, софт (должны удалиться)
                "2025", "absurd_res", "hi_res", "masterpiece", "digital_media_(artwork)", "16:9",
                // Копирайт и персонаж с сайта (должны удалиться, остаётся только Главный тег)
                "zootopia", "nick_wilde",
                // Языковой шум (english_text -> text, english_description -> удаляется)
                "english_text", "english_description", "translation_request",
                // Биологическая матрёшка e621 (схлопывается до dobermann + anthro)
                "organism", "animal", "chordate", "vertebrate", "mammal", "canid", "canis", "canine", "domestic_dog", "pinscher", "dobermann", "anthro",
                // Полезные переменные теги + взрослые/ранее цензурировавшиеся Civitai теги (НЕ должны удаляться!)
                "solo", "nude", "standing", "night", "feral", "cub", "loli", "explicit_test_tag"
            });

            var (kept, removed) = LoraTagFilter.CleanBooruTags(rawTags, LoraFilterOptions.Default, postCats);

            // Проверяем, что весь мусор вычищен
            Assert.Contains("miles df", removed);
            Assert.Contains("patreon", removed);
            Assert.Contains("watermark", removed);
            Assert.Contains("2025", removed);
            Assert.Contains("absurd res", removed);
            Assert.Contains("digital media (artwork)", removed);
            Assert.Contains("zootopia", removed);
            Assert.Contains("nick wilde", removed);
            Assert.Contains("english description", removed);
            Assert.Contains("mammal", removed);
            Assert.Contains("canid", removed);
            Assert.Contains("canis", removed);
            Assert.Contains("canine", removed);
            Assert.Contains("domestic dog", removed);
            Assert.Contains("pinscher", removed);

            // Проверяем, что конкретный вид, текст и полезные теги остались
            Assert.Contains("dobermann", kept);
            Assert.Contains("anthro", kept);
            Assert.Contains("text", kept);
            Assert.DoesNotContain("english text", kept);
            Assert.Contains("solo", kept);
            Assert.Contains("nude", kept);
            Assert.Contains("standing", kept);
            Assert.Contains("night", kept);

            // Цензуры Civitai больше нет — любые контентные теги сохраняются без фильтрации
            Assert.Contains("feral", kept);
            Assert.Contains("cub", kept);
            Assert.Contains("loli", kept);
            Assert.Contains("explicit test tag", kept);

            string caption = Caption.Build("my_char_trigger", kept);
            Assert.StartsWith("my_char_trigger, ", caption);
        }

        [Fact]
        public void LoraTagFilter_PostSkipReason_DetectsComicsSpeechBubblesSketchesAnd3D()
        {
            var filterBoth = new SaverPostFilterOptions(SkipComicsAndSpeechBubbles: true, SkipSketchesMonochrome3D: true);
            var filterNone = new SaverPostFilterOptions(SkipComicsAndSpeechBubbles: false, SkipSketchesMonochrome3D: false);

            Assert.NotNull(LoraTagFilter.CheckPostSkipReason(new[] { "solo", "comic", "wolf" }, filterBoth));
            Assert.NotNull(LoraTagFilter.CheckPostSkipReason(new[] { "solo", "speech_bubble" }, filterBoth));
            Assert.NotNull(LoraTagFilter.CheckPostSkipReason(new[] { "solo", "monochrome", "sketch" }, filterBoth));
            Assert.NotNull(LoraTagFilter.CheckPostSkipReason(new[] { "solo", "blender_(artwork)" }, filterBoth));

            Assert.Null(LoraTagFilter.CheckPostSkipReason(new[] { "solo", "wolf", "night" }, filterBoth));
            Assert.Null(LoraTagFilter.CheckPostSkipReason(new[] { "comic", "sketch" }, filterNone));
        }

        [Fact]
        public void DatasetTagCleaner_AnalyzesFrequenciesAndCleansConstantAppearanceTraits()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "ArtFinderCleanerTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // 4 файла датасета персонажа: "green eyes" и "black fur" в 4/4 (100%), "solo" в 4/4 (сцена/состав),
                // одежда/фон меняются от кадра к кадру, плюс в файлах затесался старый мусор (2024, hi res, watermark).
                File.WriteAllText(Path.Combine(tempDir, "01.txt"), "my_dog, solo, green eyes, black fur, red jacket, outdoors, 2024, hi res");
                File.WriteAllText(Path.Combine(tempDir, "02.txt"), "my_dog, solo, green eyes, black fur, nude, indoors, watermark");
                File.WriteAllText(Path.Combine(tempDir, "03.txt"), "my_dog, solo, green eyes, black fur, t-shirt, night, mammal, canid, dobermann");
                File.WriteAllText(Path.Combine(tempDir, "04.txt"), "my_dog, solo, green eyes, black fur, sitting, simple background");

                var analysis = DatasetTagCleaner.AnalyzeFolder(tempDir, mainTag: "my_dog", recursive: false);
                Assert.Equal(4, analysis.TotalFiles);

                // Главный триггер не попадает в список кандидатов на удаление
                Assert.DoesNotContain(analysis.Tags, t => t.Tag == "my dog");

                var greenEyes = analysis.Tags.First(t => t.Tag == "green eyes");
                Assert.Equal(100, greenEyes.Percent);
                Assert.False(greenEyes.IsSceneOrCountTag);

                var solo = analysis.Tags.First(t => t.Tag == "solo");
                Assert.Equal(100, solo.Percent);
                Assert.True(solo.IsSceneOrCountTag);

                // Имитируем кнопку «Внешность ≥ 65%»: вырезаем частые не-сценовые черты (green eyes, black fur) + автофильтр LoRA
                var customToBake = analysis.Tags
                    .Where(t => t.Ratio >= 0.65 && !t.IsSceneOrCountTag)
                    .Select(t => t.Tag)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                Assert.Contains("green eyes", customToBake);
                Assert.Contains("black fur", customToBake);
                Assert.DoesNotContain("solo", customToBake);

                var cleanRes = DatasetTagCleaner.CleanFolder(
                    new DatasetTagCleaner.CleanOptions(tempDir, Recursive: false, MainTag: "my_dog", LoraFilterOptions.Default, customToBake),
                    new TestJobReporter());

                Assert.Equal(4, cleanRes.UpdatedFiles);
                Assert.Equal(0, cleanRes.Errors);

                Assert.Equal("my_dog, solo, red jacket, outdoors", File.ReadAllText(Path.Combine(tempDir, "01.txt")));
                Assert.Equal("my_dog, solo, nude, indoors", File.ReadAllText(Path.Combine(tempDir, "02.txt")));
                Assert.Equal("my_dog, solo, t-shirt, night, dobermann", File.ReadAllText(Path.Combine(tempDir, "03.txt")));
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void AdBlocker_BlocksAdDomainsAndAllowsContentHosts()
        {
            var blocker = new AdBlocker();
            Assert.True(blocker.ShouldBlock(new Uri("https://rv.e621.net/ad.js")));
            Assert.True(blocker.ShouldBlock(new Uri("https://syndication.exoclick.com/ banner")));
            Assert.False(blocker.ShouldBlock(new Uri("https://e621.net/posts.json")));
            Assert.False(blocker.ShouldBlock(new Uri("https://static1.e621.net/data/ab/cd/test.png")));
        }

        [Fact]
        public void DatasetMirror_MirrorsImagesSwapsLeftRightAndSkipsDuplicates()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "ArtFinderTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // Создаём тестовое изображение 4x2 пикселя (слева красный, справа синий)
                string imgPath = Path.Combine(tempDir, "sample1.png");
                var wb = new WriteableBitmap(4, 2, 96, 96, PixelFormats.Bgra32, null);
                byte[] pixels = new byte[4 * 2 * 4];
                // Пиксель (0,0) = красный (BGRA: 0, 0, 255, 255)
                pixels[2] = 255; pixels[3] = 255;
                wb.WritePixels(new Int32Rect(0, 0, 4, 2), pixels, 16, 0);
                AtomicFile.Write(imgPath, fs =>
                {
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(wb));
                    enc.Save(fs);
                });

                File.WriteAllText(Path.Combine(tempDir, "sample1.txt"), "trigger, facing_left, cleft, right_hand", TextCodec.Utf8NoBom);

                var reporter = new TestJobReporter();
                var res1 = DatasetMirror.Run(new DatasetMirror.Options(tempDir, "_flip", Recursive: false, SwapLeftRight: true), reporter);
                Assert.Equal(1, res1.Images);
                Assert.Equal(1, res1.Captions);
                Assert.Equal(1, res1.Swapped);
                Assert.Equal(0, res1.Errors);

                string flippedTxt = File.ReadAllText(Path.Combine(tempDir, "sample1_flip.txt"));
                Assert.Equal("trigger, facing_right, cleft, left_hand", flippedTxt);
                Assert.True(File.Exists(Path.Combine(tempDir, "sample1_flip.png")));

                // Повторный запуск должен пропустить и оригинал, и уже созданный _flip
                var res2 = DatasetMirror.Run(new DatasetMirror.Options(tempDir, "_flip", Recursive: false, SwapLeftRight: true), reporter);
                Assert.Equal(0, res2.Images);
                Assert.Equal(2, res2.Skipped);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        private sealed class TestJobReporter : IJobReporter
        {
            public CancellationToken Token => CancellationToken.None;
            public void Log(string line) { }
            public void Report(int done, int total, string? text = null) { }
        }

        // ════════════════════════════════════════════════════════════════
        //  3b. ТЕСТЫ КРОСС-САЙТОВОЙ ДЕДУПЛИКАЦИИ (ХЕШ КАРТИНКИ + ХЕШ ТЕГОВ)
        // ════════════════════════════════════════════════════════════════
        [Fact]
        public void DatasetDeduplicator_DetectsExactRenamedReencodedAndConcurrentDuplicates_WhileAllowingDistinctComicPages()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "ArtFinderDedupTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // Создаём градиентное изображение 32x32 и сохраняем в локальный датасет под произвольным именем my_dataset_001.png
                byte[] pngBytes = CreateGradientImageBytes(width: 32, height: 32, invertHorizontal: false, asJpeg: false);
                byte[] reencodedJpegBytes = CreateGradientImageBytes(width: 32, height: 32, invertHorizontal: false, asJpeg: true);
                byte[] differentComicPageBytes = CreateGradientImageBytes(width: 32, height: 32, invertHorizontal: true, asJpeg: false);

                string existingImg = Path.Combine(tempDir, "my_dataset_001.png");
                File.WriteAllBytes(existingImg, pngBytes);
                File.WriteAllText(
                    Path.Combine(tempDir, "my_dataset_001.txt"),
                    "my_trigger, artist_alpha, wolf, forest, night_sky, solo",
                    TextCodec.Utf8NoBom);

                using var dedup = new DatasetDeduplicator();
                int indexed = dedup.IndexExistingFolder(tempDir, mainTag: "my_trigger", mirrorSuffix: "_flip", CancellationToken.None);
                Assert.Equal(1, indexed);

                string exactMd5 = DatasetDeduplicator.ComputeMd5Hex(pngBytes);
                var sameTagsReordered = DatasetDeduplicator.ComputeTagSignatureFromBooruTags(
                    "solo\n\nnight_sky\n\nforest\n\nwolf\n\nartist_alpha\n\nhi_res\n\n2026",
                    mainTagToIgnore: "my_trigger");

                // 1. Предпроверка ДО скачивания ловит арт с другим ID по MD5 и совпавшей сумме тегов
                string? preCheck = dedup.CheckDuplicateBeforeDownload(exactMd5, sameTagsReordered);
                Assert.NotNull(preCheck);
                Assert.Contains("my_dataset_001.png", preCheck);

                // 2. Пережатый JPEG того же арта с другого сайта (другой байтовый MD5, другой ID, но тот же dHash + теги/автор) -> ДУБЛИКАТ
                string jpegMd5 = DatasetDeduplicator.ComputeMd5Hex(reencodedJpegBytes);
                Assert.NotEqual(exactMd5, jpegMd5);

                ulong? jpegDHash = RunOnSta(() => DatasetDeduplicator.TryComputeVisualDHashFromBytes(reencodedJpegBytes));
                Assert.NotNull(jpegDHash);

                string? reencodedDup = dedup.TryRegisterOrFindDuplicate("rule34#998877", jpegMd5, jpegDHash, sameTagsReordered);
                Assert.NotNull(reencodedDup);

                // 3. Другая страница комикса того же автора с ТЕМИ ЖЕ тегами, но ДРУГОЙ картинкой -> НЕ дубликат (сохраняется!)
                string comicMd5 = DatasetDeduplicator.ComputeMd5Hex(differentComicPageBytes);
                ulong? comicDHash = RunOnSta(() => DatasetDeduplicator.TryComputeVisualDHashFromBytes(differentComicPageBytes));
                string? comicCheck = dedup.TryRegisterOrFindDuplicate("e621#777777", comicMd5, comicDHash, sameTagsReordered);
                Assert.Null(comicCheck);

                // 4. Параллельная гонка между потоками e621 и rule34 за один новый арт -> ровно 1 поток регистрирует, остальные 7 получают дубликат
                string raceMd5 = "0123456789abcdef0123456789abcdef";
                var raceTags = DatasetDeduplicator.ComputeTagSignatureFromBooruTags("cat\n\ncute\n\nartist_beta");
                int winners = 0, losers = 0;
                Parallel.For(0, 8, i =>
                {
                    string? r = dedup.TryRegisterOrFindDuplicate($"worker#{i}", raceMd5, visualDHash: 0x123456789ABCDEF0UL, raceTags);
                    if (r == null) Interlocked.Increment(ref winners);
                    else Interlocked.Increment(ref losers);
                });
                Assert.Equal(1, winners);
                Assert.Equal(7, losers);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        private static byte[] CreateGradientImageBytes(int width, int height, bool invertHorizontal, bool asJpeg)
        {
            return RunOnSta(() =>
            {
                var wb = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr24, null);
                byte[] pixels = new byte[width * height * 3];
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int gx = invertHorizontal ? (width - 1 - x) : x;
                        byte val = (byte)((gx * 255) / Math.Max(1, width - 1));
                        // Добавляем вертикальную модуляцию, чтобы верх и низ тоже отличались
                        if (invertHorizontal && y < height / 2) val = (byte)(255 - val);
                        int idx = (y * width + x) * 3;
                        pixels[idx] = val;
                        pixels[idx + 1] = val;
                        pixels[idx + 2] = val;
                    }
                }
                wb.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 3, 0);

                using var ms = new MemoryStream();
                BitmapEncoder enc = asJpeg ? new JpegBitmapEncoder { QualityLevel = 90 } : new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(wb));
                enc.Save(ms);
                return ms.ToArray();
            });
        }

        private static T RunOnSta<T>(Func<T> func)
        {
            T? res = default;
            Exception? err = null;
            var t = new Thread(() =>
            {
                try { res = func(); }
                catch (Exception ex) { err = ex; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            if (err != null) throw err;
            return res!;
        }

        // ════════════════════════════════════════════════════════════════
        //  4. ЖИВЫЕ СЕТЕВЫЕ ИНТЕГРАЦИОННЫЕ ТЕСТЫ (БЕЗ АВТОРИЗАЦИИ И С ОШИБКАМИ КЛЮЧЕЙ)
        // ════════════════════════════════════════════════════════════════
        [Fact]
        public async Task LiveNetwork_E621AnonymousListSinglePostAndImageDownload_Succeeds()
        {
            using var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
            { Timeout = TimeSpan.FromSeconds(30) };

            string ua = BooruApi.BuildE621UserAgent(null);

            // 1. Получение списка постов без API-ключа
            using var listReq = new HttpRequestMessage(HttpMethod.Get, "https://e621.net/posts.json?limit=5&tags=rating:s");
            listReq.Headers.TryAddWithoutValidation("User-Agent", ua);
            using var listResp = await http.SendAsync(listReq);
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);

            string listJson = await listResp.Content.ReadAsStringAsync();
            var posts = BooruApi.ParseE621PostList(listJson);
            Assert.NotEmpty(posts);

            var imagePost = posts.FirstOrDefault(p => !p.IsVideo && !string.IsNullOrEmpty(p.FileUrl));
            Assert.NotNull(imagePost);
            Assert.NotEmpty(imagePost!.Tags);

            // 2. Получение одиночного поста /posts/{id}.json без API-ключа
            await Task.Delay(1050);
            using var singleReq = new HttpRequestMessage(HttpMethod.Get, $"https://e621.net/posts/{imagePost.Id}.json");
            singleReq.Headers.TryAddWithoutValidation("User-Agent", ua);
            using var singleResp = await http.SendAsync(singleReq);
            Assert.Equal(HttpStatusCode.OK, singleResp.StatusCode);

            var singleParsed = BooruApi.ParseE621SinglePost(await singleResp.Content.ReadAsStringAsync());
            Assert.Equal(imagePost.Id, singleParsed.Id);
            Assert.Equal(imagePost.FileUrl, singleParsed.FileUrl);

            // 3. Пакетная подгрузка категорий тегов через /tags.json (artist / copyright / character / species / meta)
            await Task.Delay(1050);
            await TagCategoryCache.ResolveMissingFromE621Async(
                http, new[] { "zootopia", "nick_wilde", "hi_res", "wolf" }, ua);
            Assert.Equal(TagCategory.Copyright, TagCategoryCache.Get("zootopia"));
            Assert.Equal(TagCategory.Character, TagCategoryCache.Get("nick_wilde"));
            Assert.Equal(TagCategory.Meta, TagCategoryCache.Get("hi_res"));
            Assert.Equal(TagCategory.Species, TagCategoryCache.Get("wolf"));

            // 4. Реальное потоковое скачивание картинки с static1.e621.net на диск через AtomicFile
            string tmpImg = Path.Combine(Path.GetTempPath(), $"e6_live_{Guid.NewGuid():N}{Path.GetExtension(new Uri(imagePost.FileUrl!).AbsolutePath)}");
            try
            {
                using var imgReq = new HttpRequestMessage(HttpMethod.Get, imagePost.FileUrl);
                imgReq.Headers.Referrer = new Uri("https://e621.net/");
                imgReq.Headers.TryAddWithoutValidation("User-Agent", ua);
                using var imgResp = await http.SendAsync(imgReq, HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.OK, imgResp.StatusCode);

                await using var netStream = await imgResp.Content.ReadAsStreamAsync();
                await AtomicFile.WriteStreamAsync(tmpImg, netStream, overwrite: true);

                var fi = new FileInfo(tmpImg);
                Assert.True(fi.Exists && fi.Length > 256);
            }
            finally
            {
                try { if (File.Exists(tmpImg)) File.Delete(tmpImg); } catch { }
            }
        }

        [Fact]
        public async Task LiveNetwork_E621InvalidAuthAndRule34MissingAuth_ProduceClearAuthErrors()
        {
            using var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
            { Timeout = TimeSpan.FromSeconds(20) };

            // 1. Неверный API-ключ e621 → HTTP 401 с понятным описанием
            using (var req = new HttpRequestMessage(HttpMethod.Get, "https://e621.net/posts.json?limit=1"))
            {
                req.Headers.TryAddWithoutValidation("User-Agent", BooruApi.BuildE621UserAgent("invalid_user_test"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", BooruApi.BuildE621BasicAuth("invalid_user_test", "bad_key"));
                using var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
                string msg = BooruApi.DescribeE621HttpError(resp.StatusCode, await resp.Content.ReadAsStringAsync(), hasAuth: true);
                Assert.Contains("401", msg);
            }

            // 2. Запрос к api.rule34.xxx без ключей → BooruApiException (IsAuthError = true)
            using (var req = new HttpRequestMessage(HttpMethod.Get, "https://api.rule34.xxx/index.php?page=dapi&s=post&q=index&json=1&limit=1"))
            {
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                using var resp = await http.SendAsync(req);
                string body = await resp.Content.ReadAsStringAsync();
                var ex = Assert.Throws<BooruApiException>(() => BooruApi.ParseRule34ApiPosts(body));
                Assert.True(ex.IsAuthError);
            }
        }

        [Fact]
        public async Task LiveWebView2_CdpNetworkLoadResource_StreamsBinaryImageCleanly()
        {
            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            var thread = new Thread(() =>
            {
                Window? win = null;
                System.Windows.Threading.Dispatcher? disp = null;
                try
                {
                    disp = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                    win = new Window
                    {
                        Width = 100,
                        Height = 100,
                        ShowActivated = false,
                        WindowState = WindowState.Minimized,
                        ShowInTaskbar = false
                    };
                    var wv = new WebView2();
                    win.Content = wv;

                    win.Loaded += async (_, _) =>
                    {
                        try
                        {
                            var env = await CoreWebView2Environment.CreateAsync();
                            await wv.EnsureCoreWebView2Async(env);
                            wv.CoreWebView2.Navigate("https://e621.net/robots.txt");
                            await Task.Delay(1200);

                            // Берём актуальный пост для теста скачивания через CDP
                            using var http = new HttpClient();
                            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BooruApi.BuildE621UserAgent(null));
                            var posts = BooruApi.ParseE621PostList(await http.GetStringAsync("https://e621.net/posts.json?limit=3&tags=rating:s"));
                            string imgUrl = posts.First(p => !p.IsVideo && !string.IsNullOrEmpty(p.FileUrl)).FileUrl!;

                            string ftJson = await wv.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}");
                            using var ftDoc = JsonDocument.Parse(ftJson);
                            string frameId = ftDoc.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString()!;

                            string resJson = await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                                "Network.loadNetworkResource",
                                JsonSerializer.Serialize(new { frameId, url = imgUrl, options = new { disableCache = false, includeCredentials = true } }));

                            using var resDoc = JsonDocument.Parse(resJson);
                            var res = resDoc.RootElement.GetProperty("resource");
                            string handle = res.GetProperty("stream").GetString()!;

                            int total = 0;
                            try
                            {
                                while (true)
                                {
                                    string cJson = await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                                        "IO.read", JsonSerializer.Serialize(new { handle, size = 65536 }));
                                    using var cDoc = JsonDocument.Parse(cJson);
                                    string data = cDoc.RootElement.GetProperty("data").GetString()!;
                                    bool b64 = cDoc.RootElement.TryGetProperty("base64Encoded", out var bp) && bp.GetBoolean();
                                    total += b64 ? Convert.FromBase64String(data).Length : Encoding.UTF8.GetByteCount(data);
                                    if (cDoc.RootElement.GetProperty("eof").GetBoolean()) break;
                                }
                            }
                            finally
                            {
                                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync("IO.close", JsonSerializer.Serialize(new { handle }));
                            }

                            tcs.TrySetResult(total);
                        }
                        catch (Exception ex)
                        {
                            tcs.TrySetException(ex);
                        }
                        finally
                        {
                            win?.Close();
                            disp?.InvokeShutdown();
                        }
                    };

                    win.Show();
                    System.Windows.Threading.Dispatcher.Run();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();

            int downloadedBytes = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(downloadedBytes > 256);
        }
    }
}
