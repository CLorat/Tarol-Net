using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Changes;

/// <summary>
/// A reference among a seed command's inputs (N-40): the input <paramref name="Member"/> names an item of
/// <paramref name="Aggregate"/> an earlier step created, by its title or its <c>"as"</c>; the runner puts that item's id there.
/// </summary>
/// <param name="Member">The input member as the JSON names it (<c>rental</c>); a list of names is a list of ids.</param>
/// <param name="Aggregate">The aggregate the name is looked up in (<c>Rental</c>).</param>
public sealed record SeedReference(string Member, string Aggregate);

/// <summary>
/// One command a seed may run (N-40, Tarol-Language's <c>seed</c>): its name in the file, the aggregate of the item it creates or
/// changes, and how its input is read. The runnable form is <see cref="SeedCommand{TCommand}"/>.
/// </summary>
public abstract class SeedCommand
{
    private protected SeedCommand(string name, string aggregate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregate);
        Name = name;
        Aggregate = aggregate;
    }

    /// <summary>The command's name in the seed file.</summary>
    public string Name { get; }

    /// <summary>The aggregate of the item the step creates or changes; the step's names refer to it.</summary>
    public string Aggregate { get; }

    /// <summary>Every input member; another one in a step is refused (<c>no input x</c>).</summary>
    public IReadOnlyList<string> Members { get; init; } = [];

    /// <summary>The inputs a step must give (<c>x is missing</c>).</summary>
    public IReadOnlyList<string> Required { get; init; } = [];

    /// <summary>The list inputs an absent value leaves empty.</summary>
    public IReadOnlyList<string> Lists { get; init; } = [];

    /// <summary>The inputs that name items of earlier steps.</summary>
    public IReadOnlyList<SeedReference> References { get; init; } = [];

    /// <summary>The input whose text names the created item (its title), besides a step's <c>"as"</c>; <see langword="null"/> = none.</summary>
    public string? Title { get; init; }

    internal abstract ValueTask<Result<ChangeOutcome>> Run(ChangePipeline pipeline, JsonObject input, OperationContext context, string at, CancellationToken cancellationToken);
}

/// <summary>
/// A command a seed may run, read from its input with the application's JSON type info and passed to the pipeline by
/// <c>run</c>, which picks the change's or the creation's <c>Run</c> at compile time (no reflection):
/// <c>new SeedCommand&lt;StartRental&gt;("StartRental", "Rental", json, static (p, c, x, t) =&gt; p.Run(c, x, cancellationToken: t)) { Members = ["bike"], Required = ["bike"], Title = "bike" }</c>.
/// </summary>
/// <typeparam name="TCommand">The command (a change or a creation).</typeparam>
public sealed class SeedCommand<TCommand> : SeedCommand
{
    private readonly JsonTypeInfo<TCommand> _json;
    private readonly Func<ChangePipeline, TCommand, OperationContext, CancellationToken, ValueTask<Result<ChangeOutcome>>> _run;

    /// <summary>Describes a command.</summary>
    /// <param name="name">Its name in the seed file (<c>StartRental</c>).</param>
    /// <param name="aggregate">The aggregate of the item the step creates or changes.</param>
    /// <param name="json">Reads the command from its input, as the API does (value objects included).</param>
    /// <param name="run">Runs it: <c>static (pipeline, command, context, ct) =&gt; pipeline.Run(command, context, cancellationToken: ct)</c>.</param>
    public SeedCommand(string name, string aggregate, JsonTypeInfo<TCommand> json,
        Func<ChangePipeline, TCommand, OperationContext, CancellationToken, ValueTask<Result<ChangeOutcome>>> run)
        : base(name, aggregate)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(run);
        _json = json;
        _run = run;
    }

    internal override ValueTask<Result<ChangeOutcome>> Run(ChangePipeline pipeline, JsonObject input, OperationContext context, string at, CancellationToken cancellationToken)
        => _run(pipeline, Read(input, at), context, cancellationToken);

    // the command from its input, as the API reads it; its values' rules are checked by the pipeline
    private TCommand Read(JsonObject input, string at)
    {
        try
        {
            return input.Deserialize(_json) ?? throw new InvalidOperationException($"{at}: no input");
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException($"{at}: {e.Message}", e);
        }
    }
}

/// <summary>
/// Runs a seed file through an application's commands (N-40, Tarol-Language's <c>seed</c>), as the actor <c>System("Seed")</c>:
/// <c>{ "steps": [{ "StartRental": { "bike": "B-1" }, "as": "first" }, { "ReturnBike": { "rental": "first" } }] }</c>. A step
/// names one command with its input as the API takes it; a reference to an item is the name of one an earlier step created: its
/// title, or the name its step gives it with <c>"as"</c> (a name two items share names neither). An absent list is empty, an
/// absent optional input none. The first step that fails stops the seed with an <see cref="InvalidOperationException"/> naming the
/// step and the refusal (<c>seed step 4 (ReportDamage): unknown Rental B-9</c>); the steps before it stay committed, which
/// <see cref="RunIfEmpty"/> records and refuses at the next start.
/// </summary>
public sealed class SeedRunner
{
    private readonly string _context;
    private readonly Dictionary<string, SeedCommand> _commands = new(StringComparer.Ordinal);

    /// <summary>Creates the runner of a context's commands.</summary>
    /// <param name="context">The context's name, for the refusal of an unknown command (<c>X is no command of Rentals</c>).</param>
    /// <param name="commands">The commands a seed may run; names are unique.</param>
    /// <exception cref="ArgumentException">Two commands have the same name.</exception>
    public SeedRunner(string context, IEnumerable<SeedCommand> commands)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(context);
        ArgumentNullException.ThrowIfNull(commands);
        _context = context;
        foreach (var command in commands)
            if (!_commands.TryAdd(command.Name, command))
                throw new ArgumentException($"Two seed commands are named {command.Name}.", nameof(commands));
    }

    /// <summary>The commands a seed may run, by name.</summary>
    public IReadOnlyCollection<SeedCommand> Commands => _commands.Values;

    /// <summary>
    /// Runs the file if the store holds no event yet, never into data in use; also before the host starts, on a new database whose
    /// schema the store creates first (<see cref="TarolStore.SeedIfEmpty"/>). The steps commit one by one, so the store records
    /// the seed under the context's name: of two instances that start together one seeds and the other waits and skips, and a
    /// seed that stopped half-way (a refused step, a stopped process) is refused at every later start with a
    /// <see cref="SeedIncompleteException"/> instead of being skipped as data in use.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="path">The seed file.</param>
    /// <param name="tenant">The tenant to fill, or none.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns><see langword="true"/> when the seed ran, <see langword="false"/> when the store held data or a finished seed.</returns>
    /// <exception cref="SeedIncompleteException">An earlier seed started and did not finish: the store holds a part of it.</exception>
    public Task<bool> RunIfEmpty(IServiceProvider services, string path, Option<Id<ITenant>> tenant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return TarolStore.SeedIfEmpty(services, _context, token => Run(services, path, tenant, token), cancellationToken);
    }

    /// <summary>Runs the file in a scope of the host's services, at the host's time.</summary>
    /// <param name="services">The host's services.</param>
    /// <param name="path">The seed file.</param>
    /// <param name="tenant">The tenant to fill, or none.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The number of steps run.</returns>
    public async Task<int> Run(IServiceProvider services, string path, Option<Id<ITenant>> tenant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var scope = services.CreateScope();
        var clock = scope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
        var file = File.OpenRead(path);
        await using (file.ConfigureAwait(false))
        {
            var context = OperationContext.Start(Actor.System("Seed"), tenant, clock);
            return await Run(scope.ServiceProvider.GetRequiredService<ChangePipeline>(), context, file, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs the file's steps in order, each through the pipeline in <paramref name="context"/>.</summary>
    /// <param name="pipeline">The change pipeline.</param>
    /// <param name="context">Who runs the steps, in which tenant.</param>
    /// <param name="file">The seed file.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The number of steps run.</returns>
    /// <exception cref="InvalidOperationException">A step is malformed, names an unknown item or is refused.</exception>
    public async Task<int> Run(ChangePipeline pipeline, OperationContext context, Stream file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(file);
        var root = await JsonNode.ParseAsync(file, cancellationToken: cancellationToken).ConfigureAwait(false);
        var steps = root?["steps"] as JsonArray ?? throw new InvalidOperationException("seed: the file has no steps");
        var names = new SeedNames();
        for (var number = 1; number <= steps.Count; number++)
        {
            var (name, input, given) = Step(steps[number - 1], number);
            if (!_commands.TryGetValue(name, out var command))
                throw new InvalidOperationException($"{At(number, name, given)}: {name} is no command of {_context}");
            var at = At(number, name, given ?? (command.Title is { } title ? Text(input, title) : null));
            Inputs(input, at, command);
            foreach (var reference in command.References)
                names.Refer(input, reference.Member, reference.Aggregate, at);
            var result = await command.Run(pipeline, input, context, at, cancellationToken).ConfigureAwait(false);
            var id = result.TryGetValue(out ChangeOutcome outcome) ? outcome.StreamId : throw new InvalidOperationException($"{at}: {result}");
            names.Add(command.Aggregate, id, command.Title is { } t ? Text(input, t) : null, given, at);
        }
        return steps.Count;
    }

    // a step: { "<Command>": { …input… }, "as": "<name>" }, with an optional "$comment"
    private static (string Command, JsonObject Input, string? Name) Step(JsonNode? node, int number)
    {
        if (node is not JsonObject step)
            throw new InvalidOperationException($"seed step {number}: a step is an object");
        var name = step["as"] is { } named ? Text(named) ?? throw new InvalidOperationException($"seed step {number}: \"as\" is a name") : null;
        var commands = step.Where(static p => p.Key is not ("as" or "$comment")).ToList();
        if (commands is not [var (command, value)])
            throw new InvalidOperationException($"seed step {number}: a step names one command, not {commands.Count}");
        return value is JsonObject input ? (command, input, name)
            : throw new InvalidOperationException($"{At(number, command, name)}: the command's input is an object");
    }

    private static string At(int number, string command, string? name) => name is null ? $"seed step {number} ({command})" : $"seed step {number} ({command} {name})";

    // the input's members: none unknown, the required ones given, an absent list empty
    private static void Inputs(JsonObject input, string at, SeedCommand command)
    {
        foreach (var (key, _) in input)
            if (!command.Members.Contains(key))
                throw new InvalidOperationException($"{at}: no input {key}");
        foreach (var key in command.Required)
            if (input[key] is null)
                throw new InvalidOperationException($"{at}: {key} is missing");
        foreach (var key in command.Lists)
            input[key] ??= new JsonArray();
    }

    private static string? Text(JsonObject input, string key) => input[key] is { } value ? Text(value) : null;

    private static string? Text(JsonNode value) => value is JsonValue v && v.TryGetValue(out string? text) && text.Length > 0 ? text : null;

    // the items the steps created, by aggregate and name (a title, or a step's "as"); a name two items share names neither
    private sealed class SeedNames
    {
        private readonly Dictionary<(string Aggregate, string Name), Guid?> _ids = [];
        private readonly HashSet<(string Aggregate, string Name)> _given = [];

        public void Add(string aggregate, Guid id, string? title, string? name, string at)
        {
            if (name is not null)
            {
                if (!_given.Add((aggregate, name)))
                    throw new InvalidOperationException($"{at}: an earlier step named a {aggregate} {name}");
                _ids[(aggregate, name)] = id;
            }
            // a name given with "as" wins over another item's title
            if (title is null || title == name || _given.Contains((aggregate, title)))
                return;
            _ids[(aggregate, title)] = _ids.TryGetValue((aggregate, title), out var other) && other != id ? null : id;
        }

        // a reference by name, as the id the API takes; a list of them; none (absent or null)
        public void Refer(JsonObject input, string key, string aggregate, string at)
        {
            switch (input[key])
            {
                case null:
                    return;
                case JsonArray items:
                    for (var i = 0; i < items.Count; i++)
                        items[i] = Id(items[i], aggregate, at);
                    return;
                default:
                    input[key] = Id(input[key], aggregate, at);
                    return;
            }
        }

        private JsonValue Id(JsonNode? node, string aggregate, string at)
        {
            var name = node is null ? null : Text(node);
            if (name is null)
                throw new InvalidOperationException($"{at}: a {aggregate} is named by a text");
            if (!_ids.TryGetValue((aggregate, name), out var id))
                throw new InvalidOperationException($"{at}: unknown {aggregate} {name}");
            return id is { } found ? JsonValue.Create(found.ToString())
                : throw new InvalidOperationException($"{at}: two items are named {aggregate} {name}; name one with \"as\"");
        }
    }
}
