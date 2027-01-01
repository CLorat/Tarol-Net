using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Files;
using Tarol.Persistence;
using Tarol.Security;

namespace Tarol.Plans.Changes.Tests;

/// <summary>The trailers over HTTP on a TestServer, with files in memory. <c>X-Role</c> says who asks: a writer, or a driver who may read trailers and damages only.</summary>
internal sealed class TrailerApp : IAsyncDisposable
{
    private readonly ConfiguredKeyEncryptionKey _master;
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    private TrailerApp(WebApplication app, ConfiguredKeyEncryptionKey master, FakeTimeProvider time) => (_app, _master, Time, _client) = (app, master, time, app.GetTestClient());

    public FakeTimeProvider Time { get; }

    public InMemoryBlobStore Blobs => _app.Services.GetRequiredService<InMemoryBlobStore>();

    public static async Task<TrailerApp> Start(bool keeps = true, bool files = true, JsonSerializerContext? json = null)
    {
        var master = new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 31, 8, 0, 0, TimeSpan.Zero));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.AddSingleton<IKeyStore>(p => new InMemoryKeyStore(master, p.GetRequiredService<TimeProvider>()));
        var tarol = builder.Services.AddTarol(json ?? TrailerJson.Default, codec => codec.Add<TrailerModel>().Add<Trailer>().Add<Damage>())
            .UseInMemoryStore()
            .AddSecurity(roles =>
            {
                roles.Role("writer").May<OfferModel>().May<BuyTrailer>().May<ReportDamage>().May<DrawModel>().May<PutDamage>().May<TakeDamageOff>().May<Read<TrailerModel>>().May<Read<Trailer>>().May<Read<Damage>>();
                roles.Role("driver").May<ReportDamage>().May<PutDamage>().May<TakeDamageOff>().May<Read<Trailer>>().May<Read<Damage>>();
            })
            .AddEndpoints()
            .AddFiles().UseInMemoryBlobStore();
        if (keeps)
            Pictures.Keep(builder.Services);
        if (files)
            tarol.AddScopedFiles();
        builder.Services.AddProblemDetails();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, RoleScheme>("test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddOpenApi(o => o.AddTarolEndpoints());
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapOpenApi();
        app.MapChanges();
        Pictures.Map(app);
        try
        {
            await app.StartAsync(TestContext.Current.CancellationToken);
        }
        catch
        {
            await app.DisposeAsync();
            master.Dispose();
            throw;
        }

        return new TrailerApp(app, master, time);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _master.Dispose();
    }

    public async Task<(int Status, string Body)> Send(string method, string path, HttpContent? content = null, string role = "writer")
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = content };
        request.Headers.Add("X-Role", role);
        using var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    public Task<(int Status, string Body)> Json(string method, string path, string json, string role = "writer") => Send(method, path, new StringContent(json, Encoding.UTF8, "application/json"), role);

    public async Task<string> Created(string path, string json)
    {
        var (status, body) = await Json("POST", path, json);
        status.ShouldBe(201, body);
        return JsonElement.Parse(body).GetProperty("id").GetString()!;
    }

    /// <summary>Uploads a picture of this size; returns its id.</summary>
    public async Task<string> Upload(string model, int width, int height, bool small = false)
    {
        var (status, body) = await Send("POST", $"/models/{model}/drawings/{(small ? "small-pictures" : "pictures")}", new ByteArrayContent(Png(width, height)) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } });
        status.ShouldBe(200, body);
        return JsonElement.Parse(body).GetProperty("file").GetProperty("id").GetString()!;
    }

    public async Task<JsonElement> Get(string path, string role = "writer")
    {
        var (status, body) = await Send("GET", path, role: role);
        status.ShouldBe(200, body);
        return JsonElement.Parse(body);
    }

    /// <summary>A white PNG: real, and a few hundred bytes also when it is large.</summary>
    private static byte[] Png(int width, int height)
    {
        using var file = new MemoryStream();
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 1;                                                         // one bit a pixel, grey
        Chunk("IHDR"u8, header);
        using var packed = new MemoryStream();
        using (var zip = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var line = new byte[1 + ((width + 7) / 8)];
            line.AsSpan(1).Fill(0xFF);
            for (var y = 0; y < height; y++)
                zip.Write(line);
        }

        Chunk("IDAT"u8, packed.ToArray());
        Chunk("IEND"u8, []);
        return file.ToArray();

        void Chunk(ReadOnlySpan<byte> type, byte[] body)
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, body.Length);
            file.Write(number);
            byte[] sealedPart = [.. type, .. body];
            file.Write(sealedPart);
            var crc = uint.MaxValue;
            foreach (var b in sealedPart)
            {
                crc ^= b;
                for (var bit = 0; bit < 8; bit++)
                    crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }

            BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
            file.Write(number);
        }
    }

    internal sealed class RoleScheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers["X-Role"].ToString();
            Claim[] claims = [new("sub", role), new("tenant", "0193a000-0000-7000-8000-00000000000a"), new("role", role)];
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test", "sub", "role")), "test")));
        }
    }
}
