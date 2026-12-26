using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Windows;
using System.Windows.Media;

namespace ArtFinder
{
    public partial class ApiSettingsWindow : Window
    {
        private readonly HttpClient _http;
        private readonly string _browserUserAgent;
        private bool _suppressAutoParse;
        private CancellationTokenSource? _testCts;

        public string E621Login    { get; private set; }
        public string E621ApiKey   { get; private set; }
        public string Rule34UserId { get; private set; }
        public string Rule34ApiKey { get; private set; }

        public ApiSettingsWindow(
            string e621Login,
            string e621ApiKey,
            string rule34UserId,
            string rule34ApiKey,
            HttpClient http,
            string browserUserAgent)
        {
            InitializeComponent();
            _http = http;
            _browserUserAgent = browserUserAgent;

            SourceInitialized += (s, e) => WindowTheme.ApplyDark(this);
            Closed += (s, e) => { _testCts?.Cancel(); _testCts?.Dispose(); };

            _suppressAutoParse = true;
            TxtE621Login.Text   = e621Login;
            PwdE621Key.Password = e621ApiKey;
            TxtR34UserId.Text   = rule34UserId;
            PwdR34Key.Password  = rule34ApiKey;
            _suppressAutoParse = false;

            E621Login    = e621Login;
            E621ApiKey   = e621ApiKey;
            Rule34UserId = rule34UserId;
            Rule34ApiKey = rule34ApiKey;
        }

        // Если пользователь вставил строку вида "&api_key=...&user_id=..." в любое из полей rule34,
        // автоматически раскладываем User ID и API Key по местам.
        private void TxtR34UserId_TextChanged(object s, System.Windows.Controls.TextChangedEventArgs e) =>
            TrySplitPastedRule34Query(TxtR34UserId.Text);

        private void PwdR34Key_PasswordChanged(object s, RoutedEventArgs e) =>
            TrySplitPastedRule34Query(PwdR34Key.Password);

        private void TrySplitPastedRule34Query(string text)
        {
            if (_suppressAutoParse) return;
            if (!text.Contains("api_key=", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("user_id=", StringComparison.OrdinalIgnoreCase))
                return;

            var (u, k) = BooruApi.NormalizeRule34Credentials(TxtR34UserId.Text, PwdR34Key.Password);
            _suppressAutoParse = true;
            if (!string.IsNullOrEmpty(u)) TxtR34UserId.Text = u;
            if (!string.IsNullOrEmpty(k)) PwdR34Key.Password = k;
            _suppressAutoParse = false;
        }

        private void ShowVerifyMessage(string msg, bool? ok)
        {
            TxtVerifyStatus.Visibility = Visibility.Visible;
            TxtVerifyStatus.Text = msg;
            string brushKey = ok switch
            {
                true => "StatusOk",
                false => "StatusError",
                null => "TextMuted"
            };
            TxtVerifyStatus.Foreground = (Brush)FindResource(brushKey);
        }

        private CancellationToken BeginTest()
        {
            _testCts?.Cancel();
            _testCts?.Dispose();
            _testCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return _testCts.Token;
        }

        private async void BtnTestE621_Click(object s, RoutedEventArgs e)
        {
            var (login, key) = BooruApi.NormalizeE621Credentials(TxtE621Login.Text, PwdE621Key.Password);
            if ((login.Length > 0) != (key.Length > 0))
            {
                ShowVerifyMessage("⚠ Для авторизации на e621 заполните и Логин, и API Key (или очистите оба поля).", ok: false);
                return;
            }

            bool hasAuth = BooruApi.HasE621Credentials(login, key);
            var ct = BeginTest();
            BtnTestE621.IsEnabled = false;
            ShowVerifyMessage("⏳ Проверка подключения к e621.net…", ok: null);

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://e621.net/posts.json?limit=1&tags=rating:s");
                req.Headers.TryAddWithoutValidation("User-Agent", BooruApi.BuildE621UserAgent(login));
                if (hasAuth)
                    req.Headers.Authorization = new AuthenticationHeaderValue("Basic", BooruApi.BuildE621BasicAuth(login, key));

                using var resp = await _http.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    ShowVerifyMessage("❌ " + BooruApi.DescribeE621HttpError(resp.StatusCode, body, hasAuth), ok: false);
                    return;
                }

                var posts = BooruApi.ParseE621PostList(body);
                ShowVerifyMessage(hasAuth
                    ? $"✔ e621 API: авторизация «{login}» успешна (отвечает актуальный JSON API, получено постов: {posts.Count})."
                    : $"✔ e621 API: анонимный доступ работает (получено постов: {posts.Count}).",
                    ok: true);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                ShowVerifyMessage($"❌ e621 API: {ex.Message}", ok: false);
            }
            finally
            {
                BtnTestE621.IsEnabled = true;
            }
        }

        private async void BtnTestR34_Click(object s, RoutedEventArgs e)
        {
            var (userId, key) = BooruApi.NormalizeRule34Credentials(TxtR34UserId.Text, PwdR34Key.Password);
            if (userId.Length == 0 && key.Length == 0)
            {
                ShowVerifyMessage("ℹ Ключи rule34 не указаны: приложение будет читать посты напрямую через встроенный браузер.", ok: null);
                return;
            }
            if (userId.Length == 0 || key.Length == 0)
            {
                ShowVerifyMessage("⚠ Для api.rule34.xxx укажите одновременно и User ID, и API Key.", ok: false);
                return;
            }

            var ct = BeginTest();
            BtnTestR34.IsEnabled = false;
            ShowVerifyMessage("⏳ Проверка ключей на api.rule34.xxx…", ok: null);

            try
            {
                string url = BooruApi.BuildRule34ListApiUrl("safe", pageIndex: 0, limit: 1, userId, key);
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", _browserUserAgent);

                using var resp = await _http.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    ShowVerifyMessage($"❌ api.rule34.xxx: HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}", ok: false);
                    return;
                }

                var posts = BooruApi.ParseRule34ApiPosts(body);
                ShowVerifyMessage($"✔ rule34 API: авторизация (User ID {userId}) работает корректно (получено постов: {posts.Count}).", ok: true);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                ShowVerifyMessage($"❌ {ex.Message}", ok: false);
            }
            finally
            {
                BtnTestR34.IsEnabled = true;
            }
        }

        private void BtnSave_Click(object s, RoutedEventArgs e)
        {
            var (e6Login, e6Key) = BooruApi.NormalizeE621Credentials(TxtE621Login.Text, PwdE621Key.Password);
            if ((e6Login.Length > 0) != (e6Key.Length > 0))
            {
                ShowVerifyMessage("⚠ На e621 нужно заполнить оба поля (Логин и API Key) либо оставить оба пустыми.", ok: false);
                return;
            }

            var (r34User, r34Key) = BooruApi.NormalizeRule34Credentials(TxtR34UserId.Text, PwdR34Key.Password);
            if ((r34User.Length > 0) != (r34Key.Length > 0))
            {
                ShowVerifyMessage("⚠ На rule34 нужно заполнить оба поля (User ID и API Key) либо оставить оба пустыми.", ok: false);
                return;
            }

            E621Login    = e6Login;
            E621ApiKey   = e6Key;
            Rule34UserId = r34User;
            Rule34ApiKey = r34Key;
            DialogResult = true;
        }

        private void BtnCancel_Click(object s, RoutedEventArgs e) => DialogResult = false;
    }
}
