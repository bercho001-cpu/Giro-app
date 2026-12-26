using Giro.Domain.Common;

namespace Giro.Domain.Entities;

public sealed class Conversation : Entity
{
    private readonly List<ConversationMessage> _messages = [];

    private Conversation() { }

    public Conversation(Guid enterpriseId, string? customerName = null, string? customerEmail = null, string? externalChannelId = null)
    {
        EnterpriseId = enterpriseId;
        CustomerName = string.IsNullOrWhiteSpace(customerName) ? null : customerName.Trim();
        CustomerEmail = string.IsNullOrWhiteSpace(customerEmail) ? null : customerEmail.Trim();
        ExternalChannelId = string.IsNullOrWhiteSpace(externalChannelId) ? null : externalChannelId.Trim();
    }

    public Guid EnterpriseId { get; private set; }
    public string? CustomerName { get; private set; }
    public string? CustomerEmail { get; private set; }
    public string? ExternalChannelId { get; private set; }

    public IReadOnlyCollection<ConversationMessage> Messages => _messages.AsReadOnly();

    public void UpdateCustomer(string? name, string? email)
    {
        if (!string.IsNullOrWhiteSpace(name))
            CustomerName = name.Trim();
        if (!string.IsNullOrWhiteSpace(email))
            CustomerEmail = email.Trim();
        Touch();
    }

    public ConversationMessage AddMessage(string role, string content, string? toolName = null)
    {
        var msg = new ConversationMessage(Id, role, content, toolName);
        _messages.Add(msg);
        Touch();
        return msg;
    }
}

public sealed class ConversationMessage : Entity
{
    private ConversationMessage() { }

    public ConversationMessage(Guid conversationId, string role, string content, string? toolName = null)
    {
        ConversationId = conversationId;
        Role = role.Trim().ToLowerInvariant();
        Content = content;
        ToolName = toolName;
    }

    public Guid ConversationId { get; private set; }
    /// <summary>"user", "model", or "tool".</summary>
    public string Role { get; private set; } = string.Empty;
    public string Content { get; private set; } = string.Empty;
    public string? ToolName { get; private set; }
}
