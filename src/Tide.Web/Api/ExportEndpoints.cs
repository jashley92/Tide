using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Tide.Application.History;
using Tide.Application.Security;
using Tide.Domain.Enums;
using Tide.Web.Security;

namespace Tide.Web.Api;

/// <summary>When a download is written to the audit log as well as the access log.</summary>
public enum AuditedWhen
{
    /// <summary>The access log only.</summary>
    Never,

    /// <summary>When its TLP ceiling (<see cref="ExportEndpoints.NoteCeiling"/>) is above TLP:GREEN.</summary>
    AboveGreen,

    /// <summary>Every time.</summary>
    Always,
}

/// <summary>
/// What every download endpoint (exports, CSVs, email previews, the SharePoint zip) has in common. Each download that's
/// sent is recorded (<see cref="Recorded"/>): a line in the access log (who, the route, the record it names, the TLP
/// ceiling and the size), and, where the endpoint asks for it (<see cref="AuditedWhen"/>), a row in the audit log
/// (<see cref="DownloadAudit"/>).
/// </summary>
public static class ExportEndpoints
{
    /// <summary>The downloads' rate limit (its numbers are set with the others in Program.cs).</summary>
    public const string RateLimit = "exports";

    private const string CeilingItem = "Tide.Download.Ceiling", BytesItem = "Tide.Download.Bytes", RecordItem = "Tide.Download.Record";

    /// <summary>Held to <paramref name="policy"/> and the exports rate limit, never kept by a cache, and recorded (in the
    /// audit log too as <paramref name="audited"/> says). A service's refusal (<see cref="ForbiddenException"/>: someone
    /// else's records, say) answers 403, which sends nothing and so isn't recorded as a download.</summary>
    public static RouteHandlerBuilder AsExport(this RouteHandlerBuilder endpoint, string policy = Policies.ReadTeamEdition,
        AuditedWhen audited = AuditedWhen.Never) =>
        endpoint.RequireAuthorization(policy).RequireRateLimiting(RateLimit).AddEndpointFilter(NoStore).Recorded(audited).AddEndpointFilter(Refused);

    // Innermost, so the download's record sees the refusal rather than the exception.
    private static async ValueTask<object?> Refused(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (ForbiddenException) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
    }

    /// <summary>Each download sent from <paramref name="endpoint"/> is in the access log, and in the audit log as
    /// <paramref name="when"/> says.</summary>
    public static RouteHandlerBuilder Recorded(this RouteHandlerBuilder endpoint, AuditedWhen when = AuditedWhen.Never) =>
        endpoint.AddEndpointFilter(RecordAsync).WithMetadata(new DownloadAuditing(when));

    /// <summary>The TLP ceiling this download was held to, or the highest TLP in it when it's held to none, for its record.</summary>
    public static void NoteCeiling(HttpContext http, TlpLevel ceiling) => http.Items[CeilingItem] = ceiling;

    /// <summary>The record this download names, when its route's values don't ("report/2025-06", from <c>?p=</c>). Never
    /// content: it's in the security events.</summary>
    public static void NoteRecord(HttpContext http, string record) => http.Items[RecordItem] = record;

    /// <summary>The size this download's record gives when its answer doesn't know it (a zip written as it streams: the
    /// file's own size).</summary>
    public static void NoteBytes(HttpContext http, long bytes) => http.Items[BytesItem] = bytes;

    private sealed record DownloadAuditing(AuditedWhen When);

    // After the handler: an answer that sends something (a file, a page, a text) is recorded; a refusal, a redirect or a
    // "not found" isn't (a refusal is logged where it's refused). The audit row is written before the answer is sent, so a
    // download the log can't hold isn't sent.
    private static async ValueTask<object?> RecordAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var result = await next(context);
        if (!Sends(result)) return result;
        var http = context.HttpContext;
        var endpoint = http.GetEndpoint();
        var route = (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? http.Request.Path.Value ?? "";
        var key = http.Items[RecordItem] as string
            ?? string.Join('/', http.Request.RouteValues.Values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));
        TlpLevel? ceiling = http.Items.TryGetValue(CeilingItem, out var c) && c is TlpLevel t ? t : null;
        var (name, bytes) = Describe(result, http);
        // The request's access log, made ambient by UserMirrorMiddleware.
        (AmbientUser.AccessLog ?? http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(AmbientUser.AccessLogCategory)).LogInformation(
            "Download by {User}: {Route} {Key}, TLP ceiling {Ceiling}, {Bytes} bytes, as {FileName}",
            http.User.Identity?.Name ?? "anonymous", route, key, ceiling is { } l ? Tlp.Label(l) : "none", bytes?.ToString(CultureInfo.InvariantCulture) ?? "unknown", name ?? "-");
        RecordSecurityEvent(http, route, key, ceiling, bytes);
        var when = endpoint?.Metadata.GetMetadata<DownloadAuditing>()?.When ?? AuditedWhen.Never;
        if (when == AuditedWhen.Always || (when == AuditedWhen.AboveGreen && ceiling.Above(TlpLevel.Green)))
            await http.RequestServices.GetRequiredService<DownloadAudit>()
                .RecordAsync(new DownloadRecord(route, key.Length > 0 ? key : route, name, ceiling, bytes), http.RequestAborted);
        return result;
    }

    // Roadmap 22.3: a download held to a ceiling above TLP:GREEN, and a stored file's download, are security events too.
    // An export at GREEN or below isn't: the access log has it.
    private static void RecordSecurityEvent(HttpContext http, string route, string key, TlpLevel? ceiling, long? bytes)
    {
        var kind = ceiling.Above(TlpLevel.Green) ? SecurityEventKind.ExportAboveGreen
            : route.Contains("files/", StringComparison.OrdinalIgnoreCase) ? SecurityEventKind.FileDownloaded : (SecurityEventKind?)null;
        if (kind is not { } k) return;
        http.RequestServices.GetRequiredService<SecurityEventLog>().Record(k, http.User.Identity?.Name ?? "anonymous", string.Create(CultureInfo.InvariantCulture,
            $"Downloaded {route} ({key}), TLP ceiling {(ceiling is { } l ? Tlp.Label(l) : "none")}, {(bytes is { } b ? $"{b} bytes" : "size unknown")}."));
    }

    private static bool Sends(object? result) => result switch
    {
        IFileHttpResult => true,
        RedirectHttpResult => false,
        IStatusCodeHttpResult s => s.StatusCode is null or (>= 200 and < 300),
        _ => false,
    };

    private static (string? Name, long? Bytes) Describe(object? result, HttpContext http)
    {
        long? noted = http.Items.TryGetValue(BytesItem, out var b) && b is long n ? n : null;
        return result switch
        {
            FileContentHttpResult f => (f.FileDownloadName, f.FileLength ?? noted),
            FileStreamHttpResult f => (f.FileDownloadName, f.FileLength ?? noted),
            IFileHttpResult f => (f.FileDownloadName, noted),
            ContentHttpResult text => (null, text.ResponseContent is { } s ? Encoding.UTF8.GetByteCount(s) : noted),
            _ => (null, noted),
        };
    }

    // An export is the reader's own answer, built for them now: never kept by a shared cache or on disk after the download.
    private static ValueTask<object?> NoStore(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "private, no-store";
        return next(context);
    }

    /// <summary>A CSV download with a UTF-8 byte-order mark, so Excel opens it as UTF-8 rather than the local code page.</summary>
    public static IResult CsvFile(string csv, string fileName) => Results.File(Utf8WithBom(csv), "text/csv; charset=utf-8", fileName);

    /// <summary><paramref name="text"/> as UTF-8, after a byte-order mark.</summary>
    public static byte[] Utf8WithBom(string text)
    {
        var preamble = Encoding.UTF8.Preamble;
        var bytes = new byte[preamble.Length + Encoding.UTF8.GetByteCount(text)];
        preamble.CopyTo(bytes);
        Encoding.UTF8.GetBytes(text, bytes.AsSpan(preamble.Length));
        return bytes;
    }
}
