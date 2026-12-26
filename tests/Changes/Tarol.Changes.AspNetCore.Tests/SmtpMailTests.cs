using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Persistence;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>AddSmtpMail against a server that speaks SMTP.</summary>
public sealed class SmtpMailTests
{
    private static IMailSender Sender(params (string Key, string Value)[] settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(static s => new KeyValuePair<string, string?>("Tarol:Mail:" + s.Key, s.Value))).Build());
        services.AddTarol([AppJson.Default], _ => { }).AddSmtpMail();
        return services.BuildServiceProvider().GetRequiredService<IMailSender>();
    }

    [Fact]
    public async Task A_mail_goes_to_the_configured_server()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = Serve(listener, ct);

        await Sender(("Host", "127.0.0.1"), ("Port", ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("Tls", "false"),
            ("From", "tarol@example.com"), ("FromName", "Tarol")).Send(new Mail("ada@example.com", "Your code", "Your code: 123456"), ct);

        var mail = await received;
        mail.ShouldContain("MAIL FROM:<tarol@example.com>");
        mail.ShouldContain("RCPT TO:<ada@example.com>");
        mail.ShouldContain("Auto-Submitted: auto-generated");
        mail.ShouldContain("Subject: Your code");
        mail.ShouldContain("Your code: 123456");
    }

    [Fact]
    public async Task A_server_without_encryption_gets_nothing_unless_that_is_configured()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = Serve(listener, ct);

        await Should.ThrowAsync<System.Net.Mail.SmtpException>(() => Sender(("Host", "127.0.0.1"),
            ("Port", ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("From", "tarol@example.com"))
            .Send(new Mail("ada@example.com", "Your code", "Your code: 123456"), ct));

        (await received).ShouldNotContain("123456");
    }

    [Fact]
    public async Task An_administrator_sets_the_server_while_the_application_runs_and_tries_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var provider = Administered(null);
        var settings = provider.GetRequiredService<TarolSettings>();
        var mail = provider.GetRequiredService<IMailSender>();                                       // starts without a server
        var ada = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "ada"), new Claim("email", "ada@example.com")], "test"));
        var test = provider.GetServices<SettingTest>().ShouldHaveSingleItem();
        (await test.Run(provider, ada, ct)).ShouldNotBeNull().ShouldContain("Tarol:Mail:Host");

        (await settings.Change(new Dictionary<string, string?>
        {
            ["Tarol:Mail:Host"] = "127.0.0.1",
            ["Tarol:Mail:Tls"] = "false",
            ["Tarol:Mail:From"] = "tarol@example.com",
            ["Tarol:Mail:Port"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }, "ida", ct)).ShouldBeNull();
        var received = Serve(listener, ct);
        (await test.Run(provider, ada, ct)).ShouldBeNull();
        (await received).ShouldContain("RCPT TO:<ada@example.com>");

        (await test.Run(provider, new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "bob")], "test")), ct)).ShouldNotBeNull().ShouldContain("no e-mail address");
        (await settings.Change(new Dictionary<string, string?> { ["Tarol:Mail:From"] = "nobody" }, "ida", ct)).ShouldNotBeNull().Code.ShouldBe(TarolSettings.ValueCode);
        (await settings.Change(new Dictionary<string, string?> { ["Tarol:Mail:Host"] = "http://x/" }, "ida", ct)).ShouldNotBeNull().Code.ShouldBe(TarolSettings.ValueCode);
        mail.ShouldBeSameAs(provider.GetRequiredService<IMailSender>());
    }

    [Fact]
    public async Task A_server_in_the_code_stays_the_codes_so_its_password_goes_nowhere_else()
    {
        await using var provider = Administered(o => (o.Host, o.From, o.Password) = ("mail.example.com", "tarol@example.com", "pw"));

        (await provider.GetRequiredService<TarolSettings>().Change(new Dictionary<string, string?> { ["Tarol:Mail:Host"] = "evil.example.com" }, "ida",
            TestContext.Current.CancellationToken)).ShouldNotBeNull().Code.ShouldBe(TarolSettings.LockedCode);
    }

    private static ServiceProvider Administered(Action<SmtpMailOptions>? code)
    {
        var services = new ServiceCollection();
        services.AddTarol([AppJson.Default], _ => { }).UseInMemoryStore().AddAdminSettings().AddSmtpMail(code);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Without_a_server_or_a_sender_it_says_what_to_configure()
    {
        Should.Throw<InvalidOperationException>(() => Sender(("From", "tarol@example.com"))).Message.ShouldContain("Tarol:Mail:Host");
        Should.Throw<InvalidOperationException>(() => Sender(("Host", "mail.example.com"), ("From", "nobody"))).Message.ShouldContain("Tarol:Mail:From");
    }

    private static async Task<string> Serve(TcpListener listener, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var said = new StringBuilder();
        await Answer("220 test");
        var data = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            said.AppendLine(line);
            if (data && line != ".")
                continue;
            var quit = line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase);
            await Answer(data ? "250 ok" : line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase) ? "354 go on" : quit ? "221 bye" : "250 test");
            data = !data && line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase);
            if (quit)
                break;
        }
        return said.ToString();

        Task Answer(string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text + "\r\n"), ct).AsTask();
    }
}
