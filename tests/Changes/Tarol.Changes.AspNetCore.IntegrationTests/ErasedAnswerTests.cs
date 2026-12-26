using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.Primitives;
using Tarol.Queries;
using Tarol.Queries.Npgsql;
using Tarol.Security;
using Tarol.StronglyTypedId;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.IntegrationTests;

public partial class Patient : AggregateRoot<Patient>
{
    [PersonalData] public string? Name { get; private set; }

    public static Patient Admit(string name)
    {
        var patient = new Patient(Id<Patient>.New());
        patient.Raise(new Admitted(name));
        return patient;
    }

    public sealed record Admitted([property: PersonalData] string? Name) : Event;

    private void On(Admitted e) => Name = e.Name;
}

[Endpoint("GET /patients/{patient}")]
public sealed record PatientView(Guid Id, string? Name) : IView<Patient, PatientView>
{
    public static PatientView From(Patient p) => new(p.Id.Value, p.Name);
}

[Projection("patients")]
public sealed partial record PatientRow(Guid Id, string? Name)
{
    public static PatientRow When(Patient.Admitted e, RecordedEvent r) => new(r.StreamId, e.Name);
}

public enum PatientSort { Id }

[Endpoint("GET /patients")]
public sealed record Patients(PatientSort Sort = PatientSort.Id) : IQuery<PatientRow>;

[Endpoint("GET /patient-rows/{patient}")]
public sealed record PatientRowById(Id<Patient> Patient) : IRowQuery<PatientRow>;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Patient.Admitted)), JsonSerializable(typeof(PatientView)), JsonSerializable(typeof(PatientRow))]
public sealed partial class PatientJson : JsonSerializerContext;

/// <summary>After an erasure a conditional request never gets 304 for an answer that held the erased values, though no version changed.</summary>
[Trait("Category", "Integration")]
public sealed class ErasedAnswerTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Caller Doctor = new("dora", TenantA, "doctor");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_erased_aggregates_view_list_and_row_are_answered_anew(bool npgsql)
    {
        using var master = new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32));
        var schema = postgres.NewSchema();
        await using var app = await Start(
            store: tarol =>
            {
                tarol.Codec.Add<Patient>();
                if (npgsql)
                    tarol.UseNpgsqlStore(postgres.ConnectionString, new NpgsqlStoreOptions { Schema = schema }).UseNpgsqlKeyStore(new NpgsqlKeyStoreOptions { Schema = schema }).UseNpgsqlReadModels();
                else
                    tarol.UseInMemoryStore().UseInMemoryReadModels();
                tarol.AddProjections(static p => p.Add<PatientRow>(static o => o.Poll = TimeSpan.FromMilliseconds(5)));
            },
            services: s =>
            {
                s.AddSingleton<IKeyEncryptionKey>(master);
                if (!npgsql)
                    s.AddSingleton<IKeyStore>(p => new InMemoryKeyStore(master, p.GetRequiredService<TimeProvider>()));
            },
            more: static roles => roles.Role("doctor").May<Read<Patient>>(),
            json: PatientJson.Default);
        var store = app.App.Services.GetRequiredService<IAggregateStore>();
        var (ada, bob) = (Patient.Admit("Ada Lovelace"), Patient.Admit("Bob Hope"));
        foreach (var patient in new[] { ada, bob })
            (await store.Append(patient, 0, OperationContext.Start(Actor.User("dora"), (Id<ITenant>)TenantA, TimeProvider.System), Options.Option.None, Ct)).ToResult().ShouldBe(Results.Result.Success());
        foreach (var host in app.App.Services.GetServices<ProjectionHost>().Where(static h => h.Name == "patients"))
            (await host.WaitUntilCurrent(TimeSpan.FromSeconds(30), Ct)).ShouldBeTrue();
        string[] paths = [$"/patients/{ada.Id}", $"/patient-rows/{ada.Id}", "/patients"];
        Dictionary<string, string> tags = [];
        foreach (var path in paths)
        {
            var first = await app.Get(path, Doctor);
            for (var i = 0; i < 300 && !first.Body.Contains("Ada", StringComparison.Ordinal); i++)      // the projection follows
            {
                await Task.Delay(50, Ct);
                first = await app.Get(path, Doctor);
            }
            first.Status.ShouldBe(HttpStatusCode.OK, first.Body);
            first.Body.ShouldContain("Ada Lovelace");
            tags[path] = first.Response.Headers.ETag!.ToString();
            // a row may hold a value its aggregate does not: with personal data in the stream it is always sent
            (await Again(path)).Status.ShouldBe(path.StartsWith("/patient-rows", StringComparison.Ordinal) ? HttpStatusCode.OK : HttpStatusCode.NotModified, path);
        }
        var other = (await app.Get($"/patients/{bob.Id}", Doctor)).Response.Headers.ETag!.ToString();

        await app.App.Services.GetRequiredService<IKeyStore>().EraseSubject(TenantA, ada.Id.Value, Ct);
        var streams = await app.App.Services.GetRequiredService<IDataProtectionStore>().StreamsOf(TenantA, ada.Id.Value, Ct);
        foreach (var participant in app.App.Services.GetServices<ErasureParticipant>())
            await participant.Forget(TenantA, ada.Id.Value, streams, Ct);

        foreach (var path in paths)
        {
            var after = await Again(path);
            after.Status.ShouldBe(HttpStatusCode.OK, path);
            after.Body.ShouldNotContain("Ada", Case.Sensitive);                       // an id in hex may hold "ada"
        }
        tags["/patients"] = (await app.Get("/patients", Doctor)).Response.Headers.ETag!.ToString();
        (await Again("/patients")).Status.ShouldBe(HttpStatusCode.NotModified);
        (await app.Get($"/patients/{bob.Id}", Doctor, h => h.TryAddWithoutValidation("If-None-Match", other))).Status.ShouldBe(HttpStatusCode.NotModified);

        // a retention deletes the streams
        var deleted = await app.App.Services.GetRequiredService<IDataProtectionStore>().DeleteStreams(Patient.StreamType, TimeProvider.System.GetUtcNow().AddDays(1), 10, Ct);
        deleted.Count.ShouldBe(2);
        foreach (var participant in app.App.Services.GetServices<ErasureParticipant>())
            await participant.Deleted(deleted, Ct);
        (await Again(paths[0])).Status.ShouldBe(HttpStatusCode.NotFound);
        (await Again(paths[1])).Status.ShouldBe(HttpStatusCode.NotFound);
        var empty = await Again("/patients");
        empty.Status.ShouldBe(HttpStatusCode.OK);
        empty.Body.ShouldNotContain("Bob");

        Task<Tests.Answer> Again(string path) => app.Get(path, Doctor, h => h.TryAddWithoutValidation("If-None-Match", tags[path]));
    }
}
