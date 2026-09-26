using Microsoft.Web.WebView2.Core;

namespace SceneGallery.Plugin.FanboxWebView2;

/// <summary>Browser-only thread boundary. Application services must use IFanboxMetadataClient.</summary>
internal interface IFanboxWebViewHost
{
    Task EnsureInitializedAsync();
    Task RunOnWebViewThread(Func<CoreWebView2, Task> action);
    Task<T> RunOnWebViewThread<T>(Func<CoreWebView2, Task<T>> action);
    CoreWebView2WebResourceRequest CreateWebResourceGetRequest(string url, string headers);
    Task ShowChallengeWindowAsync(string pageUrl);
    Task HideChallengeWindowAsync();
}
