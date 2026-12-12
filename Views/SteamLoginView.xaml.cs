using HydraTorrent.Services.Steam;
using Playnite.SDK;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HydraTorrent.Views
{
    /// <summary>
    /// Signs in to Steam through Aurelia: QR code for the Steam Mobile app, or account name + password
    /// with a Steam Guard code when Steam asks. Aurelia keeps the session (encrypted with a key in the
    /// Windows Credential Manager); the plugin never stores the password.
    /// </summary>
    public partial class SteamLoginView : UserControl
    {
        private readonly AureliaCli _cli;
        private CancellationTokenSource _cts;
        private TaskCompletionSource<string> _guardCode;
        private bool _busy;

        /// <summary>The account name after a successful sign-in.</summary>
        public string SignedInAccount { get; private set; }

        /// <summary>Raised when the dialog should close.</summary>
        public event Action RequestClose;

        public SteamLoginView(AureliaCli cli)
        {
            _cli = cli;
            InitializeComponent();
            Loaded += (s, e) => StartQr();
            Unloaded += (s, e) => Cancel();
        }

        private static string L(string key) => ResourceProvider.GetString("LOC_HydraTorrent_" + key);

        private void SetStatus(string text, bool error = false)
        {
            Dispatcher.Invoke(() =>
            {
                txtStatus.Text = text;
                txtStatus.Foreground = error ? Brushes.OrangeRed : (Brush)new BrushConverter().ConvertFrom("#2ECC71");
            });
        }

        private void Cancel()
        {
            try { _cts?.Cancel(); } catch { }
            _guardCode?.TrySetResult(null);
        }

        // ── QR ─────────────────────────────────────────────────────────────

        private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.Source != tabs || !IsLoaded) return;
            if (tabs.SelectedItem == tabQr) StartQr();
            else Cancel();   // a waiting QR login would block a password login
        }

        private void BtnQrRetry_Click(object sender, RoutedEventArgs e) => StartQr();

        private async void StartQr()
        {
            if (_busy) return;
            _busy = true;
            Cancel();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            btnQrRetry.Visibility = Visibility.Collapsed;
            imgQr.Source = null;
            txtQrWaiting.Visibility = Visibility.Visible;
            SetStatus(L("SteamLoginQrWaiting"));

            try
            {
                var r = await Task.Run(() => _cli.LoginWithQrAsync(
                    url => Dispatcher.Invoke(() => ShowQr(url)),
                    () => SetStatus(L("SteamLoginQrScanned")),
                    300, ct));
                if (ct.IsCancellationRequested) return;
                await FinishAsync(r);
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message, true);
            }
            finally
            {
                _busy = false;
                if (SignedInAccount == null && tabs.SelectedItem == tabQr)
                    btnQrRetry.Visibility = Visibility.Visible;
            }
        }

        private void ShowQr(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            try
            {
                imgQr.Source = RenderQr(QrCodeEncoder.Encode(url, QrErrorCorrection.Medium));
                txtQrWaiting.Visibility = Visibility.Collapsed;
                SetStatus(L("SteamLoginQrShown"));
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message, true);
            }
        }

        /// <summary>Draws the modules as a vector image with the 4-module quiet zone QR readers expect.</summary>
        public static ImageSource RenderQr(bool[,] modules)
        {
            int size = modules.GetLength(0);
            const int quiet = 4;
            var dark = new GeometryGroup { FillRule = FillRule.Nonzero };
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    if (modules[y, x])
                        dark.Children.Add(new RectangleGeometry(new Rect(x + quiet, y + quiet, 1, 1)));

            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(Brushes.White, null,
                new RectangleGeometry(new Rect(0, 0, size + quiet * 2, size + quiet * 2))));
            group.Children.Add(new GeometryDrawing(Brushes.Black, null, dark));
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }

        // ── Password ───────────────────────────────────────────────────────

        private void Password_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) BtnSignIn_Click(sender, e);
        }

        private void Guard_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) BtnSignIn_Click(sender, e);
        }

        private async void BtnSignIn_Click(object sender, RoutedEventArgs e)
        {
            // Second click while Steam waits for a code: send it.
            if (_guardCode != null && !_guardCode.Task.IsCompleted)
            {
                if (!string.IsNullOrWhiteSpace(txtGuard.Text)) _guardCode.TrySetResult(txtGuard.Text.Trim());
                return;
            }
            if (_busy) return;

            var user = txtUser.Text.Trim();
            var password = pwdPassword.Password;
            if (user.Length == 0 || password.Length == 0)
            {
                SetStatus(L("SteamLoginMissing"), true);
                return;
            }

            _busy = true;
            Cancel();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            btnSignIn.IsEnabled = false;
            SetStatus(L("SteamLoginSigningIn"));
            var guardUpFront = pnlGuard.Visibility == Visibility.Visible ? txtGuard.Text : null;

            try
            {
                var r = await Task.Run(() => _cli.LoginWithPasswordAsync(user, password, guardUpFront, AskGuardCode,
                    () => SetStatus(L("SteamLoginApproveInApp")), ct));
                if (ct.IsCancellationRequested) return;
                await FinishAsync(r);
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message, true);
            }
            finally
            {
                _busy = false;
                _guardCode = null;
                btnSignIn.IsEnabled = true;
                btnSignIn.Content = L("SteamLoginSignIn");
            }
        }

        /// <summary>Runs on Aurelia's output thread: shows the code box and waits for the user (or cancel).</summary>
        private string AskGuardCode(string type)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _guardCode = tcs;
            Dispatcher.Invoke(() =>
            {
                pnlGuard.Visibility = Visibility.Visible;
                txtGuardPrompt.Text = L(type == "email" ? "SteamLoginGuardEmail" : "SteamLoginGuardDevice");
                txtGuard.Text = "";
                txtGuard.Focus();
                btnSignIn.IsEnabled = true;
                btnSignIn.Content = L("SteamLoginSubmitCode");
                SetStatus(L("SteamLoginGuardNeeded"));
            });
            var code = tcs.Task.GetAwaiter().GetResult();
            Dispatcher.Invoke(() =>
            {
                btnSignIn.IsEnabled = false;
                SetStatus(L("SteamLoginSigningIn"));
            });
            return code;
        }

        // ── Result ─────────────────────────────────────────────────────────

        private async Task FinishAsync(AureliaRunResult r)
        {
            if (r.Ok)
            {
                var health = await Task.Run(() => _cli.GetHealthAsync());
                SignedInAccount = health.Account ?? (string)(r.Json as Newtonsoft.Json.Linq.JObject)?["account"] ?? "Steam";
                SetStatus(string.Format(L("SteamLoginSignedIn"), SignedInAccount));
                imgQr.Source = null;
                await Task.Delay(900);
                RequestClose?.Invoke();
                return;
            }

            string message;
            switch (r.Error?.Type)
            {
                case "login_denied": message = L("SteamLoginDenied"); break;
                case "login_expired":
                case "timeout": message = L("SteamLoginExpired"); break;
                case "rate_limited": message = L("SteamLoginRateLimited"); break;
                case "cancelled": message = L("SteamLoginCancelled"); break;
                default: message = r.Error?.ToString() ?? $"exit code {r.ExitCode}"; break;
            }
            SetStatus(message, true);
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Cancel();
            RequestClose?.Invoke();
        }
    }
}
