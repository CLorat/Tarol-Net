using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Tarol.RichText;

/// <summary>Where a kind of an application stands.</summary>
public enum TextKindPlace
{
    /// <summary>A block with a text of the writer's (<see cref="TextPart.Runs"/>) and something beside it: a checklist item.</summary>
    Line,

    /// <summary>A block that is one thing, without a text to edit: a live table.</summary>
    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "A line or an object: the words of the form, on the page too.")]
    Object,

    /// <summary>Inside a line, like a word: a formula.</summary>
    Inline,
}

/// <summary>
/// A kind of an application: what the check needs to know of it. The page registers it under the same name, with how it is drawn and
/// edited. Its data is an object nobody else reads; what it says in words stands in <see cref="TextPart.Alt"/>, and what a person reads
/// belongs into <see cref="TextPart.Runs"/>.
/// </summary>
/// <remarks>Texts are checked by several requests at a time: keep no state.</remarks>
public abstract class TextKind
{
    /// <summary>Names the kind.</summary>
    /// <param name="name">The application, a dot, the name: <c>demo.check</c> (<c>[a-z][a-z0-9-]{0,19}\.[a-z][a-z0-9-]{0,39}</c>).</param>
    /// <param name="place">Where it stands.</param>
    /// <exception cref="ArgumentException">The name has another form.</exception>
    protected TextKind(string name, TextKindPlace place)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!TextForm.IsOwn(name))
            throw new ArgumentException($"'{name}' is no name for an own kind: application, dot, name, in lower case (demo.check).", nameof(name));
        (Name, Place) = (name, place);
    }

    /// <summary>Its name, for example <c>demo.check</c>.</summary>
    public string Name { get; }

    /// <summary>Where it stands.</summary>
    public TextKindPlace Place { get; }

    /// <summary>What is wrong with the data: a word of the kind's own, the detail of <see cref="TextErrors.DataCode"/>.</summary>
    /// <param name="data">The data, an object; <c>{}</c> when there is none. Its size, depth, numbers and characters are checked already.</param>
    /// <returns><see langword="null"/> when nothing is.</returns>
    public virtual string? Check(JsonElement data) => null;

    /// <summary>The words that belong to this data. Others are refused (<see cref="TextErrors.AltCode"/>).</summary>
    /// <param name="data">The data, which <see cref="Check"/> found right.</param>
    /// <returns><see langword="null"/>: the words are the writer's own.</returns>
    public virtual string? AltOf(JsonElement data) => null;

    /// <summary>What the data leads to: looked up like a target of the text.</summary>
    /// <param name="data">The data. <b>Nobody has checked it yet</b>: a value of another kind is none, never an exception.</param>
    /// <returns>The targets.</returns>
    public virtual IEnumerable<TextTarget> Targets(JsonElement data) => [];
}

/// <summary>The kinds an application registers. A kind that isn't here is kept where it stands; a new one is refused.</summary>
public sealed class TextKinds
{
    private static readonly JsonElement NoData = JsonElement.Parse("{}");

    private readonly Dictionary<string, TextKind> _blocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextKind> _inlines = new(StringComparer.Ordinal);

    /// <summary>Registers kinds.</summary>
    /// <param name="kinds">The kinds. One name may stand once among the blocks and once among the inlines.</param>
    /// <exception cref="ArgumentException">A name stands twice.</exception>
    public TextKinds(params ReadOnlySpan<TextKind> kinds)
    {
        foreach (var kind in kinds)
        {
            ArgumentNullException.ThrowIfNull(kind, nameof(kinds));
            if (!(kind.Place == TextKindPlace.Inline ? _inlines : _blocks).TryAdd(kind.Name, kind))
                throw new ArgumentException($"The kind '{kind.Name}' is registered twice.", nameof(kinds));
        }
    }

    /// <summary>No kinds of its own.</summary>
    public static TextKinds None { get; } = new();

    internal bool Block(string name, [NotNullWhen(true)] out TextKind? kind) => _blocks.TryGetValue(name, out kind);

    internal bool Inline(string name, [NotNullWhen(true)] out TextKind? kind) => _inlines.TryGetValue(name, out kind);

    internal static JsonElement DataOf(JsonElement? data) => data ?? NoData;
}
