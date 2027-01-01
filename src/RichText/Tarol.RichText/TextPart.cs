using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Kernel;

namespace Tarol.RichText;

/// <summary>The kinds of a part that are built in. A kind of an application has a dot in its name (<see cref="TextKind"/>).</summary>
public static class TextPartKinds
{
    /// <summary>A heading; its <see cref="TextPart.Level"/> is its rank, 1 to 3.</summary>
    public const string Heading = "heading";

    /// <summary>A paragraph; with a level it belongs to the item above it.</summary>
    public const string Paragraph = "paragraph";

    /// <summary>An item with a dot.</summary>
    public const string Bullet = "bullet";

    /// <summary>An item with a number; <see cref="TextPart.Start"/> begins a new list.</summary>
    public const string Number = "number";

    /// <summary>A picture: the id of a file.</summary>
    public const string Image = "image";

    /// <summary>A table.</summary>
    public const string Table = "table";
}

/// <summary>What a run or a block of its own leads to, for example <c>("asset", "0197…")</c>; a picture is <c>("image", its file's id)</c>.</summary>
/// <param name="Kind">The kind the application registered, or <see cref="Image"/>.</param>
/// <param name="Id">What it leads to, compared as written.</param>
public readonly record struct TextTarget(string Kind, string Id)
{
    /// <summary>The kind of a picture's file: no target of an application has this name.</summary>
    public const string Image = "image";

    /// <summary>The target as <c>kind:id</c>, the form a <see cref="TextError.Detail"/> has.</summary>
    /// <returns>For example <c>asset:0197a000-0000-7000-8000-000000000001</c>.</returns>
    public override string ToString() => $"{Kind}:{Id}";
}

/// <summary>
/// One part of a text: a heading, a paragraph, an item of a list, a picture, a table or a block of an application. Which members it has
/// depends on its <see cref="Kind"/> (<see cref="TextCheck"/> refuses the others). Two parts are equal when their normal form is.
/// </summary>
[JsonConverter(typeof(TextPartJsonConverter))]
[ClientType("Part", "@clorat/tarol-richtext")]
public sealed record TextPart
{
    /// <summary>6 to 12 of <c>a-z0-9</c>, once in the text. Empty: <see cref="FormattedText.Create"/> gives it one.</summary>
    public string Id { get; init; } = "";

    /// <summary>One of <see cref="TextPartKinds"/>, a kind of an application (<c>demo.check</c>), or one of a newer version.</summary>
    public required string Kind { get; init; }

    /// <summary>A heading's rank; an item's depth, 1 to 4; for any other part the depth of the item it belongs to. 0: none.</summary>
    public int Level { get; init; }

    /// <summary>On a <see cref="TextPartKinds.Number"/>: a new list begins here, with this number.</summary>
    public int? Start { get; init; }

    /// <summary>The key of a paragraph style.</summary>
    public string? Style { get; init; }

    /// <summary>The text of a line; <see langword="null"/> for a picture, a table and an object.</summary>
    public IReadOnlyList<TextRun>? Runs { get; init; }

    /// <summary>A picture's file, by its id.</summary>
    public string? Image { get; init; }

    /// <summary>What a picture shows, or what a block of an application says in words.</summary>
    public string? Alt { get; init; }

    /// <summary>A picture's width in percent of the text's, 10 to 100; <see langword="null"/>: the full width.</summary>
    public int? Width { get; init; }

    /// <summary>A table's columns.</summary>
    public IReadOnlyList<TextColumn>? Columns { get; init; }

    /// <summary>Whether a table's first row is its head.</summary>
    public bool Head { get; init; }

    /// <summary>A table's rows.</summary>
    public IReadOnlyList<TextRow>? Rows { get; init; }

    /// <summary>The data of a block of an application, a JSON object; <see langword="null"/>: none.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>Members this version doesn't know. They are kept.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Unknown { get; init; }

    /// <summary>Whether both have the same normal form.</summary>
    /// <param name="other">The other part.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public bool Equals(TextPart? other) => ReferenceEquals(this, other) || (other is not null && Written() == other.Written());

    /// <inheritdoc/>
    public override int GetHashCode() => Written().GetHashCode(StringComparison.Ordinal);

    private string Written() => TextJsonWriter.Of(TextForm.Normal(this));
}

/// <summary>A piece of text with one look, a target, or something of an application inside a line: exactly one of the three.</summary>
[JsonConverter(typeof(TextRunJsonConverter))]
[ClientType("Run", "@clorat/tarol-richtext")]
public sealed record TextRun
{
    /// <summary>The text; <c>\n</c> is a line break.</summary>
    public string? Text { get; init; }

    /// <summary>The kind of what this leads to, for example <c>asset</c>. Its name is never stored.</summary>
    public string? Target { get; init; }

    /// <summary>The id of what <see cref="Target"/> leads to.</summary>
    public string? Id { get; init; }

    /// <summary>A kind of an application inside a line, for example <c>demo.formula</c>.</summary>
    public string? Inline { get; init; }

    /// <summary>The data of an <see cref="Inline"/>, a JSON object; <see langword="null"/>: none.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>What an <see cref="Inline"/> says in words.</summary>
    public string? Alt { get; init; }

    /// <summary>Whether it is bold.</summary>
    public bool Bold { get; init; }

    /// <summary>Whether it is italic.</summary>
    public bool Italic { get; init; }

    /// <summary>The key of a text style.</summary>
    public string? Style { get; init; }

    /// <summary>The web address a <see cref="Text"/> leads to.</summary>
    public string? Link { get; init; }

    /// <summary>Members this version doesn't know. They are kept.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Unknown { get; init; }

    /// <summary>Whether both have the same normal form.</summary>
    /// <param name="other">The other run.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public bool Equals(TextRun? other) => ReferenceEquals(this, other) || (other is not null && Written() == other.Written());

    /// <inheritdoc/>
    public override int GetHashCode() => Written().GetHashCode(StringComparison.Ordinal);

    private string Written() => TextJsonWriter.Of(TextForm.Normal(this));
}

/// <summary>A column of a table: an object, not only an id, so that a later version can give it a width.</summary>
public sealed record TextColumn
{
    /// <summary>6 to 12 of <c>a-z0-9</c>, once in the table.</summary>
    public string Id { get; init; } = "";

    /// <summary>Members this version doesn't know. They are kept.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Unknown { get; init; }

    /// <summary>Whether both have the same normal form.</summary>
    /// <param name="other">The other column.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public bool Equals(TextColumn? other) => ReferenceEquals(this, other) || (other is not null && Written() == other.Written());

    /// <inheritdoc/>
    public override int GetHashCode() => Written().GetHashCode(StringComparison.Ordinal);

    private string Written() => TextJsonWriter.Of(TextForm.Normal(this));
}

/// <summary>A row of a table.</summary>
public sealed record TextRow
{
    /// <summary>6 to 12 of <c>a-z0-9</c>, once in the table.</summary>
    public string Id { get; init; } = "";

    /// <summary>One cell for each column, in the columns' order.</summary>
    public required IReadOnlyList<TextCell> Cells { get; init; }

    /// <summary>Members this version doesn't know. They are kept.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Unknown { get; init; }

    /// <summary>Whether both have the same normal form.</summary>
    /// <param name="other">The other row.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public bool Equals(TextRow? other) => ReferenceEquals(this, other) || (other is not null && Written() == other.Written());

    /// <inheritdoc/>
    public override int GetHashCode() => Written().GetHashCode(StringComparison.Ordinal);

    private string Written() => TextJsonWriter.Of(TextForm.Normal(this));
}

/// <summary>A cell of a table.</summary>
public sealed record TextCell
{
    /// <summary>Its lines, at least one: an empty cell gets an empty paragraph.</summary>
    public required IReadOnlyList<TextLine> Lines { get; init; }

    /// <summary>Members this version doesn't know. They are kept.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Unknown { get; init; }

    /// <summary>Whether both have the same normal form.</summary>
    /// <param name="other">The other cell.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public bool Equals(TextCell? other) => ReferenceEquals(this, other) || (other is not null && Written() == other.Written());

    /// <inheritdoc/>
    public override int GetHashCode() => Written().GetHashCode(StringComparison.Ordinal);

    private string Written() => TextJsonWriter.Of(TextForm.Normal(this));
}

/// <summary>A line of a cell: a paragraph or an item of a list, without an id.</summary>
public sealed record TextLine
{
    /// <summary><see cref="TextPartKinds.Paragraph"/>, <see cref="TextPartKinds.Bullet"/> or <see cref="TextPartKinds.Number"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>As <see cref="TextPart.Level"/>, counted in the cell.</summary>
    public int Level { get; init; }

    /// <summary>As <see cref="TextPart.Start"/>.</summary>
    public int? Start { get; init; }

    /// <summary>The key of a paragraph style.</summary>
    public string? Style { get; init; }

    /// <summary>The text of the line.</summary>
    public required IReadOnlyList<TextRun> Runs { get; init; }

    /// <summary>Members this version doesn't know. They are kept.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Unknown { get; init; }

    /// <summary>Whether both have the same normal form.</summary>
    /// <param name="other">The other line.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public bool Equals(TextLine? other) => ReferenceEquals(this, other) || (other is not null && Written() == other.Written());

    /// <inheritdoc/>
    public override int GetHashCode() => Written().GetHashCode(StringComparison.Ordinal);

    private string Written() => TextJsonWriter.Of(TextForm.Normal(this));
}
