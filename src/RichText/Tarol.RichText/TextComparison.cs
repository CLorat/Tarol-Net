using System.Text.Json.Serialization;

namespace Tarol.RichText;

/// <summary>What became of a part, a row, a cell, a column or a run.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TextChange>))]
public enum TextChange
{
    /// <summary>It is as it was.</summary>
    [JsonStringEnumMemberName("same")]
    Same,

    /// <summary>It is new.</summary>
    [JsonStringEnumMemberName("added")]
    Added,

    /// <summary>It is gone.</summary>
    [JsonStringEnumMemberName("removed")]
    Removed,

    /// <summary>A part, a row or a cell: something in it is different.</summary>
    [JsonStringEnumMemberName("changed")]
    Changed,

    /// <summary>A run: the same words with another look.</summary>
    [JsonStringEnumMemberName("look")]
    Look,

    /// <summary>A column: the same one at another place. (A part or a row that moved says so beside what became of it.)</summary>
    [JsonStringEnumMemberName("moved")]
    Moved,
}

/// <summary>
/// The difference between two texts, ready to be drawn. The names in JSON are fixed, so a view can hold it whatever the application's
/// settings are. In JSON a member that is false or has nothing to say is left out.
/// </summary>
/// <param name="Parts">The parts in the order of the new text; a removed one stands behind the one it stood behind.</param>
/// <param name="Rough">
/// Not everything that is different is said: something was too long to be compared word by word and is shown as replaced, one of the two is a
/// text of another version, whose parts nobody knows, or something of a newer version beside the parts changed. So nothing changed only when
/// <see cref="Changed"/> is 0 and this is <see langword="false"/>.
/// </param>
[JsonNumberHandling(JsonNumberHandling.Strict)]
public sealed record TextComparison(
    [property: JsonPropertyName("parts")] IReadOnlyList<TextPartChange> Parts,
    [property: JsonPropertyName("rough")] bool Rough)
{
    /// <summary>How many parts aren't the same, or moved.</summary>
    [JsonPropertyName("changed")]
    public int Changed => Parts.Count(p => p.Op != TextChange.Same || p.Moved);
}

/// <summary>What became of a part.</summary>
/// <param name="Op"><see cref="TextChange.Same"/>, <see cref="TextChange.Added"/>, <see cref="TextChange.Removed"/> or <see cref="TextChange.Changed"/>.</param>
/// <param name="Moved">Whether it moved, beside same or changed. The fewest parts are called moved.</param>
/// <param name="Before">The old part, when it was changed or removed.</param>
/// <param name="After">The new part; none when it was removed.</param>
/// <param name="What">What is different besides the words: <c>kind level start style image alt width head columns rows data other</c>. A changed part without a changed word always says something here.</param>
/// <param name="Words">The words of a changed line.</param>
/// <param name="Columns">The columns of a changed table.</param>
/// <param name="Rows">The rows of a changed table.</param>
public sealed record TextPartChange(
    [property: JsonPropertyName("op")] TextChange Op,
    [property: JsonPropertyName("moved"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Moved = false,
    [property: JsonPropertyName("before"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TextPart? Before = null,
    [property: JsonPropertyName("after"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TextPart? After = null,
    [property: JsonPropertyName("what"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? What = null,
    [property: JsonPropertyName("words"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TextRunChange>? Words = null,
    [property: JsonPropertyName("columns"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TextColumnChange>? Columns = null,
    [property: JsonPropertyName("rows"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TextRowChange>? Rows = null);

/// <summary>What became of a piece of a line.</summary>
/// <param name="Op"><see cref="TextChange.Same"/>, <see cref="TextChange.Added"/>, <see cref="TextChange.Removed"/> or <see cref="TextChange.Look"/>.</param>
/// <param name="Run">The piece; for a new look, with that one.</param>
public sealed record TextRunChange(
    [property: JsonPropertyName("op")] TextChange Op,
    [property: JsonPropertyName("run")] TextRun Run);

/// <summary>What became of a column.</summary>
/// <param name="Op"><see cref="TextChange.Same"/>, <see cref="TextChange.Moved"/>, <see cref="TextChange.Added"/> or <see cref="TextChange.Removed"/>.</param>
/// <param name="Id">The new id; a removed column's old one.</param>
/// <param name="Was">The old id, when it is another one: a table pasted again has new ids.</param>
public sealed record TextColumnChange(
    [property: JsonPropertyName("op")] TextChange Op,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("was"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Was = null);

/// <summary>What became of a row.</summary>
/// <param name="Op"><see cref="TextChange.Same"/>, <see cref="TextChange.Added"/>, <see cref="TextChange.Removed"/> or <see cref="TextChange.Changed"/>.</param>
/// <param name="Id">The new id; a removed row's old one.</param>
/// <param name="Cells">One for each of the columns above, in their order.</param>
/// <param name="Was">The old id, when it is another one.</param>
/// <param name="Moved">Whether it moved.</param>
public sealed record TextRowChange(
    [property: JsonPropertyName("op")] TextChange Op,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("cells")] IReadOnlyList<TextCellChange> Cells,
    [property: JsonPropertyName("was"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Was = null,
    [property: JsonPropertyName("moved"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Moved = false);

/// <summary>What became of a cell. A same or added one is drawn from the new table, a removed one from the old, by row and column.</summary>
/// <param name="Op"><see cref="TextChange.Same"/>, <see cref="TextChange.Added"/>, <see cref="TextChange.Removed"/> or <see cref="TextChange.Changed"/>.</param>
/// <param name="What">What is different besides the words: <c>kind level start style other</c>.</param>
/// <param name="Words">A changed cell's words as one line: each further line begins with <c>\n</c>, an item with <c>• </c> or <c># </c>.</param>
public sealed record TextCellChange(
    [property: JsonPropertyName("op")] TextChange Op,
    [property: JsonPropertyName("what"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? What = null,
    [property: JsonPropertyName("words"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TextRunChange>? Words = null);
