using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace HydraTorrent.Services.Downloads.Hosters
{
    /// <summary>
    /// Gofile's API now requires an "X-Website-Token" computed by obfuscated in-page JavaScript.
    /// Instead of reverse-engineering it (Hydra runs the script in a Node VM), we let the real page
    /// run inside a hidden WebView2, capture the api.gofile.io/contents response it makes, and
    /// reuse its account token for the actual file download.
    /// </summary>
    internal static class GofileResolver
    {
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        private static CoreWebView2Environment _environment;

        public static async Task<List<ResolvedFile>> ResolveAsync(string uri, CancellationToken ct)
        {
            var id = new Uri(uri).AbsolutePath.TrimEnd('/').Split('/').LastOrDefault();
            if (string.IsNullOrEmpty(id)) throw new HosterException("Unrecognised Gofile link: " + uri);

            if (Application.Current == null || !CloudflareBypassService.IsWebView2Available())
                throw new HosterException("Gofile links need the Microsoft Edge WebView2 Runtime");

            await Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (json, token) = await CaptureAsync(id, ct).ConfigureAwait(false);
                return Parse(json, token);
            }
            finally
            {
                Gate.Release();
            }
        }

        private static async Task<(string json, string token)> CaptureAsync(string id, CancellationToken ct)
        {
            var jsonTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            string bearer = null;
            Window window = null;
            WebView2 view = null;

            var dispatcher = Application.Current.Dispatcher;
            try
            {
                await dispatcher.InvokeAsync(async () =>
                {
                    if (_environment == null)
                    {
                        var folder = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            "Playnite", "HydraTorrent", "WebView2Hosters");
                        Directory.CreateDirectory(folder);
                        _environment = await CoreWebView2Environment.CreateAsync(null, folder);
                    }

                    // Off-screen, never activated: WebView2 needs a real HWND to initialise.
                    window = new Window
                    {
                        Width = 800, Height = 600, Left = -20000, Top = -20000,
                        WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
                        Title = "HydraTorrent Gofile"
                    };
                    view = new WebView2();
                    window.Content = view;
                    window.Show();

                    await view.EnsureCoreWebView2Async(_environment);
                    view.CoreWebView2.Settings.AreDefaultScriptDialogsEnabled = false;
                    view.CoreWebView2.Settings.AreDevToolsEnabled = false;

                    view.CoreWebView2.WebResourceResponseReceived += async (s, e) =>
                    {
                        try
                        {
                            if (e.Request.Uri.IndexOf("api.gofile.io/contents/", StringComparison.OrdinalIgnoreCase) < 0)
                                return;

                            if (e.Request.Headers.Contains("Authorization"))
                                bearer = e.Request.Headers.GetHeader("Authorization");

                            using (var stream = await e.Response.GetContentAsync())
                            {
                                if (stream == null) return;
                                using (var reader = new StreamReader(stream))
                                    jsonTcs.TrySetResult(await reader.ReadToEndAsync());
                            }
                        }
                        catch (Exception ex)
                        {
                            jsonTcs.TrySetException(ex);
                        }
                    };

                    view.CoreWebView2.Navigate($"https://gofile.io/d/{id}");
                }).Task.Unwrap().ConfigureAwait(false);

                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(45));
                    using (timeout.Token.Register(() => jsonTcs.TrySetCanceled()))
                    {
                        string json;
                        try
                        {
                            json = await jsonTcs.Task.ConfigureAwait(false);
                        }
                        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new HosterException("Gofile did not respond in time");
                        }

                        string token = bearer?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true
                            ? bearer.Substring(7).Trim()
                            : null;

                        if (string.IsNullOrEmpty(token))
                        {
                            token = await dispatcher.InvokeAsync(async () =>
                            {
                                var cookies = await view.CoreWebView2.CookieManager.GetCookiesAsync("https://gofile.io");
                                return cookies.FirstOrDefault(c => c.Name == "accountToken")?.Value;
                            }).Task.Unwrap().ConfigureAwait(false);
                        }

                        return (json, token);
                    }
                }
            }
            finally
            {
                await dispatcher.InvokeAsync(() =>
                {
                    try { view?.Dispose(); } catch { }
                    try { window?.Close(); } catch { }
                });
            }
        }

        private static List<ResolvedFile> Parse(string json, string token)
        {
            var root = JObject.Parse(json);
            var status = (string)root["status"];
            if (status != "ok")
            {
                switch (status)
                {
                    case "error-notFound": throw new HosterException("Gofile: file not found");
                    case "error-passwordRequired": throw new HosterException("Gofile: folder is password protected");
                    case "error-rateLimit": throw new HosterException("Gofile: rate limit reached, try again later");
                    default: throw new HosterException("Gofile: " + (status ?? "unknown error"));
                }
            }

            var files = new List<ResolvedFile>();
            Collect(root["data"], files, token);
            if (files.Count == 0) throw new HosterException("Gofile: no downloadable files in this link");
            return files;
        }

        private static void Collect(JToken node, List<ResolvedFile> into, string token)
        {
            if (node == null) return;

            var type = (string)node["type"];
            if (type == "file")
            {
                var link = (string)node["link"];
                if (string.IsNullOrEmpty(link)) return;

                var f = new ResolvedFile
                {
                    Url = link,
                    FileName = (string)node["name"],
                    Size = (long?)node["size"]
                };
                if (!string.IsNullOrEmpty(token)) f.Headers["Cookie"] = "accountToken=" + token;
                into.Add(f);
                return;
            }

            if (node["canAccess"]?.Type == JTokenType.Boolean && !(bool)node["canAccess"]) return;

            var children = node["children"];
            if (children is JObject dict)
            {
                foreach (var child in dict.Properties().Select(p => p.Value)
                             .OrderBy(c => (string)c["name"], StringComparer.OrdinalIgnoreCase))
                    Collect(child, into, token);
            }
            else if (children is JArray arr)
            {
                foreach (var child in arr) Collect(child, into, token);
            }
        }
    }
}
