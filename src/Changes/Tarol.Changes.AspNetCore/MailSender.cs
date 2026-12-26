using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
    /// With <c>AddAdminSettings</c> an administrator may set them while the application runs, unless the configuration or the code names a server.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Code defaults; configuration overrides them.</param>
    /// <returns>The builder.</returns>
    public static TarolBuilder AddSmtpMail(this TarolBuilder builder, Action<SmtpMailOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.Services.Any(static d => d.ServiceType == typeof(IMailSender)))
            return builder;
        SmtpMailOptions Coded()
        {
            var options = new SmtpMailOptions();
            configure?.Invoke(options);
            return options;
        }
        builder.Services.AddSingleton<IMailSender>(provider =>
        {
            if (provider.GetService<TarolSettings>() is { } settings)
                return new SmtpMailSender(async ct => Read(Coded(), (await settings.Values(Section, ct).ConfigureAwait(false)).GetValueOrDefault));
            var configuration = provider.GetService<IConfiguration>();
            var options = Read(Coded(), key => configuration?[key]);
            return new SmtpMailSender(_ => ValueTask.FromResult(options));
        });
        // what an administrator may set (AddAdminSettings). A server in the code keeps the group the code's: its password must not go elsewhere
        Setting("Host", SettingKind.Text, static o => o.Host, static v => Uri.CheckHostName(v) != UriHostNameType.Unknown);
        builder.Services.AddSingleton(_ => new SettingDefinition(Section + ":Port", SettingKind.Number)
        { Default = Coded().Port.ToString(CultureInfo.InvariantCulture), Min = 1, Max = 65535, Fixed = Coded().Host is not null });
        Setting("Tls", SettingKind.Switch, static o => o.Tls ? "true" : "false");
        Setting("From", SettingKind.Text, static o => o.From, static v => MailAddress.TryCreate(v, out var a) && a.Address == v);
        Setting("FromName", SettingKind.Text, static o => o.FromName);
        Setting("User", SettingKind.Text, static o => o.User);
        builder.Services.AddSingleton(_ => new SettingDefinition(Section + ":Password", SettingKind.Secret)
        { SentTo = [Section + ":Host", Section + ":Port", Section + ":Tls", Section + ":User"], Fixed = Coded().Host is not null });
        builder.Services.AddSingleton(new SettingTest(Section, Try));
        return builder;

        void Setting(string name, SettingKind kind, Func<SmtpMailOptions, string?> value, Func<string, bool>? check = null)
            => builder.Services.AddSingleton(_ =>
            {
                var coded = Coded();
                return new SettingDefinition(Section + ":" + name, kind) { Default = value(coded), Check = check, Fixed = coded.Host is not null };
            });
    }

    private const string Section = "Tarol:Mail";

    // the test of the settings: a mail to the administrator's own address
    private static async Task<string?> Try(IServiceProvider services, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var claims = services.GetService<UserNameOptions>()?.EmailClaims ?? ["email"];
        var address = UserNameRecorder.EmailOf(user, claims);
        if (address is null && services.GetService<IUserNames>() is { } names && services.GetService<ChangeEndpoints>() is { } entries
            && entries.TryCaller(user, out var actor, out var tenant))
            address = (await names.Profiles(tenant, [actor.Id], cancellationToken).ConfigureAwait(false)).SingleOrDefault()?.Email;
        if (address is null)
            return "Your sign-in names no e-mail address to send the test to.";
        try
        {
            await services.GetRequiredService<IMailSender>().Send(new Mail(address, "Test", "Tarol can send e-mail with these settings."), cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception e) when (e is SmtpException or InvalidOperationException or IOException or FormatException
                                  || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return e is OperationCanceledException ? "The mail server did not answer in time." : e.InnerException is { } inner ? $"{e.Message} {inner.Message}" : e.Message;
        }
    }

    private static SmtpMailOptions Read(SmtpMailOptions options, Func<string, string?> value)
    {
        options.Host = value(Section + ":Host") ?? options.Host;
        options.From = value(Section + ":From") ?? options.From;
        options.FromName = value(Section + ":FromName") ?? options.FromName;
        options.User = value(Section + ":User") ?? options.User;
        options.Password = value(Section + ":Password") ?? options.Password;
        if (value(Section + ":Port") is { Length: > 0 } port)
            options.Port = int.Parse(port, NumberStyles.None, CultureInfo.InvariantCulture);
        if (value(Section + ":Tls") is { Length: > 0 } tls)
            options.Tls = bool.Parse(tls);
        if (string.IsNullOrWhiteSpace(options.Host) || !MailAddress.TryCreate(options.From, out _))
            throw new InvalidOperationException("Sending e-mail needs a server and a sender: set Tarol:Mail:Host and Tarol:Mail:From, or register an IMailSender of your own.");
        return options;
    }
}

internal sealed class SmtpMailSender(Func<CancellationToken, ValueTask<SmtpMailOptions>> current) : IMailSender
{
    public async Task Send(Mail mail, CancellationToken cancellationToken)
    {
        var options = await current(cancellationToken).ConfigureAwait(false);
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
