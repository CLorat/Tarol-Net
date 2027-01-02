using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Changes.AspNetCore.Files.Tests;
using Tarol.Files;
using Tarol.Persistence;
using Tarol.Security;

var failures = 0;
void Check(string name, bool ok, object? detail = null)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}{(ok || detail is null ? "" : $": {detail}")}");
    if (!ok)
        failures++;
}

using var master = new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32));
var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.AddSingleton<IKeyStore>(p => new InMemoryKeyStore(master, p.GetRequiredService<TimeProvider>()));
builder.Services.AddTarol(BikeJson.Default, codec => codec.Add<Bike>())
    .UseInMemoryStore()
    .AddSecurity(roles => roles.Role("owner").May<RegisterBike>().May<SetBikePhoto>().May<RetireBike>().May<Read<Bike>>())
    .AddEndpoints()
    .AddFiles()
    .UseInMemoryBlobStore()
    .AddScopedFiles()
    .LimitUploads(o => o.MaxReceiving = 2);
builder.Services.KeepFiles<Bike, Bike.TourDescribed>(static (bike, e) => [new KeptFiles($"bike/{bike}/tour", e.Pictures)]);
builder.Services.Configure<FileLinkOptions>(o => o.Keys.Add("an-aot-smoke-key-of-at-least-32-bytes"));
builder.Services.AddProblemDetails();
builder.Services.AddAuthentication("smoke").AddScheme<AuthenticationSchemeOptions, SmokeScheme>("smoke", null);
builder.Services.AddAuthorization();
builder.Services.AddOpenApi(o => o.AddTarolEndpoints());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapOpenApi();
app.MapChanges();
app.MapTarolScopedFiles("/records/{record}/pictures", static (http, access, _) => ValueTask.FromResult(http.Request.RouteValues["record"] is "a" ? "record/a" : null));
await app.StartAsync();

using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
http.DefaultRequestHeaders.Add("X-User", "ann");

static MultipartFormDataContent Form(string? json, string part, byte[] content, string type)
{
    var form = new MultipartFormDataContent();
    if (json is not null)
        form.Add(new StringContent(json, System.Text.Encoding.UTF8, "application/json"), "input");
    var file = new ByteArrayContent(content);
    file.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
    form.Add(file, part, part + ".bin");
    return form;
}

var photo = new byte[1500];
Random.Shared.NextBytes(photo);
new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(photo, 0);

var created = await http.PostAsync("/bikes", Form("""{"name":"Bolt"}""", "photo", photo, "image/jpeg"));
Check("POST /bikes with a photo: 201", created.StatusCode == HttpStatusCode.Created, created.StatusCode);
var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("id").GetString();

var got = await http.GetAsync($"/bikes/{id}/photo");
var bytes = await got.Content.ReadAsByteArrayAsync();
Check("GET the photo: the same bytes, decrypted", got.StatusCode == HttpStatusCode.OK && bytes.AsSpan().SequenceEqual(photo), got.StatusCode);
Check("its type and ETag (the hash)", got.Content.Headers.ContentType?.MediaType == "image/jpeg"
    && got.Headers.ETag?.Tag == "\"" + Convert.ToHexStringLower(SHA256.HashData(photo)) + "\"");

using (var again = new HttpRequestMessage(HttpMethod.Get, $"/bikes/{id}/photo"))
{
    again.Headers.IfNoneMatch.Add(got.Headers.ETag!);
    Check("If-None-Match: 304", (await http.SendAsync(again)).StatusCode == HttpStatusCode.NotModified);
}

var link = JsonElement.Parse(await http.GetStringAsync($"/bikes/{id}/photo?link")).GetProperty("url").GetString()!;
using (var anonymous = new HttpClient { BaseAddress = http.BaseAddress })
{
    var linked = await anonymous.GetAsync(link);
    Check("a signed link serves the photo without a principal", linked.StatusCode == HttpStatusCode.OK
        && (await linked.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(photo), linked.StatusCode);
    var forged = await anonymous.GetAsync(link[..^4] + "AAAA");
    Check("a forged link: 403", forged.StatusCode == HttpStatusCode.Forbidden, forged.StatusCode);
}

var large = new byte[5000];
new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(large, 0);
var refused = await http.PostAsync("/bikes", Form("""{"name":"Bolt"}""", "photo", large, "image/jpeg"));
var problem = await refused.Content.ReadAsStringAsync();
Check("a too large photo: 400 File.TooLarge at photo", refused.StatusCode == HttpStatusCode.BadRequest && problem.Contains("File.TooLarge", StringComparison.Ordinal), problem);
Check("nothing left behind", app.Services.GetRequiredService<InMemoryBlobStore>().Count == 1);

using var pixel = new ByteArrayContent([0xFF, 0xD8, 0xFF, .. Convert.FromHexString("FFC0000B080001000101011100FFDA0008010100003F00D2FFD9")]);
pixel.Headers.ContentType = MediaTypeHeaderValue.Parse("image/jpeg");
var uploaded = await http.PostAsync("/records/a/pictures", pixel);
var stored = await uploaded.Content.ReadAsStringAsync();
Check("a scope's picture: uploaded, with its size", uploaded.StatusCode == HttpStatusCode.OK && stored.Contains("\"size\":{\"width\":1,\"height\":1}", StringComparison.Ordinal), stored);
var picture = JsonElement.Parse(stored).GetProperty("file").GetProperty("id").GetString();
Check("read where the caller may, 404 in another scope", (await http.GetAsync($"/records/a/pictures/{picture}")).StatusCode == HttpStatusCode.OK
    && (await http.GetAsync($"/records/b/pictures/{picture}")).StatusCode == HttpStatusCode.NotFound);

var document = await http.GetStringAsync("/openapi/v1.json");
Check("the document describes the upload and the download",
    document.Contains("multipart/form-data", StringComparison.Ordinal) && document.Contains("x-tarol-files", StringComparison.Ordinal)
    && document.Contains("\"x-tarol-kind\": \"file\"", StringComparison.Ordinal), document.Length);

await app.StopAsync();
return failures == 0 ? 0 : 1;

internal sealed class SmokeScheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers["X-User"].ToString() is not { Length: > 0 } user)
            return Task.FromResult(AuthenticateResult.NoResult());
        var identity = new ClaimsIdentity([new("sub", user), new("tenant", "0193a000-0000-7000-8000-00000000000a"), new("role", "owner")], "smoke", "sub", "role");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "smoke")));
    }
}
