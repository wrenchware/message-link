using System.Net;
using MessageLink.Presentation.Services;

internal static class GifCatalogChecks
{
    public static async Task RunAsync()
    {
        using var http = new HttpClient(new Handler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            Check(url.StartsWith("https://api.giphy.com/v1/gifs/search?"));
            Check(url.Contains("q=cat%20%26%20dog") && url.Contains("offset=24") && request.Headers.Authorization is null);
            return new(HttpStatusCode.OK) { Content = new StringContent("""
                {"data":[{"title":"Cat","images":{"fixed_height":{"url":"https://media.giphy.com/media/id/200.gif?x=1"},"original":{"url":"https://media.giphy.com/media/id/giphy.gif?x=2"}}}],"pagination":{"total_count":26}}
                """) };
        }));
        var catalog = new GiphyCatalog(http);
        var page = await catalog.SearchAsync("fake-key", "cat & dog", 24, default);
        Check(page.HasMore && page.NextOffset == 25 && page.Items[0].Original.Query == "?x=2");
        foreach (var invalid in new[] { "http://media.giphy.com/a", "https://giphy.com.evil.test/a", "file:///a", "https://user@media.giphy.com/a" })
        {
            try { GiphyCatalog.MediaUri(invalid); throw new Exception("Unsafe media accepted"); }
            catch (InvalidDataException) { }
        }
        using var limited = new HttpClient(new Handler(_ => new(HttpStatusCode.TooManyRequests)));
        try { await new GiphyCatalog(limited).SearchAsync("secret-key", "", 0, default); throw new Exception("Rate limit ignored"); }
        catch (InvalidOperationException ex) { Check(ex.Message.Contains("limit") && !ex.ToString().Contains("secret-key")); }
        using var malformed = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent("not a gif") }));
        try { await new GiphyCatalog(malformed).DownloadAsync(new("https://media.giphy.com/a"), default); throw new Exception("Bad GIF accepted"); }
        catch (InvalidDataException) { }
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        try { await catalog.SearchAsync("fake-key", "cat & dog", 24, cancellation.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS GIF catalog encoding, pagination, media-host validation, rate limits, format validation and cancellation");
    }
    private static void Check(bool value) { if (!value) throw new Exception("GIF catalog assertion failed"); }
}

// An HttpClient handler that answers every request with the given function.
sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> action) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    { cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(action(request)); }
}
