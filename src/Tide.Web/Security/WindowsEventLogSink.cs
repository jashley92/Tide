using System.Diagnostics;
using Tide.Application.Security;

namespace Tide.Web.Security;

/// <summary>
/// Writes security events (<see cref="SecurityEventLog"/>) to the Windows Application event log under the source
/// <c>SecurityEvents:EventLogSource</c> ("TIDE"), at Information with the kind's event id, for a SOC's agent (Windows
/// Event Forwarding, Splunk, the Azure Monitor agent) to collect (roadmap 22.3). Install-Tide.ps1 and Upgrade-Tide.ps1
/// register the source; the app pool's account can't. Without it, or off Windows, or with the setting blank, nothing is
/// written here: the events still go to the log under <c>Tide.Security</c>, and Diagnostics says the source is missing.
/// </summary>
public sealed class WindowsEventLogSink : ISecurityEventSink
{
    public const string SourceKey = "SecurityEvents:EventLogSource";
    public const string DefaultSource = "TIDE";

    private readonly ILogger _log;
    private volatile bool _broken;

    public WindowsEventLogSink(IConfiguration config, ILoggerFactory loggers)
    {
        _log = loggers.CreateLogger(SecurityEventLog.Category);
        Source = (config[SourceKey] ?? DefaultSource).Trim();
        Registered = Source.Length > 0 && IsRegistered(Source);
    }

    /// <summary>The source events are written under; blank when turned off.</summary>
    public string Source { get; }

    /// <summary>Whether the source is registered in the Application log, so events are written there.</summary>
    public bool Registered { get; }

    public void Write(SecurityEvent e)
    {
        if (!Registered || _broken || !OperatingSystem.IsWindows()) return;
        try
        {
            EventLog.WriteEntry(Source, e.Message, EventLogEntryType.Information, (int)e.Kind);
        }
        catch (Exception ex)
        {
            // Once: a log that won't take one event (full, its source removed) won't take the next, and saying so each
            // time would flood the log this was meant to spare.
            _broken = true;
            _log.LogWarning(ex, "Couldn't write to the Windows event log under source {Source}; security events go only to the log from now until a restart.", Source);
        }
    }

    /// <summary>Whether <paramref name="source"/> is registered under the Application log. Read from the registry, which
    /// the app pool's account can read: <see cref="EventLog.SourceExists(string)"/> also reads the Security log, which it
    /// can't.</summary>
    public static bool IsRegistered(string source)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\EventLog\Application\{source}");
            return key is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
