using ChatVerse.Domain.Entities;
using ChatVerse.Domain.Enums;
using ChatVerse.Infrastructure.ExternalServices.OpenAI;
using ChatVerse.Infrastructure.Persistence.MongoDB;
using ChatVerse.Infrastructure.Persistence.PostgreSQL;
using ChatVerse.Infrastructure.Services.UserState;

namespace ChatVerse.API.Moderation;

// ============================================================
//  EventChatModerator — AI text check for event chats (Mehfil,
//  Debate, Roast…), run BEFORE the message is stored or broadcast.
//
//  Room chat (ChatHub) moderates after broadcasting and retracts via
//  MessageBlocked; event chats have no retract events on the client, so
//  here the check is synchronous with a short timeout:
//    • clean   → post
//    • flagged → post, trust −5, logged
//    • blocked → refuse (caller throws), trust −15, logged
//  Any AI failure or timeout FAILS OPEN (message posts) so a slow or
//  out-of-quota provider never freezes live chat.
//
//  Whether it runs at all is decided by ModerationPolicy (public vs
//  private surface).
// ============================================================

public sealed class EventChatModerator
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(4);

    private readonly ModerationPolicy _policy;
    private readonly OpenAIModerationService _ai;
    private readonly MongoService _mongo;
    private readonly PostgresProcService _postgres;
    private readonly UserStateService _userState;
    private readonly ILogger<EventChatModerator> _logger;

    public EventChatModerator(
        ModerationPolicy policy,
        OpenAIModerationService ai,
        MongoService mongo,
        PostgresProcService postgres,
        UserStateService userState,
        ILogger<EventChatModerator> logger)
    {
        _policy = policy;
        _ai = ai;
        _mongo = mongo;
        _postgres = postgres;
        _userState = userState;
        _logger = logger;
    }

    /// <summary>
    /// True if the message may be posted. <paramref name="where"/> is a
    /// short audit label, e.g. "mehfil:{roomId}".
    /// </summary>
    public async Task<bool> AllowAsync(string senderId, string content, string where, bool isPrivate, CancellationToken ct)
    {
        if (!_policy.ModerateChatText(isPrivate)) return true;

        ModerationResult result;
        try
        {
            result = await _ai.CheckTextAsync(content).WaitAsync(CheckTimeout, ct);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Event chat moderation timed out for {Where} — allowing", where);
            return true;
        }
        catch (OperationCanceledException)
        {
            return true; // caller disconnected; nothing to protect
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Event chat moderation failed for {Where} — allowing", where);
            return true;
        }

        if (!result.IsFlagged) return true;

        var blocked = string.Equals(result.Action, "blocked", StringComparison.OrdinalIgnoreCase);
        try
        {
            await _mongo.InsertModerationLogAsync(new ModerationLog
            {
                // moderation_logs requires an ObjectId; event messages that
                // are refused never get one, so mint one for the audit row.
                MessageId       = global::MongoDB.Bson.ObjectId.GenerateNewId().ToString(),
                RoomId          = where,
                SenderId        = senderId,
                OriginalContent = content,
                Action          = result.Action,
                Source          = "ai_event_chat",
                OpenaiResponse  = result.RawResponse,
                TrustDelta      = result.TrustDelta,
                CreatedAt       = DateTime.UtcNow,
            });

            if (result.TrustDelta != 0 && Guid.TryParse(senderId, out var senderGuid))
            {
                await _postgres.ApplyTrustEventAsync(
                    userId: senderGuid,
                    eventType: blocked ? TrustEventType.MsgBlocked : TrustEventType.MsgFlagged,
                    delta: (short)result.TrustDelta,
                    reason: $"Event chat {result.Action}: {result.FlagReason}",
                    refSource: "event_chat");
                await _userState.InvalidateAsync(senderGuid);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Event chat moderation audit/trust update failed for {Where}", where);
        }

        if (blocked)
            _logger.LogWarning("Event chat message BLOCKED in {Where} — {Reason}", where, result.FlagReason);
        return !blocked;
    }
}
