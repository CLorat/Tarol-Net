using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tarol.Files;
using Tarol.Persistence;
using Tarol.Security;

namespace Tarol.Changes.AspNetCore.Files.Tests;

/// <summary>The bikes over HTTP on a TestServer: a header test scheme (X-User, X-Roles, X-Tenant), files in memory, OpenAPI.</summary>
internal sealed class FileApp : IAsyncDisposable
{
    public static readonly Guid TenantA = Guid.Parse("0193a000-0000-7000-8000-00000000000a");
    public static readonly Guid TenantB = Guid.Parse("0193b000-0000-7000-8000-00000000000b");

    public static readonly Caller Ann = new("ann", TenantA, "owner");
    public static readonly Caller Mia = new("mia", TenantA, "owner mechanic");
    public static readonly Caller Rob = new("rob", TenantA, "reader");
    public static readonly Caller Bea = new("bea", TenantB, "owner mechanic");

    private readonly ConfiguredKeyEncryptionKey _master;

    private FileApp(WebApplication app, ConfiguredKeyEncryptionKey master) => (App, Client, _master) =
        (app, app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>() is TestServer ? app.GetTestClient() : new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, master);

    public WebApplication App { get; }
    public HttpClient Client { get; }
    public InMemoryBlobStore Blobs => App.Services.GetRequiredService<InMemoryBlobStore>();
    public IKeyStore Keys => App.Services.GetRequiredService<IKeyStore>();

    public const string LinkKey = "a-test-key-of-at-least-thirty-two-bytes";

    public static Task<FileApp> Start(bool files = true, TimeProvider? time = null, params string[] linkKeys) => Start(files, time, null, linkKeys);

    /// <summary>On Kestrel, whose own limit of a request is <paramref name="serverLimit"/> bytes.</summary>
    public static Task<FileApp> StartOnKestrel(long serverLimit, Action<WebApplication>? map = null) => Start(true, null, serverLimit, [], map: map);

    /// <summary>With limits of uploads, and endpoints of the test's own.</summary>
    public static Task<FileApp> StartWith(Action<UploadOptions>? uploads = null, Action<WebApplication>? map = null, Action<IServiceCollection>? services = null)
        => Start(true, null, null, [], uploads, map, services);

    private static async Task<FileApp> Start(bool files, TimeProvider? time, long? serverLimit, string[] linkKeys,
        Action<UploadOptions>? uploads = null, Action<WebApplication>? map = null, Action<IServiceCollection>? services = null)
    {
        var master = new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (serverLimit is null)
            builder.WebHost.UseTestServer();
        else
            builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = serverLimit).UseUrls("http://127.0.0.1:0");
        if (time is not null)
            builder.Services.AddSingleton(time);
        builder.Services.Configure<FileLinkOptions>(o =>
        {
            foreach (var key in linkKeys.Length == 0 ? [LinkKey] : linkKeys)
                o.Keys.Add(key);
        });
        var tarol = builder.Services.AddTarol(BikeJson.Default, codec => codec.Add<Bike>())
            .UseInMemoryStore()
            .AddSecurity(roles =>
            {
                roles.Role("owner").May<RegisterBike>().May<SetBikePhoto>().May<RetireBike>().May<TellStory>().May<TellPage>().May<DescribeTour>().May<Read<Bike>>();
                roles.Role("reader").May<Read<Bike>>();
                roles.Role("mechanic").MayRead<Bike, BikeManual>();
            })
            .AddEndpoints();
        if (files)
        {
            builder.Services.AddSingleton<IKeyStore>(p => new InMemoryKeyStore(master, p.GetRequiredService<TimeProvider>()));
            TourPictures.Keep(builder.Services);
            tarol.AddFiles().UseInMemoryBlobStore().AddScopedFiles();
            if (uploads is not null)
                tarol.LimitUploads(uploads);
        }
        builder.Services.AddProblemDetails();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderScheme>("test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddOpenApi(o => o.AddTarolEndpoints());
        services?.Invoke(builder.Services);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapOpenApi();
        try
        {
            app.MapChanges();
            if (files)
                TourPictures.Map(app);
            map?.Invoke(app);
            await app.StartAsync(TestContext.Current.CancellationToken);
        }
        catch
        {
            await app.DisposeAsync();
            master.Dispose();
            throw;
        }
        return new FileApp(app, master);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.DisposeAsync();
        _master.Dispose();
    }

    public sealed record Caller(string User, Guid Tenant, string Roles);

    /// <summary>A part of a multipart request: its name, content and content type (none: no header).</summary>
    public sealed record Part(string Name, byte[] Content, string? Type = null)
    {
        public static Part Json(string json) => new("input", Encoding.UTF8.GetBytes(json), "application/json");
    }

    public Task<Answer> Multipart(HttpMethod method, string path, Caller? caller, Action<HttpRequestHeaders>? headers, params Part[] parts)
    {
        var content = new MultipartFormDataContent("tarol-boundary");
        foreach (var part in parts)
        {
            var bytes = new ByteArrayContent(part.Content);
            if (part.Type is not null)
                bytes.Headers.ContentType = MediaTypeHeaderValue.Parse(part.Type);
            content.Add(bytes, part.Name, part.Name + ".bin");
        }
        return Send(method, path, caller, headers, content);
    }

    public Task<Answer> Post(string path, Caller caller, params Part[] parts) => Multipart(HttpMethod.Post, path, caller, null, parts);

    public Task<Answer> Put(string path, Caller caller, params Part[] parts) => Multipart(HttpMethod.Put, path, caller, null, parts);

    public Task<Answer> Get(string path, Caller? caller, Action<HttpRequestHeaders>? headers = null) => Send(HttpMethod.Get, path, caller, headers, null);

    public async Task<Answer> Send(HttpMethod method, string path, Caller? caller, Action<HttpRequestHeaders>? headers, HttpContent? content)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (caller is not null)
        {
            request.Headers.Add("X-User", caller.User);
            request.Headers.Add("X-Roles", caller.Roles);
            request.Headers.Add("X-Tenant", caller.Tenant.ToString());
        }
        headers?.Invoke(request.Headers);
        var response = await Client.SendAsync(request, TestContext.Current.CancellationToken);
        return new Answer(response, await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Registers a bike with a JPEG photo; returns its id.</summary>
    public async Task<string> Register(Caller caller, byte[]? photo = null, byte[]? manual = null)
    {
        var parts = new List<Part> { Part.Json("""{"name":"Bolt"}"""), new("photo", photo ?? Samples.Jpeg(), "image/jpeg") };
        if (manual is not null)
            parts.Add(new("manual", manual, "application/pdf"));
        var created = await Post("/bikes", caller, [.. parts]);
        created.Status.ShouldBe(System.Net.HttpStatusCode.Created, created.Text);
        return System.Text.Json.JsonElement.Parse(created.Text).GetProperty("id").GetString()!;
    }

    internal sealed class HeaderScheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers["X-User"].ToString() is not { Length: > 0 } user)
                return Task.FromResult(AuthenticateResult.NoResult());
            List<Claim> claims = [new("sub", user), new("tenant", Request.Headers["X-Tenant"].ToString())];
            claims.AddRange(Request.Headers["X-Roles"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(r => new Claim("role", r)));
            var identity = new ClaimsIdentity(claims, "test", "sub", "role");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "test")));
        }
    }
}

internal sealed record Answer(HttpResponseMessage Response, byte[] Body)
{
    public System.Net.HttpStatusCode Status => Response.StatusCode;
    public string Text => Encoding.UTF8.GetString(Body);
    public override string ToString() => $"{(int)Status} {Text}";
}

internal static class Samples
{
    public static byte[] Jpeg(int length = 1000, int seed = 1) => With([0xFF, 0xD8, 0xFF, 0xE0], length, seed);

    public static byte[] Png(int length = 1000) => With([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], length, 2);

    public static byte[] Pdf(int length = 1000) => With("%PDF-1.7\n"u8.ToArray(), length, 3);

    private static byte[] With(byte[] head, int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        head.CopyTo(bytes, 0);
        return bytes;
    }
}
