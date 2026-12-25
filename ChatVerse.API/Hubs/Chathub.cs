using ChatVerse.API.Extensions;
using ChatVerse.API.Models.Games;
using ChatVerse.API.Services;
using ChatVerse.Domain.Constants;
using ChatVerse.Domain.Entities;
using ChatVerse.Infrastructure.ExternalServices.OpenAI;
using ChatVerse.Infrastructure.ExternalServices.Spotify;
using ChatVerse.Infrastructure.Persistence.MongoDB;
using ChatVerse.Infrastructure.Persistence.PostgreSQL;
using ChatVerse.Infrastructure.Persistence.Redis;
using ChatVerse.Infrastructure.Services.UserState;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChatVerse.API.Hubs;

[Authorize]
public class ChatHub : Hub
{
    private readonly MongoService _mongo;
    private readonly RedisService _redis;
    private readonly PostgresProcService _postgres;
    private readonly ModerationOrchestrator _moderation;
    private readonly UserStateService _userState;
    private readonly SpotifyOEmbedService _spotifyOEmbed;
    private readonly ILogger<ChatHub> _logger;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ChatVerse.API.Moderation.ModerationPolicy _policy;

    public ChatHub(
        MongoService mongo,
        RedisService redis,
        PostgresProcService postgres,
        ModerationOrchestrator moderation,
        UserStateService userState,
        SpotifyOEmbedService spotifyOEmbed,
        ILogger<ChatHub> logger,
        IServiceScopeFactory scopeFactory,
        ChatVerse.API.Moderation.ModerationPolicy policy)
    {
        _mongo = mongo;
        _redis = redis;
        _postgres = postgres;
        _moderation = moderation;
        _userState = userState;
        _spotifyOEmbed = spotifyOEmbed;
        _logger = logger;
        _scopeFactory = scopeFactory;
        _policy = policy;
    }

    // ============================================================
    //  OnConnectedAsync
    // ============================================================
    public override async Task OnConnectedAsync()
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var username = JwtService.GetUsername(Context.User!);
        await _redis.SetUserOnlineAsync(userId);
        _logger.LogInformation("User {Username} connected [{ConnectionId}]",
            username, Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    // ============================================================
    //  OnDisconnectedAsync
    // ============================================================
    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var username = JwtService.GetUsername(Context.User!);

        // Distributed cleanup — works across multiple API instances.
        // Replaces the static ConcurrentQueue that broke under horizontal scale.
        await _redis.RemoveFromChatMatchQueueAsync(userId);
        await _redis.SetUserOfflineAsync(userId);

        var roomSlug = await _redis.GetStringAsync($"conn:room:{Context.ConnectionId}");
        if (roomSlug != null)
        {
            await _redis.DecrementRoomCountAsync(roomSlug);
            await _redis.LeaveRoomPresenceAsync(roomSlug, userId);
            await _redis.DeleteKeyAsync($"conn:room:{Context.ConnectionId}");
            await Clients.Group(roomSlug).SendAsync("UserLeft", new
            {
                userId,
                username,
                activeCount = await _redis.GetRoomActiveCountAsync(roomSlug)
            });
        }

        // Theater cleanup — same shape as chat-room cleanup. Without
        // this an abandoned tab leaves a presence entry forever and
        // the room never auto-closes.
        var theaterRoom = await _redis.GetStringAsync(TheaterConnRoomKey(Context.ConnectionId));
        if (theaterRoom != null)
        {
            await _redis.LeaveRoomPresenceAsync(TheaterPresenceSlug(theaterRoom), userId);
            await _redis.DeleteKeyAsync(TheaterConnRoomKey(Context.ConnectionId));
            await Clients.Group(TheaterGroupFor(theaterRoom)).SendAsync("TheaterParticipantsChanged", new
            {
                leftUserId = userId,
                leftUsername = username,
                at = DateTime.UtcNow,
            });
            var remaining = await _redis.GetRoomOnlineCountAsync(TheaterPresenceSlug(theaterRoom));
            if (remaining <= 0) await CleanupTheaterRoomAsync(theaterRoom);
        }

        _logger.LogInformation("User {Username} disconnected", username);
        await base.OnDisconnectedAsync(exception);
    }

    // ============================================================
    //  JoinRoom
    // ============================================================
    public async Task JoinRoom(string roomSlug)
    {
        var userGuid = JwtService.GetUserId(Context.User!);
        var userId = userGuid.ToString();
        var username = JwtService.GetUsername(Context.User!);

        // Fresh trust + age — picks up bans / verifications within cache
        // TTL (~30s) instead of waiting for the 24h JWT to expire.
        var trustScore = await _userState.GetTrustScoreAsync(userGuid);
        var ageVerified = await _userState.GetAgeVerifiedAsync(userGuid);

        var room = await _mongo.GetRoomBySlugAsync(roomSlug);
        // A closed (deleted) room used to stay joinable by slug.
        if (room == null || !room.IsActive)
        {
            await Clients.Caller.SendAsync("Error", "Room not found");
            return;
        }

        if (room.Category == "18plus" && !ageVerified)
        {
            await Clients.Caller.SendAsync("Error", "Age verification required for this room");
            return;
        }

        // User-created rooms: only the creator and people they approved.
        var access = await RoomAccess.GetStatusAsync(_mongo, _redis, room, userId, username);
        if (!RoomAccess.CanEnter(access))
        {
            await Clients.Caller.SendAsync("RoomAccessDenied", new { roomSlug, status = access });
            return;
        }

        if (trustScore < TrustBands.NewMax)
        {
            await Clients.Caller.SendAsync("Error", "Your trust score is too low to join rooms");
            return;
        }

        var (isBanned, _, _) = await _postgres.CheckRoomBanAsync(Guid.Parse(userId), roomSlug);
        if (isBanned)
        {
            await Clients.Caller.SendAsync("Error", "You are banned from this room");
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, roomSlug);
        await _redis.SetStringAsync($"conn:room:{Context.ConnectionId}", roomSlug, TimeSpan.FromHours(24));
        await _redis.IncrementRoomCountAsync(roomSlug);
        // Set-based presence dedups across multiple tabs from the same user.
        // The legacy counter above is kept for backward compat with anything
        // still polling RoomActiveCount.
        await _redis.JoinRoomPresenceAsync(roomSlug, userId);

        var messages = await _mongo.GetRoomMessagesAsync(roomSlug, 0, 50);
        await Clients.Caller.SendAsync("RoomHistory", new
        {
            roomSlug,
            messages = messages.Select(MapMessage)
        });

        await Clients.OthersInGroup(roomSlug).SendAsync("UserJoined", new
        {
            userId,
            username,
            activeCount = await _redis.GetRoomActiveCountAsync(roomSlug)
        });

        _logger.LogInformation("User {Username} joined room {Room}", username, roomSlug);
    }

    // ============================================================
    //  LeaveRoom
    // ============================================================
    public async Task LeaveRoom(string roomSlug)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var username = JwtService.GetUsername(Context.User!);

        await Groups.RemoveFromGroupAsync(Context.ConnectionId, roomSlug);
        await _redis.DecrementRoomCountAsync(roomSlug);
        await _redis.DeleteKeyAsync($"conn:room:{Context.ConnectionId}");
        await _redis.LeaveRoomPresenceAsync(roomSlug, userId);

        await Clients.OthersInGroup(roomSlug).SendAsync("UserLeft", new
        {
            userId,
            username,
            activeCount = await _redis.GetRoomActiveCountAsync(roomSlug)
        });
    }

    // ============================================================
    //  SendMessage (Updated with Ephemeral Image / Type support)
    // ============================================================
    public async Task SendMessage(string roomSlug, string content, string type = "text", string? mediaUrl = null, string? replyToId = null)
    {
        var userGuid = JwtService.GetUserId(Context.User!);
        var userId = userGuid.ToString();
        var username = JwtService.GetUsername(Context.User!);

        // Fresh trust score — penalised users can't keep posting just
        // because their JWT is still warm.
        var trustScore = await _userState.GetTrustScoreAsync(userGuid);

        // Posting needs the same right as entering: SendMessage never checked
        // the room at all, so anyone could post into a private room (or a
        // closed one) just by knowing its slug.
        var targetRoom = await _mongo.GetRoomBySlugAsync(roomSlug);
        if (targetRoom == null || !targetRoom.IsActive)
        {
            await Clients.Caller.SendAsync("Error", "Room not found");
            return;
        }
        if (!RoomAccess.CanEnter(await RoomAccess.GetStatusAsync(_mongo, _redis, targetRoom, userId, username)))
        {
            await Clients.Caller.SendAsync("RoomAccessDenied", new { roomSlug, status = "none" });
            return;
        }

        // ── 1. EPHEMERAL IMAGE (VANISH MODE) LOGIC ──
        if (type == "ephemeral_image")
        {
            // Trust gate — keeps brand-new / penalised accounts out of the
            // vanish path entirely. One of the easier abuse vectors to seal.
            if (trustScore < EphemeralImage.MinTrustScore)
            {
                await Clients.Caller.SendAsync("Error",
                    "Your trust score is too low to send ephemeral images.");
                return;
            }

            // Defence-in-depth payload guard. SignalR already caps the
            // transport message, but base64 data URLs blow up fast and
            // this is the cleanest place to reject oversized uploads.
            if (!string.IsNullOrEmpty(mediaUrl) && mediaUrl.Length > EphemeralImage.MaxBase64Bytes)
            {
                await Clients.Caller.SendAsync("Error", "Image too large.");
                return;
            }

            var tempMsgId = Guid.NewGuid().ToString("N")[..12];

            // Server NEVER trusts a client-supplied moderation status.
            // Until vision moderation is wired up, we broadcast as
            // "pending" so clients can blur/queue rather than treating
            // an attacker-set "clean" flag as the truth.
            await Clients.Group(roomSlug).SendAsync("ReceiveMessage", new
            {
                id = tempMsgId,
                roomId = roomSlug,
                senderId = userId,
                senderName = username,
                senderAvatar = (string?)null,
                content = content ?? "sent a photo",
                type = type,
                mediaUrl = mediaUrl,
                replyTo = replyToId,
                reactions = new Dictionary<string, List<string>>(),
                modStatus = "pending",
                createdAt = DateTime.UtcNow
            });

            // Audit trail — image bytes stay ephemeral but we keep the
            // who/where/when so abuse reports can be correlated even
            // after the photo has vanished from the room.
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var mongo = scope.ServiceProvider.GetRequiredService<MongoService>();
                    await mongo.InsertModerationLogAsync(new ModerationLog
                    {
                        // ObjectId required by the moderation_logs schema —
                        // ephemeral messages don't have one, so we mint one.
                        MessageId = MongoDB.Bson.ObjectId.GenerateNewId().ToString(),
                        RoomId = roomSlug,
                        SenderId = userId,
                        OriginalContent = $"[ephemeral_image: {content ?? "(no caption)"}]",
                        Action = "pending",
                        Source = "audit_ephemeral",
                        CreatedAt = DateTime.UtcNow
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Ephemeral audit log failed");
                }
            });

            _logger.LogInformation("Ephemeral image sent by {Username} in {Room}", username, roomSlug);
            return;
        }

        // ── 2. NORMAL TEXT MESSAGE LOGIC ──
        if (string.IsNullOrWhiteSpace(content) || content.Length > 2000)
        {
            await Clients.Caller.SendAsync("Error", "Invalid message content");
            return;
        }

        // Server-side Spotify link detection. If the message body contains
        // a recognisable open.spotify.com / spotify: URL we attach a ready-
        // to-iframe embed URL to the persisted message. The frontend just
        // renders `message.spotify.embedUrl` in an iframe when present.
        var spotifyEmbed = SpotifyLinkExtractor.Extract(content);
        // Best-effort oEmbed enrichment so the panel shows a real title
        // + cover instead of generic "Spotify track". Cache hits in
        // SpotifyOEmbedService make this nearly free on repeat shares.
        if (spotifyEmbed != null)
        {
            var (title, thumb) = await _spotifyOEmbed.FetchAsync(spotifyEmbed.WebUrl);
            spotifyEmbed.Title = title;
            spotifyEmbed.ThumbnailUrl = thumb;
        }

        // Moderation policy: public rooms are moderated, private
        // (invite-only) rooms are not — see Moderation/ModerationPolicy.cs.
        // Unknown room → treat as public (the safer default).
        var roomForPolicy = await _mongo.GetRoomBySlugAsync(roomSlug);
        var moderate = _policy.ModerateChatText(isPrivate: roomForPolicy?.IsPrivate == true);

        var message = new Message
        {
            RoomId = roomSlug,
            SenderId = userId,
            SenderName = username,
            SenderTrustScore = trustScore,
            Content = content.Trim(),
            Type = type,
            MediaUrl = mediaUrl,
            ReplyTo = replyToId,
            // Not moderated → final status right away (nothing would ever
            // flip a "pending" row to clean).
            Moderation = new MessageModeration { Status = moderate ? "pending" : "clean" },
            Spotify = spotifyEmbed,
            CreatedAt = DateTime.UtcNow
        };

        var saved = await _mongo.InsertMessageAsync(message);
        await _mongo.IncrementRoomMessageCountAsync(roomSlug);

        // Broadcast immediately
        await Clients.Group(roomSlug).SendAsync("ReceiveMessage", MapMessage(saved));

        // Mark active day
        try { await _postgres.MarkUserActiveDayAsync(Guid.Parse(userId)); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to mark active day"); }

        // Moderation + trust warning — all in background with fresh scope
        var callerClient = Clients.Caller;
        var roomClients = Clients.Group(roomSlug);
        var userIdParsed = Guid.Parse(userId);
        var messageId = saved.Id!;

        if (!moderate)
        {
            _logger.LogInformation("Message sent by {Username} in {Room} (private room — not moderated)", username, roomSlug);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // Step 1: Moderate Text
                await _moderation.ModerateMessageAsync(
                    messageId: messageId,
                    roomId: roomSlug,
                    senderId: userId,
                    content: content,
                    roomClients: roomClients
                );

                // Step 2: Trust score warning — fresh scope, fresh cached score
                using var scope = _scopeFactory.CreateScope();
                var scopedUserState = scope.ServiceProvider
                    .GetRequiredService<UserStateService>();

                var newScore = await scopedUserState.GetTrustScoreAsync(userIdParsed);
                if (newScore <= 60)
                {
                    var band = newScore <= 20 ? "New" :
                               newScore <= 40 ? "Restricted" :
                               newScore <= 70 ? "Normal" :
                               newScore <= 90 ? "Trusted" : "Elite";

                    await callerClient.SendAsync("TrustWarning", new { score = newScore, band });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Moderation task failed for message {Id}", messageId);
            }
        });

        _logger.LogInformation("Message sent by {Username} in {Room}", username, roomSlug);
    }

    // ============================================================
    //  SendTyping
    // ============================================================
    public async Task SendTyping(string roomSlug)
    {
        var username = JwtService.GetUsername(Context.User!);
        await Clients.OthersInGroup(roomSlug).SendAsync("UserTyping", new { username });
    }

    // ============================================================
    //  ReactToMessage
    // ============================================================
    public async Task ReactToMessage(string roomSlug, string messageId, string emoji)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();

        // Persist the toggle so reactions survive a reload and the Music
        // Lounge panel can show counts that match the chat bubble. Toggle
        // semantics match Slack/Discord — second click from the same user
        // removes their reaction.
        Dictionary<string, List<string>> updated;
        try
        {
            updated = await _mongo.ToggleReactionAsync(messageId, emoji, userId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Persist reaction failed — broadcasting transient state");
            updated = new Dictionary<string, List<string>> { [emoji] = new() { userId } };
        }

        // Broadcast the authoritative server state so every client renders
        // the same counts. Older clients that only listen for the legacy
        // single-user payload still get the messageId+emoji+userId fields.
        await Clients.Group(roomSlug).SendAsync("MessageReaction", new
        {
            messageId,
            emoji,
            userId,
            reactions = updated,
        });
    }

    // ============================================================
    //  DIRECT MESSAGES (DMs)
    //  Realtime path — persistence + moderation are kicked off here.
    //  The REST DmsController is a fallback for cold loads / non-hub
    //  clients. Both routes converge on the same MongoDB collection
    //  and emit the same "ReceiveDm" payload.
    // ============================================================

    public async Task SendDm(string recipientId, string content)
    {
        if (JwtService.GetIsGuest(Context.User!))
        {
            await Clients.Caller.SendAsync("Error", "DMs require a registered account");
            return;
        }
        if (string.IsNullOrWhiteSpace(content) || content.Length > 2000)
        {
            await Clients.Caller.SendAsync("Error", "Invalid DM content");
            return;
        }
        if (!Guid.TryParse(recipientId, out _))
        {
            await Clients.Caller.SendAsync("Error", "Invalid recipient");
            return;
        }

        var senderId = JwtService.GetUserId(Context.User!).ToString();
        var senderName = JwtService.GetUsername(Context.User!);
        if (senderId == recipientId)
        {
            await Clients.Caller.SendAsync("Error", "You can't DM yourself");
            return;
        }

        // Blocking promises "they can't call or DM you anymore" — enforce
        // it here (calls already checked, DMs didn't). Either direction
        // blocks; the message stays neutral so it doesn't reveal who
        // blocked whom.
        if (await _mongo.IsBlockedAsync(recipientId, senderId) ||
            await _mongo.IsBlockedAsync(senderId, recipientId))
        {
            await Clients.Caller.SendAsync("Error", "You can't message this user.");
            return;
        }
        // Guests (who can't open DMs), banned users and made-up ids can't
        // receive — those messages used to be stored and go nowhere.
        if (!await _postgres.IsActiveRegisteredUserAsync(Guid.Parse(recipientId)))
        {
            await Clients.Caller.SendAsync("Error", "You can't message this user.");
            return;
        }

        var convId = Infrastructure.Persistence.MongoDB.MongoService.ConversationIdFor(senderId, recipientId);

        // Mirror room messages: detect Spotify links server-side so DM
        // payloads and history both carry a ready-to-iframe embed URL.
        var dmSpotify = SpotifyLinkExtractor.Extract(content);
        if (dmSpotify != null)
        {
            var (title, thumb) = await _spotifyOEmbed.FetchAsync(dmSpotify.WebUrl);
            dmSpotify.Title = title;
            dmSpotify.ThumbnailUrl = thumb;
        }

        var dm = new DmMessage
        {
            ConversationId = convId,
            SenderId       = senderId,
            SenderName     = senderName,
            RecipientId    = recipientId,
            Content        = content.Trim(),
            Type           = "text",
            Spotify        = dmSpotify,
            CreatedAt      = DateTime.UtcNow,
        };

        var saved = await _mongo.InsertDmAsync(dm);

        var payload = new
        {
            id            = saved.Id,
            conversationId = saved.ConversationId,
            senderId      = saved.SenderId,
            senderName    = saved.SenderName,
            recipientId   = saved.RecipientId,
            content       = saved.Content,
            type          = saved.Type,
            spotify       = saved.Spotify == null ? null : new
            {
                kind      = saved.Spotify.Kind,
                spotifyId = saved.Spotify.SpotifyId,
                embedUrl  = saved.Spotify.EmbedUrl,
                webUrl    = saved.Spotify.WebUrl,
                title     = saved.Spotify.Title,
                thumbnailUrl = saved.Spotify.ThumbnailUrl,
            },
            createdAt     = saved.CreatedAt,
        };

        // Send to both ends — the sender sees their own message echoed
        // back so the UI stays simple (single render path for incoming
        // and outgoing messages).
        await Clients.Users(new[] { senderId, recipientId }).SendAsync("ReceiveDm", payload);

        // DMs are private conversations → "PrivateChat" surface in
        // ModerationPolicy (off by default; Moderation__PrivateChat__AiText).
        if (!_policy.ModerateChatText(isPrivate: true)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var moderation = scope.ServiceProvider
                    .GetRequiredService<Infrastructure.ExternalServices.OpenAI.ModerationOrchestrator>();
                await moderation.ModerateMessageAsync(
                    messageId: saved.Id ?? "",
                    roomId: convId,
                    senderId: senderId,
                    content: content,
                    roomClients: Clients.Users(new[] { senderId, recipientId })
                );
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "DM moderation failed for {Id}", saved.Id);
            }
        });
    }

    /// <summary>Lightweight typing indicator for a 1-to-1 thread.</summary>
    public async Task SendDmTyping(string recipientId)
    {
        if (!Guid.TryParse(recipientId, out _)) return;
        var senderId = JwtService.GetUserId(Context.User!).ToString();
        var senderName = JwtService.GetUsername(Context.User!);
        var convId = Infrastructure.Persistence.MongoDB.MongoService.ConversationIdFor(senderId, recipientId);
        await Clients.User(recipientId).SendAsync("DmTyping", new
        {
            conversationId = convId,
            senderId,
            senderName,
        });
    }

    /// <summary>Mark conversation read + notify the other side.</summary>
    public async Task MarkDmRead(string otherUserId)
    {
        if (!Guid.TryParse(otherUserId, out _)) return;
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var convId = Infrastructure.Persistence.MongoDB.MongoService.ConversationIdFor(meId, otherUserId);
        var n = await _mongo.MarkDmConversationReadAsync(convId, meId);
        if (n > 0)
        {
            await Clients.User(otherUserId).SendAsync("DmRead", new
            {
                conversationId = convId,
                readerId = meId,
            });
        }
    }

    // ── 🎲 AUTO-MATCHING LOGIC ──

    // ── 🎲 AUTO-MATCHING LOGIC (सुधरा हुआ) ──
    public async Task StartAutoMatch()
    {
        var currentUserId = Context.UserIdentifier;
        if (string.IsNullOrEmpty(currentUserId)) return;

        // Optional trust gate (same rule as random GROUP calls): accounts
        // below the "restricted" band can't match strangers. Switched by
        // ModerationPolicy — Moderation__RandomVideo__TrustGate — and OFF
        // by default for now (product decision, Dec 2026).
        if (_policy.RandomVideoTrustGate && Guid.TryParse(currentUserId, out var currentGuid))
        {
            var trustScore = await _userState.GetTrustScoreAsync(currentGuid);
            if (trustScore < TrustBands.RestrictedMax)
            {
                await Clients.Caller.SendAsync("MatchRejected",
                    "Your trust score is too low for random video chat right now.");
                return;
            }
        }

        // अगर यूज़र पहले से Queue में है, तो उसे दोबारा मत डालो
        // Redis-backed match queue — safe across multiple API replicas.
        // Replaces the legacy static ConcurrentQueue which silently
        // failed to pair users that landed on different instances behind
        // a load balancer.
        if (await _redis.IsInChatMatchQueueAsync(currentUserId))
        {
            await Clients.Caller.SendAsync("WaitingForMatch");
            return;
        }

        // Take the first waiting person we're ALLOWED to meet: never someone
        // either of you blocked (they could be matched again and again), and
        // not the person you just skipped. Anyone passed over goes back to
        // the front of the queue in the same order.
        string? partnerUserId = null;
        var passedOver = new List<string>();
        for (var tries = 0; tries < 15; tries++)
        {
            var candidate = await _redis.DequeueForChatMatchAsync();
            if (candidate is null) break;
            if (candidate == currentUserId) continue;   // stale copy of myself
            if (await _mongo.IsBlockedAsync(currentUserId, candidate)
                || await _mongo.IsBlockedAsync(candidate, currentUserId)
                || await _redis.KeyExistsAsync(RecentPairKey(currentUserId, candidate)))
            {
                passedOver.Add(candidate);
                continue;
            }
            partnerUserId = candidate;
            break;
        }
        for (var i = passedOver.Count - 1; i >= 0; i--)
            await _redis.RequeueFrontForChatMatchAsync(passedOver[i]);

        if (partnerUserId != null)
        {
            var randomRoomId = Guid.NewGuid().ToString();

            // Register session participants so VideoHub partner lookups
            // resolve identically for chat-hub matches and the dedicated
            // video-hub flow.
            await _redis.SetStringAsync(
                $"video:session:{randomRoomId}",
                $"{currentUserId},{partnerUserId}",
                TimeSpan.FromHours(4));

            // Remember who is paired with whom so the signalling relays
            // below only forward between actual partners.
            await _redis.SetStringAsync(MatchPartnerKey(currentUserId), partnerUserId, MatchPairTtl);
            await _redis.SetStringAsync(MatchPartnerKey(partnerUserId), currentUserId, MatchPairTtl);

            await Clients.User(currentUserId).SendAsync("MatchFound", randomRoomId, partnerUserId, true);
            await Clients.User(partnerUserId).SendAsync("MatchFound", randomRoomId, currentUserId, false);
        }
        else
        {
            await _redis.EnqueueForChatMatchAsync(currentUserId);
            await Clients.Caller.SendAsync("WaitingForMatch");
        }
    }

    public async Task CancelMatch()
    {
        var currentUserId = Context.UserIdentifier;
        // ConcurrentQueue से रिमूव करने के लिए एक नई List बनाओ (सिर्फ cancellation के वक्त)
        if (!string.IsNullOrEmpty(currentUserId))
            await _redis.RemoveFromChatMatchQueueAsync(currentUserId);
        await Clients.Caller.SendAsync("MatchCancelled");
    }
    // ── 📞 WEBRTC SIGNALING METHODS ──

    // Pairing guard. These relays used to forward to ANY user id the
    // caller supplied, so anyone who knew a user's id (ids are visible in
    // rooms, DMs, game lobbies) could push fake offers at them or send
    // "PartnerLeft" and kill their random call. Now a relay only goes to
    // the partner the matchmaker actually paired you with.
    private static string MatchPartnerKey(string userId) => $"match:partner:{userId}";
    private static readonly TimeSpan MatchPairTtl = TimeSpan.FromHours(4);
    /// <summary>Set when a random call ends — for a short while the same two
    /// people aren't paired again ("Skip" kept landing on the same person).</summary>
    private static string RecentPairKey(string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? $"match:recent:{a}:{b}" : $"match:recent:{b}:{a}";
    private static readonly TimeSpan RecentPairTtl = TimeSpan.FromSeconds(90);

    private async Task<bool> IsMatchedWithAsync(string partnerId)
    {
        var me = Context.UserIdentifier;
        if (string.IsNullOrEmpty(me) || string.IsNullOrEmpty(partnerId)) return false;
        return await _redis.GetStringAsync(MatchPartnerKey(me)) == partnerId;
    }

    // 1. Offer भेजना
    public async Task SendWebRTCOffer(string partnerId, string sdp)
    {
        if (!await IsMatchedWithAsync(partnerId)) return;
        await Clients.User(partnerId).SendAsync("ReceiveOffer", Context.UserIdentifier, sdp);
    }

    // 2. Answer भेजना
    public async Task SendWebRTCAnswer(string partnerId, string sdp)
    {
        if (!await IsMatchedWithAsync(partnerId)) return;
        await Clients.User(partnerId).SendAsync("ReceiveAnswer", Context.UserIdentifier, sdp);
    }

    // 3. ICE Candidates (नेटवर्क का रास्ता) भेजना
    public async Task SendIceCandidate(string partnerId, string candidate)
    {
        if (!await IsMatchedWithAsync(partnerId)) return;
        await Clients.User(partnerId).SendAsync("ReceiveIceCandidate", Context.UserIdentifier, candidate);
    }

    // 4. जब कोई "Skip" या "Disconnect" दबाए
    public async Task EndMatch(string partnerId)
    {
        if (!await IsMatchedWithAsync(partnerId)) return;
        await _redis.SetStringAsync(RecentPairKey(Context.UserIdentifier!, partnerId), "1", RecentPairTtl);
        // Unpair both sides so a later relay can't reach the old partner.
        await _redis.DeleteKeyAsync(MatchPartnerKey(Context.UserIdentifier!));
        if (await _redis.GetStringAsync(MatchPartnerKey(partnerId)) == Context.UserIdentifier)
            await _redis.DeleteKeyAsync(MatchPartnerKey(partnerId));
        await Clients.User(partnerId).SendAsync("PartnerLeft");
    }

    // ============================================================
    //  LIVE VOICE CAPTIONS + TRANSLATION
    //
    //  Architecture (Phase A — captions only, no TTS):
    //   1. Each participant's browser runs Web Speech API locally to
    //      transcribe their OWN microphone — zero audio uploads.
    //   2. As soon as a phrase is recognised (interim or final), the
    //      speaker invokes BroadcastCaption(roomName, text, sourceLang, isFinal).
    //   3. We fan out "IncomingCaption" to everyone else in a SignalR
    //      group whose name mirrors the LiveKit room (the voice rooms
    //      live in LiveKit, but SignalR carries the side-channel text).
    //   4. Each receiver's frontend POSTs to /api/translate if the
    //      source language differs from their preferred language —
    //      with Redis caching, repeated phrases ("haan", "okay")
    //      translate exactly once across the whole platform.
    //
    //  Why a SignalR group instead of Clients.User(id) per listener?
    //   • A 4-person group call means 3 fanouts per phrase. Group
    //     send is a single server-side broadcast — much cheaper.
    //   • Participants come and go; group membership auto-cleans
    //     on disconnect, no manual bookkeeping.
    //
    //  The group naming is `caption:{liveKitRoomName}` so even if a
    //  user has multiple tabs in different rooms, captions stay
    //  scoped to the room they belong to.
    // ============================================================

    private static string CaptionGroupFor(string roomName) => $"caption:{roomName}";

    public async Task JoinCaptionRoom(string roomName)
    {
        if (string.IsNullOrWhiteSpace(roomName)) return;
        await Groups.AddToGroupAsync(Context.ConnectionId, CaptionGroupFor(roomName));
    }

    public async Task LeaveCaptionRoom(string roomName)
    {
        if (string.IsNullOrWhiteSpace(roomName)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, CaptionGroupFor(roomName));
    }

    /// <summary>
    /// Fire-and-forget broadcast of a transcribed phrase to every other
    /// participant in the same caption group. Sent as both interim and
    /// final passes so receivers can render a "typing-in-progress" line
    /// before the final replaces it.
    /// </summary>
    public async Task BroadcastCaption(string roomName, string text, string sourceLang, bool isFinal)
    {
        if (string.IsNullOrWhiteSpace(roomName) || string.IsNullOrWhiteSpace(text)) return;
        // Defensive cap — Web Speech occasionally returns a runaway
        // string when audio dropouts confuse the recogniser.
        if (text.Length > 1000) text = text[..1000];

        var speakerId = JwtService.GetUserId(Context.User!).ToString();
        var speakerName = JwtService.GetUsername(Context.User!);

        await Clients.GroupExcept(CaptionGroupFor(roomName), Context.ConnectionId)
            .SendAsync("IncomingCaption", new
            {
                speakerId,
                speakerName,
                text,
                sourceLang = string.IsNullOrWhiteSpace(sourceLang) ? "en" : sourceLang.ToLowerInvariant(),
                isFinal,
                at = DateTime.UtcNow,
            });
    }

    // ============================================================
    //  THEATER URL SYNC
    //
    //  Replaces the old screen-share theater. The host picks a URL
    //  (YouTube, Vimeo, Twitch, direct video, or any iframe-friendly
    //  source) and we broadcast it to everyone else in the same
    //  theater room. Each viewer loads the URL in their OWN iframe —
    //  no pixel streaming, no server-side browser, just URL fanout.
    //
    //  Late-joiner support: we also stash the latest URL in Redis
    //  keyed by `theater:url:{roomName}` (15 min TTL) so anyone who
    //  joins after the host already picked a video gets it on join.
    //
    //  Trust model: the theater room is private and invite-only. Per
    //  product spec, no moderation runs here — the host who picked
    //  the URL is responsible for whatever appears in the iframe.
    //  We DO keep the disclaimer banner on the client so users know.
    // ============================================================

    private static string TheaterGroupFor(string roomName) => $"theater:{roomName}";
    private static string TheaterStateCacheKey(string roomName) => $"theater:state:{roomName}";
    private static string TheaterCreatorCacheKey(string roomName) => $"theater:creator:{roomName}";
    private static string TheaterConnRoomKey(string connId) => $"theater:conn:{connId}";
    // Presence reuses the chat presence set machinery; we just namespace
    // the slug so theater participants never collide with chat-room ones.
    private static string TheaterPresenceSlug(string roomName) => $"theater:{roomName}";

    // Mode names the client + server agree on.
    //   "cobrowse"    → URL-sync iframe path (YouTube / direct video etc.)
    //   "screenshare" → LiveKit screen-share path (Netflix-style sites)
    private const string TheaterModeCobrowse = "cobrowse";
    private const string TheaterModeScreenShare = "screenshare";
    //   "ott"         → everyone opens the title on their OWN subscription
    //                   (Netflix / Prime …); the ChatVerse browser extension
    //                   keeps play / pause / seek in sync via the same
    //                   TheaterControlChanged events. The url is the title link.
    private const string TheaterModeOtt = "ott";

    // Hard cap — a theater room can't outlive 8 hours. Even if users
    // forget to close it, server expires the state automatically. The
    // TTL is renewed on every state broadcast so an active room won't
    // expire mid-session — only abandoned ones do.
    private static readonly TimeSpan TheaterMaxLifetime = TimeSpan.FromHours(8);

    public async Task JoinTheaterRoom(string roomName)
    {
        if (string.IsNullOrWhiteSpace(roomName)) return;

        var userId = JwtService.GetUserId(Context.User!).ToString();
        var username = JwtService.GetUsername(Context.User!);

        // Removed by the creator → straight back out.
        if (await _redis.KeyExistsAsync(Theater.BanKey(roomName, userId)))
        {
            await Clients.Caller.SendAsync("KickedFromTheater", new { roomName, byUsername = (string?)null, at = DateTime.UtcNow });
            return;
        }
        // Ended (or never created) rooms can't be revived by joining.
        var meta = await _redis.GetStringAsync(Theater.MetaKey(roomName));
        if (roomName.StartsWith(Theater.SlugPrefix) && string.IsNullOrEmpty(meta))
        {
            await Clients.Caller.SendAsync("TheaterEnded", new { reason = "not_found", byUsername = (string?)null, at = DateTime.UtcNow });
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, TheaterGroupFor(roomName));

        // ── Presence + creator tracking
        //   The creator is whoever CREATED the room (recorded at create
        //   time). It used to be "whoever's page connected first", so a
        //   guest opening the link before the host became the creator and
        //   could end the room or kick the host. The cache below is only a
        //   fallback for rooms without a creation record.
        var existingCreator = await _redis.GetStringAsync(TheaterCreatorCacheKey(roomName));
        if (string.IsNullOrEmpty(existingCreator) && string.IsNullOrEmpty(meta))
        {
            await _redis.SetStringAsync(TheaterCreatorCacheKey(roomName), $"{userId}|{username}", TheaterMaxLifetime);
        }

        // Per-connection cleanup hint so OnDisconnectedAsync can decrement
        // presence even without a graceful LeaveTheaterRoom.
        await _redis.SetStringAsync(TheaterConnRoomKey(Context.ConnectionId), roomName, TheaterMaxLifetime);
        await _redis.JoinRoomPresenceAsync(TheaterPresenceSlug(roomName), userId);

        // Notify the rest of the room about the new participant — used
        // by the manage drawer to update its list in real time.
        var creator = await GetTheaterCreatorAsync(roomName);
        await Clients.OthersInGroup(TheaterGroupFor(roomName)).SendAsync("TheaterParticipantsChanged", new
        {
            joinedUserId = userId,
            joinedUsername = username,
            at = DateTime.UtcNow,
        });

        // Replay the current state (if any) so a joiner sees whatever
        // mode + URL the host already picked, instead of dropping into
        // a blank room.
        var json = await _redis.GetStringAsync(TheaterStateCacheKey(roomName));
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var state = JsonSerializer.Deserialize<TheaterStateDto>(json);
                if (state != null)
                {
                    await Clients.Caller.SendAsync("TheaterStateChanged", new
                    {
                        mode = state.Mode,
                        url = state.Url,
                        hostId = (string?)null,
                        hostName = state.HostName,
                        creatorId = creator.userId,
                        creatorName = creator.username,
                        at = DateTime.UtcNow,
                        replay = true,
                    });
                }
            }
            catch
            {
                await _redis.DeleteKeyAsync(TheaterStateCacheKey(roomName));
            }
        }
        else
        {
            // Even with no media yet, send the creator info so the
            // joiner's UI knows who can run the manage controls.
            await Clients.Caller.SendAsync("TheaterStateChanged", new
            {
                mode = TheaterModeCobrowse,
                url = (string?)null,
                hostId = (string?)null,
                hostName = (string?)null,
                creatorId = creator.userId,
                creatorName = creator.username,
                at = DateTime.UtcNow,
                replay = true,
            });
        }
    }

    public async Task LeaveTheaterRoom(string roomName)
    {
        if (string.IsNullOrWhiteSpace(roomName)) return;
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var username = JwtService.GetUsername(Context.User!);

        await Groups.RemoveFromGroupAsync(Context.ConnectionId, TheaterGroupFor(roomName));
        await _redis.DeleteKeyAsync(TheaterConnRoomKey(Context.ConnectionId));
        await _redis.LeaveRoomPresenceAsync(TheaterPresenceSlug(roomName), userId);

        await Clients.Group(TheaterGroupFor(roomName)).SendAsync("TheaterParticipantsChanged", new
        {
            leftUserId = userId,
            leftUsername = username,
            at = DateTime.UtcNow,
        });

        // Auto-cleanup when nobody is left — frees the cache slot.
        var remaining = await _redis.GetRoomOnlineCountAsync(TheaterPresenceSlug(roomName));
        if (remaining <= 0)
        {
            await CleanupTheaterRoomAsync(roomName);
        }
    }

    /// <summary>
    /// Creator-only "End room". Broadcasts TheaterEnded → every viewer's
    /// client navigates them out → state cache cleared.
    /// </summary>
    public async Task EndTheaterRoom(string roomName, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(roomName)) return;
        var userId = JwtService.GetUserId(Context.User!).ToString();

        var creator = await GetTheaterCreatorAsync(roomName);
        if (string.IsNullOrEmpty(creator.userId) || creator.userId != userId)
        {
            await Clients.Caller.SendAsync("TheaterError", new { code = "not_creator", message = "Only the room creator can end the room." });
            return;
        }

        await Clients.Group(TheaterGroupFor(roomName)).SendAsync("TheaterEnded", new
        {
            reason = string.IsNullOrWhiteSpace(reason) ? "creator_ended" : reason,
            byUsername = JwtService.GetUsername(Context.User!),
            at = DateTime.UtcNow,
        });

        await CleanupTheaterRoomAsync(roomName);
        // Really close it: drop the creation record (no new tokens / joins)
        // and the LiveKit room (everyone's audio/video ends). Before, the
        // old link still worked and the "ended" room carried on.
        await _redis.DeleteKeyAsync(Theater.MetaKey(roomName));
        try
        {
            using var scope = _scopeFactory.CreateScope();
            await scope.ServiceProvider
                .GetRequiredService<ChatVerse.Infrastructure.Services.LiveKit.LiveKitService>()
                .DeleteRoomAsync(roomName);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Theater LiveKit close failed for {Room}", roomName); }
    }

    /// <summary>
    /// Creator-only kick. Sends KickedFromTheater to the target so their
    /// client navigates out, and yanks them from the SignalR group so
    /// they stop receiving state/control events.
    /// </summary>
    public async Task KickFromTheater(string roomName, string targetUserId)
    {
        if (string.IsNullOrWhiteSpace(roomName) || string.IsNullOrWhiteSpace(targetUserId)) return;
        var callerId = JwtService.GetUserId(Context.User!).ToString();

        var creator = await GetTheaterCreatorAsync(roomName);
        if (string.IsNullOrEmpty(creator.userId) || creator.userId != callerId)
        {
            await Clients.Caller.SendAsync("TheaterError", new { code = "not_creator", message = "Only the room creator can remove participants." });
            return;
        }
        if (targetUserId == callerId)
        {
            await Clients.Caller.SendAsync("TheaterError", new { code = "self_kick", message = "Use End room to leave as creator." });
            return;
        }

        // Push the kick — User-group fanout covers them on any active
        // connection (multiple tabs, etc.).
        await Clients.User(targetUserId).SendAsync("KickedFromTheater", new
        {
            roomName,
            byUsername = JwtService.GetUsername(Context.User!),
            at = DateTime.UtcNow,
        });

        // And tell the room their participant disappeared.
        await Clients.Group(TheaterGroupFor(roomName)).SendAsync("TheaterParticipantsChanged", new
        {
            leftUserId = targetUserId,
            kicked = true,
            at = DateTime.UtcNow,
        });
        await _redis.LeaveRoomPresenceAsync(TheaterPresenceSlug(roomName), targetUserId);

        // Make it stick: they can't rejoin with the same link, and their
        // camera/mic leaves the room now (not only if their page obeys the
        // KickedFromTheater message).
        await _redis.SetStringAsync(Theater.BanKey(roomName, targetUserId), "1", Theater.MaxLifetime);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            await scope.ServiceProvider
                .GetRequiredService<ChatVerse.Infrastructure.Services.LiveKit.LiveKitService>()
                .RemoveParticipantAsync(roomName, targetUserId);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Theater LiveKit remove failed for {Room}", roomName); }
    }

    /// <summary>Is THIS connection inside the theater (joined, not removed)?
    /// Changing the video, play/pause and the participant list are for
    /// people in the room — anyone who knew a room name used to be able to
    /// push any URL into everyone's player.</summary>
    private async Task<bool> InTheaterAsync(string roomName)
    {
        if (await _redis.GetStringAsync(TheaterConnRoomKey(Context.ConnectionId)) != roomName) return false;
        var me = Context.UserIdentifier ?? "";
        return !await _redis.KeyExistsAsync(Theater.BanKey(roomName, me));
    }

    /// <summary>
    /// Returns the room's authoritative participant list. Used by the
    /// manage drawer when the creator opens it.
    /// </summary>
    public async Task GetTheaterParticipants(string roomName)
    {
        if (string.IsNullOrWhiteSpace(roomName)) return;
        if (!await InTheaterAsync(roomName)) return;
        var participantIds = await _redis.GetRoomPresenceMembersAsync(TheaterPresenceSlug(roomName));
        var creator = await GetTheaterCreatorAsync(roomName);
        await Clients.Caller.SendAsync("TheaterParticipants", new
        {
            roomName,
            creatorId = creator.userId,
            creatorName = creator.username,
            userIds = participantIds,
            at = DateTime.UtcNow,
        });
    }

    private async Task<(string userId, string username)> GetTheaterCreatorAsync(string roomName)
    {
        // The creation record wins; the old first-joiner cache is a fallback.
        var fromMeta = Theater.CreatorFromMeta(await _redis.GetStringAsync(Theater.MetaKey(roomName)));
        if (!string.IsNullOrEmpty(fromMeta.userId)) return fromMeta;
        var raw = await _redis.GetStringAsync(TheaterCreatorCacheKey(roomName));
        if (string.IsNullOrWhiteSpace(raw)) return ("", "");
        var parts = raw.Split('|', 2);
        return parts.Length == 2 ? (parts[0], parts[1]) : ("", "");
    }

    private async Task CleanupTheaterRoomAsync(string roomName)
    {
        await _redis.DeleteKeyAsync(TheaterStateCacheKey(roomName));
        await _redis.DeleteKeyAsync(TheaterCreatorCacheKey(roomName));
        await _redis.DeleteKeyAsync(TheaterPresenceSlug(roomName));
    }

    /// <summary>
    /// Single broadcast for both mode and URL — keeps the wire model
    /// simple and means viewers can never observe an inconsistent state
    /// (mode says iframe but url is null, etc.). For screen-share mode
    /// the url is ignored (LiveKit carries the video itself).
    /// </summary>
    public async Task BroadcastTheaterState(string roomName, string mode, string? url)
    {
        if (string.IsNullOrWhiteSpace(roomName)) return;

        if (!await InTheaterAsync(roomName)) return;

        var normalisedMode = (mode ?? "").Trim().ToLowerInvariant();
        if (normalisedMode != TheaterModeCobrowse && normalisedMode != TheaterModeScreenShare
            && normalisedMode != TheaterModeOtt) return;

        // URL matters in co-browse and OTT modes; dropped in screen-share.
        string? normalisedUrl = null;
        if (normalisedMode != TheaterModeScreenShare && !string.IsNullOrWhiteSpace(url))
        {
            if (url.Length > 2048) return;
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
            normalisedUrl = url;
        }

        var hostId = JwtService.GetUserId(Context.User!).ToString();
        var hostName = JwtService.GetUsername(Context.User!);

        // Persist for late joiners — 15 minutes covers a typical movie
        // before the host updates it.
        var stateJson = JsonSerializer.Serialize(new TheaterStateDto
        {
            Mode = normalisedMode,
            Url = normalisedUrl,
            HostName = hostName,
        });
        await _redis.SetStringAsync(TheaterStateCacheKey(roomName), stateJson, TimeSpan.FromMinutes(15));

        await Clients.Group(TheaterGroupFor(roomName))
            .SendAsync("TheaterStateChanged", new
            {
                mode = normalisedMode,
                url = normalisedUrl,
                hostId,
                hostName,
                at = DateTime.UtcNow,
                replay = false,
            });
    }

    /// <summary>
    /// Compact DTO for the Redis-cached theater state. Kept private to
    /// the hub — no consumer outside this file deserialises this shape.
    /// </summary>
    private sealed class TheaterStateDto
    {
        [JsonPropertyName("mode")] public string Mode { get; set; } = TheaterModeCobrowse;
        [JsonPropertyName("url")]  public string? Url { get; set; }
        [JsonPropertyName("hostName")] public string? HostName { get; set; }
    }

    /// <summary>
    /// Fan out play / pause / seek / drift-sync events for the YouTube
    /// IFrame Player in the co-browse iframe. The control messages are
    /// tiny (~80 bytes each) so even at "send on every interaction"
    /// frequency the wire cost is negligible vs the LiveKit audio.
    ///
    /// Allowed actions:
    ///   "play"   — viewer pressed play           (position = current time)
    ///   "pause"  — viewer paused                  (position = current time)
    ///   "seek"   — viewer scrubbed to a new time  (position = new time)
    ///   "sync"   — periodic drift heartbeat       (position = current time)
    ///
    /// We DO NOT bounce the message back to the sender (GroupExcept),
    /// otherwise their own player would seek itself in a feedback loop.
    /// </summary>
    public async Task BroadcastTheaterControl(string roomName, string action, double position)
    {
        if (string.IsNullOrWhiteSpace(roomName) || string.IsNullOrWhiteSpace(action)) return;

        var act = action.Trim().ToLowerInvariant();
        if (act != "play" && act != "pause" && act != "seek" && act != "sync") return;
        if (!await InTheaterAsync(roomName)) return;

        // Clamp absurd positions — Web Speech / YT API sometimes return
        // NaN or huge values during state transitions.
        if (double.IsNaN(position) || double.IsInfinity(position)) return;
        if (position < 0) position = 0;
        if (position > 360_000) position = 360_000; // 100h ceiling

        var senderId = JwtService.GetUserId(Context.User!).ToString();
        var senderName = JwtService.GetUsername(Context.User!);

        await Clients.GroupExcept(TheaterGroupFor(roomName), Context.ConnectionId)
            .SendAsync("TheaterControlChanged", new
            {
                action = act,
                position,
                senderId,
                senderName,
                at = DateTime.UtcNow,
            });
    }

    // ============================================================
    //  DIRECT INVITE CALLING
    //  - Caller invokes InviteToCall(targetUserId, message)
    //  - Target receives "IncomingCall" event with a per-invite id
    //  - Target invokes AcceptCall(inviteId) or DeclineCall(inviteId)
    //  - On accept, both sides receive "CallAccepted" with a shared
    //    livekit room name — they then fetch a LiveKit token from
    //    POST /api/direct-call/token?roomName=...
    //  This pairs with the LiveKit-based 2-person call flow rather than
    //  raw WebRTC P2P. Two reasons: (1) consistent infra with group
    //  calls, (2) NAT traversal handled by LiveKit's TURN.
    // ============================================================

    public async Task InviteToCall(string targetUserId, string? message)
    {
        var callerId = JwtService.GetUserId(Context.User!).ToString();
        var callerName = JwtService.GetUsername(Context.User!);

        if (callerId == targetUserId)
        {
            await Clients.Caller.SendAsync("Error", "You cannot call yourself");
            return;
        }

        // Block check: if the target has blocked the caller, we don't
        // ring them — only fire a silent "CallAttempt" notification so
        // the target knows someone they blocked tried to reach them.
        // The caller is told "CallInviteSent" anyway (mirroring Instagram-
        // style opaque-block UX — they shouldn't be able to confirm
        // they were blocked).
        var isBlocked = await _mongo.IsBlockedAsync(targetUserId, callerId);
        if (isBlocked)
        {
            await Clients.User(targetUserId).SendAsync("BlockedCallAttempt", new
            {
                callerId,
                callerName,
                attemptedAt = DateTime.UtcNow,
                message,
            });
            // Lie to the caller — same "sent" envelope, but no inviteId
            // that the server would honor on Accept. Their UI shows a
            // ringing state until 60s expires.
            var fakeInviteId = Guid.NewGuid().ToString("N")[..12];
            await Clients.Caller.SendAsync("CallInviteSent", new
            {
                inviteId = fakeInviteId,
                targetUserId,
                roomName = $"dc-{fakeInviteId}",
            });
            return;
        }

        // Direct calls only ring people you're CONNECTED with (unless they
        // chose "calls from: everyone"). Random 1-on-1 / group matching
        // don't come through here and stay open to all.
        var targetPrefs = await _mongo.GetUserPrefsAsync(targetUserId);
        if (targetPrefs.CallsFrom != "everyone" && !await _mongo.AreConnectedAsync(callerId, targetUserId))
        {
            await Clients.Caller.SendAsync("CallError", new
            {
                inviteId = (string?)null,
                targetUserId,
                reason = "not_connected",
            });
            return;
        }

        // Per-invite handle so accept/decline reference the same call.
        var inviteId = Guid.NewGuid().ToString("N")[..12];
        var roomName = $"dc-{inviteId}";

        // 180s TTL — invite auto-expires if no response. 60s was too tight:
        // a cold Render container takes 30-60s to wake up, leaving little
        // headroom for the recipient to actually click Accept before the
        // invite expires. The IncomingCallModal already shows a 60-second
        // visual countdown to the user (still the soft UX limit), but the
        // backend gives an extra 2 minutes of grace so a slow accept
        // doesn't fail with "expired_or_invalid".
        await _redis.SetStringAsync(
            $"directcall:invite:{inviteId}",
            $"{callerId}:{targetUserId}:{roomName}",
            TimeSpan.FromSeconds(180));

        await Clients.User(targetUserId).SendAsync("IncomingCall", new
        {
            inviteId,
            callerId,
            callerName,
            message,
            roomName,
            expiresInSeconds = 60
        });

        await Clients.Caller.SendAsync("CallInviteSent", new { inviteId, targetUserId, roomName });
    }

    public async Task AcceptCall(string inviteId)
    {
        var accepterId = JwtService.GetUserId(Context.User!).ToString();

        var stored = await _redis.GetStringAsync($"directcall:invite:{inviteId}");
        if (stored == null)
        {
            await Clients.Caller.SendAsync("CallError", new
            {
                inviteId,
                reason = "expired_or_invalid"
            });
            return;
        }

        var parts = stored.Split(':');
        if (parts.Length != 3)
        {
            await Clients.Caller.SendAsync("CallError", new { inviteId, reason = "malformed" });
            return;
        }
        var callerId = parts[0];
        var targetId = parts[1];
        var roomName = parts[2];

        if (accepterId != targetId)
        {
            await Clients.Caller.SendAsync("CallError", new { inviteId, reason = "not_invited" });
            return;
        }

        // Burn the invite — single use.
        await _redis.DeleteKeyAsync($"directcall:invite:{inviteId}");

        // Remember who may join this 1-on-1 room. /api/direct-call/token
        // used to mint a token for ANY "dc-…" name, so anyone who learned
        // a room name could walk into a private call (and a blocked
        // caller's fake ringing room was joinable too).
        await _redis.SetStringAsync($"directcall:room:{roomName}", $"{callerId},{targetId}", TimeSpan.FromHours(8));

        // Notify both sides with the shared room name. Each side
        // fetches its own LiveKit token via /api/direct-call/token.
        await Clients.User(callerId).SendAsync("CallAccepted", new { inviteId, roomName });
        await Clients.User(targetId).SendAsync("CallAccepted", new { inviteId, roomName });
    }

    /// <summary>The caller gave up before an answer. Burns the invite and
    /// tells the callee, so the ringing card disappears right away. Before
    /// this, a cancelled call kept ringing on the other side for up to 60 s
    /// and answering it dropped them into an empty room.</summary>
    public async Task CancelCall(string inviteId)
    {
        var meId = JwtService.GetUserId(Context.User!).ToString();
        var stored = await _redis.GetStringAsync($"directcall:invite:{inviteId}");
        if (stored == null) return; // already answered / declined / expired
        var parts = stored.Split(':');
        if (parts.Length != 3 || parts[0] != meId) return; // only the caller can cancel
        await _redis.DeleteKeyAsync($"directcall:invite:{inviteId}");
        await Clients.User(parts[1]).SendAsync("CallCancelled", new
        {
            inviteId,
            callerId   = meId,
            callerName = JwtService.GetUsername(Context.User!),
        });
    }

    public async Task DeclineCall(string inviteId)
    {
        var declinerId = JwtService.GetUserId(Context.User!).ToString();

        var stored = await _redis.GetStringAsync($"directcall:invite:{inviteId}");
        if (stored == null) return; // already expired

        var parts = stored.Split(':');
        if (parts.Length != 3) return;
        var callerId = parts[0];

        await _redis.DeleteKeyAsync($"directcall:invite:{inviteId}");
        await Clients.User(callerId).SendAsync("CallDeclined", new { inviteId, declinerId });
    }

    // ============================================================
    //  ROLLING QUIZ — #general's always-on quiz round
    //
    //  Driven by the RollingQuizService BackgroundService. This RPC
    //  only accepts user submissions and tallies them; the question
    //  push + reveal happen entirely server-side on the service's
    //  cadence. Method name "SubmitRollingQuizAnswer" matches what
    //  useChatHub.submitRollingQuizAnswer invokes.
    // ============================================================

    private static readonly JsonSerializerOptions _rqJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public async Task SubmitRollingQuizAnswer(string questionId, int choiceIndex)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var username = JwtService.GetUsername(Context.User!);

        // 1) Load the current question. If id mismatches or the
        //    deadline has already passed, reject cleanly.
        var rawCurrent = await _redis.GetStringAsync(RedisKeys.RollingQuizCurrent);
        if (string.IsNullOrEmpty(rawCurrent))
        {
            await Clients.Caller.SendAsync("RollingQuizAck",
                new { accepted = false, reason = "No live question." });
            return;
        }

        var current = JsonSerializer.Deserialize<RollingQuizService.RollingQuizState>(rawCurrent, _rqJson);
        if (current is null || current.Id != questionId)
        {
            await Clients.Caller.SendAsync("RollingQuizAck",
                new { accepted = false, reason = "Stale question." });
            return;
        }
        if (DateTime.UtcNow > current.DeadlineUtc)
        {
            await Clients.Caller.SendAsync("RollingQuizAck",
                new { accepted = false, reason = "Deadline passed." });
            return;
        }
        if (choiceIndex < 0 || choiceIndex >= current.Options.Count)
        {
            await Clients.Caller.SendAsync("RollingQuizAck",
                new { accepted = false, reason = "Choice out of range." });
            return;
        }

        var subsKey = RedisKeys.RollingQuizSubmissions(current.Id);
        var orderKey = RedisKeys.RollingQuizCorrectOrder(current.Id);
        var statsKey = RedisKeys.RollingQuizStats(current.SessionId);

        // 2) Reject duplicates so users can't spam-tap to hunt for
        //    correctness. ONE submission per question per user.
        var rawSubs = await _redis.GetStringAsync(subsKey);
        var subs = string.IsNullOrEmpty(rawSubs)
            ? new Dictionary<string, RollingQuizService.RollingQuizSubmission>()
            : JsonSerializer.Deserialize<Dictionary<string, RollingQuizService.RollingQuizSubmission>>(rawSubs, _rqJson)
              ?? new();
        if (subs.ContainsKey(userId))
        {
            await Clients.Caller.SendAsync("RollingQuizAck",
                new { accepted = false, reason = "Already answered." });
            return;
        }

        var isCorrect = choiceIndex == current.CorrectIndex;
        subs[userId] = new RollingQuizService.RollingQuizSubmission
        {
            ChoiceIndex = choiceIndex,
            AtTicks = DateTime.UtcNow.Ticks,
            IsCorrect = isCorrect,
        };
        await _redis.SetStringAsync(subsKey, JsonSerializer.Serialize(subs, _rqJson),
            TimeSpan.FromMinutes(10));

        // 3) Personal ack — let the UI lock in the choice instantly.
        await Clients.Caller.SendAsync("RollingQuizAck",
            new { accepted = true, isCorrect, choiceIndex });

        // 4) If correct, append to the rank-order list and award
        //    rank-based points. Append is read-modify-write rather
        //    than RPUSH because we don't expose list ops via
        //    RedisService; the contention window per question is
        //    tiny (a single round = at most a few hundred subs).
        if (isCorrect)
        {
            var rawOrder = await _redis.GetStringAsync(orderKey);
            var order = string.IsNullOrEmpty(rawOrder)
                ? new List<string>()
                : JsonSerializer.Deserialize<List<string>>(rawOrder) ?? new();

            if (!order.Contains(userId))
            {
                order.Add(userId);
                await _redis.SetStringAsync(orderKey, JsonSerializer.Serialize(order),
                    TimeSpan.FromMinutes(10));
            }

            var rank = order.IndexOf(userId) + 1;
            var points = rank switch
            {
                1 => 100,
                2 => 70,
                3 => 50,
                _ => 30,
            };

            // 5) Bump per-day leaderboard stats hash.
            var rawStats = await _redis.GetStringAsync(statsKey);
            var stats = string.IsNullOrEmpty(rawStats)
                ? new Dictionary<string, RollingQuizService.RollingQuizUserStats>()
                : JsonSerializer.Deserialize<Dictionary<string, RollingQuizService.RollingQuizUserStats>>(rawStats, _rqJson)
                  ?? new();

            if (!stats.TryGetValue(userId, out var entry))
            {
                entry = new RollingQuizService.RollingQuizUserStats
                {
                    UserId = userId,
                    Username = username,
                    Score = 0,
                    Correct = 0,
                    Attempts = 0,
                };
                stats[userId] = entry;
            }
            entry.Username = username; // update display name if changed
            entry.Score += points;
            entry.Correct += 1;
            entry.Attempts += 1;
            await _redis.SetStringAsync(statsKey, JsonSerializer.Serialize(stats, _rqJson),
                TimeSpan.FromDays(2));

            // 6) Broadcast the scoring event so the room can render
            //    "🥇 Alice +100" notifications. Includes the running
            //    total so we don't need a separate leaderboard fetch.
            await Clients.Group("general").SendAsync("RollingQuizScored",
                new RollingQuizScored(userId, username, rank, points, entry.Score));
        }
        else
        {
            // Wrong answers still count toward attempts so accuracy
            // can be displayed honestly on the leaderboard later.
            var rawStats = await _redis.GetStringAsync(statsKey);
            var stats = string.IsNullOrEmpty(rawStats)
                ? new Dictionary<string, RollingQuizService.RollingQuizUserStats>()
                : JsonSerializer.Deserialize<Dictionary<string, RollingQuizService.RollingQuizUserStats>>(rawStats, _rqJson)
                  ?? new();

            if (!stats.TryGetValue(userId, out var entry))
            {
                entry = new RollingQuizService.RollingQuizUserStats
                {
                    UserId = userId,
                    Username = username,
                };
                stats[userId] = entry;
            }
            entry.Username = username;
            entry.Attempts += 1;
            await _redis.SetStringAsync(statsKey, JsonSerializer.Serialize(stats, _rqJson),
                TimeSpan.FromDays(2));
        }
    }

    /// <summary>
    /// Called by the client on entering #general so the panel
    /// can render the current question + today's leaderboard
    /// without waiting for the next 4-min tick.
    /// </summary>
    public async Task GetRollingQuizState()
    {
        var rawCurrent = await _redis.GetStringAsync(RedisKeys.RollingQuizCurrent);
        if (!string.IsNullOrEmpty(rawCurrent))
        {
            var st = JsonSerializer.Deserialize<RollingQuizService.RollingQuizState>(rawCurrent, _rqJson);
            if (st is not null && DateTime.UtcNow < st.DeadlineUtc)
            {
                await Clients.Caller.SendAsync("RollingQuizQuestion",
                    new RollingQuizQuestion(
                        Id: st.Id,
                        Category: st.Category,
                        Difficulty: st.Difficulty,
                        Question: st.Question,
                        Options: st.Options,
                        DeadlineUtc: st.DeadlineUtc,
                        SessionId: st.SessionId));
            }
        }

        var sessionId = RollingQuizService.SessionIdForUtc(DateTime.UtcNow);
        var rawStats = await _redis.GetStringAsync(RedisKeys.RollingQuizStats(sessionId));
        var stats = string.IsNullOrEmpty(rawStats)
            ? new Dictionary<string, RollingQuizService.RollingQuizUserStats>()
            : JsonSerializer.Deserialize<Dictionary<string, RollingQuizService.RollingQuizUserStats>>(rawStats, _rqJson)
              ?? new();

        var top = stats.Values
            .OrderByDescending(s => s.Score)
            .ThenByDescending(s => s.Correct)
            .Take(10)
            .Select(s => new RollingQuizLeaderEntry(
                s.UserId, s.Username, s.Score, s.Correct, s.Attempts))
            .ToList();

        var youUserId = JwtService.GetUserId(Context.User!).ToString();
        var youRow = stats.TryGetValue(youUserId, out var you)
            ? new RollingQuizLeaderEntry(you.UserId, you.Username, you.Score, you.Correct, you.Attempts)
            : null;

        await Clients.Caller.SendAsync("RollingQuizLeaderboard",
            new RollingQuizLeaderboard(sessionId, top, youRow));
    }

    // ── Map message to client DTO ─────────────────────────────
    //  Includes the optional Spotify embed so room history loads
    //  with embeds intact (not just live broadcasts).
    private static object MapMessage(Message m) => new
    {
        id = m.Id,
        roomId = m.RoomId,
        senderId = m.SenderId,
        senderName = m.SenderName,
        senderAvatar = m.SenderAvatarUrl,
        content = m.Content,
        type = m.Type,
        mediaUrl = m.MediaUrl,
        replyTo = m.ReplyTo,
        reactions = m.Reactions,
        modStatus = m.Moderation.Status,
        spotify = m.Spotify == null ? null : new
        {
            kind = m.Spotify.Kind,
            spotifyId = m.Spotify.SpotifyId,
            embedUrl = m.Spotify.EmbedUrl,
            webUrl = m.Spotify.WebUrl,
            title = m.Spotify.Title,
            thumbnailUrl = m.Spotify.ThumbnailUrl,
        },
        editedAt = m.EditedAt,
        createdAt = m.CreatedAt
    };

    // ──────────────────────────────────────────────────────────────
    //  Polls — in-room voting primitive (parity polish)
    //
    //  Lives on ChatHub so we can reuse the existing room SignalR
    //  group instead of opening another websocket. Hub methods are
    //  async + Context.ConnectionAborted-cancellable per house rules.
    //
    //  Push events:
    //    PollCreated  (room group) — full poll + ttl
    //    PollUpdated  (room group) — vote counts only (no voter ids
    //                                  when Anonymous=true)
    //    PollClosed   (room group) — final counts + optional voter
    //                                  reveal when Anonymous=false
    //
    //  Privacy contract:
    //    Anonymous polls NEVER serialise Votes by user. Only the per-
    //    option count arrays go out. The server preserves voter ids
    //    internally for de-duplication; clients only see totals.
    // ──────────────────────────────────────────────────────────────

    private const int MaxPollQuestionChars = 200;
    private const int MaxPollOptionChars   = 80;
    private const int MaxPollOptions       = 6;
    private const int MinPollOptions       = 2;
    private static readonly int[] AllowedPollDurations = new[] { 30, 60, 300 };

    public async Task<string?> CreatePoll(
        string roomSlug,
        string question,
        IEnumerable<string> options,
        int durationSeconds,
        bool multiSelect,
        bool anonymous)
    {
        var ct = Context.ConnectionAborted;
        if (string.IsNullOrWhiteSpace(roomSlug)) throw new HubException("Invalid room.");
        if (string.IsNullOrWhiteSpace(question) || question.Length > MaxPollQuestionChars)
            throw new HubException("Question must be 1-200 chars.");

        var trimmedOptions = (options ?? Array.Empty<string>())
            .Select(o => o?.Trim() ?? "")
            .Where(o => o.Length > 0 && o.Length <= MaxPollOptionChars)
            .Take(MaxPollOptions)
            .ToList();
        if (trimmedOptions.Count < MinPollOptions)
            throw new HubException($"At least {MinPollOptions} options required.");

        if (!AllowedPollDurations.Contains(durationSeconds))
            throw new HubException("Duration must be 30, 60, or 300 seconds.");

        var userId   = JwtService.GetUserId(Context.User!).ToString();
        var username = JwtService.GetUsername(Context.User!);
        var now      = DateTime.UtcNow;

        var poll = new Poll
        {
            RoomSlug        = roomSlug,
            CreatorUserId   = userId,
            CreatorUsername = username,
            Question        = question.Trim(),
            Options         = trimmedOptions,
            MultiSelect     = multiSelect,
            Anonymous       = anonymous,
            CreatedAt       = now,
            ExpiresAt       = now.AddSeconds(durationSeconds),
        };
        await _mongo.InsertPollAsync(poll, ct);

        await Clients.Group(roomSlug).SendAsync("PollCreated", ShapePoll(poll, includeVoters: false), ct);
        return poll.Id;
    }

    public async Task Vote(string pollId, int optionIndex)
    {
        var ct = Context.ConnectionAborted;
        if (string.IsNullOrWhiteSpace(pollId)) throw new HubException("Invalid poll.");
        var userId = JwtService.GetUserId(Context.User!).ToString();

        var updated = await _mongo.ApplyPollVoteAsync(pollId, userId, optionIndex, ct);
        if (updated is null) return;

        await Clients.Group(updated.RoomSlug).SendAsync(
            "PollUpdated",
            ShapePoll(updated, includeVoters: false),
            ct);
    }

    public async Task ClosePoll(string pollId)
    {
        var ct = Context.ConnectionAborted;
        if (string.IsNullOrWhiteSpace(pollId)) throw new HubException("Invalid poll.");
        var userId = JwtService.GetUserId(Context.User!).ToString();

        var poll = await _mongo.GetPollAsync(pollId, ct);
        if (poll is null || poll.IsClosed) return;

        // Only the creator can close early. (Future: extend to room owners.)
        if (!string.Equals(poll.CreatorUserId, userId, StringComparison.OrdinalIgnoreCase))
            throw new HubException("Only the poll creator can close it.");

        var closed = await _mongo.ClosePollAsync(pollId, ct);
        if (closed is null) return;

        // On close, include voter reveal IFF the poll is non-anonymous.
        await Clients.Group(closed.RoomSlug).SendAsync(
            "PollClosed",
            ShapePoll(closed, includeVoters: !closed.Anonymous),
            ct);
    }

    public async Task<List<object>> GetActivePollsForRoom(string roomSlug)
    {
        var ct = Context.ConnectionAborted;
        var polls = await _mongo.GetActivePollsForRoomAsync(roomSlug, ct);
        return polls.Select(p => ShapePoll(p, includeVoters: false)).ToList();
    }

    /// <summary>Project a Poll for over-the-wire serialisation.
    /// `includeVoters` only ever flips true at close on non-anonymous polls.</summary>
    private static object ShapePoll(Poll p, bool includeVoters)
    {
        // Per-option vote counts derived from the Votes dictionary.
        var counts = new int[p.Options.Count];
        foreach (var picks in p.Votes.Values)
        {
            foreach (var idx in picks)
            {
                if (idx >= 0 && idx < counts.Length) counts[idx]++;
            }
        }

        return new
        {
            id              = p.Id,
            roomSlug        = p.RoomSlug,
            creatorUserId   = p.CreatorUserId,
            creatorUsername = p.CreatorUsername,
            question        = p.Question,
            options         = p.Options,
            counts,
            multiSelect     = p.MultiSelect,
            anonymous       = p.Anonymous,
            createdAt       = p.CreatedAt,
            expiresAt       = p.ExpiresAt,
            isClosed        = p.IsClosed,
            closedAt        = p.ClosedAt,
            // Voter reveal ONLY when contract permits.
            voters          = includeVoters ? p.Votes : null,
        };
    }
}