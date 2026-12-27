using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Application.Features.Agent;
using Microsoft.EntityFrameworkCore;

namespace Giro.Api.Endpoints;

public static class AgentChatEndpoints
{
    public static IEndpointRouteBuilder MapAgentChatEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/enterprises/{slug}").WithTags("AI Sales Agent");

        group.MapPost("/agent/chat", async (string slug, AgentChatRequest request, AgentChatService service, CancellationToken ct) =>
        {
            var result = await service.ChatAsync(slug, request, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .RequireRateLimiting("agent-chat")
        .WithSummary("Send a customer message to the enterprise's Gemini AI sales agent (auto-discovers offerings, checks slots, creates orders & payment links)");

        group.MapGet("/conversations/{conversationId:guid}", async (string slug, Guid conversationId, IGiroDbContext db, CancellationToken ct) =>
        {
            var normalized = slug.Trim().ToLowerInvariant();
            var enterprise = await db.Enterprises.AsNoTracking().FirstOrDefaultAsync(e => e.Slug == normalized, ct);
            if (enterprise is null)
                return Results.NotFound(new { error = $"Enterprise '{slug}' not found." });

            var conversation = await db.Conversations
                .AsNoTracking()
                .Include(c => c.Messages.OrderBy(m => m.CreatedAtUtc))
                .FirstOrDefaultAsync(c => c.Id == conversationId && c.EnterpriseId == enterprise.Id, ct);

            if (conversation is null)
                return Results.NotFound(new { error = "Conversation not found." });

            return Results.Ok(new
            {
                conversation.Id,
                conversation.CustomerName,
                conversation.CustomerEmail,
                conversation.CreatedAtUtc,
                messages = conversation.Messages.Select(m => new { m.Role, m.Content, m.ToolName, m.CreatedAtUtc })
            });
        })
        .WithSummary("Retrieve conversation transcript including tool calls");

        return app;
    }
}
