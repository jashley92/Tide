using Tide.Domain.Common;
using Tide.Domain.Enums;

namespace Tide.Domain.Entities;

/// <summary>
/// A token another system (a SOAR playbook, Power BI) calls TIDE's API with (EP-75). Only a hash of it is kept, and the
/// last four characters to tell tokens apart; the token itself is shown once, when it's issued. It can do only what its
/// scopes allow, sees nothing above <see cref="MaxTlp"/>, and stops working when it expires or is revoked.
/// </summary>
public class ApiToken : AuditableEntity
{
    public const int MaxName = 100;

    /// <summary>Who calls with it ("XSOAR playbooks"): shown in the audit log and on what it changes.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The SHA-256 of the token, in hex.</summary>
    public string Hash { get; set; } = string.Empty;

    /// <summary>The token's last four characters.</summary>
    public string Hint { get; set; } = string.Empty;

    /// <summary>The scopes it holds, space-separated ("actions:read actions:write").</summary>
    public string Scopes { get; set; } = string.Empty;

    /// <summary>The highest TLP it reads.</summary>
    public TlpLevel MaxTlp { get; set; } = TlpLevel.Green;

    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }
    public DateTimeOffset? LastUsedAtUtc { get; set; }

    /// <summary>Calls made with it.</summary>
    public long Calls { get; set; }

    public const int MaxAddresses = 400;

    /// <summary>The addresses it may call from, space-separated IPs or CIDR ranges ("10.20.0.0/16 192.0.2.7"); null
    /// for anywhere (roadmap 22.6).</summary>
    public string? AllowedAddresses { get; set; }

    /// <summary>The teams whose actions it may change, space-separated ids; null for every team's (roadmap 22.6).</summary>
    public string? TeamIds { get; set; }
}

/// <summary>
/// An address TIDE posts to when something happens (an action raised or overdue, a brief sent), signed with HMAC-SHA256
/// so the receiver can tell it's from TIDE. The secret is kept encrypted (data protection) and shown once. It carries
/// nothing above its own ceiling (<see cref="MaxTlp"/>), whatever the team edition's.
/// </summary>
public class Webhook : AuditableEntity
{
    /// <summary>The most owning teams one hook may be filtered to.</summary>
    public const int MaxTeams = 30;

    public string Url { get; set; } = string.Empty;

    /// <summary>The highest TLP whose content it carries: never RED, and held to the team edition's ceiling too. An
    /// event above it is posted without its content (no title, no subject), or not at all when <see cref="SkipAboveCeiling"/>.</summary>
    public TlpLevel MaxTlp { get; set; } = TlpLevel.Green;

    /// <summary>Nothing is posted for an event above <see cref="MaxTlp"/>, rather than a post without its content.</summary>
    public bool SkipAboveCeiling { get; set; }

    /// <summary>Its ceiling was set from the team edition's when TIDE was upgraded to per-hook ceilings, and no
    /// administrator has saved the hook since: the page asks for a review.</summary>
    public bool CeilingCarriedOver { get; set; }

    /// <summary>The body it's posted as.</summary>
    public WebhookFormat Format { get; set; }

    /// <summary>The owning teams whose actions it's sent, space-separated ids; null for every team. A brief sent isn't
    /// any one team's, so it isn't filtered.</summary>
    public string? Teams { get; set; }

    /// <summary>The events it's sent, space-separated ("action.raised brief.sent").</summary>
    public string Events { get; set; } = string.Empty;

    /// <summary>The signing secret, protected.</summary>
    public string Secret { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>Everything up to this moment has been sent (or tried): the next delivery starts after it.</summary>
    public DateTimeOffset SentUpToUtc { get; set; }

    /// <summary>The last day whose newly overdue actions were sent.</summary>
    public DateOnly? OverdueSentFor { get; set; }

    /// <summary>How far into the moment just after <see cref="SentUpToUtc"/> a run that stopped inside it got: that
    /// moment's ticks and the last event posted ("{ticks}|A0000000012" for an action, "|B{send}" for a brief). Null when
    /// no run stopped inside one.</summary>
    public string? MomentCursor { get; set; }

    /// <summary>How far into the due date just after <see cref="OverdueSentFor"/> a run that stopped inside it got: the
    /// date and the number of the last action posted ("2026-11-18|42"). Null when no run stopped inside one.</summary>
    public string? OverdueCursor { get; set; }

    public DateTimeOffset? LastAtUtc { get; set; }
    public int? LastStatus { get; set; }
    public string? LastError { get; set; }
}
