using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tarol.Files;
using Tarol.Files.Npgsql;
using Tarol.Files.Npgsql.AotSmoke;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.Primitives;
using Tarol.StronglyTypedId;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    if (!ok)
        failures++;
}

await using (var none = new NpgsqlSlimDataSourceBuilder("Host=localhost").Build())
{
    var script = new NpgsqlBlobStore(none, "smoke").Script();
    Check("the DDL: the files table and its chunks", script.Contains("smoke.files", StringComparison.Ordinal)
        && script.Contains("smoke.file_chunks", StringComparison.Ordinal) && script.Contains("smoke.scoped_files", StringComparison.Ordinal) && script.Contains("ON DELETE CASCADE", StringComparison.Ordinal));
}

var connectionString = Environment.GetEnvironmentVariable("TAROL_PG");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.WriteLine("skip database checks: TAROL_PG is not set");
}
else
{
    await using var db = new NpgsqlSlimDataSourceBuilder(connectionString).Build();
    var schema = $"files_smoke_{Environment.ProcessId}";
    var blobs = new NpgsqlBlobStore(db, schema);
    using var master = new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32));
    var files = new FileStore(blobs, new InMemoryKeyStore(master, TimeProvider.System), TimeProvider.System);
    var context = OperationContext.Start(Actor.User("anna"), Id<ITenant>.New(), TimeProvider.System);
    var photo = RandomNumberGenerator.GetBytes(600_000);
    new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(photo, 0);

    var put = await files.Put(context, new MemoryStream(photo), "image/jpeg", new FileRules { Types = [FileTypes.Jpeg] }, CancellationToken.None);
    Check("a photo is stored", put.IsSuccess);
    var stored = put.GetValueOrThrow();
    using var copy = new MemoryStream();
    if ((await files.Open(context, stored, CancellationToken.None)).TryGetValue(out Stream? content))
    {
        await using (content)
            await content.CopyToAsync(copy);
    }

    Check("it reads back byte for byte over three chunks", copy.ToArray().AsSpan().SequenceEqual(photo));
    Check("it is deleted", await files.Delete(context, stored.Id, CancellationToken.None));
    var again = (await files.Put(context, new MemoryStream(photo), null, new FileRules { Types = [FileTypes.Jpeg] }, CancellationToken.None)).GetValueOrThrow();
    var tenant = context.Tenant.GetValueOrThrow().Value;
    Check("a tenant erasure deletes the tenant's files", await blobs.ForgetTenant(tenant, CancellationToken.None) == 1
        && await blobs.Open(tenant, again.Id.Value, CancellationToken.None) is null);
    await using (var streams = db.CreateCommand(NpgsqlSchema.Script(schema)))
        await streams.ExecuteNonQueryAsync();
    var orphan = (await files.Put(context, new MemoryStream(photo), null, new FileRules { Types = [FileTypes.Jpeg] }, CancellationToken.None)).GetValueOrThrow();
    Check("the sweep deletes a file no state refers to", await blobs.Sweep(schema, TimeProvider.System.GetUtcNow().AddMinutes(1), 100, [], new Dictionary<string, int> { ["machine"] = 1 }, CancellationToken.None) == 1
        && await blobs.Open(tenant, orphan.Id.Value, CancellationToken.None) is null);

    // a file with a scope: kept in the append's transaction
    var json = new JsonSerializerOptions(SmokeJson.Default.Options);
    var services = new ServiceCollection();
    services.AddSingleton<IKeyStore>(new InMemoryKeyStore(master, TimeProvider.System));
    new TarolBuilder(services, json, new EventCodec(json).Add<Machine>()).UseNpgsqlStore(connectionString, new NpgsqlStoreOptions { Schema = schema }).UseNpgsqlBlobStore().AddScopedFiles();
    services.KeepFiles<Machine, Machine.ManualWritten>(static (_, e) => [new KeptFiles("manual", e.Pictures)]);
    await using (var provider = services.BuildServiceProvider())
    {
        await TarolStore.Prepare(provider, CancellationToken.None);
        var scoped = provider.GetRequiredService<IScopedFileStore>();
        var events = provider.GetRequiredService<IAggregateStore>();
        var other = context with { Actor = Actor.User("bert") };
        byte[] jpeg = [0xFF, 0xD8, .. Convert.FromHexString("FFC0000B080001000201011100FFDA0008010100003F00D2FFD9")];
        var picture = (await scoped.Put(context, "manual", new MemoryStream(jpeg), null, FileRules.Pictures, CancellationToken.None)).GetValueOrThrow().File;
        Check("nobody else's event keeps an upload", !(await events.Append(Machine.With(picture.Id), 0, other, Option.None, CancellationToken.None)).IsSuccess
            && (await scoped.Open(other, "manual", picture.Id, CancellationToken.None)).IsNone);
        Check("its uploader's does, and then others read it", (await events.Append(Machine.With(picture.Id), 0, context, Option.None, CancellationToken.None)).IsSuccess
            && (await scoped.Usable(other, "manual", [picture.Id], CancellationToken.None)) is [{ Size: { Width: 2, Height: 1 } }]);
        Check("time deletes what no event kept", (await scoped.Put(context, "manual", new MemoryStream(photo), null, FileRules.Photos, CancellationToken.None)).IsSuccess
            && await provider.GetRequiredService<IScopedBlobStore>().DeleteUnkept(TimeProvider.System.GetUtcNow().AddMinutes(1), 100, CancellationToken.None) == 1);
    }

    await using var drop = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
    await drop.ExecuteNonQueryAsync();
}

Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : $"{failures} CHECK(S) FAILED");
return failures == 0 ? 0 : 1;

namespace Tarol.Files.Npgsql.AotSmoke
{
    internal sealed partial class Machine : AggregateRoot<Machine>
    {
        public int Pictures { get; private set; }

        public static Machine With(params Id<IFile>[] pictures)
        {
            var machine = new Machine(Id<Machine>.New());
            machine.Raise(new ManualWritten(pictures));
            return machine;
        }

        public sealed record ManualWritten(IReadOnlyList<Id<IFile>> Pictures) : Event;

        private void On(ManualWritten e) => Pictures = e.Pictures.Count;
    }

    [JsonSerializable(typeof(Machine.ManualWritten))]
    internal sealed partial class SmokeJson : JsonSerializerContext;
}
