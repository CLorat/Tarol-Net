using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Results;
using Tarol.Security;

namespace Tarol.Changes.AspNetCore;

/// <summary>What the text of a code's e-mail is made from.</summary>
/// <param name="Code">The six digits.</param>
/// <param name="Lifetime">How long the code counts.</param>
/// <param name="Change">The name of the change it is for, e.g. <c>ReleaseVersion</c>.</param>
/// <param name="Culture">The language the browser prefers (<c>Accept-Language</c>).</param>
public sealed record SignInCodeText(string Code, TimeSpan Lifetime, string Change, CultureInfo Culture);

/// <summary>One-time codes by e-mail (<see cref="SignInCodesEndpoint.AddSignInCodes"/>).</summary>
public sealed class SignInCodeOptions
{
    /// <summary>How long a code counts (default 5 minutes; 1 to 15).</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The most codes a person gets within an hour (default 6). With <see cref="Tries"/> it bounds how often somebody can guess.</summary>
    public int MostPerHour { get; set; } = 6;

    /// <summary>The most wrong tries of one code (default 5); after them it is dead.</summary>
    public int Tries { get; set; } = 5;

    /// <summary>
    /// The address of a caller, or <see langword="null"/> for none. By default the token's e-mail address (<see cref="UserNameOptions.EmailClaims"/>,
    /// unless <c>email_verified</c> is false), else the one the users directory knows (<c>AddUserNames</c>).
    /// </summary>
    public Func<ClaimsPrincipal, string?>? Address { get; set; }

    /// <summary>Subject and text of the e-mail; by default a short one in German or English.</summary>
    public Func<SignInCodeText, (string Subject, string Text)>? Compose { get; set; }

    internal void Validate()
    {
        if (Lifetime < TimeSpan.FromMinutes(1) || Lifetime > TimeSpan.FromMinutes(15))
            throw new ArgumentException("A code counts 1 to 15 minutes.", nameof(Lifetime));
        ArgumentOutOfRangeException.ThrowIfLessThan(MostPerHour, 1, nameof(MostPerHour));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MostPerHour, 30, nameof(MostPerHour));
        ArgumentOutOfRangeException.ThrowIfLessThan(Tries, 1, nameof(Tries));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Tries, 10, nameof(Tries));
    }
}

/// <summary>
/// The factor <see cref="SignInRules.EmailFactor"/>: a one-time code by e-mail confirms one change, for an identity provider without a
/// second factor. <c>POST /sign-in-codes</c> sends it, the change is sent again with <see cref="TarolHeaders.SignInCode"/>.
/// </summary>
public static partial class SignInCodesEndpoint
{
    /// <summary>The refusal of a caller without an e-mail address: <c>Auth.NoEmail</c> (403).</summary>
    public const string NoEmailCode = "Auth.NoEmail";

    /// <summary>The refusal of one code too many within an hour: <c>Auth.TooManyCodes</c> (429).</summary>
    public const string TooManyCode = "Auth.TooManyCodes";

    /// <summary>The refusal when the e-mail could not be sent: <c>Auth.CodeNotSent</c> (503).</summary>
    public const string NotSentCode = "Auth.CodeNotSent";

    /// <summary>
    /// Registers one-time codes by e-mail. Needs <c>AddEndpoints</c>, an <see cref="IMailSender"/> (<c>AddSmtpMail</c> or your own),
    /// <c>app.UseTarolSignInCodes()</c> and <c>app.MapTarolSignInCodes()</c>. A change accepts them when its rule names the factor:
    /// <c>roles.FreshSignIn&lt;ReleaseVersion&gt;(TimeSpan.FromMinutes(5), "hwk", "mfa", "email")</c>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Lifetime, limits, address and text.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">Called twice.</exception>
    public static TarolBuilder AddSignInCodes(this TarolBuilder builder, Action<SignInCodeOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.Services.Any(static d => d.ServiceType == typeof(SignInCodeOptions)))
            throw new InvalidOperationException("AddSignInCodes was called twice.");
        var options = new SignInCodeOptions();
        configure?.Invoke(options);
        options.Validate();
        builder.Services.AddSingleton(options);
        builder.Services.TryAddSingleton<ISignInCodes>(new InMemorySignInCodes());
        return builder;
    }

    /// <summary>
    /// Checks the code of a request that carries <see cref="TarolHeaders.SignInCode"/> and puts a <see cref="SignInCodeIdentity"/> beside
    /// the caller's own. Call it after <c>UseAuthentication</c>.
    /// </summary>
    /// <param name="app">The application.</param>
    /// <returns><paramref name="app"/>.</returns>
    /// <exception cref="InvalidOperationException"><c>AddSignInCodes</c> or <c>AddEndpoints</c> was not called.</exception>
    public static IApplicationBuilder UseTarolSignInCodes(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var options = Options(app.ApplicationServices, "UseTarolSignInCodes");
        var entries = app.ApplicationServices.GetService<ChangeEndpoints>()
                      ?? throw new InvalidOperationException("UseTarolSignInCodes needs AddEndpoints() on the Tarol builder.");
        var codes = app.ApplicationServices.GetRequiredService<ISignInCodes>();
        var time = app.ApplicationServices.GetRequiredService<TimeProvider>();
        return app.Use(next => http => http.Request.Headers[TarolHeaders.SignInCode].ToString() is { Length: > 0 } typed && http.User.Identity?.IsAuthenticated == true
            ? Check(typed, next, http)
            : next(http));

        async Task Check(string typed, RequestDelegate next, HttpContext http)
        {
            string? scope = null;
            var dot = typed.IndexOf('.', StringComparison.Ordinal);
            if (typed.Length <= 64 && dot > 0 && entries.TryCaller(http.User, out var actor, out var tenant) && actor.Kind == ActorKind.User)
            {
                var id = typed[..dot];
                var code = typed[(dot + 1)..].Replace(" ", "", StringComparison.Ordinal);
                scope = await codes.Check(tenant, actor.Id, SignInCodes.HashId(id), SignInCodes.HashCode(id, code), options.Tries, time.GetUtcNow(), http.RequestAborted).ConfigureAwait(false);
            }
            // a wrong one goes on too: the change answers what is missing, and a change that is done already is replayed
            http.User = new ClaimsPrincipal([.. http.User.Identities, new SignInCodeIdentity(scope)]);
            await next(http).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Maps <c>POST {pattern}</c> for signed-in users: <c>{ "for": "ReleaseVersion:&lt;id&gt;" }</c>, the challenge's <c>code_for</c>. Sends a code
    /// to the caller's own address and answers <c>{ "id", "sentTo", "expiresAt" }</c>, the address shortened. 400 for a change that
    /// accepts no code, 403 <see cref="NoEmailCode"/>, 429 <see cref="TooManyCode"/>, 503 <see cref="NotSentCode"/>.
    /// </summary>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route (default <c>/sign-in-codes</c>).</param>
    /// <returns>The endpoint's builder.</returns>
    /// <exception cref="InvalidOperationException"><c>AddSignInCodes</c>, <c>AddSecurity</c> or a mail sender is missing.</exception>
    public static IEndpointConventionBuilder MapTarolSignInCodes(this IEndpointRouteBuilder endpoints, string pattern = "/sign-in-codes")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        var services = endpoints.ServiceProvider;
        var options = Options(services, "MapTarolSignInCodes");
        var roles = services.GetService<ChangeRoles>() ?? throw new InvalidOperationException("MapTarolSignInCodes needs AddSecurity() on the Tarol builder.");
        var mail = services.GetService<IMailSender>()
                   ?? throw new InvalidOperationException("MapTarolSignInCodes needs a mail sender: call AddSmtpMail() on the Tarol builder, or register an IMailSender.");
        roles.SignIn.OfferCodes();
        var log = services.GetService<ILoggerFactory>()?.CreateLogger("Tarol.Security.SignInCodes") ?? (ILogger)NullLogger.Instance;
        return endpoints.MapPost(pattern, http => Send(http, options, roles, mail, log)).RequireAuthorization().ExcludeFromDescription();
    }

    private static SignInCodeOptions Options(IServiceProvider services, string caller)
        => services.GetService<SignInCodeOptions>() ?? throw new InvalidOperationException($"{caller} needs AddSignInCodes() on the Tarol builder.");

    private static async Task Send(HttpContext http, SignInCodeOptions options, ChangeRoles roles, IMailSender mail, ILogger log)
    {
        var entries = ChangeEndpoints.Of(http);
        http.Response.Headers.CacheControl = "no-store";
        var (body, status) = await entries.ReadJson(http).ConfigureAwait(false);
        if (body is null)
        {
            http.Response.StatusCode = status;
            return;
        }
        var (context, _, refused) = entries.Edge(http, body);
        if (refused is null && context.Actor.Kind != ActorKind.User)
            refused = Error.Forbidden(ChangeEndpoints.SubjectCode, "only a person gets a code");
        if (refused is not null)
        {
            await entries.Problem(http, refused).ConfigureAwait(false);
            return;
        }
        if (Scope(body) is not { } scope || scope.Split(':') is not { Length: <= 2 } parts || !roles.SignIn.AcceptsCode(parts[0]) || (parts.Length == 2 && !Guid.TryParse(parts[1], out var _)))
        {
            await entries.Problem(http, Invalid.Field("for", "Format", "The code_for of a refusal's challenge.")).ConfigureAwait(false);
            return;
        }
        if (await Address(http, options, context).ConfigureAwait(false) is not { } address)
        {
            await entries.Problem(http, Error.Forbidden(NoEmailCode, "the sign-in names no e-mail address")).ConfigureAwait(false);
            return;
        }

        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        var id = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var kept = new SignInCode(context.Tenant, context.Actor.Id, SignInCodes.HashId(id), SignInCodes.HashCode(id, code), scope, now, now + options.Lifetime);
        if (!await http.RequestServices.GetRequiredService<ISignInCodes>().Add(kept, options.MostPerHour, http.RequestAborted).ConfigureAwait(false))
        {
            await entries.Problem(http, Error.TooManyRequests(TooManyCode)).ConfigureAwait(false);
            return;
        }
        var (subject, text) = (options.Compose ?? Compose)(new SignInCodeText(code, options.Lifetime, parts[0], Culture(http)));
        try
        {
            await mail.Send(new Mail(address, subject, text), http.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !http.RequestAborted.IsCancellationRequested)
        {
            NotSent(log, e.GetType().Name, e is SmtpException smtp ? smtp.StatusCode.ToString() : "");  // not the exception: its text may name the address
            await entries.Problem(http, Error.Unavailable(NotSentCode)).ConfigureAwait(false);
            return;
        }

        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", id);
            writer.WriteString("sentTo", Shortened(address));
            writer.WriteString("expiresAt", kept.ExpiresAt);
            writer.WriteEndObject();
        }
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "application/json";
        await http.Response.Body.WriteAsync(buffer.WrittenMemory, http.RequestAborted).ConfigureAwait(false);
    }

    private static string? Scope(byte[] body)
    {
        try
        {
            var json = JsonElement.Parse(body);
            return json.ValueKind == JsonValueKind.Object && json.TryGetProperty("for", out var scope) && scope.ValueKind == JsonValueKind.String
                && scope.GetString() is { Length: > 0 and <= 300 } value ? value : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)   // the second: half a surrogate pair in the text
        {
            return null;
        }
    }

    private static async ValueTask<string?> Address(HttpContext http, SignInCodeOptions options, OperationContext context)
    {
        string? address;
        if (options.Address is { } own)
            address = own(http.User);
        else
        {
            var directory = http.RequestServices.GetService<UserNameRecorder>();
            address = directory is not null ? directory.EmailOf(http.User) : UserNameRecorder.EmailOf(http.User, ["email"]);
            if (address is null && directory is not null)
                address = (await directory.Store.Profiles(context.Tenant, [context.Actor.Id], http.RequestAborted).ConfigureAwait(false)).SingleOrDefault()?.Email;
        }
        return MailAddress.TryCreate(address, out var valid) && valid.Address == address ? address : null;
    }

    internal static string Shortened(string address)
    {
        var at = address.LastIndexOf('@');
        return at < 1 ? "…" : address[0] + "…" + address[at..];
    }

    private static CultureInfo Culture(HttpContext http)
    {
        var first = http.Request.Headers.AcceptLanguage.ToString().Split(',', ';')[0].Trim();
        try
        {
            return first.Length is > 0 and < 20 ? CultureInfo.GetCultureInfo(first) : CultureInfo.InvariantCulture;
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }

    private static (string Subject, string Text) Compose(SignInCodeText mail)
    {
        var minutes = (int)mail.Lifetime.TotalMinutes;
        return mail.Culture.TwoLetterISOLanguageName == "de"
            ? ("Ihr Bestätigungscode", $"Ihr Code: {mail.Code}\n\nEr gilt {minutes} Minuten, für die Aktion, die Sie gerade bestätigen.\n\nSie haben keinen Code angefordert? Dann geben Sie ihn niemandem und sagen Sie Ihrer IT Bescheid: Jemand benutzt vermutlich Ihre Anmeldung.\n")
            : ("Your confirmation code", $"Your code: {mail.Code}\n\nIt is valid for {minutes} minutes, for the action you are confirming.\n\nYou didn't ask for a code? Then give it to nobody and tell your IT: somebody is probably using your sign-in.\n");
    }

    [LoggerMessage(EventId = 1010, Level = LogLevel.Error, Message = "A one-time code could not be sent by e-mail: {Error} {Status}")]
    private static partial void NotSent(ILogger logger, string error, string status);
}
