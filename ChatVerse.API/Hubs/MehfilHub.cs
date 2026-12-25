using ChatVerse.API.Extensions;
using ChatVerse.API.Services;
using ChatVerse.API.Services.Tokens;
using ChatVerse.Domain.Entities;
using ChatVerse.Infrastructure.Persistence.MongoDB;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace ChatVerse.API.Hubs;

// ============================================================
//  MehfilHub — creator-room platform.
//
//  Client methods:
//    • Discover(filter, template?)  → live + upcoming room list
//    • GetRoom(roomId)               → snapshot + attendee count + tips
//    • CreateRoom(...)               → host action; locks template
//    • CancelRoom(roomId)            → host-only, scheduled rooms only
//    • StartRoom(roomId)             → host triggers transition
//    • EndRoom(roomId)               → host triggers close
//    • JoinRoom / LeaveRoom          → audience attendance
//    • SendMessage(roomId, content)  → in-room chat
//    • Tip(roomId, giftType)         → audience tip (MVP intent-only)
//    • MyRooms()                     → my hosted rooms
//
//  Server-push events (per-room SignalR group):
//    • RoomStarted     — host just transitioned to live
//    • RoomEnded       — host closed the room
//    • RoomAudience    — currentAudienceCount changed
//    • RoomMessage     — new in-room chat line
//    • RoomTip         — new tip (so audience sees a confetti banner)
//
//  Templates: 11 locked keys (see MongoService.MehfilTemplates).
//  Host verification + payment settlement deferred to Phase 5.
// ============================================================

[Authorize]
public class MehfilHub : Hub
{
    private readonly MongoService _mongo;
    private readonly TokenLedgerService _tokens;
    private readonly IHubContext<MehfilHub> _hubCtx;
    private readonly ILogger<MehfilHub> _logger;
    private readonly ChatVerse.API.Moderation.EventChatModerator _chatModerator;
    private readonly ChatVerse.API.Services.Mehfil.VoiceStageService _voice;
    private readonly ChatVerse.Infrastructure.Services.LiveKit.LiveKitService _liveKit;

    public MehfilHub(
        MongoService mongo,
        TokenLedgerService tokens,
        IHubContext<MehfilHub> hubCtx,
        ILogger<MehfilHub> logger,
        ChatVerse.API.Moderation.EventChatModerator chatModerator,
        ChatVerse.API.Services.Mehfil.VoiceStageService voice,
        ChatVerse.Infrastructure.Services.LiveKit.LiveKitService liveKit)
    {
        _mongo = mongo;
        _tokens = tokens;
        _hubCtx = hubCtx;
        _logger = logger;
        _chatModerator = chatModerator;
        _voice = voice;
        _liveKit = liveKit;
    }

    private static string RoomGroup(string roomId) => $"mehfil:{roomId}";

    // Rooms each live connection has joined. Attendance used to be closed
    // only by an explicit LeaveRoom, so a closed tab / refresh / crash
    // left a "ghost" attendee counted in CurrentAudienceCount forever —
    // popular rooms filled up with ghosts and real users got "Audience
    // cap reached". OnDisconnectedAsync now closes those attendances.
    // In-memory is enough: a connection lives on exactly one instance.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string, System.Collections.Concurrent.ConcurrentDictionary<string, byte>> ConnectionRooms = new();

    // Voice stages each connection opened — a speaker who closes the tab
    // must free their slot, or ghost speakers would fill the cap.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string, System.Collections.Concurrent.ConcurrentDictionary<string, byte>> VoiceConnectionRooms = new();

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (VoiceConnectionRooms.TryRemove(Context.ConnectionId, out var voiceRooms) && !voiceRooms.IsEmpty)
        {
            var uid = JwtService.GetUserId(Context.User!).ToString();
            foreach (var rid in voiceRooms.Keys)
            {
                try
                {
                    var wasSpeaker = await _voice.RemoveSpeakerAsync(rid, uid);
                    await _voice.LowerHandAsync(rid, uid);
                    var r = await _mongo.GetMehfilRoomByIdAsync(rid);
                    if (r is not null && r.Status == "live") await BroadcastVoiceAsync(r);
                    if (wasSpeaker)
                        await _liveKit.SetCanPublishAsync(ChatVerse.API.Services.Mehfil.VoiceStageService.LiveKitRoom(rid), uid, false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Voice stage cleanup on disconnect failed for room {RoomId}", rid);
                }
            }
        }
        if (ConnectionRooms.TryRemove(Context.ConnectionId, out var rooms) && !rooms.IsEmpty)
        {
            var meId = JwtService.GetUserId(Context.User!).ToString();
            foreach (var roomId in rooms.Keys)
            {
                try
                {
                    if (!await _mongo.LeaveMehfilRoomAsync(roomId, meId)) continue;
                    var fresh = await _mongo.GetMehfilRoomByIdAsync(roomId);
                    if (fresh is null) continue;
                    await _hubCtx.Clients.Group(RoomGroup(roomId)).SendAsync("RoomAudience", new
                    {
                        roomId,
                        currentAudienceCount = fresh.CurrentAudienceCount,
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Mehfil auto-leave on disconnect failed for room {RoomId}", roomId);
                }
            }
        }
        await base.OnDisconnectedAsync(exception);
    }

    // ─── Discovery + reads ─────────────────────────────────────

    public async Task<object> Discover(string filter, string? template = null)
    {
        // filter: "live" | "upcoming" | "template" | "all"
        // Close rooms left empty for hours (host walked away without
        // "End") so Discover doesn't list dead "LIVE · 0" rooms forever.
        try { await _mongo.EndStaleLiveMehfilRoomsAsync(TimeSpan.FromHours(3)); }
        catch (Exception ex) { _logger.LogWarning(ex, "Stale Mehfil sweep failed"); }
        IReadOnlyList<MehfilRoom> rooms = filter switch
        {
            "live"     => await _mongo.GetLiveMehfilRoomsAsync(),
            "upcoming" => await _mongo.GetUpcomingMehfilRoomsAsync(),
            "template" => template is null
                ? Array.Empty<MehfilRoom>()
                : await _mongo.GetMehfilRoomsByTemplateAsync(template),
            _ => (await _mongo.GetLiveMehfilRoomsAsync())
                .Concat(await _mongo.GetUpcomingMehfilRoomsAsync())
                .ToList(),
        };
        return new
        {
            count = rooms.Count,
            templates = MongoService.MehfilTemplates,
            gifts = MongoService.MehfilGifts,
            rooms = rooms.Select(ToCardDto).ToList(),
        };
    }

    public async Task<object> GetRoom(string roomId)
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var room = await _mongo.GetMehfilRoomByIdAsync(roomId)
            ?? throw new HubException("Mehfil not found.");
        var messages = room.Status != "scheduled"
            ? await _mongo.GetMehfilRoomMessagesAsync(room.Id!)
            : new List<MehfilMessage>();
        var attendees = room.Status == "live"
            ? await _mongo.GetMehfilLiveAttendeesAsync(room.Id!)
            : new List<MehfilAttendance>();
        var tips = await _mongo.GetMehfilRoomTipsAsync(room.Id!);

        // Whoever has the room open hears what happens in it — new messages,
        // tips, "it's live now", "it ended". Only JoinRoom put a connection
        // in the group before, so the host, anyone who hadn't pressed Join,
        // and people waiting on a scheduled room got nothing live (and the
        // "is live" ping could never reach anyone). Being counted in the
        // audience still needs JoinRoom; UnwatchRoom undoes this.
        await Groups.AddToGroupAsync(Context.ConnectionId, RoomGroup(room.Id!));

        return new
        {
            room      = ToCardDto(room),
            iAmHost   = room.HostUserId == meId,
            iAmInside = attendees.Any(a => a.UserId == meId),
            attendees = attendees.Select(a => new { username = a.Username }).ToList(),
            messages  = messages.Select(m => ToMessageDto(m, meId)).ToList(),
            tips      = tips.Select(t => new
            {
                senderUsername = t.SenderUsername,
                giftType       = t.GiftType,
                tokenAmount    = t.TokenAmount,
                createdAt      = t.CreatedAt,
            }).ToList(),
        };
    }

    public async Task<object> MyRooms()
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var rooms = await _mongo.GetMyHostedMehfilRoomsAsync(meId);
        return new { count = rooms.Count, rooms = rooms.Select(ToCardDto).ToList() };
    }

    // ─── Host actions ──────────────────────────────────────────

    public async Task<object> CreateRoom(
        string templateKind, string title, string description,
        DateTime scheduledFor, int maxAudience)
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var meName = JwtService.GetUsername(Context.User!);

        if (!MongoService.MehfilTemplates.Contains(templateKind))
            throw new HubException("Unknown template.");
        if (string.IsNullOrWhiteSpace(title))
            throw new HubException("Title is required.");
        if (title.Length > MongoService.MehfilTitleMaxChars)
            throw new HubException($"Title too long (max {MongoService.MehfilTitleMaxChars}).");
        if (maxAudience is < 2 or > 5000)
            throw new HubException("Audience cap must be between 2 and 5000.");
        if (scheduledFor < DateTime.UtcNow.AddMinutes(-10))
            throw new HubException("Scheduled time can't be in the past.");

        var room = new MehfilRoom
        {
            HostUserId    = meId,
            HostUsername  = meName,
            TemplateKind  = templateKind,
            Title         = title.Trim(),
            Description   = (description ?? "").Trim(),
            ScheduledFor  = scheduledFor,
            MaxAudience   = maxAudience,
            Status        = "scheduled",
        };
        var saved = await _mongo.InsertMehfilRoomAsync(room);
        return ToCardDto(saved);
    }

    public async Task<object> CancelRoom(string roomId)
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var room = await _mongo.GetMehfilRoomByIdAsync(roomId)
            ?? throw new HubException("Mehfil not found.");
        if (room.HostUserId != meId) throw new HubException("Only the host can cancel.");
        if (room.Status != "scheduled") throw new HubException("Already started — use End instead.");
        await _mongo.UpdateMehfilRoomStatusAsync(roomId, "cancelled");
        return new { ok = true };
    }

    public async Task<object> StartRoom(string roomId)
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var room = await _mongo.GetMehfilRoomByIdAsync(roomId)
            ?? throw new HubException("Mehfil not found.");
        if (room.HostUserId != meId) throw new HubException("Only the host can start.");
        if (room.Status != "scheduled") throw new HubException("Mehfil isn't in a startable state.");
        await _mongo.UpdateMehfilRoomStatusAsync(roomId, "live", setStartedAt: true);
        var fresh = await _mongo.GetMehfilRoomByIdAsync(roomId);
        await _hubCtx.Clients.Group(RoomGroup(roomId)).SendAsync("RoomStarted", ToCardDto(fresh!));
        return ToCardDto(fresh!);
    }

    public async Task<object> EndRoom(string roomId)
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var room = await _mongo.GetMehfilRoomByIdAsync(roomId)
            ?? throw new HubException("Mehfil not found.");
        if (room.HostUserId != meId) throw new HubException("Only the host can end.");
        if (room.Status != "live") throw new HubException("Mehfil isn't live.");
        await _mongo.UpdateMehfilRoomStatusAsync(roomId, "ended", setEndedAt: true);
        await _voice.ClearAsync(roomId);   // voice stage closes with the room
        var fresh = await _mongo.GetMehfilRoomByIdAsync(roomId);
        await _hubCtx.Clients.Group(RoomGroup(roomId)).SendAsync("RoomEnded", ToCardDto(fresh!));
        return ToCardDto(fresh!);
    }

    // ─── Voice Room stage (many speakers, host-capped) ──────────

    private async Task<(MehfilRoom room, string meId, string meName, bool isHost)> VoiceRoomAsync(string roomId)
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var meName = JwtService.GetUsername(Context.User!);
        var room = await _mongo.GetMehfilRoomByIdAsync(roomId)
            ?? throw new HubException("Mehfil not found.");
        if (room.TemplateKind != "podcast") throw new HubException("This room has no voice stage.");
        if (room.Status != "live") throw new HubException("The voice stage opens when the room is live.");
        return (room, meId, meName, room.HostUserId == meId);
    }

    private static object VoiceStateDto(ChatVerse.API.Services.Mehfil.VoiceStage s, MehfilRoom room) => new
    {
        roomId     = room.Id,
        speakerCap = s.SpeakerCap,
        maxCap     = ChatVerse.API.Services.Mehfil.VoiceStageService.MaxCap,
        host       = new { userId = room.HostUserId, username = room.HostUsername },
        speakers   = s.Speakers.Select(x => new { x.UserId, x.Username, x.Since }),
        hands      = s.Hands.OrderBy(h => h.RaisedAt).Select(h => new { h.UserId, h.Username, h.RaisedAt }),
    };

    private async Task BroadcastVoiceAsync(MehfilRoom room)
    {
        var s = await _voice.GetOrCreateAsync(room.Id!);
        await _hubCtx.Clients.Group(RoomGroup(room.Id!)).SendAsync("VoiceStateChanged", VoiceStateDto(s, room));
    }

    /// <summary>LiveKit credentials + stage state. Host and approved
    /// speakers may publish; everyone else listens.</summary>
    public async Task<object> JoinVoice(string roomId)
    {
        var (room, meId, meName, isHost) = await VoiceRoomAsync(roomId);
        var s = await _voice.GetOrCreateAsync(roomId);
        await Groups.AddToGroupAsync(Context.ConnectionId, RoomGroup(roomId));
        VoiceConnectionRooms.GetOrAdd(Context.ConnectionId, _ => new()).TryAdd(roomId, 0);
        var canPublish = isHost || s.Speakers.Any(x => x.UserId == meId);
        var lk = ChatVerse.API.Services.Mehfil.VoiceStageService.LiveKitRoom(roomId);
        await _liveKit.CreateRoomAsync(lk, emptyTimeoutSeconds: 600, maxParticipants: Math.Max(room.MaxAudience + 10, 50));
        return new
        {
            livekit = new
            {
                roomName  = lk,
                serverUrl = _liveKit.GetServerUrl(),
                token     = _liveKit.GenerateToken(lk, meId, meName, canPublish, canSubscribe: true),
                canPublish,
            },
            state = VoiceStateDto(s, room),
        };
    }

    public async Task<object> RaiseHand(string roomId)
    {
        var (room, meId, meName, isHost) = await VoiceRoomAsync(roomId);
        if (isHost) throw new HubException("You're the host — you're already on stage.");
        await _voice.RaiseHandAsync(roomId, meId, meName);
        await BroadcastVoiceAsync(room);
        return new { ok = true };
    }

    public async Task<object> LowerHand(string roomId)
    {
        var (room, meId, _, _) = await VoiceRoomAsync(roomId);
        await _voice.LowerHandAsync(roomId, meId);
        await BroadcastVoiceAsync(room);
        return new { ok = true };
    }

    /// <summary>Host lets someone speak. Fails when the stage is full.</summary>
    public async Task<object> ApproveSpeaker(string roomId, string userId)
    {
        var (room, _, _, isHost) = await VoiceRoomAsync(roomId);
        if (!isHost) throw new HubException("Only the host can bring people on stage.");
        var s = await _voice.GetOrCreateAsync(roomId);
        var username = s.Hands.FirstOrDefault(h => h.UserId == userId)?.Username
            ?? throw new HubException("That person hasn't raised their hand.");
        if (!await _voice.TryAddSpeakerAsync(roomId, userId, username))
            throw new HubException($"Stage is full ({s.SpeakerCap} speakers). Remove someone or raise the limit.");
        await _liveKit.SetCanPublishAsync(ChatVerse.API.Services.Mehfil.VoiceStageService.LiveKitRoom(roomId), userId, true);
        await _hubCtx.Clients.User(userId).SendAsync("VoiceRoleChanged", new { roomId, speaker = true });
        await BroadcastVoiceAsync(room);
        return new { ok = true };
    }

    /// <summary>Host takes someone off stage, or a speaker steps down.</summary>
    public async Task<object> RemoveSpeaker(string roomId, string userId)
    {
        var (room, meId, _, isHost) = await VoiceRoomAsync(roomId);
        if (!isHost && userId != meId) throw new HubException("Only the host can remove other speakers.");
        await _voice.RemoveSpeakerAsync(roomId, userId);
        // Revoking publish makes LiveKit unpublish their mic right away.
        await _liveKit.SetCanPublishAsync(ChatVerse.API.Services.Mehfil.VoiceStageService.LiveKitRoom(roomId), userId, false);
        await _hubCtx.Clients.User(userId).SendAsync("VoiceRoleChanged", new { roomId, speaker = false });
        await BroadcastVoiceAsync(room);
        return new { ok = true };
    }

    /// <summary>Host sets how many people may talk at once (1–40, default 6).</summary>
    public async Task<object> SetSpeakerCap(string roomId, int cap)
    {
        var (room, _, _, isHost) = await VoiceRoomAsync(roomId);
        if (!isHost) throw new HubException("Only the host can change the speaker limit.");
        if (cap < 1 || cap > ChatVerse.API.Services.Mehfil.VoiceStageService.MaxCap)
            throw new HubException($"Speaker limit must be 1–{ChatVerse.API.Services.Mehfil.VoiceStageService.MaxCap}.");
        await _voice.SetCapAsync(roomId, cap);
        await BroadcastVoiceAsync(room);
        return new { ok = true, cap };
    }

    // ─── Audience actions ──────────────────────────────────────

    public async Task<object> JoinRoom(string roomId)
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var meName = JwtService.GetUsername(Context.User!);
        var room = await _mongo.GetMehfilRoomByIdAsync(roomId)
            ?? throw new HubException("Mehfil not found.");
        if (room.Status != "live") throw new HubException("Mehfil isn't live.");
        if (room.CurrentAudienceCount >= room.MaxAudience)
            throw new HubException("Audience cap reached.");

        await _mongo.JoinMehfilRoomAsync(roomId, meId, meName);
        await Groups.AddToGroupAsync(Context.ConnectionId, RoomGroup(roomId));
        ConnectionRooms.GetOrAdd(Context.ConnectionId, _ => new()).TryAdd(roomId, 0);

        var fresh = await _mongo.GetMehfilRoomByIdAsync(roomId);
        await _hubCtx.Clients.Group(RoomGroup(roomId)).SendAsync("RoomAudience", new
        {
            roomId,
            currentAudienceCount = fresh?.CurrentAudienceCount ?? 0,
        });
        return ToCardDto(fresh!);
    }

    /// <summary>Closing a room you only looked at (never joined): stop its
    /// live events reaching this tab. A joined room is left via LeaveRoom.</summary>
    public async Task<object> UnwatchRoom(string roomId)
    {
        if (ConnectionRooms.TryGetValue(Context.ConnectionId, out var inRooms) && inRooms.ContainsKey(roomId))
            return new { ok = true };
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, RoomGroup(roomId));
        return new { ok = true };
    }

    public async Task<object> LeaveRoom(string roomId)
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        await _mongo.LeaveMehfilRoomAsync(roomId, meId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, RoomGroup(roomId));
        if (ConnectionRooms.TryGetValue(Context.ConnectionId, out var joined)) joined.TryRemove(roomId, out _);
        var fresh = await _mongo.GetMehfilRoomByIdAsync(roomId);
        if (fresh is not null)
        {
            await _hubCtx.Clients.Group(RoomGroup(roomId)).SendAsync("RoomAudience", new
            {
                roomId,
                currentAudienceCount = fresh.CurrentAudienceCount,
            });
        }
        return new { ok = true };
    }

    public async Task<object> SendMessage(string roomId, string content)
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var meName = JwtService.GetUsername(Context.User!);
        var room = await _mongo.GetMehfilRoomByIdAsync(roomId)
            ?? throw new HubException("Mehfil not found.");
        if (room.Status != "live") throw new HubException("Mehfil isn't live.");

        if (string.IsNullOrWhiteSpace(content))
            throw new HubException("Message can't be empty.");
        if (content.Length > MongoService.MehfilMessageMaxChars)
            throw new HubException($"Keep it under {MongoService.MehfilMessageMaxChars} chars.");

        // Mehfil rooms are listed publicly in Discover → public surface
        // in ModerationPolicy.
        if (!await _chatModerator.AllowAsync(meId, content.Trim(), $"mehfil:{roomId}", isPrivate: false, Context.ConnectionAborted))
            throw new HubException("Message removed by moderation.");

        var msg = new MehfilMessage
        {
            RoomId         = roomId,
            SenderUserId   = meId,
            SenderUsername = meName,
            IsHost         = room.HostUserId == meId,
            Content        = content.Trim(),
        };
        var saved = await _mongo.InsertMehfilMessageAsync(msg);
        // You're talking in the room, so you hear the replies too.
        await Groups.AddToGroupAsync(Context.ConnectionId, RoomGroup(roomId));
        // Broadcast a viewer-neutral copy (each client works out "mine" from
        // senderUserId). It used to carry the SENDER's view, so everyone saw
        // other people's new messages as their own until they reloaded.
        await _hubCtx.Clients.Group(RoomGroup(roomId)).SendAsync("RoomMessage", ToMessageDto(saved, ""));
        return ToMessageDto(saved, meId);
    }

    public async Task<object> Tip(string roomId, string giftType)
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var meName = JwtService.GetUsername(Context.User!);
        var room = await _mongo.GetMehfilRoomByIdAsync(roomId)
            ?? throw new HubException("Mehfil not found.");
        if (room.Status != "live") throw new HubException("Tips only during live shows.");
        if (room.HostUserId == meId) throw new HubException("Host can't tip themselves.");
        if (!MongoService.MehfilGifts.TryGetValue(giftType, out var amount))
            throw new HubException("Unknown gift.");

        // ── Real token settlement now that Phase 5 ledger exists. ──
        //    Debit sender → if they don\'t have enough tokens, the
        //    transfer fails before the tip row is written. Then credit
        //    host. If the credit half fails (very unlikely — the only
        //    way is a Mongo write error), TransferAsync auto-rolls
        //    back the debit via a refund ledger row.
        var (transferOk, transferErr) = await _tokens.TransferAsync(
            fromUserId:   meId,
            toUserId:     room.HostUserId,
            amount:       amount,
            debitReason:  TokenReasons.TipSent,
            creditReason: TokenReasons.TipReceived,
            note:         $"mehfil:{giftType}:{roomId}");
        if (!transferOk)
            throw new HubException(transferErr ?? "Couldn\'t complete the tip.");

        var tip = new MehfilTip
        {
            RoomId          = roomId,
            SenderUserId    = meId,
            SenderUsername  = meName,
            RecipientUserId = room.HostUserId,
            GiftType        = giftType,
        };
        var saved = await _mongo.InsertMehfilTipAsync(tip);
        var fresh = await _mongo.GetMehfilRoomByIdAsync(roomId);

        await _hubCtx.Clients.Group(RoomGroup(roomId)).SendAsync("RoomTip", new
        {
            roomId,
            senderUsername = saved.SenderUsername,
            giftType       = saved.GiftType,
            tokenAmount    = saved.TokenAmount,
            totalTipsTokens = fresh?.TotalTipsTokens ?? 0,
        });
        return new
        {
            id           = saved.Id,
            giftType     = saved.GiftType,
            tokenAmount  = saved.TokenAmount,
        };
    }

    // ─── DTO shaping ───────────────────────────────────────────

    private static object ToCardDto(MehfilRoom r) => new
    {
        id            = r.Id,
        title         = r.Title,
        description   = r.Description,
        templateKind  = r.TemplateKind,
        hostUsername  = r.HostUsername,
        scheduledFor  = r.ScheduledFor,
        startedAt     = r.StartedAt,
        endedAt       = r.EndedAt,
        status        = r.Status,
        maxAudience   = r.MaxAudience,
        currentAudienceCount = r.CurrentAudienceCount,
        totalAttendeesCount  = r.TotalAttendeesCount,
        totalTipsTokens      = r.TotalTipsTokens,
    };

    private static object ToMessageDto(MehfilMessage m, string viewerId) => new
    {
        id             = m.Id,
        roomId         = m.RoomId,
        senderUserId   = m.SenderUserId,
        senderUsername = m.SenderUsername,
        isHost         = m.IsHost,
        mine           = m.SenderUserId == viewerId,
        content        = m.Content,
        createdAt      = m.CreatedAt,
    };
}
