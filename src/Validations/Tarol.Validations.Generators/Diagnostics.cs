using Microsoft.CodeAnalysis;

namespace Tarol.Validations.Generators;

internal static class Diagnostics
{
    private const string Category = "Tarol.Validations";

    /// <summary>TVAL001: a value object or an input (or a type containing it) is not partial.</summary>
    public static readonly DiagnosticDescriptor NotPartial = new(
        "TVAL001",
        "Validated type must be partial",
        "'{0}' must be declared partial so that its validation can be generated{1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: "The generator adds Create, Check and the JSON converter to a value object, and Validate to an IValidatable record, as a partial declaration. Every containing type must be partial too.");

    /// <summary>TVAL002: a declaration shape the generator does not support.</summary>
    public static readonly DiagnosticDescriptor Unsupported = new(
        "TVAL002",
        "Unsupported validated type",
        "'{0}' cannot be validated by the generator: {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: "Generic value objects, file-local types and IValidatable records that inherit IValidatable from a base record are not supported. Write the rule by hand (a static Check method, or implement IValidatable.Validate; a derived input names IValidatable again and declares its own Validate).");

    /// <summary>TVAL003: a rule attribute in a place the generator never reads.</summary>
    public static readonly DiagnosticDescriptor WrongPlace = new(
        "TVAL003",
        "Validation rule has no effect here",
        "[{0}] has no effect on parameter '{1}' of '{2}': rules belong on primary-constructor parameters of a record (a value object or an IValidatable input)",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: "Rule attributes are read only from the primary constructor of a record or record struct. On a method, a class or struct primary constructor or a normal constructor they would be silently ignored.");

    /// <summary>TVAL004: a rule that does not apply to the parameter's type.</summary>
    public static readonly DiagnosticDescriptor NotApplicable = new(
        "TVAL004",
        "Validation rule does not apply to the type",
        "[{0}] cannot be applied to '{1}' of type '{2}': {3}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: "Range applies to numbers, Length, Pattern and Email to strings, NotEmpty to strings, Guid and Id<T>, Count to arrays and IReadOnlyList<T>. A member whose type is a value object or an IValidatable input gets its rules from that type.");

    /// <summary>TVAL005: invalid rule arguments.</summary>
    public static readonly DiagnosticDescriptor InvalidArguments = new(
        "TVAL005",
        "Invalid validation rule arguments",
        "[{0}] on '{1}' has invalid arguments: {2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>TVAL006: constructing a value object without its factory.</summary>
    public static readonly DiagnosticDescriptor BypassesCreate = new(
        "TVAL006",
        "Value object constructed without its rules",
        "'{0}' has validation rules; {1} skips them. Use {0}.Create(…), which returns a Result<{0}>.",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        description: "The constructor of a value object trusts its input, because deserialization and replay must load old values that today's rules reject. Live code calls Create. Tests that build invalid fixtures on purpose may suppress this warning per file.");

    /// <summary>TVAL007: a DataAnnotations validation attribute on a value object or an input.</summary>
    public static readonly DiagnosticDescriptor DataAnnotations = new(
        "TVAL007",
        "DataAnnotations attribute has no effect",
        "[{0}] from System.ComponentModel.DataAnnotations has no effect on '{1}' of '{2}': Tarol does not read it. Use {3}.",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        description: "Tarol.Validations matches its own attributes by full name, so DataAnnotations attributes are ignored (the old generator turned [MaxLength] into an exact length, finding 3).");

    /// <summary>TVAL008: a member of an input whose type the generator cannot validate.</summary>
    public static readonly DiagnosticDescriptor MemberNotValidated = new(
        "TVAL008",
        "Input member is not validated",
        "Member '{0}' of '{1}' has type '{2}', which is neither a value object, an IValidatable input, an id, a primitive nor a supported collection; only null is checked",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        description: "Make the member type a value object (a record with rule attributes), an IValidatable record, or a supported collection (array or IReadOnlyList<T>) of those.");

    /// <summary>TVAL009: a same-assembly source-generated context used directly writes value objects in their object shape.</summary>
    public static readonly DiagnosticDescriptor ContextWithoutResolver = new(
        "TVAL009",
        "JSON context needs the value-object resolver",
        "'{0}.Default' serializes the value object '{1}' as an object ({{\"value\":…}}), because the JSON source generator cannot see generated converters in the same assembly. Use ValueObjectJson.Options({0}.Default).",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        description: "Source generators do not see each other's output, so a JsonSerializerContext in the assembly that declares a value object ignores its generated [JsonConverter]. ValueObjectJson.Options(context) puts the value-object resolver first. Contexts in another assembly, and options that already contain ValueObjectJson.Resolver, are not affected.");

    /// <summary>TVAL010: a [Pattern] a JavaScript client cannot check the same way (BC-4).</summary>
    public static readonly DiagnosticDescriptor NotEcmaScript = new(
        "TVAL010",
        "Pattern is not ECMAScript-compatible",
        "The [Pattern] of '{0}' is not ECMAScript-compatible: {1}; a browser client cannot check the same rule (x-tarol-rules)",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        description: "The OpenAPI document gives the pattern to clients (x-tarol-rules), which check it with JavaScript's RegExp. Use the syntax both engines read the same way: no \\A, \\Z, \\z, \\G, atomic groups (?>…), inline options (?i), comments (?#…) or .NET-only constructs; [0-9] rather than \\d where the input may hold non-ASCII digits.");

    /// <summary>TVAL011: a same-assembly context that keeps the serialization fast path, which writes value objects as objects.</summary>
    public static readonly DiagnosticDescriptor ContextFastPath = new(
        "TVAL011",
        "JSON context with value objects must be metadata-only",
        "'{0}' reaches the value object '{1}' and keeps System.Text.Json's serialization fast path, which writes it as {{\"value\":…}} past ValueObjectJson.Resolver; set GenerationMode = JsonSourceGenerationMode.Metadata in [JsonSourceGenerationOptions]",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        description: "With the default GenerationMode a JsonSerializerContext also generates a serialization fast path. System.Text.Json takes it even for options built with ValueObjectJson.Options(context) when the value object is reached through a type the context resolves itself (an Option<T>, a list, …), and the fast path serializes that member with the context's own options, which cannot see the value object's generated converter. The event is stored as {\"value\":…} and cannot be read back. A metadata-only context has no fast path. A [JsonSerializable] entry that sets its own GenerationMode overrides the context's.");

    /// <summary>TVAL012: a member that JSON sets and nothing validates, because it is not a primary-constructor parameter.</summary>
    public static readonly DiagnosticDescriptor MemberOutsideConstructor = new(
        "TVAL012",
        "Settable member is not validated",
        "JSON can set '{0}' of '{1}', but nothing validates it: only parameters of the primary constructor are checked. Declare '{0}' as a parameter, or keep JSON from setting it ([JsonIgnore] or a private setter, without 'required').",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: "System.Text.Json also sets the init-only and settable properties of a record that is nested in a request (declared in its body or inherited), [JsonInclude] members, and get-only properties through a constructor of your own. It reads value objects without their rules, so an invalid value would reach the domain and its events. The binder's Required and the rules in the OpenAPI document know constructor parameters only, too. Reported when the member would have a check as a parameter; a bool, a number or a nullable string has none. A parameter has its own default: a member with an initializer other than a constant becomes an Option<T>, and code applies the default. [JsonIgnore] on a required member compiles and fails when the type is read, so remove required too. [JsonExtensionData] holds raw JSON and is not reported, nor is a record with a hand-written IValidatable.Validate or its own [JsonConverter].");

    public static DiagnosticDescriptor ById(string id) => id switch
    {
        "TVAL012" => MemberOutsideConstructor,
        "TVAL010" => NotEcmaScript,
        "TVAL001" => NotPartial,
        "TVAL002" => Unsupported,
        "TVAL004" => NotApplicable,
        "TVAL005" => InvalidArguments,
        _ => MemberNotValidated
    };
}
