using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Tarol.Persistence;
using Tarol.Validations;

namespace Tarol.Changes.AspNetCore;

/// <summary>Registers the HTTP entries on the <see cref="TarolBuilder"/>.</summary>
public static class EndpointsTarolBuilderExtensions
{
    /// <summary>
    /// The runtime of the generated entries (<see cref="ChangeEndpoints"/>), the webhook edge (<see cref="Webhooks"/>,
    /// configured with <c>services.Configure&lt;WebhookOptions&gt;(…)</c>), and the application's JSON context in ASP.NET
    /// Core's own options (<c>ValueObjectJson.Resolver</c> first). Map the entries with the generated <c>app.MapChanges()</c>.
    /// The authorization middleware's own 401 and 403 answers get <see cref="TarolHeaders.RequestId"/> as well (BC-21), unless
    /// the app registered its own <see cref="IAuthorizationMiddlewareResultHandler"/>.
    /// Needs <c>AddSecurity</c> (the entries fail closed without an authorization).
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Claim names, actor and tenant hooks, body limit, problem details.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">Called twice.</exception>
    public static TarolBuilder AddEndpoints(this TarolBuilder builder, Action<ChangeEndpointOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        if (services.Any(static d => d.ServiceType == typeof(ChangeEndpointOptions)))
            throw new InvalidOperationException("AddEndpoints was called twice.");
        var options = new ChangeEndpointOptions { Json = builder.Json };
        configure?.Invoke(options);
        options.Validate();
        services.AddSingleton(options);
        services.AddSingleton(static provider => new ChangeEndpoints(provider.GetRequiredService<ChangeEndpointOptions>(),
            provider.GetRequiredService<ChangePipeline>(), provider.GetRequiredService<IAggregateReader>(),
            provider.GetRequiredService<TimeProvider>(), provider.GetService<IChangeAuthorization>()));
        // BC-21: the middleware's own 401 and 403 carry Tarol-Request-Id. ASP.NET's default handler is replaced (AddAuthorization
        // may already have added it, or adds it later with TryAdd); an app's own handler is kept.
        var result = services.FirstOrDefault(static d => d.ServiceType == typeof(IAuthorizationMiddlewareResultHandler));
        if (result is null || result.ImplementationType == typeof(AuthorizationMiddlewareResultHandler))
        {
            if (result is not null)
                services.Remove(result);
            services.AddSingleton<IAuthorizationMiddlewareResultHandler, RequestIdResultHandler>();
        }
        services.AddOptions<WebhookOptions>().ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<WebhookOptions>, WebhookOptionsValidator>());
        services.AddOptions<FileLinkOptions>();
        services.AddSingleton<Webhooks>();
        services.Configure<JsonOptions>(o =>
        {
            // TN-33 (Tatalu FB-4): the application's contexts come right after the value objects, before ASP.NET's own
            // resolvers (the reflection-based default when reflection is on). Appended, the default answered first: it writes
            // enums as numbers although a context with UseStringEnumConverter writes names, so the OpenAPI document said
            // integer while the entries wrote names.
            o.SerializerOptions.AddValueObjects();
            var at = o.SerializerOptions.TypeInfoResolverChain.IndexOf(ValueObjectJson.Resolver) + 1;
            foreach (var resolver in options.Json.TypeInfoResolverChain)
            {
                if (resolver == ValueObjectJson.Resolver || o.SerializerOptions.TypeInfoResolverChain.Contains(resolver))
                    continue;
                o.SerializerOptions.TypeInfoResolverChain.Insert(at++, resolver);
            }
            // Workbook WS-5: last, so an application's own context for these types answers first
            o.SerializerOptions.TypeInfoResolverChain.Add(ProblemJson.Default);
            o.SerializerOptions.TypeInfoResolverChain.Add(OptionValueJson.Default);
        });
        return builder;
    }
}
