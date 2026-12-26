using System.Text.Json;

namespace Giro.Application.Common.Models;

public sealed record AgentToolDeclaration(
    string Name,
    string Description,
    JsonElement ParametersSchema);

public sealed record AgentFunctionCall(
    string Name,
    JsonElement Arguments);

public sealed record AgentTurn(
    string Role,
    string? Text = null,
    AgentFunctionCall? FunctionCall = null,
    string? FunctionResponseName = null,
    JsonElement? FunctionResponsePayload = null);

public sealed record AgentModelRequest(
    string ModelName,
    string SystemInstruction,
    double Temperature,
    IReadOnlyList<AgentTurn> Conversation,
    IReadOnlyList<AgentToolDeclaration> Tools);

public sealed record AgentModelResponse(
    string? Text,
    IReadOnlyList<AgentFunctionCall> FunctionCalls,
    string? FinishReason);

public sealed record AgentChatRequest(
    string Message,
    Guid? ConversationId = null,
    string? CustomerName = null,
    string? CustomerEmail = null,
    string? ExternalChannelId = null);

public sealed record AgentChatResponse(
    Guid ConversationId,
    string Reply,
    Guid? CreatedOrderId,
    string? CheckoutUrl,
    string? PaymentProvider,
    IReadOnlyList<string> ToolsExecuted);
