using System.Net.Mail;
using System.Net.Mime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tide.Application.Distribution;

namespace Tide.Infrastructure.Notifications;

/// <summary>
/// The one email path: briefs and corrections, reminders, rotation and handoff notices and template test sends all go
/// through it. It reads its options on every send,
/// so a corrected relay setting applies without a restart. A message is multipart/alternative (plain text, then HTML),
/// and the HTML part carries the screenshots as linked resources (<c>cid:</c>), which Outlook shows inline without
/// fetching anything. A send is watched by the analyst who made it, so nothing is held and retried behind their back:
/// a failure is returned for them to see. A relay that stops answering is backed off (<see cref="OutboundCircuit"/>) so
/// the next try fails fast. A send the relay may have taken (it didn't answer in time, or the connection dropped once the
/// session began) is <see cref="EmailSendStatus.Unknown"/>, not a failure: sent again, it could reach everyone twice. A
/// clear refusal (a recipient, the sign-in, the sender before any data, a relay that can't be reached, the pickup folder)
/// is a failure. The log gets counts and SMTP status codes, never addresses, subjects or the relay's reply.
/// </summary>
public sealed class EmailSender(IOptionsMonitor<EmailOptions> options, ILogger<EmailSender> log, OutboundCircuit circuit) : IEmailSender
{
    public bool Enabled => options.CurrentValue.Enabled;

    /// <summary>What a send is told when the pickup folder can't be made or written to.</summary>
    internal const string PickupUnusable = "The email pickup folder (Email:PickupDirectory) can't be created or written to.";

    /// <summary>What a send is told when the relay may have taken it: it isn't sent again by itself.</summary>
    internal const string CheckFirst = "so whether it took the message isn't known. Check whether it arrived before sending it again.";

    internal static string TimedOut(TimeSpan timeout) => $"The mail relay didn't answer within {timeout.TotalSeconds:0} seconds, {CheckFirst}";

    internal const string Dropped = "The connection to the mail relay dropped partway through, " + CheckFirst;

    public static string Target(EmailOptions o) => string.IsNullOrWhiteSpace(o.PickupDirectory) ? $"smtp:{o.SmtpHost}:{o.SmtpPort}" : "pickup";

    public async Task<EmailSendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        var o = options.CurrentValue;
        if (!o.Enabled)
        {
            log.LogInformation("Email delivery disabled; not sending to {RecipientCount} recipient(s).", email.To.Count);
            return new EmailSendResult(EmailSendStatus.Disabled);
        }
        if (o.SignInProblem() is { } problem) return new EmailSendResult(EmailSendStatus.Failed, problem);
        if (string.IsNullOrWhiteSpace(o.PickupDirectory) && string.IsNullOrWhiteSpace(o.SmtpHost))
            return new EmailSendResult(EmailSendStatus.Failed, "No mail relay is set (Email:SmtpHost).");

        var target = Target(o);
        if (!circuit.TryEnter(target))
            return new EmailSendResult(EmailSendStatus.Failed,
                $"The mail relay hasn't been answering; try again in {circuit.MinutesLeft(target)} minute(s).");

        MailMessage message;
        int valid;
        try { (message, valid) = Compose(o, email); }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            circuit.Release(target);   // nothing was sent
            return new EmailSendResult(EmailSendStatus.Failed, ex.Message);
        }

        SmtpClient client;
        try { client = SmtpClientFactory.Create(o); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The pickup folder can't be made or used: nothing was handed to anyone, so it's a failure, not an unknown outcome.
            message.Dispose();
            circuit.Release(target);
            log.LogError("The email pickup directory can't be used: {Failure}.", ex.GetType().Name);
            return new EmailSendResult(EmailSendStatus.Failed, PickupUnusable);
        }

        using (message)
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(o.Timeout);
            try
            {
                await client.SendMailAsync(message, timeout.Token);
                circuit.Succeeded(target);
                log.LogInformation("Sent an email to {RecipientCount} recipient(s) with {Images} inline image(s).", valid, email.Images.Count);
                return new EmailSendResult(EmailSendStatus.Sent);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // It may have the message and be slow to say so: unknown, not failed.
                circuit.Failed(target);
                log.LogError("The mail relay didn't answer within {Seconds} seconds; whether it took the message isn't known.", o.Timeout.TotalSeconds);
                return new EmailSendResult(EmailSendStatus.Unknown, TimedOut(o.Timeout));
            }
            catch (OperationCanceledException)
            {
                circuit.Release(target);
                throw;
            }
            catch (SmtpFailedRecipientsException ex) when (ex.InnerExceptions.Length < valid)
            {
                // The relay took it for the others; sending again would repeat it to all of them.
                circuit.Succeeded(target);
                return Partial(ex.InnerExceptions.Select(e => e.FailedRecipient), message, ex);
            }
            catch (SmtpFailedRecipientException ex) when (ex is not SmtpFailedRecipientsException && valid > 1)
            {
                // When exactly one of several addresses is refused, SmtpClient throws the singular exception after the
                // others got it: the same partial delivery.
                circuit.Succeeded(target);
                return Partial([ex.FailedRecipient], message, ex);
            }
            catch (Exception ex) when (ex is SmtpException or IOException or InvalidOperationException or System.Net.Sockets.SocketException
                                       && !string.IsNullOrWhiteSpace(o.PickupDirectory))
            {
                // The folder is there but the .eml couldn't be written (no write permission, a full disk): no relay was
                // asked, so it isn't one that doesn't answer, and nothing was handed to anyone.
                circuit.Release(target);
                log.LogError("The email pickup directory can't be written to: {Failure}.", Failure(ex));
                return new EmailSendResult(EmailSendStatus.Failed, PickupUnusable);
            }
            catch (Exception ex) when (ex is SmtpException or IOException or InvalidOperationException or System.Net.Sockets.SocketException)
            {
                var unreachable = Unreachable(ex);
                if (unreachable) circuit.Failed(target);
                else circuit.Succeeded(target);   // it answered (with a refusal), so it isn't backed off
                if (unreachable && MayHaveTaken(ex))
                {
                    log.LogError("Sending an email to {RecipientCount} recipient(s) didn't finish; whether the relay took it isn't known: {Failure}.",
                        valid, Failure(ex));
                    return new EmailSendResult(EmailSendStatus.Unknown, IsTimeout(ex) ? TimedOut(o.Timeout) : Dropped);
                }
                log.LogError("Failed to send an email to {RecipientCount} recipient(s): {Failure}.", valid, Failure(ex));
                return new EmailSendResult(EmailSendStatus.Failed, Explain(ex));
            }
        }
    }

    // Some addresses were refused and the rest took it. A refused copy (CC or BCC) never counts against the email: it
    // went to its recipients. Only when every one of its recipients was refused did it fail (its copies got it anyway).
    private EmailSendResult Partial(IEnumerable<string?> failed, MailMessage message, Exception ex)
    {
        var refused = failed.Select(f => (f ?? "").Trim().Trim('<', '>')).ToList();
        var recipients = message.To.Select(a => a.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var toRefused = refused.Count(recipients.Contains);
        var copiesRefused = refused.Count - toRefused;
        if (copiesRefused > 0) log.LogWarning("{Copies} copy address(es) on an email were refused ({Failure}); its recipients still got it.", copiesRefused, Failure(ex));
        if (toRefused > 0 && toRefused == recipients.Count)
        {
            log.LogError("Every recipient of an email was refused ({Failure}).", Failure(ex));
            return new EmailSendResult(EmailSendStatus.Failed, Explain(ex))
            {
                RefusedCopies = copiesRefused,
                CopiesReached = [.. message.CC.Concat(message.Bcc).Select(a => a.Address).Except(refused, StringComparer.OrdinalIgnoreCase)],
            };
        }
        if (toRefused > 0)
            log.LogWarning("An email reached {Delivered} of {RecipientCount} recipient(s); {Refused} were refused ({Failure}).",
                recipients.Count - toRefused, recipients.Count, toRefused, Failure(ex));
        return new EmailSendResult(EmailSendStatus.Sent, Refused: toRefused) { RefusedCopies = copiesRefused };
    }

    // A MailMessage for the addresses that parse: text first (the fallback), then HTML with its images linked in.
    private (MailMessage Message, int Valid) Compose(EmailOptions o, OutgoingEmail email)
    {
        var message = new MailMessage();
        try
        {
            message.From = new MailAddress(o.From, o.FromName);
            message.Subject = EmailComposer.SingleLine(email.Subject);
            var bad = 0;
            foreach (var addr in email.To)
            {
                if (MailAddress.TryCreate(addr, out var parsed)) message.To.Add(parsed);
                else bad++;
            }
            if (message.To.Count == 0) throw new FormatException("None of the recipient addresses is a valid email address.");
            if (bad > 0) log.LogWarning("Skipped {Bad} recipient address(es) that aren't valid; sending to {Good}.", bad, message.To.Count);
            // Its copies (a template's standing CC and BCC, the archive's BCC): an address that doesn't parse is left out.
            foreach (var addr in email.Cc)
                if (MailAddress.TryCreate(addr, out var cc)) message.CC.Add(cc);
            foreach (var addr in email.Bcc)
                if (MailAddress.TryCreate(addr, out var bcc)) message.Bcc.Add(bcc);
            // Replies go to whoever follows the work, when the email says so (an address that doesn't parse is left out).
            foreach (var addr in email.ReplyTo ?? [])
                if (MailAddress.TryCreate(addr, out var reply)) message.ReplyToList.Add(reply);
            // Out-of-office and other automatic replies to a daily brief are noise.
            message.Headers.Add("X-Auto-Response-Suppress", "OOF, AutoReply");
            message.Headers.Add("Auto-Submitted", "auto-generated");

            message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(email.Text, System.Text.Encoding.UTF8, MediaTypeNames.Text.Plain));
            var html = AlternateView.CreateAlternateViewFromString(email.Html, System.Text.Encoding.UTF8, MediaTypeNames.Text.Html);
            foreach (var img in email.Images)
            {
                var resource = new LinkedResource(new MemoryStream(img.Bytes, writable: false), img.ContentType)
                {
                    ContentId = img.ContentId,
                    TransferEncoding = TransferEncoding.Base64,
                };
                resource.ContentType.Name = img.FileName;
                html.LinkedResources.Add(resource);
            }
            message.AlternateViews.Add(html);
            return (message, message.To.Count + message.CC.Count + message.Bcc.Count);
        }
        catch
        {
            message.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Whether a send that threw with the relay unreachable or gone (<see cref="Unreachable"/>) may still have left it the
    /// message (<see cref="EmailSendStatus.Unknown"/>): it didn't answer in time, or the connection dropped once it was
    /// made (SmtpClient doesn't say how far it got). Not when the connection was never made, or a TLS handshake failed
    /// before anything was sent. A refusal the relay answered with isn't unreachable, so isn't asked.
    /// </summary>
    internal static bool MayHaveTaken(Exception ex)
    {
        if (IsTimeout(ex)) return true;
        System.Net.Sockets.SocketException? socket = null;
        bool tls = false, io = false;
        for (var e = ex; e is not null; e = e.InnerException)
        {
            tls |= e is System.Security.Authentication.AuthenticationException;
            io |= e is IOException;
            socket ??= e as System.Net.Sockets.SocketException;
        }
        if (tls) return false;
        return socket is not null ? !NeverConnected(socket.SocketErrorCode) : io;
    }

    /// <summary>SmtpClient's own time limit (<see cref="SmtpClient.Timeout"/>, which applies to an async send too): a general
    /// failure with no cause beneath it.</summary>
    internal static bool IsTimeout(Exception ex) => ex is SmtpException { StatusCode: SmtpStatusCode.GeneralFailure, InnerException: null };

    // The connection was never made, so nothing reached the relay.
    private static bool NeverConnected(System.Net.Sockets.SocketError e) => e is System.Net.Sockets.SocketError.ConnectionRefused
        or System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.HostUnreachable or System.Net.Sockets.SocketError.NetworkUnreachable
        or System.Net.Sockets.SocketError.NetworkDown or System.Net.Sockets.SocketError.TryAgain or System.Net.Sockets.SocketError.NoData
        or System.Net.Sockets.SocketError.AddressNotAvailable or System.Net.Sockets.SocketError.AddressFamilyNotSupported;

    /// <summary>The relay couldn't be reached, or dropped the session (as opposed to answering with a refusal).</summary>
    internal static bool Unreachable(Exception ex) => ex switch
    {
        SmtpFailedRecipientException => false,
        SmtpException s => s.StatusCode is SmtpStatusCode.GeneralFailure or SmtpStatusCode.ServiceNotAvailable
                           || s.InnerException is IOException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException,
        _ => ex is IOException or System.Net.Sockets.SocketException,
    };

    // What the analyst is told: what kind of failure, never the relay's own words (they can echo addresses).
    private static string Explain(Exception ex)
    {
        if (Unreachable(ex)) return "The mail relay couldn't be reached. Check Email:SmtpHost and Email:SmtpPort, or try again shortly.";
        var code = ex switch
        {
            SmtpFailedRecipientsException { InnerExceptions.Length: > 0 } many => (int)many.InnerExceptions[0].StatusCode,
            SmtpException s => (int)s.StatusCode,
            _ => 0,
        };
        return code switch
        {
            530 or 534 or 535 or 538 => $"The mail relay refused the sign-in (SMTP {code}). Check Email:SmtpUsername and its password, or Email:SmtpUseDefaultCredentials.",
            >= 400 and < 500 => $"The mail relay said to try again later (SMTP {code}).",
            > 0 => $"The mail relay refused the message (SMTP {code}).",
            _ => "The mail relay didn't take the message.",
        };
    }

    /// <summary>For the log: the exception's type and SMTP status, never its message (which carries the relay's reply).</summary>
    internal static string Failure(Exception ex)
    {
        var text = ex switch
        {
            SmtpFailedRecipientsException many => $"{ex.GetType().Name} {string.Join("/", many.InnerExceptions.Select(r => (int)r.StatusCode).Distinct())}",
            SmtpException s => $"{ex.GetType().Name} {(int)s.StatusCode} {s.StatusCode}",
            _ => ex.GetType().Name,
        };
        var root = ex.GetBaseException();
        return ReferenceEquals(root, ex) ? text : $"{text}, from {root.GetType().Name}";
    }
}
