using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Files;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Plans.Changes.Tests;

/// <summary>The pictures of the drawings: uploaded before the save, kept by its event, read by whoever may read a trailer of the kind.</summary>
internal static class Pictures
{
    public static void Keep(IServiceCollection services)
        => services.KeepFiles<TrailerModel, TrailerModel.Drawn>(static (model, e) => [new KeptFiles($"model/{model}/drawings", e.Drawings.Files)]);

    public static void Map(WebApplication app)
    {
        foreach (var (path, rules) in new[] { ("pictures", PlanLimits.Picture), ("small-pictures", PlanLimits.Small) })
            app.MapPost($"/models/{{model}}/drawings/{path}", (RequestDelegate)(async http =>
            {
                var web = ChangeEndpoints.Of(http);
                if (!Id<TrailerModel>.TryParse(http.Request.RouteValues["model"] as string, null, out var id) || await web.Load(http, id) is not { } model)
                    return;                                                    // it answered already
                var context = web.Edge(http).Context;
                if ((await http.RequestServices.GetRequiredService<IChangeAuthorization>().Check(new DrawModel(id, PlanSheets.Empty), model,
                    new ChangeContext(context, TimeProvider.System.GetUtcNow()), http.User, http.RequestAborted)).TryGetValue(out Violation? denied))
                {
                    await web.Problem(http, denied);
                    return;
                }

                var stored = await http.RequestServices.GetRequiredService<IScopedFileStore>().Put(context, $"model/{id}/drawings", http.Request.Body, http.Request.ContentType, rules, http.RequestAborted);
                if (stored.TryGetValue(out Violation? refused))
                    await web.Problem(http, refused);
                else
                    await http.Response.WriteAsJsonAsync(stored.GetValueOrThrow(), TrailerJson.Default.StoredFile);
            })).RequireAuthorization();

        // skill: reading
        // asked at the thing that shows the plan: who may read the trailer sees its drawings, whether or not they may read the model
        app.MapGet("/trailers/{trailer}/drawings/{picture}", (RequestDelegate)(async http =>
        {
            var web = ChangeEndpoints.Of(http);
            if (!Id<Trailer>.TryParse(http.Request.RouteValues["trailer"] as string, null, out var id) || !Id<IFile>.TryParse(http.Request.RouteValues["picture"] as string, null, out var picture))
                await web.Problem(http, FileErrors.NotFound());
            else if (await web.Load(http, id) is { } trailer)                  // it answers itself when this reader may not
                await web.WriteScopedFile(http, await http.RequestServices.GetRequiredService<IScopedFileStore>()
                    .Open(web.Edge(http).Context, $"model/{trailer.Model}/drawings", picture, http.RequestAborted));
        })).RequireAuthorization();
        // end of the skill
    }
}
