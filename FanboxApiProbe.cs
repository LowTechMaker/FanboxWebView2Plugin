using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using SceneGallery.PluginCore.WebView;

namespace SceneGallery.Plugin.FanboxWebView2;

// Browser script implementation: retain AsTask/WaitAsync/abandoned observer as one lifecycle block.
internal sealed class FanboxApiProbe(IWebViewPage host, Action<string> log)
{
    private readonly Action<string> _log = log;
    internal Task<FanboxNavigationResult> FetchAsync(string apiUrl, CancellationToken ct)
        => host.RunOnWebViewThread(webView => FetchApiAsync(webView, apiUrl, ct));

    private async Task<FanboxNavigationResult> FetchApiAsync(
        CoreWebView2 webView,
        string apiUrl,
        CancellationToken ct)
    {
        var apiUrlLiteral = JsonSerializer.Serialize(apiUrl);
        var script = $$"""
            (async () => {
              try {
                const response = await fetch({{apiUrlLiteral}}, {
                  credentials: "include",
                  headers: { "accept": "application/json, text/plain, */*" }
                });
                const body = await response.text();
                return JSON.stringify({
                  ok: response.ok,
                  status: response.status,
                  contentType: response.headers.get("content-type"),
                  body
                });
              } catch (error) {
                const details = {
                  name: String(error && error.name ? error.name : ""),
                  message: String(error && error.message ? error.message : ""),
                  stack: String(error && error.stack ? error.stack : ""),
                  href: String(location && location.href ? location.href : ""),
                  origin: String(location && location.origin ? location.origin : ""),
                  readyState: String(document && document.readyState ? document.readyState : "")
                };
                return JSON.stringify({
                  ok: false,
                  status: 0,
                  contentType: null,
                  body: JSON.stringify(details)
                });
              }
            })();
            """;

        var scriptTask = webView.ExecuteScriptAsync(script).AsTask();
        string scriptResult;
        try
        {
            scriptResult = await scriptTask.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ObserveAbandonedScript(scriptTask, apiUrl);
            throw;
        }

        var resultJson = WebViewPage.UnwrapScriptResult(scriptResult);
        return JsonSerializer.Deserialize<FanboxNavigationResult>(resultJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        }) ?? new FanboxNavigationResult(false, 0, null, "No result");
    }

    private void ObserveAbandonedScript(Task scriptTask, string apiUrl)
    {
        _ = scriptTask.ContinueWith(
            completed =>
            {
                var error = completed.Exception!.GetBaseException();
                _log($"Fanbox WebView2 API script failed after its caller stopped waiting for {apiUrl}: {error.Message}");
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
