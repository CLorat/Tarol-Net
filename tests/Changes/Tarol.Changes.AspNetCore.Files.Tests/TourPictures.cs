using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Files;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Changes.AspNetCore.Files.Tests;

/// <summary>The pictures of a tour's text: uploaded one by one, kept by the event that saves the text (the example of skills/tarol-file-endpoints).</summary>
internal static class TourPictures
{
    public static void Keep(IServiceCollection services)
        => services.KeepFiles<Bike, Bike.TourDescribed>(static (bike, e) => [new KeptFiles($"bike/{bike}/tour", e.Pictures)]);

    public static void Map(WebApplication app)
    {
        // skill: upload and read
        app.MapPost("/bikes/{bike}/tour/pictures", (RequestDelegate)(async http =>
        {
            var web = ChangeEndpoints.Of(http);
            if (await TourScope(http, web, upload: true) is not { } scope)
                return;
            var stored = await http.RequestServices.GetRequiredService<IScopedFileStore>()
                .Put(web.Edge(http).Context, scope, http.Request.Body, http.Request.ContentType, FileRules.Pictures, http.RequestAborted);
            if (stored.TryGetValue(out Violation? refused))
                await web.Problem(http, refused);
            else
                await http.Response.WriteAsJsonAsync(stored.GetValueOrThrow(), BikeJson.Default.StoredFile);
        })).RequireAuthorization();

        app.MapGet("/bikes/{bike}/tour/pictures/{picture}", (RequestDelegate)(async http =>
        {
            var web = ChangeEndpoints.Of(http);
            if (!Id<IFile>.TryParse(http.Request.RouteValues["picture"] as string, null, out var picture))
                await web.Problem(http, FileErrors.NotFound());
            else if (await TourScope(http, web, upload: false) is { } scope)
                await web.WriteScopedFile(http, await http.RequestServices.GetRequiredService<IScopedFileStore>()
                    .Open(web.Edge(http).Context, scope, picture, http.RequestAborted));
        })).RequireAuthorization();

        // the rights are the application's: who may read the bike reads its pictures, who may save the text uploads them
        static async ValueTask<string?> TourScope(HttpContext http, ChangeEndpoints web, bool upload)
        {
            if (!Id<Bike>.TryParse(http.Request.RouteValues["bike"] as string, null, out var id))
            {
                await web.Problem(http, FileErrors.NotFound());
                return null;
            }

            if (await web.Load(http, id) is not { } bike)                      // it answered already
                return null;
            if (upload && (await http.RequestServices.GetRequiredService<IChangeAuthorization>().Check(new DescribeTour(id, "", []), bike,
                new ChangeContext(web.Edge(http).Context, TimeProvider.System.GetUtcNow()), http.User, http.RequestAborted)).TryGetValue(out Violation? denied))
            {
                await web.Problem(http, denied);
                return null;
            }

            return $"bike/{id}/tour";
        }
        // end of the skill
    }
}
