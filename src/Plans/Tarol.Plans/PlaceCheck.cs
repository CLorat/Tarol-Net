namespace Tarol.Plans;

/// <summary>A thing something may be placed on, with the plan that counts there: its own, or the one its type gives.</summary>
/// <remarks>A thing with several plans, e.g. one for its building work and one for its network, is there once for each.</remarks>
/// <param name="Of">The thing.</param>
/// <param name="Plan">Its plan; <see langword="null"/>: none.</param>
/// <param name="Kind">What it is, where a place may be on the plans of several kinds of things; else <see langword="null"/>.</param>
public readonly record struct PlanOf(Guid Of, PlanSheets? Plan, string? Kind = null);

/// <summary>Whether a place counts: the record still stands in the thing, the thing's plan has the sheet, and the point is on its picture. Pure, and the same as on the page.</summary>
/// <remarks>The things come from the stored record (the room a camera is in, and that room's building), never from the request: else a caller names another one.</remarks>
public static class PlaceCheck
{
    /// <summary>Checks a place that somebody wants to save. One that is stored already may stay, also when it no longer counts.</summary>
    /// <param name="place">The new place; <see langword="null"/> takes it off the plan, which is always allowed.</param>
    /// <param name="stored">The place in the store.</param>
    /// <param name="plans">The things this record may be on, with their plans: only those this writer may read. Another one gets the same answer as one that isn't there.</param>
    /// <returns>The error, or <see langword="null"/> when it may be saved.</returns>
    public static PlanError? Check(PlaceOnPlan? place, PlaceOnPlan? stored, params ReadOnlySpan<PlanOf> plans)
    {
        if (place is null)
            return null;
        if (place.Unknown is { } unknown)
            return new("", PlanErrors.PlaceUnknownMemberCode, unknown);
        return place == stored ? null : ToDo(place, plans);
    }

    /// <summary>Why a stored place doesn't count, e.g. because its sheet is gone or the camera has another room now: something to do, never a refusal. Nothing is drawn there.</summary>
    /// <param name="place">The place.</param>
    /// <param name="plans">All things this record may be on, with their plans, <b>whoever asks</b>: a plan left out looks like a camera that moved. Who may not read the plan isn't
    /// told the answer: there is nothing they could do. A thing that is there with several plans has the place if one of them has it.</param>
    /// <returns><see langword="null"/> when it counts. Else the most that can be said of all the thing's plans: the point is beside the picture, before the sheet is gone, before it is no thing for this.</returns>
    public static PlanError? ToDo(PlaceOnPlan place, params ReadOnlySpan<PlanOf> plans)
    {
        ArgumentNullException.ThrowIfNull(place);
        PlanError? kind = null, gone = null, off = null;
        foreach (var on in plans)
        {
            if (on.Of != place.Of || on.Plan is not { } plan)
                continue;
            if (on.Kind != place.Kind)
            {
                kind = new("", PlanErrors.NotHereCode, "kind");
                continue;
            }

            // a thing can have several plans, e.g. one of its own and one of its type: the sheet may be in the next one
            if (plan.Find(place.Sheet) is not { Picture: var picture })
                gone ??= new("", PlanErrors.SheetGoneCode);
            else if (place.X is >= 0 and <= PlanLimits.Unit && place.Y >= 0 && place.Y <= picture.Depth)
                return null;
            else
                off ??= new("", PlanErrors.OffSheetCode, $"{PlanLimits.Unit}x{picture.Depth}");
        }

        return off ?? gone ?? kind ?? new("", PlanErrors.NotHereCode);
    }
}
