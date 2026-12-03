using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using MessageLink.Core.Services;

namespace MessageLink.Server.Network;

// A file from Hermes (wire format in docs/PROVIDERS.md, Hermes): POST /v1/reports/files, behind everything the report route
// checks first (the place, the token, the server stopping). The body is multipart/form-data with a length: an optional
// "caption" part, a report's text, then one "file" part named by its filename* (or filename) and typed by its
// Content-Type. The file is read into memory, never onto the disk in the clear, and kept sealed by the backend only
// once it is whole and within the limits; a refusal at any step keeps nothing.
internal sealed partial class NetworkServer
{
    /// <summary>How long a file's body may take to arrive: 100 MB over a slow tailnet link.</summary>
    internal TimeSpan FileReadLimit { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The least a file's transfer must keep up, upload or download: 16 KB a second over each 10 seconds.</summary>
    internal TransferPace FilePace { get; set; } = new(16 * 1024, TimeSpan.FromSeconds(10));

    // Room for the multipart framing and a caption around the file itself.
    private const long FileFraming = 64 * 1024;

    // One file's body in memory at a time: 100 MB each, so two at once would be the server's to carry for nothing. A
    // second is refused, not queued.
    private readonly SemaphoreSlim fileBodies = new(1, 1);

    private async Task FileReportAsync(HttpContext context, IAgentReports reports, byte[] hash, string tag)
    {
        var request = context.Request;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 70 } boundary)
        {
            await ReportAnswerAsync(context, StatusCodes.Status415UnsupportedMediaType, "refused", "type", tag).ConfigureAwait(false);
            return;
        }
        // A length up front, so a file too large is refused before a byte of it is read.
        if (request.ContentLength is not { } length)
        {
            await ReportAnswerAsync(context, StatusCodes.Status411LengthRequired, "refused", "length", tag).ConfigureAwait(false);
            return;
        }
        if (length > AgentReportRules.MaxFileBytes + FileFraming)
        {
            await ReportErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "file_too_large", tag).ConfigureAwait(false);
            return;
        }
        var keys = request.Headers["Idempotency-Key"];
        string? key = keys.Count == 0 ? null : keys.Count == 1 ? keys[0] : "";
        if (key is not null && !AgentReportRules.ValidKey(key))
        {
            await ReportErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_key", tag).ConfigureAwait(false);
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = AgentReportRules.MaxFileBytes + FileFraming;
        // Another file's body is being read: answered at once with 503, which says nothing was kept, rather than left
        // waiting until the client gives up and can't tell whether it arrived.
        if (!fileBodies.Wait(0))
        {
            await ReportAnswerAsync(context, StatusCodes.Status503ServiceUnavailable, "unavailable", "busy", tag).ConfigureAwait(false);
            return;
        }
        try
        {
            ReadFile read;
            // The deadline is this body's only rate: Kestrel's own (240 B/s after 5 s) would refuse a stall first, with
            // no reason the client can read.
            if (context.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } kestrelRate) kestrelRate.MinDataRate = null;
            using (var deadline = new TransferDeadline(context.RequestAborted, FileReadLimit, FilePace))
            {
                try { read = await ReadFileAsync(request.Body, boundary, length, deadline).ConfigureAwait(false); }
                catch (BadHttpRequestException tooLarge) when (tooLarge.StatusCode == StatusCodes.Status413PayloadTooLarge) { read = new(null, null, "file_too_large"); }
                // The framing broken: a missing boundary, a header too long, the body ending inside a part.
                catch (InvalidDataException) { read = new(null, null, "invalid_file"); }
                // Below the minimum rate, or past the transfer limit: the reason in the answer, for a client that is
                // still reading.
                catch (OperationCanceledException) when (deadline.Expired) { read = new(null, null, "too_slow"); }
                catch (Exception failure) when (failure is OperationCanceledException or IOException or BadHttpRequestException)
                {
                    await ReportAnswerAsync(context, StatusCodes.Status400BadRequest, "refused", "body", tag).ConfigureAwait(false);
                    return;
                }
            }
            if (read.Error is { } error)
            {
                await ReportErrorAsync(context, error == "file_too_large" ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status400BadRequest, error, tag).ConfigureAwait(false);
                return;
            }
            AgentReportResult outcome;
            try { outcome = await reports.DeliverFileAsync(hash, read.File!, read.Caption, key, context.RequestAborted).ConfigureAwait(false); }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                log($"hermes report outcome=failed kind=file error={failure.GetType().Name} tag={tag}");
                outcome = new(AgentReportOutcome.Unavailable, Tag: tag);
            }
            await ReportOutcomeAsync(context, outcome, read.Caption?.Length ?? 0, read.File!.Bytes.Length).ConfigureAwait(false);
        }
        finally { fileBodies.Release(); }
    }

    // What a file's body came to: the file and its caption, or the refusal's word.
    private sealed record ReadFile(AgentReportFile? File, string? Caption, string? Error);

    private static async Task<ReadFile> ReadFileAsync(Stream body, string boundary, long length, TransferDeadline deadline)
    {
        var cancellationToken = deadline.Token;
        var reader = new MultipartReader(boundary, body) { HeadersCountLimit = 8, HeadersLengthLimit = 4096, BodyLengthLimit = null };
        // No limit of the reader's own: it throws as a part crosses it, which read as a broken body (400) for a file
        // merely too large. Kestrel's cap bounds the whole body, and each part is read to its own limit below.
        string? caption = null;
        AgentReportFile? file = null;
        while (await reader.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false) is { } section)
        {
            if (file is not null || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase))
                return new(null, null, "invalid_file");
            var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
            if (name == "caption" && caption is null && !disposition.IsFileDisposition())
            {
                var bytes = await ReadUpToAsync(section.Body, AgentReportRules.MaxBodyBytes, 0, deadline).ConfigureAwait(false);
                if (bytes is null) return new(null, null, "invalid_text");
                string raw;
                try { raw = StrictUtf8.GetString(bytes); }
                catch (ArgumentException) { return new(null, null, "invalid_text"); }
                caption = AgentReportRules.Clean(raw);
                if (caption.Length > AgentReportRules.MaxChars) return new(null, null, "invalid_text");
                if (caption.Length == 0) caption = null;
            }
            else if (name == "file")
            {
                var named = disposition.FileNameStar.HasValue ? disposition.FileNameStar.Value : HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
                if (string.IsNullOrWhiteSpace(named)) return new(null, null, "invalid_file");
                // Sized from the body's length up front, so a large file is never copied as its buffer grows.
                var bytes = await ReadUpToAsync(section.Body, AgentReportRules.MaxFileBytes, Math.Min(length, AgentReportRules.MaxFileBytes), deadline).ConfigureAwait(false);
                if (bytes is null) return new(null, null, "file_too_large");
                if (bytes.Length == 0) return new(null, null, "empty_file");
                file = new(AgentReportRules.FileName(named), AgentReportRules.FileType(section.ContentType), bytes);
            }
            else return new(null, null, "invalid_file");
        }
        return file is null ? new(null, null, "invalid_file") : new(file, caption, null);
    }

    // A part's bytes, or null when there are more than `most`. The parts are nearly all of a body, so the pace counts
    // them alone; the framing between them still has to arrive within the grace.
    private static async Task<byte[]?> ReadUpToAsync(Stream part, long most, long expected, TransferDeadline deadline)
    {
        using var copy = new MemoryStream((int)expected);
        var buffer = new byte[81920];
        int read;
        while ((read = await part.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) > 0)
        {
            if (copy.Length + read > most) return null;
            copy.Write(buffer, 0, read);
            deadline.Moved(read);
        }
        return copy.ToArray();
    }

    // ---- a file the user sent, fetched by the agent ----

    /// <summary>The file id in <c>/v1/reports/files/&lt;id&gt;</c> (32 lowercase hex, as HermesFiles makes them), or
    /// null for any other path.</summary>
    internal static string? SentFileId(string? path)
    {
        if (path is null || path.Length != ReportFilesPath.Length + 33 || !path.StartsWith(ReportFilesPath + "/", StringComparison.Ordinal)) return null;
        var id = path[(ReportFilesPath.Length + 1)..];
        return id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? id : null;
    }

    // GET /v1/reports/files/<id>, behind everything the report route checks first: the file's bytes, named, with their
    // length, for ml-report --get. Anything the token may not read is the reports' bare 404. It shares the one place a
    // file's bytes may take in memory with an upload (busy: 503, nothing sent).
    private async Task SentFileAsync(HttpContext context, IAgentReports reports, byte[] hash, string id, string tag)
    {
        if (!fileBodies.Wait(0))
        {
            await ReportAnswerAsync(context, StatusCodes.Status503ServiceUnavailable, "unavailable", "busy", tag).ConfigureAwait(false);
            return;
        }
        try
        {
            AgentReportFile? file;
            try { file = await reports.ReadSentFileAsync(hash, id, context.RequestAborted).ConfigureAwait(false); }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                log($"hermes report fetch outcome=failed error={failure.GetType().Name} tag={tag}");
                await ReportAnswerAsync(context, StatusCodes.Status503ServiceUnavailable, "unavailable", "hermes", tag).ConfigureAwait(false);
                return;
            }
            if (file is null)
            {
                await ReportAnswerAsync(context, StatusCodes.Status404NotFound, "refused", "file", tag).ConfigureAwait(false);
                return;
            }
            var response = context.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.Headers.Connection = "close";
            response.Headers.CacheControl = "no-store";
            response.Headers.XContentTypeOptions = "nosniff";
            response.ContentType = "application/octet-stream";
            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(file.Name);
            response.Headers.ContentDisposition = disposition.ToString();
            response.ContentLength = file.Bytes.Length;
            // Bounded as an upload is, so a reader that stalls or reads too slowly can't keep the one place a file takes
            // in memory: the connection is dropped, and the client, seeing less than the length, keeps nothing.
            using var deadline = new TransferDeadline(context.RequestAborted, FileReadLimit, FilePace);
            try
            {
                await deadline.WriteAsync(response.Body, file.Bytes).ConfigureAwait(false);
                await response.CompleteAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.Expired)
            {
                log($"hermes report fetch outcome=too_slow tag={tag}");
                context.Abort();
            }
        }
        finally { fileBodies.Release(); }
    }
}
