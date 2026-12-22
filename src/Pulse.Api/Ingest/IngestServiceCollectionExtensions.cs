using Microsoft.AspNetCore.Authentication;
using Pulse.Core.Otlp;

namespace Pulse.Api.Ingest;

/// <summary>Registers and maps the ingest API.</summary>
internal static class IngestServiceCollectionExtensions
{
    public const string Policy = "Ingest";

    public static IServiceCollection AddPulseIngest(this IServiceCollection services)
    {
        services.AddProblemDetails();
        services.AddExceptionHandler<StoreUnavailableExceptionHandler>();
        services.AddSingleton<IngestMetrics>();
        services.AddHostedService<KeyRevocationListener>();

        services.AddOptions<IngestOptions>()
            .BindConfiguration(IngestOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, configureOptions: null);

        services.AddAuthorizationBuilder()
            .AddPolicy(Policy, policy => policy
                .AddAuthenticationSchemes(ApiKeyAuthenticationHandler.SchemeName)
                .RequireAuthenticatedUser()
                .RequireClaim(PulseClaims.ProjectId));

        return services;
    }

    public static IEndpointRouteBuilder MapPulseIngest(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(IngestEndpoint.Path, IngestEndpoint.HandleAsync)
            .RequireAuthorization(Policy)
            .WithName("IngestSpans");
        endpoints.MapPost(OtlpEndpoint.Path, OtlpEndpoint.HandleAsync)
            .RequireAuthorization(Policy)
            .WithName("IngestOtlpTraces");
        endpoints.MapPost(GrpcWire.ExportPath, OtlpGrpcEndpoint.HandleAsync)
            .RequireAuthorization(Policy)
            .WithName("IngestOtlpGrpcTraces");
        endpoints.MapGet(GuardEndpoint.Path, GuardEndpoint.HandleAsync)
            .RequireAuthorization(Policy)
            .WithName("GetGuardState");
        endpoints.MapPost(FeedbackEndpoint.Path, FeedbackEndpoint.HandleAsync)
            .RequireAuthorization(Policy)
            .WithName("SendFeedback");
        return endpoints;
    }
}
