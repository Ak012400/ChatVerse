using ChatVerse.API.Extensions;
using ChatVerse.API.Models.Games;
using ChatVerse.API.Services.Games;
using ChatVerse.Infrastructure.Persistence.Redis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using System.Text.Json;

namespace ChatVerse.API.Hubs;

// ============================================================
//  GameHub — SignalR endpoint for Gaming Hall rooms.
//
//  Surface (client → server):
//    JoinRoom(slug)           — actually attaches to the SignalR group;
//                                actual session join already happened via
//                                POST /api/game-rooms/{slug}/join.
//    StartQuiz(slug)          — host starts the round
//    SubmitAnswer(slug,...)   — player submits
//    SendChat(slug, text)     — anyone in room
//    LeaveRoom(slug)          — explicit leave
//
//  Surface (server → client):
//    RoomSnapshot, QuestionPushed, QuestionRevealed,
//    ScoreUpdated, GameEnded, ParticipantJoined, ParticipantLeft,
//    ChatMessage
//
//  Why the REST + Hub split for joining?
//    REST handles authorization + cap checks + persisting the new
//    participant. The hub then just routes the user's connection
//    to the right group. This split keeps the hub thin (no DB
//    writes on the connection path) and means a transient SignalR
//    disconnect doesn't make the user "leave" the room — they
//    can reconnect and re-attach to the same membership.
//
//  Connection lifetime:
//    The slug a user "is in" is tracked in Redis (conn:game:{cid})
//    so OnDisconnectedAsync can mark them offline without a scan.
// ============================================================

[Authorize]
public class GameHub : Hub
{
    private readonly GameSessionRegistry _registry;
    private readonly GameTickerService _ticker;
    private readonly RedisService _redis;
    private readonly ILogger<GameHub> _logger;
    private readonly ChatVerse.API.Moderation.EventChatModerator _chatModerator;
    private readonly IHubContext<ChatHub> _chatHub;
    private readonly ChatVerse.Infrastructure.Persistence.MongoDB.MongoService _mongo;

    public GameHub(
        GameSessionRegistry registry,
        GameTickerService ticker,
        RedisService redis,
        ILogger<GameHub> logger,
        ChatVerse.API.Moderation.EventChatModerator chatModerator,
        IHubContext<ChatHub> chatHub,
        ChatVerse.Infrastructure.Persistence.MongoDB.MongoService mongo)
    {
        _registry = registry;
        _ticker = ticker;
        _redis = redis;
        _logger = logger;
        _chatModerator = chatModerator;
        _chatHub = chatHub;
        _mongo = mongo;
    }

    /// <summary>
    /// SignalR group name for a room. Centralised so hub + ticker
    /// can't drift on naming.
    /// </summary>
    public static string RoomGroup(string slug) => $"game:room:{slug}";

    // Live connections per (room, user), so a disconnect only counts as
    // "player gone" when it was that user's LAST connection to the room
    // (a second tab, or a reconnect that landed before the old socket's
    // disconnect was noticed, must not start the grace timer).
    // In-memory is enough: a connection lives on exactly one instance and
    // the app runs a single instance.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string, System.Collections.Concurrent.ConcurrentDictionary<string, byte>> RoomUserConnections = new();
    private static string RoomUserKey(string slug, string userId) => $"{slug}|{userId}";

    /// <summary>Removes this connection; true if the user has no other
    /// connection left in the room.</summary>
    private static bool DetachConnection(string slug, string userId, string connectionId)
    {
        var key = RoomUserKey(slug, userId);
        if (!RoomUserConnections.TryGetValue(key, out var conns)) return true;
        conns.TryRemove(connectionId, out _);
        if (!conns.IsEmpty) return false;
        RoomUserConnections.TryRemove(key, out _);
        return true;
    }

    // ───────────────────────────────────────────────────────────────
    //  Connection lifecycle
    // ───────────────────────────────────────────────────────────────

    public override async Task OnConnectedAsync()
    {
        var username = JwtService.GetUsername(Context.User!);
        var userId = JwtService.GetUserId(Context.User!).ToString();
        // Richer connection-arrival log — the userId helps cross-reference
        // with REST audit trails when debugging multi-tab / multi-device
        // sessions, and the explicit "GameHub" prefix makes filtering in
        // Render's log search a single-keyword job.
        _logger.LogInformation(
            "GameHub: {Username} (userId={UserId}) connected [conn={ConnectionId}]",
            username, userId, Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        // Tracked-slug bookkeeping — clean up Redis pointers so the
        // user doesn't appear "online" in a room they were in last
        // session.
        var slug = await _redis.GetStringAsync($"conn:game:{Context.ConnectionId}");
        if (!string.IsNullOrEmpty(slug))
        {
            await _redis.DeleteKeyAsync($"conn:game:{Context.ConnectionId}");
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, RoomGroup(slug));
            // We do NOT call session.LeaveAsync here — a refresh /
            // reconnect should NOT make the user lose their slot.
            // Chess mid-game: if this was the player's last connection,
            // start the 60 s grace (seat kept; a return cancels it) so the
            // opponent isn't left waiting on a move that never comes.
            var userId = JwtService.GetUserId(Context.User!).ToString();
            if (DetachConnection(slug, userId, Context.ConnectionId))
            {
                try
                {
                    var session = await _registry.GetOrLoadAsync(slug, CancellationToken.None);
                    if (session is ChessSession chess)
                    {
                        await chess.MarkConnectionLostAsync(userId, CancellationToken.None);
                        await FlushSessionEventsAsync(session, CancellationToken.None);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "GameHub: grace-on-disconnect failed for {UserId} in {Slug}", userId, slug);
                }
            }
        }
        await base.OnDisconnectedAsync(exception);
    }

    // ───────────────────────────────────────────────────────────────
    //  JoinRoom — attach SignalR connection + push initial snapshot
    // ───────────────────────────────────────────────────────────────

    public async Task JoinRoom(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return;

        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null)
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Room not found or has expired." });
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, RoomGroup(slug));
        await _redis.SetStringAsync(
            $"conn:game:{Context.ConnectionId}", slug, TimeSpan.FromHours(2));
        RoomUserConnections.GetOrAdd(RoomUserKey(slug, userId), _ => new())
            .TryAdd(Context.ConnectionId, 0);

        // Back inside a chess grace window via automatic reconnect (no REST
        // join on that path) → keep the seat, tell the room.
        if (session is ChessSession chess)
            await chess.MarkConnectionRestoredAsync(userId, Context.ConnectionAborted);

        var snapshot = await session.GetSnapshotAsync(userId, Context.ConnectionAborted);
        await Clients.Caller.SendAsync("RoomSnapshot", snapshot);

        // Flush any events the session has queued (e.g. a recent
        // ParticipantJoined from the REST join that hadn't broadcast
        // yet). Spec-wise the ticker would catch them within 1s but
        // doing it here gives instant feedback.
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    // ───────────────────────────────────────────────────────────────
    //  StartQuiz — host-only
    // ───────────────────────────────────────────────────────────────

    public async Task StartQuiz(string slug)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null)
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Room not found." });
            return;
        }

        var result = await session.StartAsync(userId, Context.ConnectionAborted);
        if (!result.Accepted)
        {
            await Clients.Caller.SendAsync("Error", new { message = result.Reason });
            return;
        }
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    // ───────────────────────────────────────────────────────────────
    //  SubmitAnswer
    // ───────────────────────────────────────────────────────────────

    public async Task SubmitAnswer(string slug, string questionId, int choiceIndex)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null) return;

        var payload = JsonSerializer.SerializeToElement(
            new QuizAnswerSubmit(questionId, choiceIndex));
        var result = await session.SubmitMoveAsync(userId, payload, Context.ConnectionAborted);

        // Personal ack — lets the client lock the UI in if accepted
        // without having to wait for the next ScoreUpdated broadcast.
        await Clients.Caller.SendAsync("AnswerAck",
            new { accepted = result.Accepted, reason = result.Reason });

        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    // ───────────────────────────────────────────────────────────────
    //  ReactToJoke — Jokes-mode equivalent of SubmitAnswer.
    //
    //  Reaction is last-write-wins, so players can change their mind
    //  inside the 30-second window. The session's broadcast cadence
    //  handles UI updates; this method just bridges the RPC.
    // ───────────────────────────────────────────────────────────────
    public async Task ReactToJoke(string slug, string jokeId, string reaction)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null) return;

        // Defensive enum parse — don't crash the hub if a client sends
        // a malformed reaction name, just reject with an ack.
        if (!Enum.TryParse<JokeReactionType>(reaction, ignoreCase: true, out var parsed))
        {
            await Clients.Caller.SendAsync("AnswerAck",
                new { accepted = false, reason = "Unknown reaction." });
            return;
        }

        var payload = JsonSerializer.SerializeToElement(
            new JokeReactSubmit(jokeId, parsed));
        var result = await session.SubmitMoveAsync(userId, payload, Context.ConnectionAborted);

        await Clients.Caller.SendAsync("AnswerAck",
            new { accepted = result.Accepted, reason = result.Reason });

        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    // ───────────────────────────────────────────────────────────────
    //  CHESS — move submission, resign, snapshot pull, join requests
    //
    //  All chess actions guard against guest auth — we re-check the
    //  JWT's "is_guest" claim before any mutating call.
    // ───────────────────────────────────────────────────────────────

    public Task SubmitChessMove(string slug, string san, string uci, string fenAfter)
        => SubmitChessMoveWithOutcome(slug, san, uci, fenAfter, null);

    /// <summary>Same as SubmitChessMove, plus what the mover's chess.js saw
    /// after the move ("stalemate"), so a stalemate ends the game as a draw.</summary>
    public async Task SubmitChessMoveWithOutcome(string slug, string san, string uci, string fenAfter, string? outcome)
    {
        // Guests can connect to the hub and chat, but mutations are
        // strictly registered-only.
        if (IsGuest()) {
            await Clients.Caller.SendAsync("Error",
                new { message = "Sign in to make moves." });
            return;
        }

        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null) return;

        var payload = JsonSerializer.SerializeToElement(new ChessMoveSubmit(san, uci, fenAfter, outcome));
        var result = await session.SubmitMoveAsync(userId, payload, Context.ConnectionAborted);

        await Clients.Caller.SendAsync("ChessMoveAck",
            new { accepted = result.Accepted, reason = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    /// <summary>Host picks the chess clock (3+2, 5+3, 10+5, 15+10) before
    /// the game starts.</summary>
    public async Task SetChessTimeControl(string slug, int minutes, int increment)
    {
        if (IsGuest()) return;
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not ChessSession chess) return;
        var result = await chess.SetTimeControlAsync(userId, minutes, increment, Context.ConnectionAborted);
        if (!result.Accepted)
            await Clients.Caller.SendAsync("Error", new { message = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    public async Task ResignChess(string slug)
    {
        if (IsGuest()) return;
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not ChessSession chess) return;

        var result = await chess.ResignAsync(userId, Context.ConnectionAborted);
        await Clients.Caller.SendAsync("ChessMoveAck",
            new { accepted = result.Accepted, reason = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    /// <summary>
    /// Late-joiner pulls full chess board state (FEN + history +
    /// seating) so the page can paint without waiting for the next
    /// broadcast.
    /// </summary>
    public async Task GetChessState(string slug)
    {
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not ChessSession chess) return;
        var snap = await chess.GetChessSnapshotAsync(Context.ConnectionAborted);
        await Clients.Caller.SendAsync("ChessStateSnapshot", snap);
    }

    /// <summary>
    /// Host pulls the current pending-request list (e.g. on opening
    /// the requests panel).
    /// </summary>
    public async Task GetPendingRequests(string slug)
    {
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not ChessSession chess) return;
        var list = await chess.GetPendingRequestsAsync(Context.ConnectionAborted);
        await Clients.Caller.SendAsync("PendingRequests", list);
    }

    public async Task ApproveJoinRequest(string slug, string requestId)
    {
        if (IsGuest()) return;
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not ChessSession chess) return;

        var result = await chess.ApproveJoinRequestAsync(userId, requestId, Context.ConnectionAborted);
        await Clients.Caller.SendAsync("JoinRequestAck",
            new { accepted = result.Accepted, reason = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    public async Task DeclineJoinRequest(string slug, string requestId)
    {
        if (IsGuest()) return;
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not ChessSession chess) return;

        var result = await chess.DeclineJoinRequestAsync(userId, requestId, Context.ConnectionAborted);
        await Clients.Caller.SendAsync("JoinRequestAck",
            new { accepted = result.Accepted, reason = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    // ───────────────────────────────────────────────────────────────
    //  Director-mode seat controls — host explicitly assigns who
    //  plays which colour. Replaces the old auto-seat behaviour
    //  where the first player to join became White.
    //
    //  Color is sent as a string ("White" / "Black") to keep the
    //  TypeScript client simple — we parse to the enum here.
    // ───────────────────────────────────────────────────────────────
    public async Task AssignChessSeat(string slug, string targetUserId, string color)
    {
        if (IsGuest()) return;
        if (!Enum.TryParse<ChessColor>(color, ignoreCase: true, out var parsedColor))
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Invalid colour — expected 'White' or 'Black'." });
            return;
        }

        var hostUserId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not ChessSession chess) return;

        var result = await chess.AssignSeatAsync(
            hostUserId, targetUserId, parsedColor, Context.ConnectionAborted);
        await Clients.Caller.SendAsync("SeatAssignAck",
            new { accepted = result.Accepted, reason = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    public async Task UnassignChessSeat(string slug, string color)
    {
        if (IsGuest()) return;
        if (!Enum.TryParse<ChessColor>(color, ignoreCase: true, out var parsedColor))
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Invalid colour." });
            return;
        }

        var hostUserId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not ChessSession chess) return;

        var result = await chess.UnassignSeatAsync(
            hostUserId, parsedColor, Context.ConnectionAborted);
        await Clients.Caller.SendAsync("SeatAssignAck",
            new { accepted = result.Accepted, reason = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    /// <summary>
    /// Host's "Don't wait, reassign now" button — skips the remaining
    /// grace timer for a disconnected seated player and frees the
    /// seat immediately. Mid-game timeout still resets the board.
    /// </summary>
    public async Task OverrideGraceWait(string slug, string targetUserId)
    {
        if (IsGuest()) return;
        var hostUserId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not ChessSession chess) return;

        var result = await chess.OverrideGraceWaitAsync(
            hostUserId, targetUserId, Context.ConnectionAborted);
        await Clients.Caller.SendAsync("GraceOverrideAck",
            new { accepted = result.Accepted, reason = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    // Pull "is_guest" from the JWT. Existing JwtClaims constant
    // already defines this — see Domainconstants.cs.
    private bool IsGuest()
    {
        var claim = Context.User?.FindFirst(ChatVerse.Domain.Constants.JwtClaims.IsGuest)?.Value;
        return string.Equals(claim, "true", StringComparison.OrdinalIgnoreCase);
    }

    // ───────────────────────────────────────────────────────────────
    //  Spectator → Player seat request
    //
    //  Works for any IGameSession that implements the upgrade path.
    //  Chess uses it; Quiz/Jokes fall back to a friendly "wait for
    //  next round" message until we add similar logic to them.
    // ───────────────────────────────────────────────────────────────
    public async Task RequestPlayerSeat(string slug)
    {
        if (IsGuest()) {
            await Clients.Caller.SendAsync("Error",
                new { message = "Sign in to request a player seat." });
            return;
        }

        var userId = JwtService.GetUserId(Context.User!).ToString();
        var username = JwtService.GetUsername(Context.User!);
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null) return;

        if (session is ChessSession chess)
        {
            var result = await chess.RequestPlayerSeatAsync(userId, username, Context.ConnectionAborted);
            await Clients.Caller.SendAsync("SeatRequestAck",
                new { accepted = result.Accepted, reason = result.Reason });
            await FlushSessionEventsAsync(session, Context.ConnectionAborted);
            return;
        }

        await Clients.Caller.SendAsync("SeatRequestAck",
            new { accepted = false, reason = "Wait for the next round to join as a player." });
    }

    // ───────────────────────────────────────────────────────────────
    //  Host invites
    //
    //  Host sends a targeted notification; recipient gets a toast
    //  with Accept/Decline; Accept resolves the invite token and
    //  returns the slug so the page can navigate to /play/{slug}.
    //  10-min TTL on Redis token; one-shot consumption.
    // ───────────────────────────────────────────────────────────────
    public async Task InviteToGameRoom(string targetUserId, string slug)
    {
        if (IsGuest()) return;
        var fromUserId = JwtService.GetUserId(Context.User!).ToString();
        var fromUsername = JwtService.GetUsername(Context.User!);

        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null)
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Room not found." });
            return;
        }
        if (session.HostUserId != fromUserId)
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Only the host can invite." });
            return;
        }

        if (!Guid.TryParse(targetUserId, out _) || targetUserId == fromUserId)
        {
            await Clients.Caller.SendAsync("Error", new { message = "Pick someone to invite." });
            return;
        }
        // Blocked in either direction → don't deliver. The host still sees
        // "Invite sent" so a block isn't revealed.
        if (await _mongo.IsBlockedAsync(targetUserId, fromUserId)
            || await _mongo.IsBlockedAsync(fromUserId, targetUserId))
        {
            await Clients.Caller.SendAsync("InviteSent", new { inviteId = "", targetUserId });
            return;
        }

        var snap = await session.GetSnapshotAsync(fromUserId, Context.ConnectionAborted);
        var inviteId = Guid.NewGuid().ToString("N")[..12];
        var token = $"{fromUserId}:{targetUserId}:{slug}";
        await _redis.SetStringAsync(
            ChatVerse.Domain.Constants.RedisKeys.GameInvite(inviteId),
            token,
            TimeSpan.FromMinutes(10));

        var invite = new GameRoomInvite(
            InviteId: inviteId,
            Slug: slug,
            RoomName: snap.Room.Name,
            Type: snap.Room.Type,
            FromUsername: fromUsername,
            SentAtUtc: DateTime.UtcNow);

        // Per-user push over the CHAT hub. It used to go over this game
        // hub, but the game hub is only connected while the user is on a
        // game page — so an invite to someone browsing anywhere else in
        // the app was silently dropped. The chat hub is connected app-wide
        // for every signed-in user. Clients.User routes by the user UUID.
        await _chatHub.Clients.User(targetUserId).SendAsync("GameRoomInvite", invite);
        await Clients.Caller.SendAsync("InviteSent",
            new { inviteId, targetUserId });
    }

    /// <summary>
    /// Creator explicitly closes the room. Broadcasts a "RoomClosed"
    /// event so all members of the SignalR group can navigate back to
    /// chat. Then drops the session from the registry so it disappears
    /// from the Active Games panel.
    /// </summary>
    public async Task EndRoom(string slug)
    {
        if (IsGuest()) return;
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null) return;
        if (session.HostUserId != userId)
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Only the host can end the room." });
            return;
        }

        // Tell everyone in the room to bounce.
        await Clients.Group(RoomGroup(slug)).SendAsync(
            "RoomClosed",
            new { slug, reason = "Host closed the room." },
            Context.ConnectionAborted);

        // Fire-and-forget drop — we don't want the caller to wait on
        // the Redis cleanup. The broadcast above has already informed
        // every client.
        _ = Task.Run(async () =>
        {
            try { await _registry.DropAsync(slug); }
            catch (Exception ex) { _logger.LogWarning(ex, "DropAsync failed for {Slug}", slug); }
        });
    }

    // ───────────────────────────────────────────────────────────────
    //  LUDO (Sprint B) — server-authoritative; clients only render.
    //  All methods flush session events so the full board snapshot
    //  ("LudoState") reaches the room after every mutation.
    // ───────────────────────────────────────────────────────────────

    /// <summary>Late joiner / reconnect catch-up — full board to caller.</summary>
    public async Task GetLudoState(string slug)
    {
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not LudoSession ludo) return;
        var snap = await ludo.GetLudoStateAsync(Context.ConnectionAborted);
        await Clients.Caller.SendAsync("LudoState", snap, Context.ConnectionAborted);
    }

    public async Task LudoRoll(string slug)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not LudoSession) return;

        var payload = JsonSerializer.SerializeToElement(new { action = "roll" });
        var result = await session.SubmitMoveAsync(userId, payload, Context.ConnectionAborted);
        if (!result.Accepted)
            await Clients.Caller.SendAsync("Error", new { message = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    public async Task LudoMove(string slug, int tokenIndex)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not LudoSession) return;

        var payload = JsonSerializer.SerializeToElement(new { action = "move", token = tokenIndex });
        var result = await session.SubmitMoveAsync(userId, payload, Context.ConnectionAborted);
        if (!result.Accepted)
            await Clients.Caller.SendAsync("Error", new { message = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    public async Task AssignLudoSeat(string slug, string targetUserId, string color)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not LudoSession ludo) return;
        if (!Enum.TryParse<LudoColor>(color, ignoreCase: true, out var parsed))
        {
            await Clients.Caller.SendAsync("Error", new { message = "Invalid colour." });
            return;
        }

        var result = await ludo.AssignSeatAsync(
            userId, targetUserId, parsed, Context.ConnectionAborted);
        if (!result.Accepted)
            await Clients.Caller.SendAsync("Error", new { message = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    public async Task UnassignLudoSeat(string slug, string color)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not LudoSession ludo) return;
        if (!Enum.TryParse<LudoColor>(color, ignoreCase: true, out var parsed))
        {
            await Clients.Caller.SendAsync("Error", new { message = "Invalid colour." });
            return;
        }

        var result = await ludo.UnassignSeatAsync(userId, parsed, Context.ConnectionAborted);
        if (!result.Accepted)
            await Clients.Caller.SendAsync("Error", new { message = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    public async Task RequestLudoSeat(string slug)
    {
        if (IsGuest())
        {
            await Clients.Caller.SendAsync("LudoSeatAck",
                new { accepted = false, reason = "Sign up to play — guests can watch and chat." });
            return;
        }
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is not LudoSession ludo) return;

        var result = await ludo.RequestSeatAsync(userId, Context.ConnectionAborted);
        await Clients.Caller.SendAsync("LudoSeatAck",
            new { accepted = result.Accepted, reason = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    // ───────────────────────────────────────────────────────────────
    //  RequestQuizSeat (Quiz v2 director mode) — spectator raises a
    //  hand for a player seat. Host approves via SetQuizRole.
    // ───────────────────────────────────────────────────────────────
    public async Task RequestQuizSeat(string slug)
    {
        if (IsGuest())
        {
            await Clients.Caller.SendAsync("QuizSeatAck",
                new { accepted = false, reason = "Sign up to play — guests can watch and chat." });
            return;
        }
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null) return;
        if (session is not QuizSession quiz)
        {
            await Clients.Caller.SendAsync("QuizSeatAck",
                new { accepted = false, reason = "Seat requests are only for quiz rooms." });
            return;
        }

        var result = await quiz.RequestSeatAsync(userId, Context.ConnectionAborted);
        await Clients.Caller.SendAsync("QuizSeatAck",
            new { accepted = result.Accepted, reason = result.Reason });
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    // ───────────────────────────────────────────────────────────────
    //  SetQuizRole (Quiz v2 director mode) — host seats a spectator as
    //  Player or moves a Player back to the audience. Role arrives as
    //  a string ("Player"/"Spectator") and is parsed defensively.
    // ───────────────────────────────────────────────────────────────
    public async Task SetQuizRole(string slug, string targetUserId, string role)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null)
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Room not found." });
            return;
        }
        if (session is not QuizSession quiz)
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Seating is only available for quiz rooms." });
            return;
        }
        if (!Enum.TryParse<GameRole>(role, ignoreCase: true, out var parsedRole))
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Invalid role." });
            return;
        }

        var result = await quiz.SetRoleAsync(
            userId, targetUserId, parsedRole, Context.ConnectionAborted);
        if (!result.Accepted)
        {
            await Clients.Caller.SendAsync("Error", new { message = result.Reason });
            return;
        }
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    // ───────────────────────────────────────────────────────────────
    //  RematchQuiz (Quiz v2) — host-only, resets an Ended quiz back to
    //  Lobby with the same settings + participants, cleared scores.
    // ───────────────────────────────────────────────────────────────
    public async Task RematchQuiz(string slug)
    {
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null)
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Room not found." });
            return;
        }
        if (session is not QuizSession quiz)
        {
            await Clients.Caller.SendAsync("Error",
                new { message = "Rematch is only available for quiz rooms." });
            return;
        }

        var result = await quiz.RematchAsync(userId, Context.ConnectionAborted);
        if (!result.Accepted)
        {
            await Clients.Caller.SendAsync("Error", new { message = result.Reason });
            return;
        }
        await FlushSessionEventsAsync(session, Context.ConnectionAborted);
    }

    // ───────────────────────────────────────────────────────────────
    //  SendCheer (Quiz v2) — spectators (or anyone) hype the players.
    //  Ephemeral fire-and-forget: no persistence, straight broadcast.
    //  Emoji is whitelist-gated so arbitrary strings never hit the wire.
    // ───────────────────────────────────────────────────────────────
    public async Task SendCheer(string slug, string emoji)
    {
        if (string.IsNullOrWhiteSpace(slug)) return;
        if (emoji is not ("🔥" or "👏" or "😂" or "💀" or "🎉")) return;

        var userId = JwtService.GetUserId(Context.User!).ToString();
        var username = JwtService.GetUsername(Context.User!);

        await Clients.Group(RoomGroup(slug)).SendAsync(
            "CheerPushed",
            new { userId, username, emoji },
            Context.ConnectionAborted);
    }

    public async Task AcceptInvite(string inviteId)
    {
        if (IsGuest()) return;
        var userId = JwtService.GetUserId(Context.User!).ToString();

        var token = await _redis.GetStringAsync(
            ChatVerse.Domain.Constants.RedisKeys.GameInvite(inviteId));
        if (string.IsNullOrEmpty(token))
        {
            await Clients.Caller.SendAsync("InviteAck",
                new { accepted = false, reason = "Invite expired or invalid." });
            return;
        }
        var parts = token.Split(':');
        if (parts.Length != 3 || parts[1] != userId)
        {
            await Clients.Caller.SendAsync("InviteAck",
                new { accepted = false, reason = "Invite was not addressed to you." });
            return;
        }
        var slug = parts[2];
        await _redis.DeleteKeyAsync(ChatVerse.Domain.Constants.RedisKeys.GameInvite(inviteId));

        await Clients.Caller.SendAsync("InviteAck",
            new { accepted = true, slug });
    }

    // ───────────────────────────────────────────────────────────────
    //  SendChat — players + spectators
    // ───────────────────────────────────────────────────────────────

    public async Task SendChat(string slug, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        var userId = JwtService.GetUserId(Context.User!).ToString();
        var username = JwtService.GetUsername(Context.User!);
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null) return;

        // Look up the sender's role in the session so we can tag the
        // message. Cheaper than asking the session — we read the
        // snapshot, but session caches it in memory already.
        var snapshot = await session.GetSnapshotAsync(userId, Context.ConnectionAborted);
        var role = snapshot.ViewerRole ?? GameRole.Spectator;

        // Public game rooms → moderated; private (link-only) rooms → not,
        // per ModerationPolicy. Sessions clamp chat to 280 chars anyway.
        var isPublic = await _registry.IsPublicRoomAsync(slug);
        var checkText = text.Length > 280 ? text[..280] : text;
        if (!await _chatModerator.AllowAsync(userId, checkText, $"game:{slug}", isPrivate: !isPublic, Context.ConnectionAborted))
        {
            await Clients.Caller.SendAsync("Error", new { message = "Message removed by moderation." });
            return;
        }

        var msg = await session.AppendChatAsync(
            userId, username, role, text, Context.ConnectionAborted);

        await Clients.Group(RoomGroup(slug)).SendAsync("ChatMessage", msg);
    }

    // ───────────────────────────────────────────────────────────────
    //  LeaveRoom — explicit leave (vs disconnect)
    //
    //  Distinguishes between:
    //   • Non-host leaves   — only the caller is removed from the
    //                          participant list. Room stays alive for
    //                          everyone else.
    //   • HOST leaves       — broadcasts RoomClosed to all members
    //                          and drops the session from the registry.
    //                          Everyone gets navigated back to chat.
    //
    //  Done here (not in OnDisconnectedAsync) because a disconnect is
    //  often transient (refresh, network blip); LeaveRoom is the user's
    //  deliberate intent to abandon the room.
    // ───────────────────────────────────────────────────────────────

    public async Task LeaveRoom(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return;
        var userId = JwtService.GetUserId(Context.User!).ToString();
        var session = await _registry.GetOrLoadAsync(slug, Context.ConnectionAborted);
        if (session is null) return;

        var hostLeaving = session.HostUserId == userId;

        await session.LeaveAsync(userId, Context.ConnectionAborted);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, RoomGroup(slug));
        await _redis.DeleteKeyAsync($"conn:game:{Context.ConnectionId}");
        DetachConnection(slug, userId, Context.ConnectionId);

        await FlushSessionEventsAsync(session, Context.ConnectionAborted);

        // Host leaving = room closes for everyone. Broadcast + drop the
        // registry entry so Active Games panel + ListActive stop showing
        // it. The drop is fire-and-forget so the caller's RPC returns
        // immediately; the broadcast has already informed every client.
        if (hostLeaving)
        {
            await Clients.Group(RoomGroup(slug)).SendAsync(
                "RoomClosed",
                new { slug, reason = "Host left the room." },
                Context.ConnectionAborted);

            _ = Task.Run(async () =>
            {
                try { await _registry.DropAsync(slug); }
                catch (Exception ex) { _logger.LogWarning(ex, "DropAsync after host-leave failed for {Slug}", slug); }
            });
        }
    }

    // ───────────────────────────────────────────────────────────────
    //  Drain + broadcast pending session events
    // ───────────────────────────────────────────────────────────────

    private async Task FlushSessionEventsAsync(IGameSession session, CancellationToken ct)
    {
        // DrainEvents is part of the IGameSession contract — every
        // concrete session (Quiz, Jokes, future Chess…) exposes it.
        foreach (var ev in session.DrainEvents())
            await _ticker.BroadcastAsync(session.Slug, ev, ct);
    }
}
