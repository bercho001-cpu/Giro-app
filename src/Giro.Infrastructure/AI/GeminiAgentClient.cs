using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Giro.Infrastructure.AI;

public sealed class GeminiOptions
{
    public const string SectionName = "Gemini";

    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com";
    public string DefaultModel { get; set; } = "gemini-2.5-flash";
}

public sealed class GeminiAgentClient(
    HttpClient httpClient,
    IOptions<GeminiOptions> options,
    ILogger<GeminiAgentClient> logger) : IAIAgentClient
{
    private readonly GeminiOptions _options = options.Value;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<AgentModelResponse> GenerateAsync(
        AgentModelRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
            throw new InvalidOperationException("Gemini API key is not configured. Set Gemini__ApiKey (AI Studio free tier key).");

        var model = string.IsNullOrWhiteSpace(request.ModelName) ? _options.DefaultModel : request.ModelName.Trim();
        var endpoint = $"{_options.BaseUrl.TrimEnd('/')}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";

        var contents = request.Conversation.Select(MapTurn).ToList();

        var body = new GeminiRequest
        {
            SystemInstruction = new GeminiContent
            {
                Parts = [new GeminiPart { Text = request.SystemInstruction }]
            },
            Contents = contents,
            Tools = request.Tools.Count == 0
                ? null
                :
                [
                    new GeminiTool
                    {
                        FunctionDeclarations = request.Tools.Select(t => new GeminiFunctionDeclaration
                        {
                            Name = t.Name,
                            Description = t.Description,
                            Parameters = t.ParametersSchema
                        }).ToList()
                    }
                ],
            GenerationConfig = new GeminiGenerationConfig
            {
                Temperature = request.Temperature
            }
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(body, options: JsonOptions)
        };
        httpRequest.Headers.Add("x-goog-api-key", _options.ApiKey);

        using var response = await httpClient.SendAsync(httpRequest, cancellationToken);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogError("Gemini API error ({StatusCode}) for model {Model}: {Body}",
                (int)response.StatusCode, model, raw);
            throw new InvalidOperationException($"Gemini AI Studio returned HTTP {(int)response.StatusCode}: {raw}");
        }

        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
            return new AgentModelResponse("I couldn't generate a response right now. Please try again.", [], "EMPTY");

        var candidate = candidates[0];
        var finishReason = candidate.TryGetProperty("finishReason", out var fr) ? fr.GetString() : null;

        var textParts = new List<string>();
        var functionCalls = new List<AgentFunctionCall>();

        if (candidate.TryGetProperty("content", out var content) &&
            content.TryGetProperty("parts", out var parts))
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
                {
                    textParts.Add(textEl.GetString()!);
                }
                else if (part.TryGetProperty("functionCall", out var fcEl))
                {
                    var name = fcEl.GetProperty("name").GetString() ?? string.Empty;
                    var args = fcEl.TryGetProperty("args", out var argsEl)
                        ? argsEl.Clone()
                        : JsonDocument.Parse("{}").RootElement.Clone();

                    functionCalls.Add(new AgentFunctionCall(name, args));
                }
            }
        }

        var combinedText = textParts.Count > 0 ? string.Join("\n", textParts) : null;
        return new AgentModelResponse(combinedText, functionCalls, finishReason);
    }

    private static GeminiContent MapTurn(AgentTurn turn)
    {
        if (turn.FunctionCall is not null)
        {
            return new GeminiContent
            {
                Role = "model",
                Parts =
                [
                    new GeminiPart
                    {
                        FunctionCall = new GeminiFunctionCall
                        {
                            Name = turn.FunctionCall.Name,
                            Args = turn.FunctionCall.Arguments
                        }
                    }
                ]
            };
        }

        if (turn.FunctionResponseName is not null && turn.FunctionResponsePayload.HasValue)
        {
            return new GeminiContent
            {
                Role = "function",
                Parts =
                [
                    new GeminiPart
                    {
                        FunctionResponse = new GeminiFunctionResponse
                        {
                            Name = turn.FunctionResponseName,
                            Response = turn.FunctionResponsePayload.Value
                        }
                    }
                ]
            };
        }

        return new GeminiContent
        {
            Role = turn.Role,
            Parts = [new GeminiPart { Text = turn.Text ?? string.Empty }]
        };
    }

    private sealed class GeminiRequest
    {
        [JsonPropertyName("system_instruction")]
        public GeminiContent? SystemInstruction { get; set; }

        [JsonPropertyName("contents")]
        public List<GeminiContent> Contents { get; set; } = [];

        [JsonPropertyName("tools")]
        public List<GeminiTool>? Tools { get; set; }

        [JsonPropertyName("generationConfig")]
        public GeminiGenerationConfig? GenerationConfig { get; set; }
    }

    private sealed class GeminiContent
    {
        [JsonPropertyName("role")]
        public string? Role { get; set; }

        [JsonPropertyName("parts")]
        public List<GeminiPart> Parts { get; set; } = [];
    }

    private sealed class GeminiPart
    {
        [JsonPropertyName("text")]
        public string? Text { get; set; }

        [JsonPropertyName("functionCall")]
        public GeminiFunctionCall? FunctionCall { get; set; }

        [JsonPropertyName("functionResponse")]
        public GeminiFunctionResponse? FunctionResponse { get; set; }
    }

    private sealed class GeminiFunctionCall
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("args")]
        public JsonElement Args { get; set; }
    }

    private sealed class GeminiFunctionResponse
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("response")]
        public JsonElement Response { get; set; }
    }

    private sealed class GeminiTool
    {
        [JsonPropertyName("function_declarations")]
        public List<GeminiFunctionDeclaration> FunctionDeclarations { get; set; } = [];
    }

    private sealed class GeminiFunctionDeclaration
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("parameters")]
        public JsonElement Parameters { get; set; }
    }

    private sealed class GeminiGenerationConfig
    {
        [JsonPropertyName("temperature")]
        public double Temperature { get; set; }
    }
}
