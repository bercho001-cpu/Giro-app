using Giro.Application.Features.Enterprises;

namespace Giro.Api.Endpoints;

public static class EnterpriseEndpoints
{
    public static IEndpointRouteBuilder MapEnterpriseEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/enterprises").WithTags("Enterprises");

        group.MapPost("/", async (CreateEnterpriseRequest request, EnterpriseService service, CancellationToken ct) =>
        {
            var result = await service.CreateAsync(request, ct);
            return result.IsSuccess
                ? Results.Created($"/api/enterprises/{result.Value!.Slug}", result.Value)
                : Results.Conflict(new { error = result.Error });
        })
        .WithSummary("Register a new enterprise tenant with a default Gemini AI sales agent");

        group.MapGet("/", async (EnterpriseService service, CancellationToken ct) =>
        {
            var result = await service.ListAsync(ct);
            return Results.Ok(result.Value);
        })
        .WithSummary("List all registered enterprises");

        group.MapGet("/{slug}", async (string slug, EnterpriseService service, CancellationToken ct) =>
        {
            var result = await service.GetBySlugAsync(slug, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.NotFound(new { error = result.Error });
        })
        .WithSummary("Get an enterprise profile, agent configuration, and enabled payment providers");

        group.MapPut("/{slug}/agent", async (string slug, ConfigureAgentRequest request, EnterpriseService service, CancellationToken ct) =>
        {
            var result = await service.ConfigureAgentAsync(slug, request, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .WithSummary("Customize the enterprise's Gemini AI Studio agent persona, instructions, model, and policies");

        group.MapPut("/{slug}/payments", async (string slug, ConfigurePaymentProviderRequest request, EnterpriseService service, CancellationToken ct) =>
        {
            var result = await service.ConfigurePaymentProviderAsync(slug, request, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .WithSummary("Configure Stripe, MercadoPago, or PayPal credentials for an enterprise (encrypted at rest)");

        return app;
    }
}
