using Microsoft.Extensions.Options;

namespace TixFlow.Api.Modules.Assistant;

internal static class AssistantHandlers
{
    public static IResult GetStatus(IOptions<AssistantOptions> options) => Results.Ok(new
    {
        module = "AI Booking Assistant",
        status = options.Value.Provider == "OpenAI" && !string.IsNullOrWhiteSpace(options.Value.ApiKey)
            ? "ready"
            : "fallback",
        provider = options.Value.Provider,
        model = options.Value.Model,
        confirmationRequired = true
    });

    public static async Task<IResult> PrepareHoldAsync(
        PrepareHoldRequest request,
        AssistantTools tools,
        CancellationToken ct)
    {
        await tools.PrepareHold(request, ct);
        return Results.Ok(tools.Proposals.Single());
    }

    public static async Task<IResult> ConfirmHoldAsync(
        ConfirmHoldRequest request,
        AssistantTokens tokens,
        AssistantTools tools,
        IAssistantBookingApi api,
        CancellationToken ct)
    {
        if (!request.Confirmed) throw new AssistantProblem(422, "EXPLICIT_CONFIRMATION_REQUIRED");
        ConfirmationState state = tokens.Confirmation(tools.Subject, request.ConfirmationToken);
        return await tools.Audited("CreateHold", () => api.CreateHoldAsync(state.Request,
            $"assistant-{state.Nonce:N}", request.AdmissionToken, ct), ct);
    }

    public static async Task<IResult> MessageAsync(
        AssistantMessage request,
        AssistantTokens tokens,
        IAssistantProvider provider,
        AssistantTools tools,
        IOptions<AssistantOptions> options,
        TimeProvider clock,
        ILogger<AssistantOptions> logger,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > 2000)
            throw new AssistantProblem(422, "MESSAGE_LENGTH_INVALID");

        IReadOnlyList<ConversationTurn> history = tokens.History(tools.Subject, request.ConversationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.TimeoutSeconds));

        string reply;
        bool fallback = false;
        try
        {
            reply = await provider.ReplyAsync(history, request.Message, tools, deadline.Token);
            if (string.IsNullOrWhiteSpace(reply)) throw new AssistantProblem(503, "EMPTY_PROVIDER_RESPONSE");
            reply = reply[..Math.Min(reply.Length, 4000)];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Assistant provider unavailable: {FailureType}", ex.GetType().Name);
            fallback = true;
            tools.Proposals.Clear();
            reply = "Trợ lý AI hiện chưa khả dụng. Bạn vẫn có thể tìm sự kiện và đặt vé tại trang Sự kiện. Chưa có vé nào được giữ từ cuộc trò chuyện này.";
        }

        ConversationTurn[] turns = TrimConversationHistory(history, request.Message, reply);
        string token = tokens.Protect("conversation",
            new ConversationState(tools.Subject, clock.GetUtcNow().AddMinutes(30), turns));
        return Results.Ok(new AssistantReply(reply, token, fallback, tools.Proposals.ToArray(), tools.ToolsUsed.ToArray()));
    }

    private static ConversationTurn[] TrimConversationHistory(
        IReadOnlyList<ConversationTurn> history,
        string userMessage,
        string assistantReply)
    {
        ConversationTurn[] turns = history.Append(new ConversationTurn(userMessage, assistantReply)).TakeLast(3).ToArray();
        while (turns.Sum(t => t.User.Length + t.Assistant.Length) > 6000 && turns.Length > 1)
            turns = turns[1..];
        return turns;
    }
}
