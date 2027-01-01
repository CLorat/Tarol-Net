using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Kernel;
using Tarol.StronglyTypedId;
using Tarol.Validations;

namespace Tarol.Plans;

/// <summary>
/// A point on a sheet of a thing's plan. A member of an event, a command, a state or a view of <b>the record that says something stands there</b>: the camera, the
/// damage, or the link, where one part stands in several assemblies.
/// </summary>
/// <remarks>
/// It names the thing and not only the sheet, because forty trailers may share the sheets of their model. Its JSON is the same whatever the application's settings are:
/// <c>{"of":"…","sheet":"…","x":2310,"y":4120}</c>. What a later version adds is left out when it is read, and refused in an input (as for <see cref="PlanSheets"/>).
/// A stored place isn't wrong when it no longer counts: it is something to do (<see cref="PlaceCheck.ToDo"/>).
/// </remarks>
/// <param name="Of">The thing on whose plan it is: the building, the trailer. Also when its type gives the sheets.</param>
/// <param name="Sheet">The sheet.</param>
/// <param name="X">From the left, 0 to 10,000 (<see cref="PlanLimits.Unit"/>), the width of the sheet's first picture.</param>
/// <param name="Y">From the top, in the same unit, 0 to <see cref="PlanPicture.Depth"/>.</param>
/// <param name="Kind">What <paramref name="Of"/> is, e.g. <c>Trailer</c>: only where a place may be on the plans of several kinds of things.</param>
[JsonConverter(typeof(PlaceOnPlanJsonConverter))]
[ClientType("PlaceOnPlan", "@clorat/tarol-components/plans")]
public sealed record PlaceOnPlan(Guid Of, Id<PlanSheet> Sheet, int X, int Y, string? Kind = null) : IValidatable
{
    // a copy is a new place, which this version knows in full: server code may move one that a later version stored
    private PlaceOnPlan(PlaceOnPlan from) => (Of, Sheet, X, Y, Kind) = (from.Of, from.Sheet, from.X, from.Y, from.Kind);

    /// <summary>As <see cref="PlanSheets.Unknown"/>.</summary>
    internal string? Unknown { get; init; }

    /// <summary>Reads a place.</summary>
    /// <param name="json">Its JSON.</param>
    /// <returns>The place.</returns>
    /// <exception cref="JsonException">It isn't a place at all: a member is missing, of another type or there twice.</exception>
    public static PlaceOnPlan Parse(string json) => PlanJson.Parse(json, PlanJson.Place);

    /// <summary>Its JSON: compact, members in a fixed order.</summary>
    /// <returns>The JSON.</returns>
    public string ToJson() => Encoding.UTF8.GetString(PlanJson.Of(this));

    /// <summary>What holds whatever it may be on: an input has no member this version would lose. Everything else is <see cref="PlaceCheck.Check"/>.</summary>
    /// <param name="errors">The collector.</param>
    public void Validate(ref ValidationErrors errors)
    {
        if (Unknown is not null)
            errors.Add(PlanErrors.PlaceUnknownMemberCode, Unknown);
    }

    /// <summary>Whether both are the same place.</summary>
    /// <param name="other">The other one.</param>
    /// <returns><see langword="true"/> when they are.</returns>
    public bool Equals(PlaceOnPlan? other) => other is not null && Of == other.Of && Sheet == other.Sheet && X == other.X && Y == other.Y && Kind == other.Kind;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Of, Sheet, X, Y, Kind);
}
