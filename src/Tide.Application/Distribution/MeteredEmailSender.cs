using Tide.Application.Operations;

namespace Tide.Application.Distribution;

/// <summary>
/// Counts each email's outcome on <see cref="TideMeters"/> (roadmap 22.5), around the sender that does the work. It
/// changes nothing about the send: the result and any exception pass through as they were. Email turned off counts as
/// neither.
/// </summary>
public sealed class MeteredEmailSender(IEmailSender inner) : IEmailSender
{
    public bool Enabled => inner.Enabled;

    public async Task<EmailSendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        EmailSendResult result;
        try { result = await inner.SendAsync(email, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TideMeters.EmailsFailed.Add(1);
            throw;
        }
        if (result.MayHaveGone) TideMeters.EmailsSent.Add(1);
        else if (result.Status == EmailSendStatus.Failed) TideMeters.EmailsFailed.Add(1);
        return result;
    }
}
