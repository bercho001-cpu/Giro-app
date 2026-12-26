using Giro.Domain.Common;

namespace Giro.Domain.Entities;

public sealed class AgentConfiguration : Entity
{
    private AgentConfiguration() { }

    public AgentConfiguration(
        Guid enterpriseId,
        string agentName,
        string persona,
        string systemInstructions,
        string modelName = "gemini-2.5-flash",
        double temperature = 0.4,
        string language = "en",
        string? greetingMessage = null,
        string? bookingPolicy = null,
        string? successRedirectUrl = null,
        string? cancelRedirectUrl = null)
    {
        EnterpriseId = enterpriseId;
        Update(
            agentName,
            persona,
            systemInstructions,
            modelName,
            temperature,
            language,
            greetingMessage,
            bookingPolicy,
            successRedirectUrl,
            cancelRedirectUrl);
    }

    public Guid EnterpriseId { get; private set; }
    public string AgentName { get; private set; } = string.Empty;
    public string Persona { get; private set; } = string.Empty;
    public string SystemInstructions { get; private set; } = string.Empty;
    public string ModelName { get; private set; } = "gemini-2.5-flash";
    public double Temperature { get; private set; } = 0.4;
    public string Language { get; private set; } = "en";
    public string? GreetingMessage { get; private set; }
    public string? BookingPolicy { get; private set; }
    public string? SuccessRedirectUrl { get; private set; }
    public string? CancelRedirectUrl { get; private set; }

    public void Update(
        string agentName,
        string persona,
        string systemInstructions,
        string modelName,
        double temperature,
        string language,
        string? greetingMessage,
        string? bookingPolicy,
        string? successRedirectUrl,
        string? cancelRedirectUrl)
    {
        if (string.IsNullOrWhiteSpace(agentName))
            throw new ArgumentException("Agent name is required.", nameof(agentName));

        AgentName = agentName.Trim();
        Persona = persona.Trim();
        SystemInstructions = systemInstructions.Trim();
        ModelName = string.IsNullOrWhiteSpace(modelName) ? "gemini-2.5-flash" : modelName.Trim();
        Temperature = Math.Clamp(temperature, 0.0, 2.0);
        Language = string.IsNullOrWhiteSpace(language) ? "en" : language.Trim();
        GreetingMessage = string.IsNullOrWhiteSpace(greetingMessage) ? null : greetingMessage.Trim();
        BookingPolicy = string.IsNullOrWhiteSpace(bookingPolicy) ? null : bookingPolicy.Trim();
        SuccessRedirectUrl = string.IsNullOrWhiteSpace(successRedirectUrl) ? null : successRedirectUrl.Trim();
        CancelRedirectUrl = string.IsNullOrWhiteSpace(cancelRedirectUrl) ? null : cancelRedirectUrl.Trim();
        Touch();
    }
}
