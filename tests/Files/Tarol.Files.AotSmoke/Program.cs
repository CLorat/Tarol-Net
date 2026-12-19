using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Files;
using Tarol.Files.AotSmoke;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Results;
using Tarol.StronglyTypedId;

var failures = 0;

void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    if (!ok)
        failures++;
}

Check("running as native code", !RuntimeFeature.IsDynamicCodeSupported);

var services = new ServiceCollection();
var json = new JsonSerializerOptions(SmokeJson.Default.Options);
services.AddSingleton<IKeyEncryptionKey>(new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32)));
services.AddSingleton<IKeyStore>(static p => new InMemoryKeyStore(p.GetRequiredService<IKeyEncryptionKey>(), p.GetRequiredService<TimeProvider>()));
new TarolBuilder(services, json, new EventCodec(json)).AddFiles().UseInMemoryBlobStore();
await using var provider = services.BuildServiceProvider();
var files = provider.GetRequiredService<IFileStore>();
var keys = provider.GetRequiredService<IKeyStore>();

var a = OperationContext.Start(Actor.User("ada"), Id<ITenant>.New(), TimeProvider.System);
var b = OperationContext.Start(Actor.User("bob"), Id<ITenant>.New(), TimeProvider.System);
var photo = new byte[200_000];
RandomNumberGenerator.Fill(photo);
((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF, 0xE0]).CopyTo(photo);

var put = await files.Put(a, new MemoryStream(photo), "image/jpeg", FileRules.Photos, default);
Check("a photo is stored", put.IsSuccess);
var file = put.GetValueOrThrow();
Check("its type is sniffed and its hash kept", file.ContentType == FileTypes.Jpeg && file.Sha256 == Convert.ToHexStringLower(SHA256.HashData(photo)));

var opened = await files.Open(a, file, default);
using var copy = new MemoryStream();
if (opened.TryGetValue(out Stream? content))
    await using (content)
        await content.CopyToAsync(copy);
Check("it opens decrypted", copy.ToArray().AsSpan().SequenceEqual(photo));
Check("another tenant does not find it", (await files.Open(b, file, default)).IsNone);

var pdf = await files.Put(a, new MemoryStream("%PDF-1.7"u8.ToArray()), null, FileRules.Photos, default);
Check("a PDF is no photo", pdf.TryGetValue(out Violation? refused) && refused is Invalid { Errors: [{ Code: FileErrors.TypeNotAllowedCode }] });

var stored = JsonSerializer.Serialize(new PhotoSet(file), SmokeJson.Default.PhotoSet);
Check("a FileRef round-trips in source-generated JSON", JsonSerializer.Deserialize(stored, SmokeJson.Default.PhotoSet) == new PhotoSet(file));

await keys.EraseTenant(a.Tenant.GetValueOrThrow().Value, default);
Check("erasing the tenant makes it unreadable", (await files.Open(a, file, default)).IsNone);

Console.WriteLine(failures == 0 ? "Tarol.Files AOT smoke: all checks passed" : $"Tarol.Files AOT smoke: {failures} check(s) failed");
return failures == 0 ? 0 : 1;

namespace Tarol.Files.AotSmoke
{
    internal sealed record PhotoSet(FileRef Photo);

    [JsonSerializable(typeof(PhotoSet))]
    internal sealed partial class SmokeJson : JsonSerializerContext;
}
