using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.History;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Api;

/// <summary>One audit log row as the API gives it: who, when, what kind of change to which record, and the names of the
/// fields it changed. Never their values (product default for roadmap 22.4: the log holds every field at every TLP).</summary>
public sealed record ApiAuditRow(Guid Id, DateTimeOffset AtUtc, string UserId, string UserName, string Action, string Kind, string RecordType,
    string RecordKey, IReadOnlyList<string> Fields);

/// <summary>A page of the audit log, oldest first. <see cref="Next"/> is the cursor for the page after it (pass it as
/// <c>?cursor=</c>), or null when this page reached the end.</summary>
public sealed record ApiAuditPage(IReadOnlyList<ApiAuditRow> Rows, string? Next);

/// <summary>
/// The audit log since a point in time, for a SOC's SIEM (roadmap 22.4, <c>GET /api/v1/audit</c>, scope
/// <c>audit:read</c>): rows after <c>since</c>, oldest first, a page at a time. A page ends with a cursor that carries on
/// exactly where it stopped, rows written in the same instant included. Requires <see cref="Permission.ReadAuditLog"/>.
/// Rows are in stamp order, not commit order: a row committed after a page was read but stamped at or before its last row
/// isn't on a later page, and when such a row shares the last row's very instant, the skip count lands one short and a
/// row comes twice. docs/API.md says so and to key on Id; (AtUtc, Id) keyset paging would only trade the repeat for the
/// same miss, at the cost of a Guid comparison the providers order differently.
/// </summary>
public sealed class AuditFeedService(IAppDbContextFactory dbs, ICurrentUser user)
{
    public const int DefaultLimit = 500;
    public const int MaxLimit = 1000;

    public async Task<ApiAuditPage> PageAsync(DateTimeOffset? since, string? cursor, int? limit, CancellationToken ct = default)
    {
        if (!user.Has(Permission.ReadAuditLog)) throw new ForbiddenException("Reading the audit log needs the audit:read scope.");
        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        await using var db = await dbs.CreateAsync(ct);
        DateTimeOffset from;
        int skip;
        if (cursor is null)
        {
            from = since ?? throw new ArgumentException("Give since as an ISO 8601 time, such as 2026-12-01T00:00:00Z, or the cursor the last page gave.");
            // "After since": the rows written in that very instant were the last page's, or are before the point asked for.
            skip = await db.AuditLog.AsNoTracking().CountAsync(e => e.AtUtc == from, ct);
        }
        else if (ParseCursor(cursor) is { } c)
            (from, skip) = c;
        else
            throw new ArgumentException("That cursor isn't one this API gave.");

        var rows = await db.AuditLog.AsNoTracking().Where(e => e.AtUtc >= from).OrderBy(e => e.AtUtc).ThenBy(e => e.Id)
            .Skip(skip).Take(take + 1).ToListAsync(ct);
        var more = rows.Count > take;
        if (more) rows.RemoveAt(take);
        string? next = null;
        if (more)
        {
            var last = rows[^1].AtUtc;
            var atLast = rows.Count(r => r.AtUtc == last) + (last == from ? skip : 0);
            next = Cursor(last, atLast);
        }
        return new ApiAuditPage([.. rows.Select(Row)], next);
    }

    internal static ApiAuditRow Row(AuditLogEntry e) =>
        new(e.Id, e.AtUtc, e.UserId, e.UserName, e.Action, AuditKinds.Name(e.EntityType), e.EntityType, RecordKey(e), Fields(e.ChangesJson));

    // The stored key, without the content some keys hold: a CVE or technique on an article is keyed by the article's id and
    // the CVE or technique itself, and the download of a lookup by the indicator looked up. The token's TLP ceiling can't be
    // applied to a key, so the article's id, or "lookup", is all that's given. The audit log page shows the whole key.
    private static string RecordKey(AuditLogEntry e) => e.EntityType switch
    {
        nameof(ArticleCve) or nameof(ArticleTechnique) => e.EntityKey.Split('/')[0],
        DownloadAudit.EntityType when e.EntityKey.StartsWith("lookup/", StringComparison.OrdinalIgnoreCase) => "lookup",
        _ => e.EntityKey,
    };

    // The names of the fields a change touched, from its {"Field": [before, after]} JSON; never the values.
    internal static IReadOnlyList<string> Fields(string? changesJson)
    {
        if (string.IsNullOrWhiteSpace(changesJson)) return [];
        try
        {
            using var doc = JsonDocument.Parse(changesJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? [.. doc.RootElement.EnumerateObject().Select(p => p.Name)] : [];
        }
        catch (JsonException) { return []; }
    }

    internal static string Cursor(DateTimeOffset at, int skip) =>
        string.Create(CultureInfo.InvariantCulture, $"{at.UtcTicks}.{skip}");

    internal static (DateTimeOffset Since, int Skip)? ParseCursor(string cursor)
    {
        var parts = cursor.Split('.');
        return parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks <= DateTimeOffset.MaxValue.UtcTicks && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var skip)
            ? (new DateTimeOffset(ticks, TimeSpan.Zero), skip)
            : null;
    }
}
