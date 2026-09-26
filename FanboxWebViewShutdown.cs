namespace SceneGallery.Plugin.FanboxWebView2;

/// <summary>Closes a captured browser session on its owning dispatcher before shutting down the queue.</summary>
internal static class FanboxWebViewShutdown
{
    internal static async Task RunAsync(Func<Action, bool> enqueueClose, Action close, Func<Task> shutdownQueue)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!enqueueClose(() =>
        {
            try { close(); closed.TrySetResult(); }
            catch (Exception ex) { closed.TrySetException(ex); }
        }))
        {
            // Calling COM/DestroyWindow from the caller thread is unsafe. Report the failure;
            // the caller must not interpret an unavailable dispatcher as a successful close.
            throw new InvalidOperationException("Fanbox browser dispatcher rejected teardown; thread-affine cleanup was not executed.");
        }
        try { await closed.Task.ConfigureAwait(false); }
        finally { await shutdownQueue().ConfigureAwait(false); }
    }
}
