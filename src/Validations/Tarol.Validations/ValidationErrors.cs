using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Tarol.Results;

namespace Tarol.Validations;

/// <summary>
///     Collects the field errors of one validation run and tracks the current input path (<c>Lines[2].Quantity</c>).
/// </summary>
/// <remarks>
///     <para>
///         A mutable struct: create it with <see langword="default" />, pass it by <see langword="ref" /> and read it with
///         <see cref="ToInvalid" />. A copy does not share errors with the original.
///     </para>
///     <para>
///         The path is a stack of segments (<see cref="Enter" />, <see cref="EnterIndex" />, <see cref="Exit" />) held
///         inline; it becomes a string only when an error is added, so a run without errors allocates nothing. Paths use the
///         C# member names; the web edge converts them to its JSON naming policy.
///     </para>
///     <para>
///         One run is bounded, whatever the input holds: it keeps the first <see cref="MaxErrors" /> errors, the patterns of
///         all values share <see cref="PatternBudget" /> (<see cref="Matches" />), and a loop over the input's elements ends when
///         <see cref="Stopped" />.
///     </para>
/// </remarks>
public struct ValidationErrors
{
    /// <summary>How many errors one run keeps (100); errors after them are counted, not kept.</summary>
    public const int MaxErrors = 100;

    private const int InlineDepth = 8;

    private List<FieldError>? _errors;
    private Segments _segments;
    private List<Segment>? _deep;
    private int _depth;
    private int _dropped;
    private TimeSpan _matching;
    private bool _overBudget;

    /// <summary>The time the patterns of one run may take together (500 ms), besides the match that spends it.</summary>
    public static TimeSpan PatternBudget { get; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Whether no error has been added.</summary>
    public readonly bool IsValid => _errors is null;

    /// <summary>The number of errors added so far, also of those after <see cref="MaxErrors" />, which are not kept.</summary>
    public readonly int Count => (_errors?.Count ?? 0) + _dropped;

    /// <summary>
    ///     Whether the run should look at no further element: the input is refused already, and it has <see cref="MaxErrors" />
    ///     errors or its patterns spent <see cref="PatternBudget" />. Generated loops end here; end your own loop over an
    ///     input's elements too.
    /// </summary>
    public readonly bool Stopped => _errors is not null && (Count >= MaxErrors || _overBudget);

    /// <summary>The current path, as it would appear in an error added now (empty at the root).</summary>
    public readonly string CurrentPath => BuildPath(null);

    /// <summary>Descends into the member <paramref name="member" /> (<c>Price</c> → <c>Price.Amount</c>).</summary>
    /// <param name="member">The member name.</param>
    /// <exception cref="ArgumentException"><paramref name="member" /> is <see langword="null" /> or empty.</exception>
    public void Enter(string member)
    {
        ArgumentException.ThrowIfNullOrEmpty(member);
        Push(new Segment(member, -1));
    }

    /// <summary>Descends into the element <paramref name="index" /> of the current collection (<c>Lines</c> → <c>Lines[2]</c>).</summary>
    /// <param name="index">The zero-based index.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index" /> is negative.</exception>
    public void EnterIndex(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        Push(new Segment(null, index));
    }

    /// <summary>Leaves the segment entered last.</summary>
    /// <exception cref="InvalidOperationException">No segment is entered.</exception>
    public void Exit()
    {
        if (_depth == 0)
            throw new InvalidOperationException("Exit() was called more often than Enter()/EnterIndex().");

        _depth--;
        if (_depth >= InlineDepth)
            _deep!.RemoveAt(_deep.Count - 1);
    }

    /// <summary>Adds an error at the current path.</summary>
    /// <param name="code">The rule's code, e.g. <see cref="ValidationCodes.Range" />.</param>
    /// <param name="detail">An optional detail, e.g. the limits <c>"1..100"</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="code" /> is <see langword="null" /> or empty.</exception>
    public void Add(string code, string? detail = null)
        => Keep(null, code, detail);

    /// <summary>Adds an error at the member <paramref name="member" /> below the current path, without entering it.</summary>
    /// <param name="member">The member name.</param>
    /// <param name="code">The rule's code.</param>
    /// <param name="detail">An optional detail.</param>
    /// <exception cref="ArgumentException"><paramref name="member" /> or <paramref name="code" /> is <see langword="null" /> or empty.</exception>
    public void AddAt(string member, string code, string? detail = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(member);
        Keep(member, code, detail);
    }

    /// <summary>
    ///     Whether <paramref name="value" /> matches <paramref name="regex" />, as <see cref="Rules.Matches" />, with the time counted
    ///     against <see cref="PatternBudget" />: a timeout bounds one match, the budget every match of the run. When it is spent, the
    ///     answer is <see langword="false" /> without matching; the caller adds its error, as for a match that timed out.
    /// </summary>
    /// <param name="regex">The pattern, with a timeout. A timeout longer than the budget raises the budget to it.</param>
    /// <param name="value">The text; <see langword="null" /> never matches.</param>
    /// <returns><see langword="true" /> when the text matches in time.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="regex" /> is <see langword="null" />.</exception>
    public bool Matches(Regex regex, string? value)
    {
        ArgumentNullException.ThrowIfNull(regex);
        if (_matching >= PatternBudget && _matching >= regex.MatchTimeout)
        {
            _overBudget = true;
            return false;
        }

        var start = Stopwatch.GetTimestamp();
        var matches = Rules.Matches(regex, value);
        _matching += Stopwatch.GetElapsedTime(start);
        return matches;
    }

    /// <summary>The collected errors as one <see cref="Invalid" />, or <see langword="null" /> when there are none.</summary>
    /// <returns>An <see cref="Invalid" /> with the first <see cref="MaxErrors" /> in the order they were added, or <see langword="null" />.</returns>
    public readonly Invalid? ToInvalid() => _errors is null ? null : new Invalid(_errors);

    /// <summary>The collected errors as a <see cref="Result" />: success when there are none.</summary>
    /// <returns><see cref="Result.Success()" /> or the <see cref="Invalid" />.</returns>
    public readonly Result ToResult() => _errors is null ? Result.Success() : new Invalid(_errors);

    private void Keep(string? member, string code, string? detail)
    {
        if (_errors is { Count: >= MaxErrors })
        {
            ArgumentException.ThrowIfNullOrEmpty(code);
            _dropped++;
            return;
        }

        (_errors ??= new List<FieldError>(4)).Add(new FieldError(BuildPath(member), code, detail));
    }

    private void Push(Segment segment)
    {
        if (_depth < InlineDepth)
            _segments[_depth] = segment;
        else
            (_deep ??= []).Add(segment);

        _depth++;
    }

    private readonly string BuildPath(string? leaf)
    {
        if (_depth == 0)
            return leaf ?? string.Empty;

        var text = new StringBuilder(32);
        for (var i = 0; i < _depth; i++)
            Append(text, i < InlineDepth ? _segments[i] : _deep![i - InlineDepth]);

        if (leaf is not null)
            Append(text, new Segment(leaf, -1));

        return text.ToString();
    }

    private static void Append(StringBuilder text, Segment segment)
    {
        if (segment.Member is null)
        {
            text.Append('[').Append(segment.Index.ToString(CultureInfo.InvariantCulture)).Append(']');
            return;
        }

        if (text.Length > 0)
            text.Append('.');

        text.Append(segment.Member);
    }

    private readonly record struct Segment(string? Member, int Index);

    [InlineArray(InlineDepth)]
    private struct Segments
    {
        private Segment _element;
    }
}
