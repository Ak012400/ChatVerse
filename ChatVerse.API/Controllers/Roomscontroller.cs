using ChatVerse.API.Extensions;
using ChatVerse.API.Services;
using ChatVerse.Domain.Constants;
using ChatVerse.Domain.Entities;
using ChatVerse.Infrastructure.Persistence.MongoDB;
using ChatVerse.Infrastructure.Persistence.Redis;
using ChatVerse.Infrastructure.Services.UserState;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using System.Text.RegularExpressions;

namespace ChatVerse.API.Controllers;

[ApiController]
[Route("api/rooms")]
[Authorize]
public class RoomsController : ControllerBase
{
    private readonly MongoService _mongo;
    private readonly RedisService _redis;
    private readonly UserStateService _userState;
    private readonly ILogger<RoomsController> _logger;
    private readonly Microsoft.AspNetCore.SignalR.IHubContext<ChatVerse.API.Hubs.ChatHub> _chatHub;

    public RoomsController(
        MongoService mongo,
        RedisService redis,
        UserStateService userState,
        ILogger<RoomsController> logger,
        Microsoft.AspNetCore.SignalR.IHubContext<ChatVerse.API.Hubs.ChatHub> chatHub)
    {
        _mongo = mongo;
        _redis = redis;
        _userState = userState;
        _logger = logger;
        _chatHub = chatHub;
    }

    private const string NeedsApproval = "This room needs the owner's approval to enter.";

    /// <summary>Access status of the caller for this room (see RoomAccess).</summary>
    private Task<string> AccessAsync(Room room) =>
        RoomAccess.GetStatusAsync(_mongo, _redis, room,
            JwtService.GetUserId(User).ToString(), JwtService.GetUsername(User));

    // ============================================================
    //  GET /api/rooms
    //  All active *public* rooms with live active count. Private
    //  rooms (user-created, invite-only) never surface here.
    // ============================================================
    [HttpGet]
    public async Task<IActionResult> GetRooms()
    {
        var ageVerified = await _userState.GetAgeVerifiedAsync(JwtService.GetUserId(User));
        var rooms = await _mongo.GetActiveRoomsAsync();

        // Filter: hide private rooms entirely; hide 18+ rooms unless verified.
        var filtered = rooms
            .Where(r => !r.IsPrivate)
            .Where(r => r.Category != "18plus" || ageVerified)
            .ToList();

        // Enrich with live Redis counts
        var result = await Task.WhenAll(filtered.Select(async r =>
        {
            var liveCount = await _redis.GetRoomActiveCountAsync(r.Slug);
            return new
            {
                slug = r.Slug,
                displayName = r.DisplayName,
                description = r.Description,
                category = r.Category,
                iconEmoji = r.IconEmoji,
                activeNow = liveCount > 0 ? liveCount : r.Stats.ActiveNow,
                totalMessages = r.Stats.TotalMessages
            };
        }));

        return Ok(ApiResponse<object>.Ok(result));
    }

    // ============================================================
    //  GET /api/rooms/{slug}
    //  Single room details
    // ============================================================
    [HttpGet("{slug}")]
    public async Task<IActionResult> GetRoom(string slug)
    {
        var ageVerified = await _userState.GetAgeVerifiedAsync(JwtService.GetUserId(User));
        var room = await _mongo.GetRoomBySlugAsync(slug);

        if (room == null || !room.IsActive)
            return NotFound(ApiResponse.Fail("Room not found"));

        if (room.Category == "18plus" && !ageVerified)
            return StatusCode(403, ApiResponse.Fail("Age verification required"));

        if (!RoomAccess.CanEnter(await AccessAsync(room)))
            return StatusCode(403, ApiResponse.Fail(NeedsApproval));

        var liveCount = await _redis.GetRoomActiveCountAsync(slug);

        return Ok(ApiResponse<object>.Ok(new
        {
            slug = room.Slug,
            displayName = room.DisplayName,
            description = room.Description,
            category = room.Category,
            iconEmoji = room.IconEmoji,
            rules = room.Rules,
            activeNow = liveCount > 0 ? liveCount : room.Stats.ActiveNow,
            totalMessages = room.Stats.TotalMessages
        }));
    }

    // ============================================================
    //  GET /api/rooms/{slug}/messages?skip=0&limit=50
    //  Paginated message history (REST fallback — SignalR is primary)
    // ============================================================
    [HttpGet("{slug}/messages")]
    public async Task<IActionResult> GetMessages(
        string slug,
        [FromQuery] int skip = 0,
        [FromQuery] int limit = 50)
    {
        var ageVerified = await _userState.GetAgeVerifiedAsync(JwtService.GetUserId(User));
        var room = await _mongo.GetRoomBySlugAsync(slug);

        if (room == null || !room.IsActive)
            return NotFound(ApiResponse.Fail("Room not found"));

        if (room.Category == "18plus" && !ageVerified)
            return StatusCode(403, ApiResponse.Fail("Age verification required"));

        // Private history used to be readable by anyone who knew the slug.
        if (!RoomAccess.CanEnter(await AccessAsync(room)))
            return StatusCode(403, ApiResponse.Fail(NeedsApproval));

        // Clamp limit
        limit = Math.Clamp(limit, 1, 100);

        var messages = await _mongo.GetRoomMessagesAsync(slug, skip, limit);

        var result = messages.Select(m => new
        {
            id = m.Id,
            senderId = m.SenderId,
            senderName = m.SenderName,
            senderAvatar = m.SenderAvatarUrl,
            content = m.Content,
            type = m.Type,
            mediaUrl = m.MediaUrl,
            replyTo = m.ReplyTo,
            reactions = m.Reactions,
            modStatus = m.Moderation.Status,
            // Include Spotify embed in REST history so embeds survive a
            // cold reload, not just live SignalR broadcasts.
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
        });

        return Ok(ApiResponse<object>.Ok(new
        {
            roomSlug = slug,
            skip,
            limit,
            messages = result
        }));
    }

    // ============================================================
    //  GET /api/rooms/{slug}/spotify-tracks?limit=20
    //  Last N Spotify-bearing messages — powers the Music Lounge
    //  jukebox panel without forcing the client to fetch the full
    //  message history and filter on its own.
    // ============================================================
    [HttpGet("{slug}/spotify-tracks")]
    public async Task<IActionResult> GetSpotifyTracks(
        string slug,
        [FromQuery] int limit = 20)
    {
        var room = await _mongo.GetRoomBySlugAsync(slug);
        if (room == null)
            return NotFound(ApiResponse.Fail("Room not found"));

        var ageVerified = await _userState.GetAgeVerifiedAsync(JwtService.GetUserId(User));
        if (room.Category == "18plus" && !ageVerified)
            return StatusCode(403, ApiResponse.Fail("Age verification required"));
        if (!RoomAccess.CanEnter(await AccessAsync(room)))
            return StatusCode(403, ApiResponse.Fail(NeedsApproval));

        var messages = await _mongo.GetRoomSpotifyTracksAsync(slug, limit);

        // Newest first — frontend "Now Playing" = index 0.
        var tracks = messages
            .Where(m => m.Spotify != null)
            .Select(m => new
            {
                messageId = m.Id,
                senderId = m.SenderId,
                senderName = m.SenderName,
                senderAvatar = m.SenderAvatarUrl,
                caption = m.Content,
                spotify = new
                {
                    kind = m.Spotify!.Kind,
                    spotifyId = m.Spotify.SpotifyId,
                    embedUrl = m.Spotify.EmbedUrl,
                    webUrl = m.Spotify.WebUrl,
                    title = m.Spotify.Title,
                    thumbnailUrl = m.Spotify.ThumbnailUrl,
                },
                reactions = m.Reactions,
                createdAt = m.CreatedAt,
            });

        return Ok(ApiResponse<object>.Ok(new
        {
            roomSlug = slug,
            count = messages.Count,
            tracks,
        }));
    }

    // ============================================================
    //  POST /api/rooms
    //  Create a private/user-defined room. Trust gate keeps low-score
    //  accounts from spawning throwaway rooms.
    // ============================================================
    [HttpPost]
    public async Task<IActionResult> CreateRoom([FromBody] CreateRoomRequest req)
    {
        if (JwtService.GetIsGuest(User))
            return StatusCode(403, ApiResponse.Fail("Sign up to create rooms"));

        // Fresh trust read so a recently-penalised user can't keep
        // creating throwaway rooms with a stale JWT.
        var trustScore = await _userState.GetTrustScoreAsync(JwtService.GetUserId(User));
        if (trustScore < TrustBands.RestrictedMax)
            return StatusCode(403, ApiResponse.Fail(
                "Trust score too low to create rooms. Minimum required: 41"));

        if (string.IsNullOrWhiteSpace(req.DisplayName) || req.DisplayName.Length < 3 || req.DisplayName.Length > 60)
            return BadRequest(ApiResponse.Fail("Room name must be 3–60 characters"));

        var meId = JwtService.GetUserId(User).ToString();

        // Slug: kebab-case of display-name + 6-char suffix for uniqueness.
        var baseSlug = Regex.Replace(req.DisplayName.ToLower(), @"[^a-z0-9]+", "-").Trim('-');
        if (string.IsNullOrEmpty(baseSlug)) baseSlug = "room";
        var slug = $"{baseSlug[..Math.Min(baseSlug.Length, 40)]}-{Guid.NewGuid().ToString("N")[..6]}";

        var inviteToken = Guid.NewGuid().ToString("N");

        var room = new Room
        {
            Slug         = slug,
            DisplayName  = req.DisplayName.Trim(),
            Description  = req.Description?.Trim(),
            Category     = string.IsNullOrWhiteSpace(req.Category) ? "public" : req.Category!.ToLower(),
            IconEmoji    = string.IsNullOrWhiteSpace(req.IconEmoji) ? "💬" : req.IconEmoji,
            Rules        = req.Rules?.ToList() ?? new(),
            CreatedBy    = meId,
            IsActive     = true,
            IsPrivate    = true,           // user-created → invite-only
            InviteToken  = inviteToken,    // persisted so we can look up later
            CreatedAt    = DateTime.UtcNow,
        };

        await _mongo.InsertRoomAsync(room);

        // The creator joins their own room implicitly so it shows up in
        // their sidebar without an extra round-trip.
        await _redis.AddJoinedRoomAsync(meId, slug);
        await _mongo.UpsertApprovedRoomMemberAsync(slug, meId, JwtService.GetUsername(User), decidedBy: meId);

        _logger.LogInformation("Private room {Slug} created by {UserId}", slug, meId);

        return Ok(ApiResponse<object>.Ok(new
        {
            slug,
            displayName = room.DisplayName,
            description = room.Description,
            category    = room.Category,
            iconEmoji   = room.IconEmoji,
            createdBy   = meId,
            inviteToken,
            inviteUrl   = $"/rooms/join/{inviteToken}",
        }, "Room created"));
    }

    // ============================================================
    //  GET /api/rooms/join/{token}
    //  Public preview — returns minimal info for a share-link page.
    // ============================================================
    [AllowAnonymous]
    [HttpGet("join/{token}")]
    public async Task<IActionResult> PreviewByInvite(string token)
    {
        var room = await _mongo.GetRoomByInviteTokenAsync(token);
        if (room == null || !room.IsActive)
            return NotFound(ApiResponse.Fail("Invite is invalid or expired"));

        return Ok(ApiResponse<object>.Ok(new
        {
            slug        = room.Slug,
            displayName = room.DisplayName,
            description = room.Description,
            iconEmoji   = room.IconEmoji,
            category    = room.Category,
        }));
    }

    // ============================================================
    //  POST /api/rooms/join/{token}
    //  Actually joins the current user (guest or registered) to a
    //  private room. Adds the slug to their joined-rooms set so it
    //  appears in their "My rooms" sidebar from now on.
    // ============================================================
    [HttpPost("join/{token}")]
    public async Task<IActionResult> JoinByInvite(string token)
    {
        var meId = JwtService.GetUserId(User).ToString();
        var meName = JwtService.GetUsername(User);

        var room = await _mongo.GetRoomByInviteTokenAsync(token);
        if (room == null || !room.IsActive)
            return NotFound(ApiResponse.Fail("Invite is invalid or expired"));

        var status = await AccessAsync(room);
        if (!RoomAccess.CanEnter(status))
        {
            // The invite link no longer lets people straight in: it files an
            // entry request the room's creator approves or declines.
            var member = await _mongo.RequestRoomJoinAsync(room.Slug, meId, meName);
            status = member.Status;
            if (status == "pending")
            {
                // One owner ping per requester per 10 min — re-clicking the
                // link must not spam the creator.
                var pingKey = $"roomreq:ping:{room.Slug}:{meId}";
                if (await _redis.GetCounterAsync(pingKey) == 0)
                {
                    await _redis.IncrementCounterAsync(pingKey, TimeSpan.FromMinutes(10));
                    await _chatHub.Clients.User(room.CreatedBy!).SendAsync("RoomJoinRequest", new
                    {
                        roomSlug    = room.Slug,
                        roomName    = room.DisplayName,
                        userId      = meId,
                        username    = meName,
                        requestedAt = member.RequestedAt,
                    });
                }
                _logger.LogInformation("User {UserId} requested to join room {Slug}", meId, room.Slug);
            }
        }

        if (RoomAccess.CanEnter(status))
            await _redis.AddJoinedRoomAsync(meId, room.Slug);   // sidebar "My rooms"

        return Ok(ApiResponse<object>.Ok(new
        {
            slug        = room.Slug,
            displayName = room.DisplayName,
            description = room.Description,
            iconEmoji   = room.IconEmoji,
            category    = room.Category,
            status,                                   // owner | approved | pending | declined
        }, RoomAccess.CanEnter(status) ? "Joined room" : "Request sent to the room owner"));
    }

    // ============================================================
    //  GET /api/rooms/{slug}/access
    //  The caller's entry status — lets the room page show "waiting for
    //  approval" instead of an empty, silently-broken chat.
    // ============================================================
    [HttpGet("{slug}/access")]
    public async Task<IActionResult> GetAccess(string slug)
    {
        var room = await _mongo.GetRoomBySlugAsync(slug);
        if (room == null || !room.IsActive) return NotFound(ApiResponse.Fail("Room not found"));
        var status = await AccessAsync(room);
        return Ok(ApiResponse<object>.Ok(new
        {
            slug, status, canEnter = RoomAccess.CanEnter(status),
            displayName = room.DisplayName, iconEmoji = room.IconEmoji,
        }));
    }

    // ============================================================
    //  POST /api/rooms/{slug}/request
    //  Ask to enter a user-created room from inside the app (e.g. after
    //  a decline, or when opened by slug instead of the invite link).
    // ============================================================
    [HttpPost("{slug}/request")]
    public async Task<IActionResult> RequestEntry(string slug)
    {
        var room = await _mongo.GetRoomBySlugAsync(slug);
        if (room == null || !room.IsActive) return NotFound(ApiResponse.Fail("Room not found"));

        var status = await AccessAsync(room);
        if (RoomAccess.CanEnter(status))
            return Ok(ApiResponse<object>.Ok(new { slug, status }));

        // Re-request after a decline at most every 10 minutes.
        var meId = JwtService.GetUserId(User).ToString();
        var meName = JwtService.GetUsername(User);
        var limitKey = $"roomreq:retry:{slug}:{meId}";
        if (status == "declined" && await _redis.GetCounterAsync(limitKey) > 0)
            return StatusCode(429, ApiResponse.Fail("The owner declined recently. Try again in a few minutes."));
        await _redis.IncrementCounterAsync(limitKey, TimeSpan.FromMinutes(10));

        var member = await _mongo.RequestRoomJoinAsync(slug, meId, meName);
        if (member.Status == "pending")
        {
            await _chatHub.Clients.User(room.CreatedBy!).SendAsync("RoomJoinRequest", new
            {
                roomSlug = slug, roomName = room.DisplayName, userId = meId, username = meName,
                requestedAt = member.RequestedAt,
            });
        }
        return Ok(ApiResponse<object>.Ok(new { slug, status = member.Status }, "Request sent to the room owner"));
    }

    // ============================================================
    //  GET /api/rooms/{slug}/requests        (owner only)
    //  POST /api/rooms/{slug}/requests/{userId}/approve|decline
    // ============================================================
    [HttpGet("{slug}/requests")]
    public async Task<IActionResult> GetRequests(string slug)
    {
        var room = await _mongo.GetRoomBySlugAsync(slug);
        if (room == null) return NotFound(ApiResponse.Fail("Room not found"));
        if (room.CreatedBy != JwtService.GetUserId(User).ToString())
            return StatusCode(403, ApiResponse.Fail("Only the room owner can see entry requests"));

        var pending = await _mongo.GetPendingRoomRequestsAsync(slug);
        return Ok(ApiResponse<object>.Ok(pending.Select(m => new
        {
            userId = m.UserId, username = m.Username, requestedAt = m.RequestedAt,
        })));
    }

    [HttpPost("{slug}/requests/{userId}/approve")]
    public Task<IActionResult> ApproveRequest(string slug, string userId) => DecideAsync(slug, userId, approve: true);

    [HttpPost("{slug}/requests/{userId}/decline")]
    public Task<IActionResult> DeclineRequest(string slug, string userId) => DecideAsync(slug, userId, approve: false);

    private async Task<IActionResult> DecideAsync(string slug, string userId, bool approve)
    {
        var meId = JwtService.GetUserId(User).ToString();
        var room = await _mongo.GetRoomBySlugAsync(slug);
        if (room == null || !room.IsActive) return NotFound(ApiResponse.Fail("Room not found"));
        if (room.CreatedBy != meId)
            return StatusCode(403, ApiResponse.Fail("Only the room owner can approve entry"));

        var member = await _mongo.DecideRoomJoinAsync(slug, userId, approve, meId);
        if (member == null)
            return NotFound(ApiResponse.Fail("No pending request from this user"));

        if (approve) await _redis.AddJoinedRoomAsync(userId, slug);

        await _chatHub.Clients.User(userId).SendAsync("RoomJoinDecision", new
        {
            roomSlug = slug, roomName = room.DisplayName, iconEmoji = room.IconEmoji, approved = approve,
        });
        _logger.LogInformation("Room {Slug}: owner {Owner} {Decision} {UserId}",
            slug, meId, approve ? "approved" : "declined", userId);

        return Ok(ApiResponse<object>.Ok(new { slug, userId, status = member.Status }));
    }

    // ============================================================
    //  GET /api/rooms/mine
    //  The user's joined private rooms — kept separate from /rooms
    //  so the public list stays cacheable. Returns same shape as
    //  /rooms so the sidebar can render them uniformly.
    // ============================================================
    [HttpGet("mine")]
    public async Task<IActionResult> GetMyRooms()
    {
        var meId = JwtService.GetUserId(User).ToString();
        // Redis joined-set (fast, but in-memory on the free tier) ∪ approved
        // memberships in Mongo (survive a Redis wipe).
        var slugs = (await _redis.GetJoinedRoomsAsync(meId))
            .Union(await _mongo.GetApprovedRoomSlugsAsync(meId))
            .Distinct().ToList();
        if (slugs.Count == 0) return Ok(ApiResponse<object>.Ok(Array.Empty<object>()));

        var rooms = await _mongo.GetRoomsBySlugsAsync(slugs);

        // Prune any slugs that no longer resolve to an active room.
        var aliveSlugs = rooms.Select(r => r.Slug).ToHashSet();
        foreach (var stale in slugs.Where(s => !aliveSlugs.Contains(s)))
            _ = _redis.RemoveJoinedRoomAsync(meId, stale);

        var result = await Task.WhenAll(rooms.Select(async r =>
        {
            var live = await _redis.GetRoomActiveCountAsync(r.Slug);
            return new
            {
                slug          = r.Slug,
                displayName   = r.DisplayName,
                description   = r.Description,
                category      = r.Category,
                iconEmoji     = r.IconEmoji,
                activeNow     = live > 0 ? live : r.Stats.ActiveNow,
                totalMessages = r.Stats.TotalMessages,
                isPrivate     = true,
            };
        }));

        return Ok(ApiResponse<object>.Ok(result));
    }

    // ============================================================
    //  DELETE /api/rooms/{slug}
    //  Only the original creator may deactivate (Phase 1 — no admin
    //  override yet beyond the admin dashboard).
    // ============================================================
    [HttpDelete("{slug}")]
    public async Task<IActionResult> DeactivateRoom(string slug)
    {
        var meId = JwtService.GetUserId(User).ToString();
        var room = await _mongo.GetRoomBySlugAsync(slug);
        if (room == null) return NotFound(ApiResponse.Fail("Room not found"));
        if (room.CreatedBy != meId)
            return StatusCode(403, ApiResponse.Fail("Only the creator can close this room"));

        await _mongo.DeactivateRoomAsync(slug);
        _logger.LogInformation("Room {Slug} deactivated by {UserId}", slug, meId);
        return Ok(ApiResponse.Ok("Room closed"));
    }
}

public record CreateRoomRequest(
    [System.ComponentModel.DataAnnotations.Required] string DisplayName,
    string? Description,
    string? Category,
    string? IconEmoji,
    IEnumerable<string>? Rules
);