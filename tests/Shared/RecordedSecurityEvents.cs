using System.Collections.Concurrent;
using Tide.Application.Security;

namespace Tide.TestSupport;

/// <summary>The security events written (roadmap 22.3), in order, as the Windows event log would get them.</summary>
public sealed class RecordedSecurityEvents : ISecurityEventSink
{
    private readonly ConcurrentQueue<SecurityEvent> _written = new();

    public IReadOnlyList<SecurityEvent> Written => [.. _written];

    public IReadOnlyList<SecurityEvent> Of(SecurityEventKind kind) => [.. _written.Where(e => e.Kind == kind)];

    public void Write(SecurityEvent e) => _written.Enqueue(e);
}
