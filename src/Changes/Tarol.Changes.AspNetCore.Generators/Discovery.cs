using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tarol.Validations.Generators;

namespace Tarol.Changes.AspNetCore.Generators;

/// <summary>Reads only what the user wrote ([Endpoint], [Webhook], IChange/ICreation/IView, the value objects' rule attributes);
/// never another generator's output (generators do not see each other).</summary>
internal static class Discovery
{
    public const string EndpointAttribute = "Tarol.Changes.AspNetCore.EndpointAttribute";
    public const string WebhookAttribute = "Tarol.Changes.AspNetCore.WebhookAttribute";
    private static readonly string[] Verbs = ["GET", "POST", "PUT", "PATCH", "DELETE"];
    private static readonly SymbolDisplayFormat Fq = SymbolDisplayFormat.FullyQualifiedFormat;

    public static EntryResult Entry(GeneratorAttributeSyntaxContext context, CancellationToken ct)
    {
        var result = Discover(context, ct);
        if (result.Model is not { } entry || context.Attributes[0].NamedArguments.FirstOrDefault(static n => n.Key == "MaxBody") is not { Key: not null, Value.Value: int max })
            return result;
        return max < 1 ? Fail("MaxBody is the largest body in bytes, at least 1")
            : !entry.HasBody ? Fail("MaxBody is the limit of a request's body, and this entry reads none")
            : result with { Model = entry with { MaxBody = max } };

        EntryResult Fail(string why) => new(null, default, new EquatableArray<DiagnosticInfo>(ImmutableArray.Create(
            DiagnosticInfo.Create(Diagnostics.NotAnEntry, entry.Location, context.TargetSymbol.Name, why))));
    }

    private static EntryResult Discover(GeneratorAttributeSyntaxContext context, CancellationToken ct)
    {
        var type = (INamedTypeSymbol)context.TargetSymbol;
        var attribute = context.Attributes[0];
        var location = LocationInfo.From(type.Locations.FirstOrDefault() ?? Location.None);
        var route = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? "" : "";
        EntryResult Fail(DiagnosticDescriptor d, params string[] args)
            => new(null, default, new EquatableArray<DiagnosticInfo>(ImmutableArray.Create(DiagnosticInfo.Create(d, location, args))));

        var space = route.IndexOf(' ');
        if (space <= 0 || space == route.Length - 1 || route[space + 1] != '/')
            return Fail(Diagnostics.BadRoute, route, type.Name, "write the verb, one space and a pattern starting with '/'");
        var verb = route.Substring(0, space).ToUpperInvariant();
        if (Array.IndexOf(Verbs, verb) < 0)
            return Fail(Diagnostics.BadRoute, route, type.Name, $"'{verb}' is not GET, POST, PUT, PATCH or DELETE");
        var pattern = route.Substring(space + 1);
        var placeholders = Placeholders(pattern);
        var capability = attribute.NamedArguments.Any(static n => n.Key == "Capability" && n.Value.Value is true);

        if (capability && (type.AllInterfaces.Any(static i => i.OriginalDefinition.ToDisplayString() is "Tarol.Queries.IQuery<TRow>" or "Tarol.Queries.IRowQuery<TRow>"
                                                              or "Tarol.Changes.AspNetCore.IView<TAggregate, TSelf>" or "Tarol.Changes.AspNetCore.IFileView<TAggregate, TSelf>")))
            return Fail(Diagnostics.NotAnEntry, type.Name, "a capability link is a change or a creation, not a read");
        if (capability && attribute.NamedArguments.Any(static n => n.Key == "Policy" && n.Value.Value is not null))
            return Fail(Diagnostics.NotAnEntry, type.Name, "a capability link has no Policy: the caller is not signed in, the token is the authorization");
        if (capability && !(placeholders.Contains("tenant") && placeholders.Contains("token")))
            return Fail(Diagnostics.RouteValue, type.Name, "a capability link names the tenant and the token in its route: \"POST /…/{tenant}/{token}…\"");
        if (type.AllInterfaces.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() == "Tarol.Queries.IQuery<TRow>") is { } query)
            return List(type, attribute, verb, pattern, placeholders, (INamedTypeSymbol)query.TypeArguments[0], location, ct);
        if (type.AllInterfaces.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() == "Tarol.Queries.IRowQuery<TRow>") is { } rowQuery)
            return Row(type, attribute, verb, pattern, placeholders, (INamedTypeSymbol)rowQuery.TypeArguments[0], location, ct);
        if (attribute.NamedArguments.Any(n => n.Key == "RequiresScope" && n.Value.Value is true))
            return Fail(Diagnostics.NotAnEntry, type.Name, "RequiresScope applies to list and row queries (IQuery<TRow>, IRowQuery<TRow>) only");
        if (type.AllInterfaces.FirstOrDefault(static i => i.OriginalDefinition.ToDisplayString() is OperationName or SilentOperationName) is { } operation)
            return Operation(type, operation, attribute, verb, pattern, placeholders, location, context.SemanticModel.Compilation, ct);
        if (attribute.NamedArguments.Any(static n => n.Key is "Raises" or "Produces"))
            return Fail(Diagnostics.NotAnEntry, type.Name, "Raises and Produces apply to operations (IOperation<TInput, TResult>) only");

        string? aggregate = null;
        var kind = EntryKind.Change;
        var perTenant = false;
        ITypeSymbol? aggregateSymbol = null;
        foreach (var i in type.AllInterfaces)
        {
            var definition = i.OriginalDefinition.ToDisplayString();
            if (definition is not ("Tarol.Changes.IChange<T>" or "Tarol.Changes.ICreation<T>" or "Tarol.Changes.AspNetCore.IView<TAggregate, TSelf>"
                    or "Tarol.Changes.AspNetCore.IFileView<TAggregate, TSelf>"))
                continue;
            (aggregate, kind) = (i.TypeArguments[0].ToDisplayString(Fq),
                definition.Contains("IFileView") ? EntryKind.File : definition.Contains("IView") ? EntryKind.View
                : definition.Contains("ICreation") ? EntryKind.Creation : EntryKind.Change);
            perTenant = i.TypeArguments[0].GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Tarol.Primitives.PerTenantAttribute");
            aggregateSymbol = i.TypeArguments[0];
        }
        if (aggregate is null)
            return Fail(Diagnostics.NotAnEntry, type.Name, IsAggregate(type)
                ? "an aggregate's stored state is not an API; declare a view (IView<TAggregate, TSelf>) with [Endpoint(\"GET …\")]"
                : "it implements neither IChange<T>, ICreation<T>, IView<TAggregate, TSelf>, IFileView<TAggregate, TSelf> nor IOperation<TInput, TResult>");
        if (type.IsGenericType || type.DeclaredAccessibility != Accessibility.Public)
            return Fail(Diagnostics.NotAnEntry, type.Name, "an entry is a public, non-generic type");
        var read = kind is EntryKind.View or EntryKind.File;
        if (read != (verb == "GET"))
            return Fail(Diagnostics.NotAnEntry, type.Name, read ? "a view is read with GET" : "a change is not read with GET; use POST, PUT, PATCH or DELETE");
        if (kind == EntryKind.File && ViewFroms(type) is var fileFroms && ((fileFroms.Plain ? 1 : 0) + (fileFroms.Contextual ? 1 : 0) != 1 || fileFroms.Asking))
            return Fail(Diagnostics.NotAnEntry, type.Name, "a file view declares one factory: a static From(aggregate) or From(aggregate, ViewContext) returning Option<FileRef>");
        if (kind == EntryKind.View && ViewFroms(type) is var froms && (froms.Plain ? 1 : 0) + (froms.Contextual ? 1 : 0) + (froms.Asking ? 1 : 0) != 1)
            return Fail(Diagnostics.NotAnEntry, type.Name, froms.Plain || froms.Contextual || froms.Asking
                ? "a view declares one factory: From(aggregate), From(aggregate, ViewContext) or From(aggregate, ViewContext, CancellationToken)"
                : "a view declares a static From(aggregate), From(aggregate, ViewContext) or From(aggregate, ViewContext, CancellationToken)");

        var members = new List<Member>();
        var valueObjects = new List<ValueObjectModel>();
        var diagnostics = new List<DiagnosticInfo>();
        var warnings = new List<DiagnosticInfo>();
        var memberRules = new List<MemberRulesModel>();
        var reached = new HashSet<string>(StringComparer.Ordinal);
        if (read)
        {
            if (perTenant && placeholders.Count == 0)
            {
                // TN-2: the tenant's one aggregate; no member, the delegate loads it from the caller's tenant
            }
            else if (placeholders.Count != 1)
                return Fail(Diagnostics.RouteValue, type.Name, perTenant
                    ? "the view of a [PerTenant] aggregate has no route value (the tenant's one), or exactly one, the aggregate's id"
                    : "a view's route has exactly one value, the aggregate's id");
            else
                members.Add(new Member("Id", $"global::Tarol.StronglyTypedId.Id<{aggregate}>", null, placeholders[0], "id", false, null));
            if (kind == EntryKind.View
                && type.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public).OrderByDescending(c => c.Parameters.Length).FirstOrDefault() is { } shape)
                foreach (var p in shape.Parameters)
                {
                    if (IsOptionWithDefault(p))
                        diagnostics.Add(DiagnosticInfo.Create(Diagnostics.OptionDefault, location, type.Name, p.Name));
                    // a value object only a view shows (an amount, a code) gets its type and rules too, not the empty schema {}
                    var name = char.ToUpperInvariant(p.Name[0]) + p.Name.Substring(1);
                    var property = type.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault();
                    var json = JsonName(p.GetAttributes()) ?? (property is null ? null : JsonName(property.GetAttributes()));
                    Reach(type, p, name, json, valueObjects, memberRules, reached, 0);
                }
        }
        else
        {
            if (!Bind(type, type.Name, placeholders, capability, query: false, location, members, valueObjects, memberRules, reached, diagnostics, warnings, ct))
                return new(null, default, new EquatableArray<DiagnosticInfo>(diagnostics.ToImmutableArray()));
        }
        var policy = attribute.NamedArguments.FirstOrDefault(n => n.Key == "Policy").Value.Value as string;
        var anonymous = capability || attribute.NamedArguments.FirstOrDefault(n => n.Key == "Anonymous").Value.Value is true;
        var model = new EntryModel(type.Name, type.ToDisplayString(Fq), kind, aggregate, verb, pattern, policy, anonymous,
            new EquatableArray<Member>(members.ToImmutableArray()), location)
        {
            Errors = WithFileCodes(Codes(kind, aggregate, placeholders.Contains("tenant"), type, context.SemanticModel.Compilation, ct, perTenant,
                tenantRequired: perTenant && (!read || placeholders.Count == 0), aggregateSymbol: aggregateSymbol), members),
            Restricted = attribute.NamedArguments.Any(static n => n.Key == "Restricted" && n.Value.Value is true),
            Sensitive = attribute.NamedArguments.Any(static n => n.Key == "Sensitive" && n.Value.Value is true),
            Capability = capability,
            // TN-42: a load-or-create (ILoads<T>) or IOrStart<T> change may start its stream: 201 as well as 204
            MayCreate = kind == EntryKind.Change && type.AllInterfaces.Any(static i => i.OriginalDefinition.ToDisplayString() is "Tarol.Changes.ILoads<T>" or "Tarol.Changes.IOrStart<T>"),
            Contextual = kind == EntryKind.File || (kind == EntryKind.View && (ViewFroms(type) is var f && (f.Contextual || f.Asking))),
            Asking = kind == EntryKind.View && ViewFroms(type).Asking,
            Startable = kind == EntryKind.View && aggregateSymbol is not null
                        && aggregateSymbol.AllInterfaces.Any(static i => i.OriginalDefinition.ToDisplayString() == "Tarol.Changes.IStartable<T>"),
        };
        warnings.AddRange(diagnostics);                                         // a view's warnings (an entry with errors returned earlier)
        return new(model, new EquatableArray<ValueObjectModel>(valueObjects.ToImmutableArray()), new EquatableArray<DiagnosticInfo>(warnings.ToImmutableArray()))
        {
            MemberRules = new EquatableArray<MemberRulesModel>(memberRules.ToImmutableArray()),
        };
    }

    /// <summary>The members of an input record: route values, files, the body (or, with <paramref name="query"/>, the query string).</summary>
    private static bool Bind(INamedTypeSymbol type, string entry, List<string> placeholders, bool capability, bool query, LocationInfo? location, List<Member> members,
        List<ValueObjectModel> valueObjects, List<MemberRulesModel> memberRules, HashSet<string> reached, List<DiagnosticInfo> diagnostics,
        List<DiagnosticInfo> warnings, CancellationToken ct)
    {
        var ctor = type.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public && !(c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, type)))
            .OrderByDescending(c => c.Parameters.Length).FirstOrDefault();
        if (ctor is null || (ctor.Parameters.Length == 0 && type.GetMembers().OfType<IPropertySymbol>().Any(p => !p.IsStatic && p.SetMethod is not null && !p.IsImplicitlyDeclared && p.Name != "EqualityContract")))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.NoConstructor, location, type.Name));
            return false;
        }
        foreach (var p in ctor.Parameters)
        {
            ct.ThrowIfCancellationRequested();
            var name = char.ToUpperInvariant(p.Name[0]) + p.Name.Substring(1);
            var placeholder = placeholders.FirstOrDefault(h => string.Equals(h, p.Name, StringComparison.OrdinalIgnoreCase));
            var memberType = p.Type.ToDisplayString(Fq);
            string? routeKind = null;
            if (placeholder is not null)
            {
                routeKind = RouteKind(p.Type);
                if (routeKind is null)
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.RouteValue, location, entry,
                        $"route member '{name}' is a {p.Type.ToDisplayString()}; route members are Id<T>, Guid, string, int, long or an enum"));
                    continue;
                }
            }
            var property = type.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault();
            var jsonName = JsonName(p.GetAttributes()) ?? (property is null ? null : JsonName(property.GetAttributes()));
            // step FI-B: a file is a direct [File] FileRef member, read from its multipart part; a FileRef never comes from the JSON
            var fileAttribute = p.GetAttributes().Concat(property?.GetAttributes() ?? ImmutableArray<AttributeData>.Empty)
                .FirstOrDefault(static a => a.AttributeClass?.ToDisplayString() == FileAttribute);
            FileModel? file = null;
            if (IsFileRef(p.Type))
            {
                var problem = placeholder is not null ? "a file is not a route value"
                    : capability ? "a capability link takes no file"
                    : fileAttribute is null ? "a file member needs [File(Types = [...])]: the accepted types and, optionally, MaxBytes"
                    : null;
                var types = fileAttribute?.NamedArguments.FirstOrDefault(static n => n.Key == "Types").Value is { Kind: TypedConstantKind.Array } t
                    ? t.Values.Select(static v => v.Value as string).Where(static v => v is not null).Select(static v => v!).ToImmutableArray()
                    : ImmutableArray<string>.Empty;
                var maxBytes = fileAttribute?.NamedArguments.FirstOrDefault(static n => n.Key == "MaxBytes").Value.Value is long max ? max : DefaultMaxBytes;
                problem ??= types.IsEmpty ? "[File] names the accepted types: Types = [FileTypes.Jpeg, …]"
                    : maxBytes < 1 ? "[File] MaxBytes is at least 1"
                    : null;
                if (problem is not null)
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.FileMember, location, entry, name, problem));
                    continue;
                }
                file = new FileModel(new EquatableArray<string>(types), maxBytes);
            }
            else if (fileAttribute is not null)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.FileMember, location, entry, name, "[File] goes on a FileRef or FileRef? member"));
                continue;
            }
            else if (HoldsFileRef(p.Type))
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.FileMember, location, entry, name,
                    "a FileRef is a direct [File] member of the input; in a list, an Option<T> or a nested record (its constructor, a settable property) it would be read from the request's JSON"));
                continue;
            }
            QueryMemberModel? asked = null;
            if (query && placeholder is null && (asked = QueryMember(p.Type)) is null)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.RouteValue, location, entry,
                    $"'{name}' is a {p.Type.ToDisplayString()}, which cannot be read from the query string of a GET (a single value: an id, a text, a number, a date, an enum, a value object of one); use POST"));
                continue;
            }
            var optional = IsOption(p.Type) || p.HasExplicitDefaultValue || p.NullableAnnotation == NullableAnnotation.Annotated
                           || p.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
            members.Add(new Member(name, memberType, jsonName, placeholder, routeKind, optional, Default(p))
            {
                Query = asked,
                Nested = placeholder is null && file is null && !query ? NestedOf(p.Type, 0) : default,
                NestedList = file is null && IsList(p.Type),
                File = file,
            });
            if (placeholder is null && file is null)
                Reach(type, p, name, jsonName, valueObjects, memberRules, reached, 0);
            if (!query && IsOptionWithDefault(p))
                warnings.Add(DiagnosticInfo.Create(Diagnostics.OptionDefault, location, type.Name, name));
        }
        foreach (var h in placeholders.Where(h => !ctor.Parameters.Any(p => string.Equals(h, p.Name, StringComparison.OrdinalIgnoreCase))))
            if (!(capability && h is "tenant" or "token"))                          // TN-50: the edge reads them
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.RouteValue, location, entry, $"the route value '{{{h}}}' is not a member of the input"));
        return diagnostics.Count == 0;
    }

    private const string OperationName = "Tarol.Changes.AspNetCore.IOperation<TInput, TResult>";
    private const string SilentOperationName = "Tarol.Changes.AspNetCore.IOperation<TInput>";

    /// <summary>An operation (N-47): the class that runs it; its input binds like a change's, its answer is a value, a file or nothing.</summary>
    private static EntryResult Operation(INamedTypeSymbol type, INamedTypeSymbol contract, AttributeData attribute, string verb, string pattern, List<string> placeholders,
        LocationInfo? location, Compilation compilation, CancellationToken ct)
    {
        EntryResult Fail(string why)
            => new(null, default, new EquatableArray<DiagnosticInfo>(ImmutableArray.Create(DiagnosticInfo.Create(Diagnostics.NotAnEntry, location, type.Name, why))));
        object? Named(string name) => attribute.NamedArguments.FirstOrDefault(n => n.Key == name).Value is { Kind: not TypedConstantKind.Array } v ? v.Value : null;

        if (type.IsGenericType || type.IsAbstract || type.TypeKind != TypeKind.Class || type.DeclaredAccessibility != Accessibility.Public)
            return Fail("an operation is a public, non-generic, non-abstract class");
        if (type.AllInterfaces.Count(static i => i.OriginalDefinition.ToDisplayString() is OperationName or SilentOperationName) > 1)
            return Fail("a class is one operation");
        if (Named("Anonymous") is true || Named("Capability") is true)
            return Fail("an operation is granted by a role (May<TInput>), so its caller is signed in: no Anonymous, no Capability");
        if (Named("Restricted") is true || Named("Sensitive") is true)
            return Fail("Restricted and Sensitive apply to reads; an operation has its own grant (May<TInput>)");
        if (contract.TypeArguments[0] is not INamedTypeSymbol { IsGenericType: false, TypeKind: TypeKind.Class or TypeKind.Struct } input || input.DeclaredAccessibility != Accessibility.Public)
            return Fail("its input is a public, non-generic record");
        if (input.AllInterfaces.Any(static i => i.OriginalDefinition.ToDisplayString() is "Tarol.Changes.IChange<T>" or "Tarol.Changes.ICreation<T>"))
            return Fail($"{input.Name} is a change; put [Endpoint] on it, the pipeline runs it");
        if (input.GetAttributes().Any(static a => a.AttributeClass?.OriginalDefinition.ToDisplayString() == "Tarol.Changes.ReadsAttribute<T>"))
            return Fail($"{input.Name} has [Reads<T>], which is a change's; an operation reads the aggregates of its [Read] ids, and others with IAggregateReader");
        var result = contract.TypeArguments.Length == 2 ? contract.TypeArguments[1] : null;
        var file = result?.ToDisplayString() is "Tarol.Changes.AspNetCore.FileAnswer" or "Tarol.Changes.AspNetCore.FileAnswer?";
        var produces = Named("Produces") as string;
        if (produces is not null && !file)
            return Fail("Produces is the content type of a FileAnswer; every other answer is JSON");

        var constructors = type.InstanceConstructors.Where(static c => c.DeclaredAccessibility == Accessibility.Public).ToArray();
        if (constructors.Length != 1)
            return Fail("an operation has one public constructor; its parameters are the request's services");
        var services = new List<ServiceModel>();
        foreach (var p in constructors[0].Parameters)
        {
            if (p.RefKind != RefKind.None || p.Type.IsValueType || p.GetAttributes().Any(static a => a.AttributeClass?.Name is "FromKeyedServicesAttribute" or "ServiceKeyAttribute"))
                return Fail($"the constructor's parameter '{p.Name}' is not a service by its type (a class or an interface, without a key)");
            services.Add(new ServiceModel(p.Type.ToDisplayString(Fq), p.HasExplicitDefaultValue || p.NullableAnnotation == NullableAnnotation.Annotated));
        }

        var members = new List<Member>();
        var valueObjects = new List<ValueObjectModel>();
        var memberRules = new List<MemberRulesModel>();
        var diagnostics = new List<DiagnosticInfo>();
        var warnings = new List<DiagnosticInfo>();
        if (!Bind(input, type.Name, placeholders, capability: false, query: verb == "GET", location, members, valueObjects, memberRules, new HashSet<string>(StringComparer.Ordinal),
                diagnostics, warnings, ct))
            return new(null, default, new EquatableArray<DiagnosticInfo>(diagnostics.ToImmutableArray()));
        if (members.Any(static m => m.File is not null))
            return Fail("an operation takes no file: a file is stored with the change that refers to it");
        if (!Symbols.ImplementsValidatable(input) && string.Join(", ", Ruled(input)) is { Length: > 0 } ruled)
            warnings.Add(DiagnosticInfo.Create(Diagnostics.OperationNotValidated, location, input.Name, ruled, type.Name));

        var reads = new List<OperationReadModel>();
        var codes = new SortedSet<string>(Codes(EntryKind.Operation, "", placeholders.Contains("tenant"), type, compilation, ct), StringComparer.Ordinal);
        if (attribute.NamedArguments.FirstOrDefault(static n => n.Key == "Raises").Value is { Kind: TypedConstantKind.Array, IsNull: false } raises)
            codes.UnionWith(raises.Values.Select(static v => v.Value as string).Where(static v => !string.IsNullOrEmpty(v)).Select(static v => v!));
        foreach (var member in members)
        {
            var parameter = input.InstanceConstructors.SelectMany(static c => c.Parameters)
                .FirstOrDefault(p => string.Equals(p.Name, member.Name, StringComparison.OrdinalIgnoreCase));
            var property = input.GetMembers(member.Name).OfType<IPropertySymbol>().FirstOrDefault();
            var read = (parameter?.GetAttributes() ?? ImmutableArray<AttributeData>.Empty).Concat(property?.GetAttributes() ?? ImmutableArray<AttributeData>.Empty)
                .FirstOrDefault(static a => a.AttributeClass?.ToDisplayString() == "Tarol.Changes.ReadAttribute");
            if (read is null || parameter is null)
                continue;
            var id = parameter.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0]
                : IsOption(parameter.Type) ? ((INamedTypeSymbol)parameter.Type).TypeArguments[0] : parameter.Type;
            if (RouteKind(id) != "id")
                return Fail($"[Read] goes on an Id<T> member; '{member.Name}' is a {parameter.Type.ToDisplayString()}");
            var aggregate = ((INamedTypeSymbol)id).TypeArguments[0];
            var optional = read.NamedArguments.Any(static n => n.Key == "Optional" && n.Value.Value is true);
            reads.Add(new OperationReadModel(member.Name, aggregate.ToDisplayString(Fq), IsOption(parameter.Type), optional));
            if (!optional)
                codes.Add(aggregate.Name + ".NotFound");
        }
        var model = new EntryModel(input.Name, input.ToDisplayString(Fq), EntryKind.Operation, "", verb, pattern, Named("Policy") as string, false,
            new EquatableArray<Member>(members.ToImmutableArray()), location)
        {
            Errors = new EquatableArray<string>(codes.ToImmutableArray()),
            Operation = new OperationModel(type.ToDisplayString(Fq), result?.ToDisplayString(Fq), file, produces, new EquatableArray<ServiceModel>(services.ToImmutableArray()),
                new EquatableArray<OperationReadModel>(reads.ToImmutableArray())),
        };
        return new(model, new EquatableArray<ValueObjectModel>(valueObjects.ToImmutableArray()), new EquatableArray<DiagnosticInfo>(warnings.ToImmutableArray()))
        {
            MemberRules = new EquatableArray<MemberRulesModel>(memberRules.ToImmutableArray()),
        };
    }

    private static bool IsOption(ITypeSymbol type)
        => type is INamedTypeSymbol { TypeArguments.Length: 1 } option && option.OriginalDefinition.ToDisplayString() == "Tarol.Options.Option<T>";

    /// <summary>How a member of an operation is read from the query string: a scalar, an id, or a value object of one; null: it can't be.</summary>
    private static QueryMemberModel? QueryMember(ITypeSymbol type)
    {
        var value = Underlying(IsOption(type) ? ((INamedTypeSymbol)type).TypeArguments[0] : type);
        if (RouteKind(value) == "id")
            return new QueryMemberModel(value.ToDisplayString(Fq), "parsable", "uuid", default, null, ((INamedTypeSymbol)value).TypeArguments[0].Name);
        string? wrapper = null;
        if (ValueObject(value) is not null)
        {
            wrapper = value.ToDisplayString(Fq);
            value = ((INamedTypeSymbol)value).InstanceConstructors.First(c => c.Parameters.Length == 1 && !SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, value)).Parameters[0].Type;
        }
        if (!IsScalar(value) || ParseKind(value) is not { Parse: { } parse } kind)
            return null;
        var names = value.TypeKind == TypeKind.Enum
            ? value.GetMembers().OfType<IFieldSymbol>().Where(static f => f.HasConstantValue).Select(static f => f.Name).ToImmutableArray()
            : ImmutableArray<string>.Empty;
        return new QueryMemberModel(value.ToDisplayString(Fq), parse, kind.OpenApi, new EquatableArray<string>(names), wrapper, null);
    }

    /// <summary>
    /// BC-4: the rules a member carries (its own attributes, as the validation generator reads them) and the types it reaches:
    /// a single-field value object becomes a <see cref="ValueObjectModel"/> (rules on its schema), a multi-field or class value
    /// object and an <c>IValidatable</c> record give the rules of their own members (rules on their property schemas), to a
    /// depth of four. <c>Option&lt;T&gt;</c>, <c>T?</c> and the element of a list or array are looked through.
    /// </summary>
    private static void Reach(INamedTypeSymbol owner, IParameterSymbol p, string member, string? jsonName, List<ValueObjectModel> valueObjects,
        List<MemberRulesModel> memberRules, HashSet<string> reached, int depth)
    {
        var type = Unwrap(p.Type);
        var rules = RulesOf(p.GetAttributes());
        if (rules.Count > 0)
            memberRules.Add(new MemberRulesModel(owner.ToDisplayString(Fq), member, jsonName, new EquatableArray<RuleModel>(rules.ToImmutableArray())));
        if (depth >= 4 || !reached.Add(type.ToDisplayString(Fq)))
            return;
        if (ValueObject(type) is { } vo)
        {
            valueObjects.Add(vo);
            return;
        }
        if (type is not INamedTypeSymbol { IsRecord: true } record || record.ContainingNamespace?.ToDisplayString().StartsWith("System", StringComparison.Ordinal) == true)
            return;
        var ctor = record.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public
                && !(c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, record)))
            .OrderByDescending(c => c.Parameters.Length).FirstOrDefault();
        if (ctor is null)
            return;
        foreach (var inner in ctor.Parameters)
        {
            var name = char.ToUpperInvariant(inner.Name[0]) + inner.Name.Substring(1);
            var property = record.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault();
            Reach(record, inner, name, JsonName(inner.GetAttributes()) ?? (property is null ? null : JsonName(property.GetAttributes())), valueObjects, memberRules,
                reached, depth + 1);
        }
    }

    /// <summary>
    /// TN-23 (Tatalu FB-F02.1-3, FB-F03.9-1): the constructor members of the record <paramref name="type"/> holds (through
    /// <c>Option&lt;T&gt;</c>, <c>T?</c> or a list), to a depth of four, so the binder reports a missing one as <c>Required</c>
    /// instead of reading a <c>DateOnly</c> as 0001-01-01 or an enum as its first value. A missing <c>Option&lt;T&gt;</c> is none, as
    /// its type says (V-4). Value objects and BCL types end it, and so does a converter of its own: only that knows what its members are called in JSON.
    /// </summary>
    private static EquatableArray<RequiredModel> NestedOf(ITypeSymbol type, int depth)
    {
        if (depth >= 4 || ValueObject(Unwrap(type)) is not null)
            return default;
        if (Unwrap(type) is not INamedTypeSymbol { IsRecord: true, TypeKind: TypeKind.Class or TypeKind.Struct } record
            || record.ContainingNamespace?.ToDisplayString().StartsWith("System", StringComparison.Ordinal) == true || HasConverter(record))
            return default;
        var ctor = record.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public
                && !(c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, record)))
            .OrderByDescending(c => c.Parameters.Length).FirstOrDefault();
        if (ctor is null || ctor.Parameters.Length == 0)
            return default;
        var nested = new List<RequiredModel>();
        foreach (var inner in ctor.Parameters)
        {
            var name = char.ToUpperInvariant(inner.Name[0]) + inner.Name.Substring(1);
            var property = record.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault();
            var optional = IsOption(inner.Type) || inner.HasExplicitDefaultValue || inner.NullableAnnotation == NullableAnnotation.Annotated
                           || inner.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
            nested.Add(new RequiredModel(name, JsonName(inner.GetAttributes()) ?? (property is null ? null : JsonName(property.GetAttributes())), optional,
                IsList(inner.Type), property is not null && HasConverter(property) ? default : NestedOf(inner.Type, depth + 1)));
        }
        return new EquatableArray<RequiredModel>(nested.ToImmutableArray());
    }

    /// <summary>
    /// Whether a converter of its own reads the type or the property: <c>[JsonConverter]</c>, or an attribute derived from it. <c>[ClientType]</c> says the
    /// same of a type whose converter stands in the application's options.
    /// </summary>
    private static bool HasConverter(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
            for (var a = attribute.AttributeClass; a is not null; a = a.BaseType)
                if (a.ToDisplayString() is "System.Text.Json.Serialization.JsonConverterAttribute" or ClientTypes.Attribute)
                    return true;
        return false;
    }

    private static bool IsList(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { TypeArguments.Length: 1 } generic && generic.OriginalDefinition.ToDisplayString() == "Tarol.Options.Option<T>")
            type = generic.TypeArguments[0];
        return type is IArrayTypeSymbol || (type is INamedTypeSymbol { TypeArguments.Length: 1 } list && list.OriginalDefinition.ToDisplayString() is
            "System.Collections.Generic.IReadOnlyList<T>" or "System.Collections.Generic.List<T>" or "System.Collections.Generic.IList<T>"
            or "System.Collections.Generic.IReadOnlyCollection<T>" or "System.Collections.Generic.IEnumerable<T>");
    }

    /// <summary>The value type behind <c>Option&lt;T&gt;</c>, <c>T?</c>, <c>IReadOnlyList&lt;T&gt;</c> and <c>T[]</c>.</summary>
    private static ITypeSymbol Unwrap(ITypeSymbol type)
    {
        for (var i = 0; i < 3; i++)
        {
            if (type is IArrayTypeSymbol array)
                type = array.ElementType;
            else if (type is INamedTypeSymbol { TypeArguments.Length: 1 } generic
                     && (generic.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                         || generic.OriginalDefinition.ToDisplayString() == "Tarol.Options.Option<T>"))
                type = generic.TypeArguments[0];
            else if (type is INamedTypeSymbol { TypeArguments.Length: 1 } list && list.OriginalDefinition.ToDisplayString() is
                     "System.Collections.Generic.IReadOnlyList<T>" or "System.Collections.Generic.List<T>" or "System.Collections.Generic.IList<T>"
                     or "System.Collections.Generic.IReadOnlyCollection<T>" or "System.Collections.Generic.IEnumerable<T>")
                type = list.TypeArguments[0];
            else
                break;
        }
        return type;
    }

    /// <summary>The <c>Tarol.Validations</c> rules of one parameter, as the client checks them (BC-4): rule, code, bounds, pattern.</summary>
    internal static List<RuleModel> RulesOf(ImmutableArray<AttributeData> attributes)
    {
        var rules = new List<RuleModel>();
        foreach (var a in attributes)
        {
            if (a.AttributeClass?.ContainingNamespace?.ToDisplayString() != "Tarol.Validations")
                continue;
            var named = a.NamedArguments.ToDictionary(n => n.Key, n => n.Value.Value);
            object? Arg(int index, string name) => a.ConstructorArguments.Length == 2 ? a.ConstructorArguments[index].Value : named.TryGetValue(name, out var v) ? v : null;
            string? Bound(object? value) => value is int.MaxValue ? null : Number(value);
            switch (a.AttributeClass.Name)
            {
                case "LengthAttribute":
                    rules.Add(new RuleModel("Length", "Length", Bound(Arg(0, "Min")) ?? "0", Bound(Arg(1, "Max")), null, null));
                    break;
                case "CountAttribute":
                    rules.Add(new RuleModel("Count", "Count", Bound(Arg(0, "Min")) ?? "0", Bound(Arg(1, "Max")), null, null));
                    break;
                case "RangeAttribute":
                    rules.Add(new RuleModel("Range", "Range", Number(Arg(0, "Min")), Number(Arg(1, "Max")), null, null));
                    break;
                case "ScaleAttribute" when a.ConstructorArguments.Length == 1 && a.ConstructorArguments[0].Value is int digits and >= 0 and <= 28:
                    // TN-53: multipleOf 10^-digits; the step as text (0.01), exact as a decimal
                    rules.Add(new RuleModel("Scale", "Scale", null, null, null, null,
                        digits == 0 ? "1" : "0." + new string('0', digits - 1) + "1"));
                    break;
                case "NotEmptyAttribute":
                    rules.Add(new RuleModel("NotEmpty", "Required", null, null, null, null));
                    break;
                case "EmailAttribute":
                    rules.Add(new RuleModel("Email", "Email", null, null, null, null));
                    break;
                case "PatternAttribute":
                    var pattern = a.ConstructorArguments.Length == 1 ? a.ConstructorArguments[0].Value as string : null;
                    // JavaScript flags: i for IgnoreCase, u for Unicode categories (\p{…}, which RegExp reads only with u)
                    var flags = (named.TryGetValue("IgnoreCase", out var ignore) && ignore is true ? "i" : "")
                                + (pattern is not null && (pattern.Contains("\\p{") || pattern.Contains("\\P{")) ? "u" : "");
                    rules.Add(new RuleModel("Pattern", "Pattern", null, null, pattern, flags.Length == 0 ? null : flags));
                    break;
            }
        }
        return [.. rules.OrderBy(static r => r.Rule == "Pattern")];            // stable; the server runs a pattern after the other rules
    }

    private static bool IsOptionWithDefault(IParameterSymbol p)
        => p.HasExplicitDefaultValue && p.Type is INamedTypeSymbol { Name: "Option", TypeArguments.Length: 1 } option
           && option.ContainingNamespace.ToDisplayString() == "Tarol.Options";

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { "tenant", "id", "version", "doc" };

    /// <summary>
    /// A row entry (TN-54): an IRowQuery&lt;TRow&gt; record read with GET; its one member is the row's stream id from the route,
    /// or it has none and the aggregate is [PerTenant].
    /// </summary>
    private static EntryResult Row(INamedTypeSymbol type, AttributeData attribute, string verb, string pattern, List<string> placeholders,
        INamedTypeSymbol row, LocationInfo? location, CancellationToken ct)
    {
        EntryResult Fail(DiagnosticDescriptor d, params string[] args)
            => new(null, default, new EquatableArray<DiagnosticInfo>(ImmutableArray.Create(DiagnosticInfo.Create(d, location, args))));
        if (verb != "GET")
            return Fail(Diagnostics.NotAnEntry, type.Name, "a row query is read with GET");
        if (type.IsGenericType || type.DeclaredAccessibility != Accessibility.Public)
            return Fail(Diagnostics.NotAnEntry, type.Name, "an entry is a public, non-generic type");
        var aggregate = RowAggregate(row);
        if (aggregate is null)
            return Fail(Diagnostics.NotAnEntry, type.Name, $"{row.Name} is not a [Projection] row record with When methods over an aggregate's events, or an SQL projection's row with Aggregate = typeof(<an aggregate root>)");
        var ctor = type.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public && !(c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, type)))
            .OrderByDescending(c => c.Parameters.Length).FirstOrDefault();
        if (ctor is null)
            return Fail(Diagnostics.NoConstructor, type.Name);
        var members = new List<Member>();
        if (ctor.Parameters.Length == 0)
        {
            if (!(RowAggregateSymbol(row)?.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Tarol.Primitives.PerTenantAttribute") ?? false))
                return Fail(Diagnostics.RouteValue, type.Name, $"a row query without a member reads the tenant's row of a [PerTenant] aggregate; give it a route member Guid or Id<{Short(aggregate)}>");
        }
        else
        {
            var p = ctor.Parameters[0];
            var kind = RouteKind(p.Type);
            var placeholder = placeholders.FirstOrDefault(h => string.Equals(h, p.Name, StringComparison.OrdinalIgnoreCase));
            if (ctor.Parameters.Length > 1 || placeholder is null || kind is not ("guid" or "id"))
                return Fail(Diagnostics.RouteValue, type.Name, "a row query has one member, the row's stream id from the route (a Guid or an Id<T>)");
            members.Add(new Member(char.ToUpperInvariant(p.Name[0]) + p.Name.Substring(1), p.Type.ToDisplayString(Fq), null, placeholder, kind, false, null));
        }
        foreach (var h in placeholders.Where(h => !ctor.Parameters.Any(p => string.Equals(h, p.Name, StringComparison.OrdinalIgnoreCase))))
            return Fail(Diagnostics.RouteValue, type.Name, $"the route value '{{{h}}}' is not a member of the input");
        var policy = attribute.NamedArguments.FirstOrDefault(n => n.Key == "Policy").Value.Value as string;
        var anonymous = attribute.NamedArguments.FirstOrDefault(n => n.Key == "Anonymous").Value.Value is true;
        var model = new EntryModel(type.Name, type.ToDisplayString(Fq), EntryKind.Row, aggregate, verb, pattern, policy, anonymous,
            new EquatableArray<Member>(members.ToImmutableArray()), location,
            new QueryModel(row.ToDisplayString(Fq), new EquatableArray<FilterModel>(ImmutableArray<FilterModel>.Empty), null,
                new EquatableArray<SortModel>(ImmutableArray<SortModel>.Empty), null,
                attribute.NamedArguments.Any(static n => n.Key == "RequiresScope" && n.Value.Value is true), HasAggregate(row)))
        {
            Errors = Codes(EntryKind.Row, aggregate, placeholders.Contains("tenant"), type, null, ct),
            Restricted = attribute.NamedArguments.Any(static n => n.Key == "Restricted" && n.Value.Value is true),
            Sensitive = attribute.NamedArguments.Any(static n => n.Key == "Sensitive" && n.Value.Value is true),
        };
        return new(model, default, new EquatableArray<DiagnosticInfo>(ImmutableArray<DiagnosticInfo>.Empty));
    }

    /// <summary>A list entry: an IQuery&lt;TRow&gt; record read with GET (step 12C, QR-4, QR-6).</summary>
    private static EntryResult List(INamedTypeSymbol type, AttributeData attribute, string verb, string pattern, List<string> placeholders,
        INamedTypeSymbol row, LocationInfo? location, CancellationToken ct)
    {
        var diagnostics = new List<DiagnosticInfo>();
        EntryResult Fail(DiagnosticDescriptor d, params string[] args)
            => new(null, default, new EquatableArray<DiagnosticInfo>(ImmutableArray.Create(DiagnosticInfo.Create(d, location, args))));
        if (verb != "GET")
            return Fail(Diagnostics.NotAnEntry, type.Name, "a list query is read with GET");
        if (type.IsGenericType || type.DeclaredAccessibility != Accessibility.Public)
            return Fail(Diagnostics.NotAnEntry, type.Name, "an entry is a public, non-generic type");
        var aggregate = RowAggregate(row);
        if (aggregate is null)
            return Fail(Diagnostics.NotAnEntry, type.Name, $"{row.Name} is not a [Projection] row record with When methods over an aggregate's events, or an SQL projection's row with Aggregate = typeof(<an aggregate root>)");

        // the row's typed columns: scalar public members except the key, in snake case
        var ctorParameters = row.InstanceConstructors.SelectMany(c => c.Parameters).ToList();
        var columns = new Dictionary<string, (ITypeSymbol Type, string Column, bool Sortable)>(StringComparer.Ordinal);
        var arrays = new Dictionary<string, (ITypeSymbol Element, string Column)>(StringComparer.Ordinal);    // N-19: array columns (TN-6)
        foreach (var property in row.GetMembers().OfType<IPropertySymbol>())
        {
            if (property.IsStatic || property.IsIndexer || property.DeclaredAccessibility != Accessibility.Public || property.Name == "EqualityContract")
                continue;
            var column = Snake(property.Name);
            if (!Reserved.Contains(column) && ArrayColumnElement(property.Type) is { } element)
                arrays[property.Name] = (element, column);
            if (Reserved.Contains(column) || !IsScalar(Underlying(property.Type)))
                continue;
            var sortable = HasAttribute(property, "Tarol.Queries.SortAttribute")
                           || ctorParameters.Any(p => p.Name == property.Name && HasAttribute(p, "Tarol.Queries.SortAttribute"));
            columns[property.Name] = (property.Type, column, sortable && !IsNullable(property.Type));
        }

        var ctor = type.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public && !(c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, type)))
            .OrderByDescending(c => c.Parameters.Length).FirstOrDefault();
        if (ctor is null)
            return new(null, default, new EquatableArray<DiagnosticInfo>(ImmutableArray.Create(DiagnosticInfo.Create(Diagnostics.NoConstructor, location, type.Name))));

        var members = new List<Member>();
        var filters = new List<FilterModel>();
        var sorts = new List<SortModel>();
        string? sortMember = null, defaultSort = null;
        foreach (var p in ctor.Parameters)
        {
            ct.ThrowIfCancellationRequested();
            var name = char.ToUpperInvariant(p.Name[0]) + p.Name.Substring(1);
            var property = type.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault();
            var claim = ClaimOf(p) ?? (property is null ? null : ClaimOf(property));
            var placeholder = placeholders.FirstOrDefault(h => string.Equals(h, p.Name, StringComparison.OrdinalIgnoreCase));
            var underlying = Underlying(p.Type);
            void Bad(string why) => diagnostics.Add(DiagnosticInfo.Create(Diagnostics.QueryMember, location, type.Name, name, why));

            if (claim is null && string.Equals(name, "Sort", StringComparison.Ordinal) && underlying.TypeKind == TypeKind.Enum)
            {
                sortMember = name;
                foreach (var field in underlying.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue))
                {
                    var descending = HasAttribute(field, "Tarol.Queries.DescendingAttribute");
                    if (field.Name == "Id")
                        sorts.Add(new SortModel(field.Name, "id", descending));
                    else if (columns.TryGetValue(field.Name, out var c) && c.Sortable)
                        sorts.Add(new SortModel(field.Name, c.Column, descending));
                    else
                        Bad($"the sort '{underlying.Name}.{field.Name}' names no [Sort] member of {row.Name} (nor Id)");
                    if (p.HasExplicitDefaultValue && Equals(p.ExplicitDefaultValue, field.ConstantValue))
                        defaultSort = field.Name;
                }
                defaultSort ??= sorts.FirstOrDefault()?.EnumMember;
                continue;
            }
            if ((SearchedBy(p) ?? (property is null ? null : SearchedBy(property))) is { } searched)
            {
                // [Contains(members)]: a text searched for in the texts of the row
                if (claim is not null || placeholder is not null || BoundOf(p) is not null || (property is not null && BoundOf(property) is not null))
                    Bad("a [Contains] member is read from the query string, not a claim or the route, and is no bound");
                else if (underlying.SpecialType != SpecialType.System_String)
                    Bad($"a [Contains] member is a string, not {underlying.ToDisplayString()}");
                else if (!IsNullable(p.Type))
                    Bad("a filter member is nullable: absent means no filter");
                else if (searched.Length == 0)
                    Bad($"[Contains] names at least one text of {row.Name}");
                else if (searched.FirstOrDefault(m => !columns.TryGetValue(m, out var c) || Underlying(c.Type).SpecialType != SpecialType.System_String) is { } wrong)
                    Bad($"{row.Name} has no text column '{wrong}' to search (a string member of the row, no array)");
                else
                    filters.Add(new FilterModel(name, "string", columns[searched[0]].Column, "string", "query", null, "string", default,
                        Searched: new EquatableArray<string>(searched.Select(m => columns[m].Column).Distinct().ToImmutableArray())));
                continue;
            }
            var (bound, bounded) = BoundOf(p) ?? (property is null ? null : BoundOf(property)) ?? (null, name);
            if (SetElement(p.Type) is { } element)
            {
                // N-19: an array member is a set filter from the repeated key (?tags=a&tags=b): one of the values on a scalar column,
                // a value shared with the array on an array column
                if (bound is not null || claim is not null || placeholder is not null)
                {
                    Bad("an array member is a set filter read from the query string (?key=a&key=b), not a claim, the route or a bound");
                    continue;
                }
                string setColumn;
                bool overlap;
                if (arrays.TryGetValue(name, out var array))
                {
                    if (!SymbolEqualityComparer.Default.Equals(element, array.Element))
                    {
                        Bad($"the array column '{array.Column}' holds {array.Element.ToDisplayString()}, not {element.ToDisplayString()}");
                        continue;
                    }
                    (setColumn, overlap) = (array.Column, true);
                }
                else if (columns.TryGetValue(name, out var scalar))
                {
                    if (!SymbolEqualityComparer.Default.Equals(element, Underlying(scalar.Type)))
                    {
                        Bad($"the column '{scalar.Column}' holds {Underlying(scalar.Type).ToDisplayString()}, not {element.ToDisplayString()}");
                        continue;
                    }
                    (setColumn, overlap) = (scalar.Column, false);
                }
                else
                {
                    Bad($"{row.Name} has no column '{name}' for the set filter (a scalar or an array member of the row)");
                    continue;
                }
                if (!IsNullable(p.Type))
                {
                    Bad("a filter member is nullable: absent means no filter");
                    continue;
                }
                var (setParse, setOpenApi) = ParseKind(element);
                if (setParse is null)
                {
                    Bad($"{element.ToDisplayString()} cannot be read from the query string");
                    continue;
                }
                var setValues = element.TypeKind == TypeKind.Enum
                    ? element.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).Select(f => f.Name).ToImmutableArray()
                    : ImmutableArray<string>.Empty;
                filters.Add(new FilterModel(name, element.ToDisplayString(Fq), setColumn, setParse, "query", null, setOpenApi,
                    new EquatableArray<string>(setValues), null, overlap ? "overlap" : "in"));
                continue;
            }
            if (bound is not null && (claim is not null || placeholder is not null))
            {
                Bad("an [AtLeast]/[AtMost] member is read from the query string, not a claim or the route");
                continue;
            }
            if (!columns.TryGetValue(bounded, out var target))
            {
                Bad(bound is null && arrays.TryGetValue(name, out var arrayColumn)
                    ? $"the column '{arrayColumn.Column}' is an array: filter it with an array member ({arrayColumn.Element.ToDisplayString()}[]? {name}), a set filter"
                    : bound is null
                    ? $"{row.Name} has no typed column '{name}' (filters compare equal to a scalar member of the row)"
                    : $"{row.Name} has no typed column '{bounded}' for the [{bound}] bound");
                continue;
            }
            if (!SymbolEqualityComparer.Default.Equals(underlying, Underlying(target.Type)))
            {
                Bad($"the column '{target.Column}' holds {Underlying(target.Type).ToDisplayString()}, not {underlying.ToDisplayString()}");
                continue;
            }
            var (parse, openApi) = ParseKind(underlying);
            var values = underlying.TypeKind == TypeKind.Enum
                ? underlying.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).Select(f => f.Name).ToImmutableArray()
                : ImmutableArray<string>.Empty;
            var typeName = underlying.ToDisplayString(Fq);
            if (claim is not null)
            {
                if (underlying.SpecialType != SpecialType.System_String && underlying.ToDisplayString() != "System.Guid")
                {
                    Bad("a [FromClaim] member is a string or a Guid");
                    continue;
                }
                if (placeholder is not null)
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.ClaimAlsoRouted, location, type.Name, name, claim, placeholder));
                filters.Add(new FilterModel(name, typeName, target.Column, parse ?? "string", "claim", claim, openApi, new EquatableArray<string>(values)));
                continue;
            }
            if (placeholder is not null)
            {
                var routeKind = RouteKind(p.Type);
                if (routeKind is null or "id" or "enum")
                {
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.RouteValue, location, type.Name,
                        $"route member '{name}' of a list is a Guid, string, int or long"));
                    continue;
                }
                members.Add(new Member(name, p.Type.ToDisplayString(Fq), null, placeholder, routeKind, false, null));
                filters.Add(new FilterModel(name, typeName, target.Column, parse ?? "string", "route", null, openApi, new EquatableArray<string>(values)));
                continue;
            }
            if (!IsNullable(p.Type))
            {
                Bad("a filter member is nullable: absent means no filter");
                continue;
            }
            if (parse is null)
            {
                Bad($"{underlying.ToDisplayString()} cannot be read from the query string");
                continue;
            }
            filters.Add(new FilterModel(name, typeName, target.Column, parse!, "query", null, openApi, new EquatableArray<string>(values), bound));
        }
        foreach (var h in placeholders.Where(h => !ctor.Parameters.Any(p => string.Equals(h, p.Name, StringComparison.OrdinalIgnoreCase))))
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.RouteValue, location, type.Name, $"the route value '{{{h}}}' is not a member of the input"));
        if (diagnostics.Any(d => d.Id != Diagnostics.ClaimAlsoRouted.Id))
            return new(null, default, new EquatableArray<DiagnosticInfo>(diagnostics.ToImmutableArray()));

        var policy = attribute.NamedArguments.FirstOrDefault(n => n.Key == "Policy").Value.Value as string;
        var anonymous = attribute.NamedArguments.FirstOrDefault(n => n.Key == "Anonymous").Value.Value is true;
        var model = new EntryModel(type.Name, type.ToDisplayString(Fq), EntryKind.List, aggregate, verb, pattern, policy, anonymous,
            new EquatableArray<Member>(members.ToImmutableArray()), location,
            new QueryModel(row.ToDisplayString(Fq), new EquatableArray<FilterModel>(filters.ToImmutableArray()), sortMember,
                new EquatableArray<SortModel>(sorts.ToImmutableArray()), defaultSort,
                attribute.NamedArguments.FirstOrDefault(n => n.Key == "RequiresScope").Value.Value is true))
        {
            Errors = Codes(EntryKind.List, aggregate, placeholders.Contains("tenant"), type, null, ct),
            Restricted = attribute.NamedArguments.Any(static n => n.Key == "Restricted" && n.Value.Value is true),
            Sensitive = attribute.NamedArguments.Any(static n => n.Key == "Sensitive" && n.Value.Value is true),
        };
        return new(model, default, new EquatableArray<DiagnosticInfo>(diagnostics.ToImmutableArray()));
    }

    // [AtLeast(member)] / [AtMost(member)] (TN-44): the bound and the row member it applies to
    private static (string? Bound, string Member)? BoundOf(ISymbol symbol)
    {
        foreach (var a in symbol.GetAttributes())
        {
            var name = a.AttributeClass?.ToDisplayString();
            if (name is "Tarol.Queries.AtLeastAttribute" or "Tarol.Queries.AtMostAttribute" && a.ConstructorArguments.Length == 1 && a.ConstructorArguments[0].Value is string member)
                return (name == "Tarol.Queries.AtLeastAttribute" ? "AtLeast" : "AtMost", member);
        }
        return null;
    }

    // [Contains(members)]: the row members searched; null without the attribute
    private static string[]? SearchedBy(ISymbol symbol)
        => symbol.GetAttributes().FirstOrDefault(static a => a.AttributeClass?.ToDisplayString() == "Tarol.Queries.ContainsAttribute") is { ConstructorArguments.Length: 1 } a
            ? a.ConstructorArguments[0].Kind == TypedConstantKind.Array && !a.ConstructorArguments[0].IsNull
                ? [.. a.ConstructorArguments[0].Values.Select(static v => v.Value as string ?? "")]
                : []
            : null;

    private static string? ClaimOf(ISymbol symbol)
        => symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Tarol.Changes.AspNetCore.FromClaimAttribute")
            is { ConstructorArguments.Length: 1 } a ? a.ConstructorArguments[0].Value as string : null;

    private static bool HasAttribute(ISymbol symbol, string name) => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == name);

    private static bool IsNullable(ITypeSymbol type)
        => type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T || (type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated);

    private static ITypeSymbol Underlying(ITypeSymbol type)
        => type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n ? n.TypeArguments[0] : type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);

    /// <summary>The element of an array column (Tarol.Queries' rule, TN-6): T[] or IReadOnlyList&lt;T&gt; of a non-nullable Guid, string,
    /// short, int, long or int enum; null otherwise.</summary>
    private static ITypeSymbol? ArrayColumnElement(ITypeSymbol type)
    {
        var element = type switch
        {
            IArrayTypeSymbol { Rank: 1 } a => a.ElementType,
            INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } list
                when list.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IReadOnlyList<T>" => list.TypeArguments[0],
            _ => null,
        };
        if (element is null || element.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            || (element.IsReferenceType && element.NullableAnnotation == NullableAnnotation.Annotated))
            return null;
        var ok = element.TypeKind == TypeKind.Enum
            ? element is INamedTypeSymbol { EnumUnderlyingType.SpecialType: SpecialType.System_Int32 }
            : element.SpecialType is SpecialType.System_String or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64
              || element.ToDisplayString() == "System.Guid";
        return ok ? element : null;
    }

    /// <summary>The element of a set filter member (N-19): T[] or IReadOnlyList&lt;T&gt; (nullable or not) of a non-nullable scalar.</summary>
    private static ITypeSymbol? SetElement(ITypeSymbol type)
    {
        var element = type switch
        {
            IArrayTypeSymbol { Rank: 1 } a => a.ElementType,
            INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } list
                when list.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IReadOnlyList<T>" => list.TypeArguments[0],
            _ => null,
        };
        if (element is null || element.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            || (element.IsReferenceType && element.NullableAnnotation == NullableAnnotation.Annotated) || !IsScalar(element))
            return null;
        return element.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
    }

    private static bool IsScalar(ITypeSymbol type)
        => type.TypeKind == TypeKind.Enum ? ((INamedTypeSymbol)type).EnumUnderlyingType?.SpecialType != SpecialType.System_UInt64
         : type.SpecialType is SpecialType.System_String or SpecialType.System_Boolean or SpecialType.System_Int16 or SpecialType.System_Int32
             or SpecialType.System_Int64 or SpecialType.System_Decimal or SpecialType.System_Double
           || type.ToDisplayString() is "System.Guid" or "System.DateTimeOffset" or "System.DateOnly" or "System.TimeOnly";

    /// <summary>How the binder parses a filter ("string", "enum", "parsable") and its OpenAPI kind.</summary>
    private static (string? Parse, string OpenApi) ParseKind(ITypeSymbol type)
        => type.TypeKind == TypeKind.Enum ? ("enum", "enum")
         : type.SpecialType switch
         {
             SpecialType.System_String => ("string", "string"),
             SpecialType.System_Boolean => ("parsable", "boolean"),
             SpecialType.System_Int16 or SpecialType.System_Int32 => ("parsable", "int32"),
             SpecialType.System_Int64 => ("parsable", "int64"),
             SpecialType.System_Decimal or SpecialType.System_Double => ("parsable", "number"),
             _ => type.ToDisplayString() switch
             {
                 "System.Guid" => ("parsable", "uuid"),
                 "System.DateTimeOffset" => ("parsable", "date-time"),
                 "System.DateOnly" => ("date", "date"),
                 "System.TimeOnly" => ("time", "time"),
                 _ => (null, "string"),
             },
         };

    /// <summary>The aggregate of a projection row: the root of its When methods' first event (AggregateRoot&lt;T&gt; or Entity&lt;TRoot, _&gt;).</summary>
    private static string? RowAggregate(INamedTypeSymbol row) => RowAggregateSymbol(row)?.ToDisplayString(Fq);

    /// <summary>Which factories a view declares (also explicit implementations of IView's From, TN-77): (aggregate),
    /// (aggregate, ViewContext) and (aggregate, ViewContext, CancellationToken), the one that asks (N-32).</summary>
    /// <summary>FI-B: a change with files can answer the file refusals (Tarol.Files.FileErrors), each a code a client shows.</summary>
    private static EquatableArray<string> WithFileCodes(EquatableArray<string> codes, List<Member> members)
        => members.Any(static m => m.File is not null)
            ? new EquatableArray<string>(codes.Concat(["File.Busy", "File.Empty", "File.TenantErased", "File.TooLarge", "File.TypeMismatch", "File.TypeNotAllowed"])
                .Distinct().OrderBy(static c => c, StringComparer.Ordinal).ToImmutableArray())
            : codes;

    private const string FileAttribute = "Tarol.Files.FileAttribute";
    private const string FileRef = "Tarol.Files.FileRef";
    private const long DefaultMaxBytes = 10 * 1024 * 1024;                     // Tarol.Files.FileRules.DefaultMaxBytes

    /// <summary>A member a file binds to: <c>FileRef</c> or <c>FileRef?</c> (step FI-B).</summary>
    private static bool IsFileRef(ITypeSymbol type) => type.OriginalDefinition.ToDisplayString().TrimEnd('?') == FileRef;

    /// <summary>
    /// Whether JSON can set a <c>FileRef</c> somewhere inside the member's type: in a collection or an <c>Option&lt;T&gt;</c>, in a
    /// constructor parameter, a settable property (also an inherited one) or a <c>[JsonDerivedType]</c> of a record or class, at any depth.
    /// </summary>
    private static bool HoldsFileRef(ITypeSymbol type) => Holds(type, IsFileRef, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));

    /// <summary>
    /// The members of an operation's input that carry rules, at any depth: a rule attribute, a value object, an <c>IValidatable</c>
    /// record; and the input's own custom rule. Only an <c>IValidatable</c> input runs them.
    /// </summary>
    private static IEnumerable<string> Ruled(INamedTypeSymbol input)
    {
        var ctor = input.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public && !JsonMembers.IsCopy(c, input))
            .OrderByDescending(static c => c.Parameters.Length).FirstOrDefault();
        foreach (var p in ctor?.Parameters ?? ImmutableArray<IParameterSymbol>.Empty)
            if (p.GetAttributes().Any(Symbols.IsRule)
                || Holds(p.Type, static t => Symbols.ImplementsValidatable(t) || Symbols.IsValueObject(t), new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default)))
                yield return p.Name;
        if (Symbols.CustomRule(input, null) is { } rule)
            yield return rule.Name;
    }

    private static bool Holds(ITypeSymbol type, Func<ITypeSymbol, bool> wanted, HashSet<ITypeSymbol> visited)
    {
        if (type is IArrayTypeSymbol array)
            return Holds(array.ElementType, wanted, visited);
        if (type is not INamedTypeSymbol named || !visited.Add(named))
            return false;
        if (wanted(named))
            return true;
        var ns = named.ContainingNamespace?.ToDisplayString() ?? "";
        if (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal) || ns == "Tarol.Options")
            return named.TypeArguments.Any(t => Holds(t, wanted, visited));     // a list, a dictionary, T?, Option<T>
        if (ns == "Tarol.StronglyTypedId")
            return false;                                                       // Id<Bike> holds no bike
        var ctor = named.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public && !JsonMembers.IsCopy(c, named))
            .OrderByDescending(static c => c.Parameters.Length).FirstOrDefault();
        return named.InstanceConstructors.Where(c => SymbolEqualityComparer.Default.Equals(c, ctor) || JsonMembers.Has(c, "JsonConstructorAttribute"))
                .SelectMany(static c => c.Parameters).Any(p => Holds(p.Type, wanted, visited))
            || JsonMembers.Settable(named).Any(m => Holds(m.Type, wanted, visited))
            || named.AllInterfaces.Any(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T && Holds(i.TypeArguments[0], wanted, visited))
            || named.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonDerivedTypeAttribute"
                && a.ConstructorArguments.Length > 0 && a.ConstructorArguments[0].Value is ITypeSymbol derived && Holds(derived, wanted, visited));
    }

    private static (bool Plain, bool Contextual, bool Asking) ViewFroms(INamedTypeSymbol view)
    {
        bool plain = false, contextual = false, asking = false;
        foreach (var method in view.GetMembers().OfType<IMethodSymbol>())
        {
            if (!method.IsStatic || !(method.Name == "From" || method.ExplicitInterfaceImplementations.Any(static i => i.Name == "From")))
                continue;
            if (method.Parameters.Length == 1)
                plain = true;
            else if (method.Parameters.Length == 2 && method.Parameters[1].Type.ToDisplayString() == "Tarol.Changes.AspNetCore.ViewContext")
                contextual = true;
            else if (method.Parameters.Length == 3 && method.Parameters[1].Type.ToDisplayString() == "Tarol.Changes.AspNetCore.ViewContext"
                     && method.Parameters[2].Type.ToDisplayString() == "System.Threading.CancellationToken")
                asking = true;
        }
        return (plain, contextual, asking);
    }

    private static ITypeSymbol? RowAggregateSymbol(INamedTypeSymbol row)
    {
        // TN-54 (P-2): an SQL projection's row names the aggregate of its read grant
        var named = row.GetAttributes().FirstOrDefault(static a => a.AttributeClass?.ToDisplayString() == "Tarol.Queries.ProjectionAttribute")?
            .NamedArguments.FirstOrDefault(static n => n.Key == "Aggregate").Value.Value as INamedTypeSymbol;
        if (named is not null)
            return IsAggregateRoot(named) ? named : null;
        foreach (var method in row.GetMembers("When").OfType<IMethodSymbol>())
        {
            if (method.Parameters.Length == 0 || method.Parameters[0].Type is not INamedTypeSymbol domainEvent)
                continue;
            for (var current = domainEvent.BaseType; current is not null; current = current.BaseType)
            {
                if (current.ContainingType is not { } owner || owner.ContainingNamespace?.ToDisplayString() != "Tarol.Primitives")
                    continue;
                if (owner.MetadataName is "AggregateRoot`1" or "Entity`2")
                    return owner.TypeArguments[0];
            }
        }
        return null;
    }

    /// <summary>Whether an aggregate backs a projection's row (its own, or its entity's): not an SQL projection's (TN-54).</summary>
    private static bool HasAggregate(INamedTypeSymbol row)
        => !row.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() == "Tarol.Queries.ProjectionAttribute"
            && a.NamedArguments.Any(static n => n.Key == "Sql" && n.Value.Value is true));

    private static bool IsAggregateRoot(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
            if (current.MetadataName == "AggregateRoot`1" && current.ContainingNamespace?.ToDisplayString() == "Tarol.Primitives")
                return true;
        return false;
    }

    /// <summary>The column name of a member (the Queries generator's rule): EndsAt → ends_at.</summary>
    internal static string Snake(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                var previousLower = i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1]));
                var nextLower = i + 1 < name.Length && char.IsLower(name[i + 1]);
                if (i > 0 && name[i - 1] != '_' && (previousLower || (nextLower && char.IsUpper(name[i - 1]))))
                    sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    public static ImmutableArray<HookResult> Hooks(GeneratorAttributeSyntaxContext context, CancellationToken ct)
    {
        var method = (IMethodSymbol)context.TargetSymbol;
        var location = LocationInfo.From(method.Locations.FirstOrDefault() ?? Location.None);
        var results = ImmutableArray.CreateBuilder<HookResult>();
        foreach (var attribute in context.Attributes)
        {
            ct.ThrowIfCancellationRequested();
            var sender = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? "" : "";
            var type = attribute.ConstructorArguments.Length > 1 ? attribute.ConstructorArguments[1].Value as string ?? "" : "";
            var version = attribute.NamedArguments.FirstOrDefault(n => n.Key == "Version").Value.Value as string;
            var change = method.ContainingType;
            string? why = null;
            if (sender.Length == 0 || type.Length == 0 || sender.Any(c => !(char.IsLetterOrDigit(c) || c == '-' || c == '_')))
                why = "the sender is a name of letters, digits, '-' and '_', and the type is not empty";
            else if (!method.IsStatic || method.DeclaredAccessibility != Accessibility.Public || method.Parameters.Length != 1)
                why = "the factory is a public static method with one parameter, the payload";
            else if (!SymbolEqualityComparer.Default.Equals(method.ReturnType, change))
                why = $"the factory returns its change, {change.Name}";
            else if (!change.AllInterfaces.Any(i => i.OriginalDefinition.ToDisplayString() is "Tarol.Changes.IChange<T>" or "Tarol.Changes.ICreation<T>"))
                why = $"{change.Name} is not a change (IChange<T> or ICreation<T>)";
            results.Add(why is not null
                ? new HookResult(null, DiagnosticInfo.Create(Diagnostics.BadWebhook, location, sender, type, method.Name, why))
                : new HookResult(new HookModel(sender, type, version, method.Parameters[0].Type.ToDisplayString(Fq), change.ToDisplayString(Fq), method.Name), null));
        }
        return results.ToImmutable();
    }

    public static IEnumerable<DiagnosticInfo> Duplicates(ImmutableArray<EntryModel> entries, ImmutableArray<HookModel> hooks)
    {
        // an operation is granted and named by its input: two of one input could not be told apart
        foreach (var group in entries.Where(static e => e.Operation is not null).GroupBy(static e => e.FullName, StringComparer.Ordinal).Where(static g => g.Count() > 1))
        {
            var all = group.OrderBy(static e => e.Operation!.Class, StringComparer.Ordinal).ToArray();
            yield return DiagnosticInfo.Create(Diagnostics.NotAnEntry, all[1].Location, Short(all[1].Operation!.Class),
                $"{Short(all[0].Operation!.Class)} takes {all[0].Name} too; each operation has its own input record");
        }
        foreach (var group in entries.GroupBy(e => e.Verb + " " + Normalized(e.Pattern), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            var all = group.OrderBy(e => e.FullName, StringComparer.Ordinal).ToArray();
            yield return DiagnosticInfo.Create(Diagnostics.Duplicate, all[1].Location, all[0].Name, all[1].Name, group.Key);
        }
        foreach (var group in hooks.GroupBy(h => (h.Sender, h.Type, h.Version)).Where(g => g.Count() > 1))
            yield return DiagnosticInfo.Create(Diagnostics.BadWebhook, null, group.Key.Sender, group.Key.Type, group.First().Method,
                $"another factory reads the same (sender, type, version {group.Key.Version ?? "none"})");
    }

    private static string Normalized(string pattern)
    {
        var chars = new System.Text.StringBuilder();
        var inside = false;
        foreach (var c in pattern)
        {
            if (c == '{')
            { inside = true; chars.Append("{}"); }
            else if (c == '}')
                inside = false;
            else if (!inside)
                chars.Append(c);
        }
        return chars.ToString().TrimEnd('/');
    }

    private static bool IsAggregate(INamedTypeSymbol type)
    {
        for (var b = type.BaseType; b is not null; b = b.BaseType)
            if (b.OriginalDefinition.ToDisplayString() == "Tarol.Primitives.AggregateRoot<TSelf>")
                return true;
        return false;
    }

    private static List<string> Placeholders(string pattern)
    {
        var list = new List<string>();
        for (var i = pattern.IndexOf('{'); i >= 0; i = pattern.IndexOf('{', i + 1))
        {
            var end = pattern.IndexOf('}', i);
            if (end < 0)
                break;
            var inner = pattern.Substring(i + 1, end - i - 1).TrimStart('*');
            var cut = inner.IndexOfAny([':', '=', '?']);
            list.Add(cut < 0 ? inner : inner.Substring(0, cut));
        }
        return list;
    }

    /// <summary>The conflict code of a <c>[Unique]</c>: its <c>Error</c>, else <c>&lt;Aggregate&gt;.&lt;Members&gt;Taken</c> (as Tarol.Primitives' generator names it).</summary>
    private static string UniqueCode(AttributeData unique, string aggregate)
    {
        if (unique.NamedArguments.FirstOrDefault(static n => n.Key == "Error").Value.Value is string { Length: > 0 } error && error.Trim().Length > 0)
            return error;
        var members = unique.ConstructorArguments.Length == 1 && unique.ConstructorArguments[0].Kind == TypedConstantKind.Array
            ? unique.ConstructorArguments[0].Values.Select(static v => v.Value as string ?? "")
            : [];
        return aggregate + "." + string.Concat(members.Select(static m =>
        {
            var trimmed = m.TrimStart('_');
            return trimmed.Length == 0 ? m : char.ToUpperInvariant(trimmed[0]) + trimmed.Substring(1);
        })) + "Taken";
    }

    /// <summary>
    /// The problem codes an entry can answer that are known at compile time (BC-3): Tarol's own for the kind, and the constant
    /// first argument of every <c>Tarol.Results.Error</c> factory called in the input's methods and in the methods of the input
    /// or the aggregate that those call (two levels; source only). A code built at run time is not found.
    /// </summary>
    internal static EquatableArray<string> Codes(EntryKind kind, string aggregate, bool tenantRoute, INamedTypeSymbol input, Compilation? compilation,
        CancellationToken ct, bool perTenant = false, bool tenantRequired = false, ITypeSymbol? aggregateSymbol = null)
    {
        var name = Short(aggregate);
        var codes = new SortedSet<string>(StringComparer.Ordinal) { "Auth.Forbidden" };
        if (tenantRoute)
            codes.Add("Tenant.NotFound");
        // BC-31: the caller's tenant's one aggregate needs a tenant (TenantAggregates.TenantRequiredCode)
        if (tenantRequired)
            codes.Add("Tenant.Required");
        var loads = input.AllInterfaces.Any(static i => i.OriginalDefinition.ToDisplayString() == "Tarol.Changes.ILoads<T>");
        // BC-31: a load-or-start change starts a missing target instead of answering NotFound
        var starts = input.AllInterfaces.Any(static i => i.OriginalDefinition.ToDisplayString() == "Tarol.Changes.IOrStart<T>");
        switch (kind)
        {
            case EntryKind.Change:
                // TN-30 (Tatalu FB-F04.1-2): an ILoads change loads itself; its NotFound is only what Load returns (scanned below)
                if (!loads && !starts)
                    codes.Add(name + ".NotFound");
                // N-37: a change that counts a list's rows (IReads<T, QueryRows, TData>) answers 503 while the projection builds
                if (input.AllInterfaces.Any(static i => i.OriginalDefinition.ToDisplayString() == "Tarol.Changes.IReads<T, TReader, TData>"
                        && i.TypeArguments[1].ToDisplayString() == "Tarol.Queries.QueryRows"))
                    codes.Add("Projection.Building");
                codes.UnionWith(["Stream.VersionConflict", "Idempotency.KeyReused", "Idempotency.DuplicateKey"]);
                break;
            case EntryKind.Creation:
                // TN-30 (Tatalu FB-F17.6-1): AlreadyExists only when the id can repeat: it comes from the input, or is the tenant's
                if (perTenant || IdMembers(input).Any(t => t.ToDisplayString(Fq) == aggregate))
                    codes.Add(name + ".AlreadyExists");
                codes.UnionWith(["Stream.VersionConflict", "Idempotency.KeyReused", "Idempotency.DuplicateKey"]);
                break;
            case EntryKind.View:
                codes.Add(name + ".NotFound");
                break;
            case EntryKind.File:
                codes.Add(name + ".NotFound");
                codes.Add("File.NotFound");
                break;
            case EntryKind.List:
                codes.Add("Projection.Building");
                break;
            case EntryKind.Row:
                codes.Add("Projection.Building");
                codes.Add(name + ".NotFound");
                break;
        }
        if (kind is EntryKind.Change or EntryKind.Creation)
        {
            // TN-30 (Tatalu FB-F04.1-2): a missing [Read] aggregate is 422 <X>.NotFound; not for an Optional one (TN-40)
            static bool Required(AttributeData a) => a.AttributeClass?.ToDisplayString() == "Tarol.Changes.ReadAttribute"
                && !a.NamedArguments.Any(static n => n.Key == "Optional" && n.Value.Value is true);
            foreach (var member in input.GetMembers().Where(static m => m is IPropertySymbol or IParameterSymbol))
                if (member.GetAttributes().Any(Required) && IdTarget(member) is { } read)
                    codes.Add(read.Name + ".NotFound");
            foreach (var ctor in input.InstanceConstructors)
                foreach (var p in ctor.Parameters)
                    if (p.GetAttributes().Any(Required) && IdTarget(p) is { } read)
                        codes.Add(read.Name + ".NotFound");
            // [Reads<T>] on the change type (TN-40)
            foreach (var a in input.GetAttributes())
                if (a.AttributeClass is { IsGenericType: true } reads && reads.OriginalDefinition.ToDisplayString() == "Tarol.Changes.ReadsAttribute<T>"
                    && !a.NamedArguments.Any(static n => n.Key == "Optional" && n.Value.Value is true))
                    codes.Add(reads.TypeArguments[0].Name + ".NotFound");
        }
        // C-16: a commit of the aggregate fails with the Error of each of its [Unique] keys when another stream holds the key
        if (kind is EntryKind.Change or EntryKind.Creation && aggregateSymbol is not null)
            foreach (var unique in aggregateSymbol.GetAttributes().Where(static a => a.AttributeClass?.ToDisplayString() == "Tarol.Primitives.UniqueAttribute"))
                codes.Add(UniqueCode(unique, aggregateSymbol.Name));
        if (kind is EntryKind.Change or EntryKind.Creation or EntryKind.Operation && compilation is not null)
        {
            var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            foreach (var method in input.GetMembers().OfType<IMethodSymbol>())
                if (!method.IsImplicitlyDeclared)
                    Scan(method, 0);

            void Scan(IMethodSymbol method, int depth)
            {
                if (!visited.Add(method.OriginalDefinition))
                    return;
                foreach (var reference in method.OriginalDefinition.DeclaringSyntaxReferences)
                {
                    ct.ThrowIfCancellationRequested();
                    var node = reference.GetSyntax(ct);
                    if (!compilation!.ContainsSyntaxTree(node.SyntaxTree))
                        continue;
                    var model = compilation.GetSemanticModel(node.SyntaxTree);
                    foreach (var invocation in node.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        // a step the lifecycle forbids is Error.Conflict("<Enum>.NotAllowed"); the <Enum>Lifecycle class comes from
                        // another generator, invisible here, so the receiver's [Lifecycle] enum says it (state.RequireTransitionTo(to))
                        if (invocation.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "RequireTransitionTo" } step
                            && model.GetTypeInfo(step.Expression, ct).Type is { TypeKind: TypeKind.Enum } lifecycle
                            && lifecycle.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() == "Tarol.Primitives.LifecycleAttribute"))
                        {
                            codes.Add(lifecycle.Name + ".NotAllowed");
                            continue;
                        }
                        if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol called)
                            continue;
                        if (called.IsStatic && called.ContainingType?.ToDisplayString() is "Tarol.Results.Error" or "Tarol.Results.Invalid")
                        {
                            // TN-38 (Tatalu FB-F01.1-9, FB-F15.1-8): also Invalid.Field codes of the change and its aggregate
                            if (Code(invocation, called, model, ct) is { } code)
                                codes.Add(code);
                        }
                        else if (depth < 2 && called.DeclaringSyntaxReferences.Length > 0
                                 && (SymbolEqualityComparer.Default.Equals(called.ContainingType, input)
                                     || called.ContainingType?.ToDisplayString(Fq) == aggregate))
                            Scan(called, depth + 1);
                    }
                }
            }
        }
        return new EquatableArray<string>(codes.ToImmutableArray());
    }

    /// <summary>
    /// A row rule (<c>ChangeHandler&lt;TChange, TAggregate&gt;</c> or <c>ViewHandler&lt;TView, TAggregate&gt;</c>, skill
    /// tarol-security) and the constant codes it <c>Deny</c>s with, for the <c>x-tarol-errors</c> of the entries it guards:
    /// its change, or every view and row query of the aggregate for a <c>Read&lt;T&gt;</c> rule, or its one view or row query.
    /// </summary>
    internal static DenyModel? Denies(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is not INamedTypeSymbol { IsAbstract: false } type)
            return null;
        string? target = null;
        string? aggregate = null;
        for (var b = type.BaseType; b is not null && target is null; b = b.BaseType)
        {
            var name = b.OriginalDefinition.ToDisplayString();
            if (name == "Tarol.Security.ViewHandler<TView, TAggregate>")
                target = b.TypeArguments[0].ToDisplayString(Fq);
            else if (name == "Tarol.Security.ChangeHandler<TChange, TAggregate>")
            {
                var change = b.TypeArguments[0];
                if (change is INamedTypeSymbol { IsGenericType: true } read && read.OriginalDefinition.ToDisplayString() == "Tarol.Security.Read<TAggregate>")
                    aggregate = read.TypeArguments[0].ToDisplayString(Fq);
                else
                    target = change.ToDisplayString(Fq);
                if (aggregate is not null)
                    break;
            }
        }
        if (target is null && aggregate is null)
            return null;
        var codes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var invocation in ctx.Node.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            ct.ThrowIfCancellationRequested();
            if (ctx.SemanticModel.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol { Name: "Deny" } deny
                && deny.ContainingType?.OriginalDefinition.ToDisplayString() == "Tarol.Security.ChangeHandler<TChange, TAggregate>"
                && Code(invocation, deny, ctx.SemanticModel, ct) is { } code)
                codes.Add(code);
        }
        return codes.Count == 0 ? null : new DenyModel(target, aggregate, new EquatableArray<string>(codes.ToImmutableArray()));
    }

    /// <summary>A conditioned grant <c>roles.Role(…).May&lt;TChange, TAggregate&gt;(condition, "code")</c> (N-5) or a relation grant
    /// <c>MayRelated&lt;TChange, TAggregate, TRelation&gt;(key, "code")</c> (N-16) and its constant code.</summary>
    internal static DenyModel? GrantDenies(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        var invocation = (InvocationExpressionSyntax)ctx.Node;
        // the aggregate's IAggregateRoot<T> comes from another generator, which this one can't see: the call then fails its
        // constraint and Roslyn offers the method as the only candidate
        var info = ctx.SemanticModel.GetSymbolInfo(invocation, ct);
        if ((info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null)) is not IMethodSymbol may
            || (may.Name, may.TypeArguments.Length) is not (("May", 2) or ("MayRelated", 3))
            || may.ContainingType?.ToDisplayString() != "Tarol.Security.RoleGrants"
            || Code(invocation, may, ctx.SemanticModel, ct) is not { } code)
            return null;
        var change = may.TypeArguments[0];
        return change is INamedTypeSymbol { IsGenericType: true } read && read.OriginalDefinition.ToDisplayString() == "Tarol.Security.Read<TAggregate>"
            ? new DenyModel(null, read.TypeArguments[0].ToDisplayString(Fq), new EquatableArray<string>(ImmutableArray.Create(code)))
            : new DenyModel(change.ToDisplayString(Fq), null, new EquatableArray<string>(ImmutableArray.Create(code)));
    }

    /// <summary>The entries with the codes of the row rules that guard them added.</summary>
    internal static ImmutableArray<EntryModel> WithDenies(ImmutableArray<EntryModel> entries, ImmutableArray<DenyModel> denies)
    {
        if (denies.IsEmpty)
            return entries;
        return entries.Select(e =>
        {
            var extra = denies.Where(d => d.Target == e.FullName || (d.Aggregate is not null && d.Aggregate == e.Aggregate
                    && (e.Kind is EntryKind.View or EntryKind.File || (e.Kind == EntryKind.Row && e.Query!.AggregateRow))))
                .SelectMany(static d => d.Codes).ToArray();
            if (extra.Length == 0)
                return e;
            return e with { Errors = new EquatableArray<string>(e.Errors.Concat(extra).Distinct().OrderBy(static c => c, StringComparer.Ordinal).ToImmutableArray()) };
        }).ToImmutableArray();
    }

    private static IEnumerable<ITypeSymbol> IdMembers(INamedTypeSymbol input)
        => input.InstanceConstructors.SelectMany(static c => c.Parameters).Select(static p => IdTarget(p)).Where(static t => t is not null).Select(static t => t!);

    /// <summary>The <c>T</c> of an <c>Id&lt;T&gt;</c> (or <c>Option&lt;Id&lt;T&gt;&gt;</c>) member.</summary>
    private static ITypeSymbol? IdTarget(ISymbol member)
    {
        var type = member switch { IPropertySymbol p => p.Type, IParameterSymbol p => p.Type, _ => null };
        if (type is INamedTypeSymbol { TypeArguments.Length: 1 } option && option.OriginalDefinition.ToDisplayString() == "Tarol.Options.Option<T>")
            type = option.TypeArguments[0];
        return type is INamedTypeSymbol { TypeArguments.Length: 1 } id && id.OriginalDefinition.ToDisplayString() == "Tarol.StronglyTypedId.Id<T>" ? id.TypeArguments[0] : null;
    }

    /// <summary>The code of an <c>Error</c> factory call: a constant <c>code</c> argument, or the parameter's default.</summary>
    private static string? Code(InvocationExpressionSyntax invocation, IMethodSymbol called, SemanticModel model, CancellationToken ct)
    {
        var parameter = called.Parameters.FirstOrDefault(p => p.Name == "code");
        if (parameter is null || parameter.Type.SpecialType != SpecialType.System_String)
            return null;
        var index = called.Parameters.IndexOf(parameter);
        foreach (var (argument, i) in invocation.ArgumentList.Arguments.Select((a, i) => (a, i)))
            if (argument.NameColon?.Name.Identifier.Text == "code" || (argument.NameColon is null && i == index))
                return model.GetConstantValue(argument.Expression, ct).Value as string;
        return parameter.HasExplicitDefaultValue ? parameter.ExplicitDefaultValue as string : null;
    }

    private static string Short(string fullName)
    {
        var name = fullName.StartsWith("global::", StringComparison.Ordinal) ? fullName.Substring(8) : fullName;
        var generic = name.IndexOf('<');
        if (generic >= 0)
            name = name.Substring(0, generic);
        return name.Substring(name.LastIndexOf('.') + 1);
    }

    private static string? RouteKind(ITypeSymbol type)
        => type is INamedTypeSymbol { Name: "Id", TypeArguments.Length: 1 } id && id.ContainingNamespace.ToDisplayString() == "Tarol.StronglyTypedId" ? "id"
         : type.TypeKind == TypeKind.Enum ? "enum"                           // TN-34 (Tatalu FB-F17.4-5): a name, like in the body
         : type.SpecialType switch
         {
             SpecialType.System_String => "string",
             SpecialType.System_Int32 => "int",
             SpecialType.System_Int64 => "long",
             _ => type.ToDisplayString() == "System.Guid" ? "guid" : null,
         };

    private static string? JsonName(ImmutableArray<AttributeData> attributes)
        => attributes.FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonPropertyNameAttribute")
            is { ConstructorArguments.Length: 1 } a ? a.ConstructorArguments[0].Value as string : null;

    private static string? Default(IParameterSymbol p)
    {
        if (!p.HasExplicitDefaultValue)
            return null;
        var value = p.ExplicitDefaultValue;
        if (value is null)
            return "default!";
        var literal = value switch
        {
            string s => SymbolDisplay.FormatLiteral(s, quote: true),
            bool b => b ? "true" : "false",
            char c => SymbolDisplay.FormatLiteral(c, quote: true),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture) + (value is decimal ? "m" : value is float ? "f" : value is double ? "d" : ""),
            _ => null,
        };
        return literal is null ? "default!" : $"({p.Type.ToDisplayString(Fq)})({literal})";
    }

    /// <summary>
    /// A value object: a record struct with one positional member of a JSON primitive, and its rules. A record struct of a
    /// referenced assembly does not say it is a record in metadata; there the <c>Check</c> method the validation generator
    /// writes marks it (Tatalu FB-F01.1-3, FB-F02.1-4: a value object of a contract assembly without endpoints was <c>{}</c>).
    /// </summary>
    private static ValueObjectModel? ValueObject(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { IsValueType: true } record || !(record.IsRecord || HasCheck(record)))
            return null;
        var ctor = record.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length == 1 && !SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, record));
        if (ctor is null)
            return null;
        var p = ctor.Parameters[0];
        var (jsonType, format) = p.Type.SpecialType switch
        {
            SpecialType.System_String => ("String", (string?)null),
            SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_Byte => ("Integer", "int32"),
            SpecialType.System_Int64 => ("Integer", "int64"),
            SpecialType.System_Decimal or SpecialType.System_Double or SpecialType.System_Single => ("Number", (string?)null),
            SpecialType.System_Boolean => ("Boolean", (string?)null),
            _ => p.Type.ToDisplayString() switch
            {
                "System.Guid" => ("String", "uuid"),
                "System.DateTimeOffset" or "System.DateTime" => ("String", "date-time"),
                "System.TimeOnly" => ("String", "time"),
                "System.DateOnly" => ("String", "date"),
                _ => (null!, null),
            },
        };
        if (jsonType is null)
            return null;
        int? minLength = null, maxLength = null;
        string? minimum = null, maximum = null, pattern = null;
        foreach (var a in p.GetAttributes())
        {
            var named = a.NamedArguments.ToDictionary(n => n.Key, n => n.Value.Value);
            switch (a.AttributeClass?.ToDisplayString())
            {
                case "Tarol.Validations.LengthAttribute":
                    minLength = a.ConstructorArguments.Length == 2 ? (int?)a.ConstructorArguments[0].Value : named.TryGetValue("Min", out var mn) ? (int?)mn : null;
                    maxLength = a.ConstructorArguments.Length == 2 ? (int?)a.ConstructorArguments[1].Value : named.TryGetValue("Max", out var mx) ? (int?)mx : null;
                    if (maxLength == int.MaxValue)
                        maxLength = null;
                    break;
                case "Tarol.Validations.NotEmptyAttribute":
                    minLength ??= 1;
                    break;
                case "Tarol.Validations.RangeAttribute":
                    minimum = Number(a.ConstructorArguments.Length == 2 ? a.ConstructorArguments[0].Value : named.TryGetValue("Min", out var rmin) ? rmin : null);
                    maximum = Number(a.ConstructorArguments.Length == 2 ? a.ConstructorArguments[1].Value : named.TryGetValue("Max", out var rmax) ? rmax : null);
                    break;
                case "Tarol.Validations.PatternAttribute":
                    pattern = a.ConstructorArguments.Length == 1 ? a.ConstructorArguments[0].Value as string : null;
                    break;
                case "Tarol.Validations.EmailAttribute":
                    format = "email";
                    break;
            }
        }
        return new ValueObjectModel(record.ToDisplayString(Fq), jsonType, format, minLength, maxLength, minimum, maximum, pattern)
        {
            Rules = new EquatableArray<RuleModel>(RulesOf(p.GetAttributes()).ToImmutableArray()),
        };
    }

    /// <summary>The generated <c>static void Check(T value, ref ValidationErrors errors)</c> of a value object (Tarol.Validations).</summary>
    private static bool HasCheck(INamedTypeSymbol type)
        => type.GetMembers("Check").OfType<IMethodSymbol>().Any(m => m is { IsStatic: true, ReturnsVoid: true, Parameters.Length: 2 }
            && m.Parameters[1].RefKind == RefKind.Ref && m.Parameters[1].Type.ToDisplayString() == "Tarol.Validations.ValidationErrors"
            && SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, type));

    private static string? Number(object? value) => value switch
    {
        null => null,
        string s => s,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => null,
    };
}
