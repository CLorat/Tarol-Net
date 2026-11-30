using Tarol.Results;

namespace Tarol.Validations.Tests;

/// <summary>A handover: who picks the child up. A guardian or a pickup person names the person; another person names a name.</summary>
public sealed partial record Handover(HandoverKind Kind, Guid? Person, [Length(Max = 120)] string? Name) : IValidatable
{
    // N-17: a rule across the input's members, after their own rules
    private static void Validate(Handover value, ref ValidationErrors errors)
    {
        if (value.Kind is HandoverKind.Guardian or HandoverKind.Pickup && value.Person is null)
            errors.AddAt("Person", ValidationCodes.Required);
        if (value.Kind == HandoverKind.Other && value.Name is null)
            errors.AddAt("Name", ValidationCodes.Required);
    }
}

public enum HandoverKind { None, Guardian, Pickup, Other }

/// <summary>An input that holds the handover: the cross-member rule reports under its path.</summary>
public sealed partial record CheckOut(Handover PickedUpBy) : IValidatable;

public class CrossFieldTests
{
    [Fact]
    public void A_rule_across_members_runs_after_their_own_rules()
    {
        new Handover(HandoverKind.Guardian, null, null).Validated()
            .ShouldBe(new Invalid(new FieldError("Person", "Required")));
        new Handover(HandoverKind.Other, null, new string('x', 121)).Validated()
            .ShouldBe(new Invalid(new FieldError("Name", "Length", "..120")));
        new Handover(HandoverKind.Pickup, Guid.NewGuid(), null).Validated().IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void A_nested_input_reports_the_rule_under_its_member()
        => new CheckOut(new Handover(HandoverKind.Other, null, null)).Validated()
            .ShouldBe(new Invalid(new FieldError("PickedUpBy.Name", "Required")));
}
