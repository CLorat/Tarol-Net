using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Tarol.Changes.AspNetCore;

/// <summary>
/// ASP.NET Core's problem types, for the OpenAPI document of an application whose own endpoints declare them
/// (<c>ProducesProblem</c>, <c>ProducesValidationProblem</c>): without reflection-based JSON the document needs their metadata, and
/// ASP.NET Core's own context for them is only added by <c>AddProblemDetails</c>.
/// </summary>
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(HttpValidationProblemDetails))]
internal sealed partial class ProblemJson : JsonSerializerContext;
