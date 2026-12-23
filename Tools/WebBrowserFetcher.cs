// Isolated headless WebView2 fetcher for JS-rendered or bot-protected web pages.
using System.Net;
using System.Text.Json;
using System.Threading;
using LocalAgenticHydra.Core;
using Microsoft.Web.WebView2.Core;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;
using Wv2WinForms = Microsoft.Web.WebView2.WinForms;

namespace LocalAgenticHydra.Tools;

public static class WebBrowserFetcher
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> HostBlocked = new(StringComparer.OrdinalIgnoreCase);
    private static WinForms.Control _host;
    private static Wv2WinForms.WebView2 _wv;
    private static bool _initFailed;

    public static async Task<string> FetchTextAsync(string url, CancellationToken ct)
    {
        if (_initFailed) return null;
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initFailed) return null;
            var host = await EnsureHostAsync(ct).ConfigureAwait(false);
            if (host == null || _wv?.CoreWebView2 == null) return null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            return await InvokeOnHostAsync(host, () => NavigateAndExtractAsync(url, cts.Token), cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static Task<WinForms.Control> EnsureHostAsync(CancellationToken ct)
    {
        if (_host != null && !_host.IsDisposed && _wv?.CoreWebView2 != null)
            return Task.FromResult(_host);

        var ready = new TaskCompletionSource<WinForms.Control>(TaskCreationOptions.RunContinuationsAsynchronously);
        var th = new Thread(() =>
        {
            try
            {
                Directory.CreateDirectory(AppPaths.WebViewDir);
                var frm = new WinForms.Form
                {
                    ShowInTaskbar = false,
                    FormBorderStyle = WinForms.FormBorderStyle.None,
                    Size = new Drawing.Size(1280, 800),
                    Location = new Drawing.Point(-32000, -32000),
                    Opacity = 0
                };
                var wv = new Wv2WinForms.WebView2 { Dock = WinForms.DockStyle.Fill };
                frm.Controls.Add(wv);
                frm.Load += async (_, _) =>
                {
                    try
                    {
                        var env = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewDir);
                        await wv.EnsureCoreWebView2Async(env);
                        wv.CoreWebView2.Settings.AreDefaultScriptDialogsEnabled = false;
                        wv.CoreWebView2.Settings.IsStatusBarEnabled = false;
                        wv.CoreWebView2.Settings.AreDevToolsEnabled = false;
                        wv.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
                        wv.CoreWebView2.NavigationStarting += (_, e) =>
                        {
                            try
                            {
                                var uri = WorkspaceGuard.ValidatePublicUrl(e.Uri);
                                if (IPAddress.TryParse(uri.DnsSafeHost, out var ip) && WorkspaceGuard.IsPrivateOrReserved(ip))
                                {
                                    e.Cancel = true;
                                    return;
                                }
                                if (HostBlocked.TryGetValue(uri.DnsSafeHost, out var blocked))
                                {
                                    if (blocked) e.Cancel = true;
                                    return;
                                }
                                // Warm DNS classification off the STA thread to avoid blocking WebView2.
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        var addrs = await Dns.GetHostAddressesAsync(uri.DnsSafeHost).ConfigureAwait(false);
                                        var isBad = addrs.Any(WorkspaceGuard.IsPrivateOrReserved);
                                        HostBlocked[uri.DnsSafeHost] = isBad;
                                        if (isBad && !frm.IsDisposed)
                                            frm.BeginInvoke(() => { try { wv.CoreWebView2?.Stop(); } catch { } });
                                    }
                                    catch { HostBlocked[uri.DnsSafeHost] = true; }
                                });
                            }
                            catch { e.Cancel = true; }
                        };
                        _host = frm;
                        _wv = wv;
                        ready.TrySetResult(frm);
                    }
                    catch
                    {
                        _initFailed = true;
                        ready.TrySetResult(null);
                        frm.Close();
                        WinForms.Application.ExitThread();
                    }
                };
                // Create handle without flashing a visible window on screen.
                var _ = frm.Handle;
                wv.CreateControl();
                frm.Show();
                frm.Hide();
                WinForms.Application.Run();
            }
            catch
            {
                _initFailed = true;
                ready.TrySetResult(null);
            }
        });
        th.IsBackground = true;
        th.SetApartmentState(ApartmentState.STA);
        th.Start();

        var reg = ct.Register(() => ready.TrySetCanceled(ct));
        return ready.Task.ContinueWith(t => { reg.Dispose(); return t.GetAwaiter().GetResult(); },
            TaskContinuationOptions.ExecuteSynchronously);
    }

    private static Task<T> InvokeOnHostAsync<T>(WinForms.Control host, Func<Task<T>> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        host.BeginInvoke(new Action(async () =>
        {
            try
            {
                tcs.TrySetResult(await work());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                reg.Dispose();
            }
        }));
        return tcs.Task;
    }

    private static async Task<string> NavigateAndExtractAsync(string url, CancellationToken ct)
    {
        var core = _wv.CoreWebView2;
        var navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDone(object _, CoreWebView2NavigationCompletedEventArgs e) => navTcs.TrySetResult(e.IsSuccess);

        core.NavigationCompleted += OnDone;
        using var reg = ct.Register(() =>
        {
            try { core.Stop(); } catch { }
            navTcs.TrySetCanceled(ct);
        });

        try
        {
            core.Navigate(url);
            var ok = await navTcs.Task;
            if (!ok || ct.IsCancellationRequested) return null;
            // Allow short client-side redirects (e.g., Google News) and JS hydration to settle.
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(350, ct);
                var locJson = await core.ExecuteScriptAsync("window.location.href");
                var loc = JsonSerializer.Deserialize<string>(locJson) ?? "";
                if (!loc.StartsWith("https://news.google.com/rss/articles/", StringComparison.OrdinalIgnoreCase))
                    break;
            }
            ct.ThrowIfCancellationRequested();

            var txtJson = await core.ExecuteScriptAsync(
                "document.body ? (document.body.innerText || document.body.textContent || '') : ''");
            var txt = JsonSerializer.Deserialize<string>(txtJson)?.Trim() ?? "";
            return string.IsNullOrWhiteSpace(txt) ? null : txt;
        }
        finally
        {
            core.NavigationCompleted -= OnDone;
        }
    }
}
