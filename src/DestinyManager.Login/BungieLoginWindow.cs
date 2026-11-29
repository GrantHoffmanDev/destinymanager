using System.Web;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DestinyManager.Login;

/// <summary>
/// Shows Bungie's sign-in page in an embedded Edge (WebView2) window and captures the OAuth code
/// when Bungie redirects to the app's redirect URL. The redirect is intercepted before it loads,
/// so no local HTTPS server or certificate is needed.
/// </summary>
public static class BungieLoginWindow
{
    /// <returns>The authorization code, or null if the user closed the window.</returns>
    public static Task<string?> GetAuthorizationCodeAsync(string authorizeUrl, string expectedState, string userDataFolder)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Application.EnableVisualStyles();
                using var form = new LoginForm(authorizeUrl, expectedState, userDataFolder);
                Application.Run(form);
                if (form.Error is not null) tcs.TrySetException(form.Error);
                else tcs.TrySetResult(form.Code);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    sealed class LoginForm : Form
    {
        readonly string _url;
        readonly string _state;
        readonly string _dataFolder;
        readonly WebView2 _web = new() { Dock = DockStyle.Fill };

        public string? Code { get; private set; }
        public Exception? Error { get; private set; }

        public LoginForm(string url, string state, string dataFolder)
        {
            _url = url;
            _state = state;
            _dataFolder = dataFolder;
            Text = "Sign in to Bungie.net - Destiny Manager";
            Width = 560;
            Height = 780;
            StartPosition = FormStartPosition.CenterScreen;
            Controls.Add(_web);
            Load += OnLoadAsync;
        }

        async void OnLoadAsync(object? sender, EventArgs e)
        {
            try
            {
                Directory.CreateDirectory(_dataFolder);
                var env = await CoreWebView2Environment.CreateAsync(null, _dataFolder);
                await _web.EnsureCoreWebView2Async(env);
                _web.CoreWebView2.NavigationStarting += OnNavigationStarting;
                _web.CoreWebView2.Navigate(_url);
            }
            catch (Exception ex)
            {
                Error = new InvalidOperationException("The built-in sign-in window couldn't start (is the Microsoft Edge WebView2 runtime installed?). " + ex.Message, ex);
                Close();
            }
        }

        void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)) return;
            if (uri.Host.EndsWith("bungie.net", StringComparison.OrdinalIgnoreCase)) return;

            var query = HttpUtility.ParseQueryString(uri.Query);
            var code = query["code"];
            if (string.IsNullOrEmpty(code)) return;

            e.Cancel = true;
            if (query["state"] != _state)
            {
                Error = new InvalidOperationException("Sign-in response didn't match this request (state mismatch). Please try again.");
            }
            else
            {
                Code = code;
            }
            BeginInvoke(new Action(Close));
        }
    }
}
