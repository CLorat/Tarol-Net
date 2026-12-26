using System.Globalization;
using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tarol.Persistence;

namespace Tarol.Changes.AspNetCore;

/// <summary>A plain-text e-mail Tarol sends.</summary>
/// <param name="To">The recipient's address.</param>
/// <param name="Subject">The subject, one line.</param>
/// <param name="Text">The text.</param>
public sealed record Mail(string To, string Subject, string Text);

/// <summary>
/// Sends Tarol's e-mails (the one-time codes of <c>AddSignInCodes</c>). <see cref="MailTarolBuilderExtensions.AddSmtpMail"/> sends them over
/// SMTP; for a mail service's own API register your implementation as a singleton.
/// </summary>
public interface IMailSender
{
    /// <summary>Hands the mail over; throws when that fails.</summary>
    /// <param name="mail">The mail. Do not log it: it holds a code and an address.</param>
    /// <param name="cancellationToken">Cancels the sending.</param>
    /// <returns>A task.</returns>
    Task Send(Mail mail, CancellationToken cancellationToken);
}

/// <summary>An SMTP server (configuration <c>Tarol:Mail</c>).</summary>
public sealed class SmtpMailOptions
{
    /// <summary>The server (<c>Tarol:Mail:Host</c>).</summary>
    public string? Host { get; set; }

    /// <summary>The port (<c>Tarol:Mail:Port</c>, default 587).</summary>
    public int Port { get; set; } = 587;

    /// <summary>Whether the connection must be encrypted (<c>Tarol:Mail:Tls</c>, default true): STARTTLS. The implicit TLS of port 465 is not supported.</summary>
    public bool Tls { get; set; } = true;

    /// <summary>The sender's address (<c>Tarol:Mail:From</c>), e.g. <c>workbook@example.com</c>.</summary>
    public string? From { get; set; }

    /// <summary>The sender's name (<c>Tarol:Mail:FromName</c>).</summary>
    public string? FromName { get; set; }

    /// <summary>The user to sign in to the server with (<c>Tarol:Mail:User</c>); none = anonymous.</summary>
    public string? User { get; set; }

    /// <summary>The password (<c>Tarol:Mail:Password</c>), from a secret store.</summary>
    public string? Password { get; set; }

    /// <summary>How long a sending may take (default 15 seconds).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>E-mail over SMTP on the <see cref="TarolBuilder"/>.</summary>
public static class MailTarolBuilderExtensions
{
    /// <summary>
    /// Registers an <see cref="IMailSender"/> over SMTP, configured in <c>Tarol:Mail</c> (<c>Host</c>, <c>Port</c>, <c>Tls</c>, <c>From</c>,
    /// <c>FromName</c>, <c>User</c>, <c>Password</c>). A sender the application registered itself wins.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Code defaults; configuration overrides them.</param>
    /// <returns>The builder.</returns>
    public static TarolBuilder AddSmtpMail(this TarolBuilder builder, Action<SmtpMailOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddSingleton<IMailSender>(provider =>
        {
            var options = new SmtpMailOptions();
            configure?.Invoke(options);
            if (provider.GetService<IConfiguration>()?.GetSection("Tarol:Mail") is { } section)
            {
                options.Host = section["Host"] ?? options.Host;
                options.From = section["From"] ?? options.From;
                options.FromName = section["FromName"] ?? options.FromName;
                options.User = section["User"] ?? options.User;
                options.Password = section["Password"] ?? options.Password;
                if (section["Port"] is { Length: > 0 } port)
                    options.Port = int.Parse(port, NumberStyles.None, CultureInfo.InvariantCulture);
                if (section["Tls"] is { Length: > 0 } tls)
                    options.Tls = bool.Parse(tls);
            }
            if (string.IsNullOrWhiteSpace(options.Host) || !MailAddress.TryCreate(options.From, out _))
                throw new InvalidOperationException("Sending e-mail needs a server and a sender: set Tarol:Mail:Host and Tarol:Mail:From, or register an IMailSender of your own.");
            return new SmtpMailSender(options);
        });
        return builder;
    }
}

internal sealed class SmtpMailSender(SmtpMailOptions options) : IMailSender
{
    public async Task Send(Mail mail, CancellationToken cancellationToken)
    {
        using var message = new MailMessage(new MailAddress(options.From!, options.FromName), new MailAddress(mail.To)) { Subject = mail.Subject, Body = mail.Text };
        message.Headers.Add("Auto-Submitted", "auto-generated");                                 // RFC 3834: no out-of-office answers
        using var client = new SmtpClient(options.Host, options.Port) { EnableSsl = options.Tls };
        if (options.User is { Length: > 0 } user)
            client.Credentials = new NetworkCredential(user, options.Password);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);                                                    // SmtpClient.Timeout does not count for async sending
        await client.SendMailAsync(message, timeout.Token).ConfigureAwait(false);
    }
}
