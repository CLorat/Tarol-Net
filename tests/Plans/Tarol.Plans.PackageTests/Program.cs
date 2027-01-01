using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Files;
using Tarol.Plans;
using Tarol.StronglyTypedId;
using Tarol.Validations;

var plan = PlanSheets.Create([new PlanSheet { Id = Id<PlanSheet>.New(), Name = "Ground floor", Picture = new PlanPicture { Id = Id<IFile>.New() } }]);
var json = JsonSerializer.Serialize(new DrawPlan(plan), ConsumerJson.Default.DrawPlan);
var read = JsonSerializer.Deserialize(json, ConsumerJson.Default.DrawPlan)!;
var valid = read.Validated();
var later = new DrawPlan(PlanSheets.Parse("""{"sheets":[],"north":90}""")).Validated();
var errors = PlanCheck.Check(new PlanRules(), read.Plan, null, []).Errors.ToInvalid("plan");

if (read.Plan != plan || !valid.IsSuccess || later.IsSuccess || errors?.Errors is not [{ Code: PlanErrors.PictureUnknownCode }] || PlanChanges.Between(null, plan).Count != 1)
{
    Console.Error.WriteLine($"Tarol.Plans package consumer: unexpected result {json} {errors} {valid} {later}");
    return 1;
}

Console.WriteLine($"Tarol.Plans package consumer: {json}");
return 0;

internal sealed partial record DrawPlan(PlanSheets Plan) : IValidatable;

[JsonSerializable(typeof(DrawPlan))]
internal sealed partial class ConsumerJson : JsonSerializerContext;
