using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RorexAutoResume.Infrastructure.Artifacts;

namespace RorexAutoResume.App;

public sealed class WebViewPdfCallback(WebView2 webView) : IHtmlToPdfCallback
{
    private readonly WebView2 _webView = webView ?? throw new ArgumentNullException(nameof(webView));
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<ReadOnlyMemory<byte>> PrintToPdfAsync(
        string html,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(html);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var operation = _webView.Dispatcher.InvokeAsync(
                () => PrintOnUiAsync(html, cancellationToken),
                DispatcherPriority.Normal,
                cancellationToken);
            return await operation.Task.Unwrap().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ReadOnlyMemory<byte>> PrintOnUiAsync(
        string html,
        CancellationToken cancellationToken)
    {
        var core = _webView.CoreWebView2
            ?? throw new InvalidOperationException("The PDF WebView is not initialized.");
        var navigation = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args) =>
            navigation.TrySetResult(args);

        core.NavigationCompleted += OnNavigationCompleted;
        try
        {
            _webView.NavigateToString(html);
            var result = await navigation.Task.WaitAsync(cancellationToken);
            if (!result.IsSuccess)
            {
                throw new InvalidOperationException($"PDF preview navigation failed ({result.WebErrorStatus}).");
            }
        }
        finally
        {
            core.NavigationCompleted -= OnNavigationCompleted;
        }

        await core.ExecuteScriptAsync(
            "new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
        var temporary = Path.Combine(Path.GetTempPath(), $"rorex-{Guid.NewGuid():N}.pdf");
        try
        {
            var succeeded = await core.PrintToPdfAsync(temporary);
            cancellationToken.ThrowIfCancellationRequested();
            if (!succeeded || !File.Exists(temporary))
            {
                throw new InvalidOperationException("WebView2 did not create a PDF file.");
            }

            var bytes = await File.ReadAllBytesAsync(temporary, cancellationToken);
            PdfFileValidator.Validate(bytes);
            return bytes;
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
