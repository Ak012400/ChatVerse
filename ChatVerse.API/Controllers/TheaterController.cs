using ChatVerse.API.Extensions;
using ChatVerse.Domain.Constants;
using ChatVerse.Infrastructure.Persistence.Redis;
using ChatVerse.Infrastructure.Services.LiveKit;
using ChatVerse.Infrastructure.Services.UserState;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;

namespace ChatVerse.API.Controllers;

/// <summary>
/// Watch-party rooms — up to 10 friends sharing one user's screen via
/// LiveKit's screen-share track plus per-participant video tiles. The
/// "host" of the moment is just whichever participant currently has a
/// screen-share track published; LiveKit's track ownership model means
/// the rotation happens client-side without server bookkeeping.
///
/// Mobile reality: phone browsers can't INITIATE getDisplayMedia, but
/// they can VIEW a shared screen — so the client lets phone users join
/// as viewers and hides the "Share screen" button automatically.
///
/// Copyright note: this controller doesn't ship/proxy any media. It
/// only provisions LiveKit rooms and tokens. What participants choose
/// to put on their screens is their responsibility — same as on Zoom
/// or Google Meet. The client surfaces a disclaimer banner.
/// </summary>
[ApiController]
[Route("api/theater")]
[Authorize]
public class TheaterController : ControllerBase
{
    private readonly LiveKitService _liveKit;
    private readonly RedisService _redis;
    private readonly UserStateService _userState;
    private readonly ILogger<TheaterController> _logger;
    private readonly Microsoft.AspNetCore.SignalR.IHubContext<ChatVerse.API.Hubs.ChatHub> _chatHub;

    private static string TheaterKey(string roomName) => Theater.MetaKey(roomName);

    public TheaterController(
        LiveKitService liveKit,
        RedisService redis,
        UserStateService userState,
        ILogger<TheaterController> logger,
        Microsoft.AspNetCore.SignalR.IHubContext<ChatVerse.API.Hubs.ChatHub> chatHub)
    {
        _liveKit = liveKit;
        _redis = redis;
        _userState = userState;
        _logger = logger;
        _chatHub = chatHub;
    }

    // ============================================================
    //  POST /api/theater/create
    //  Host creates a watch party. Returns LiveKit token + room name.
    // ============================================================
    [HttpPost("create")]
    public async Task<IActionResult> Create([FromBody] CreateTheaterRequest req)
    {
        var userGuid = JwtService.GetUserId(User);
        var userId = userGuid.ToString();
        var username = JwtService.GetUsername(User);

        // Trust gate — same threshold as group calls / video chat. Stops
        // brand-new accounts from spinning up rooms to harvest viewers.
        var trustScore = await _userState.GetTrustScoreAsync(userGuid);
        if (trustScore < TrustBands.RestrictedMax)
            return StatusCode(403, ApiResponse.Fail(
                "Trust score too low for theater rooms. Minimum required: 41"));

        if (string.IsNullOrWhiteSpace(req.Title) || req.Title.Length < 3 || req.Title.Length > 60)
            return BadRequest(ApiResponse.Fail("Title must be 3–60 characters"));

        // Slug carries the th- prefix so the client router can detect
        // theater rooms without an extra round-trip.
        var roomName = $"{Theater.SlugPrefix}{SanitizeRoomName(req.Title)}-{Guid.NewGuid().ToString("N")[..6]}";

        var created = await _liveKit.CreateRoomAsync(
            roomName,
            emptyTimeoutSeconds: Theater.EmptyTimeoutSeconds,
            maxParticipants: Theater.MaxParticipants);

        if (!created)
            return StatusCode(500, ApiResponse.Fail("Could not create theater room"));

        // Lightweight metadata so the client can render a card on the
        // active-rooms list before any tokens are issued.
        await _redis.SetStringAsync(
            TheaterKey(roomName),
            $"{userId}:{username}:{req.Title}:{DateTime.UtcNow:O}",
            Theater.MaxLifetime);   // was 4h while the room itself lives 8h

        var token = _liveKit.GenerateToken(roomName: roomName, userId: userId, username: username);

        _logger.LogInformation("Theater room created: {Room} by {User}", roomName, userId);

        return Ok(ApiResponse<object>.Ok(new
        {
            roomName,
            token,
            serverUrl = _liveKit.GetServerUrl(),
            title = req.Title,
            maxParticipants = Theater.MaxParticipants,
            shareLink = $"/theater/{roomName}",
        }));
    }

    // ============================================================
    //  POST /api/theater/token   { roomName }
    //  A viewer joins an existing room. Capacity check stops the
    //  11th joiner — LiveKit enforces this server-side too, but we
    //  give a friendlier error before they try.
    // ============================================================
    [HttpPost("token")]
    public async Task<IActionResult> JoinToken([FromBody] JoinTheaterRequest req)
    {
        var userGuid = JwtService.GetUserId(User);
        var userId = userGuid.ToString();
        var username = JwtService.GetUsername(User);

        var trustScore = await _userState.GetTrustScoreAsync(userGuid);
        if (trustScore < TrustBands.RestrictedMax)
            return StatusCode(403, ApiResponse.Fail(
                "Trust score too low to join theater rooms"));

        if (string.IsNullOrWhiteSpace(req.RoomName) || !req.RoomName.StartsWith(Theater.SlugPrefix))
            return BadRequest(ApiResponse.Fail("Invalid theater room name"));

        // The room must still exist. Before, any made-up "th-…" name (or an
        // ENDED room's old link) got a token and LiveKit quietly created a
        // fresh room — "End room" didn't actually stop anyone rejoining.
        var meta = await _redis.GetStringAsync(TheaterKey(req.RoomName));
        if (string.IsNullOrEmpty(meta))
            return NotFound(ApiResponse.Fail("This theater has ended or doesn't exist."));
        // Removed by the creator → can't walk back in with the same link.
        if (await _redis.KeyExistsAsync(Theater.BanKey(req.RoomName, userId)))
            return StatusCode(403, ApiResponse.Fail("You were removed from this theater."));

        var participants = await _liveKit.GetRoomParticipantsAsync(req.RoomName);
        if (participants.Count >= Theater.MaxParticipants)
            return StatusCode(409, ApiResponse.Fail(
                $"Theater is full ({Theater.MaxParticipants} max)"));

        var token = _liveKit.GenerateToken(roomName: req.RoomName, userId: userId, username: username);

        return Ok(ApiResponse<object>.Ok(new
        {
            token,
            serverUrl = _liveKit.GetServerUrl(),
            roomName = req.RoomName,
            currentParticipants = participants.Count,
            maxParticipants = Theater.MaxParticipants,
        }));
    }

    // ============================================================
    //  GET /api/theater/active
    //  Lobby listing — shows currently-running theaters so a user
    //  can browse and join without an invite link.
    // ============================================================
    [HttpGet("active")]
    public async Task<IActionResult> ListActive()
    {
        // Theater rooms are private, invite-only. This used to list EVERY
        // running theater to every user (names included), which let anyone
        // walk into a stranger's watch party. Now: only the caller's own.
        var me = JwtService.GetUserId(User).ToString();
        var rooms = await _liveKit.ListActiveRoomsAsync();
        var theaters = new List<object>();
        foreach (var r in rooms.Where(r => r.Name.StartsWith(Theater.SlugPrefix)))
        {
            var (creatorId, _) = Theater.CreatorFromMeta(await _redis.GetStringAsync(TheaterKey(r.Name)));
            if (creatorId != me) continue;
            theaters.Add(new
            {
                roomName = r.Name,
                participants = r.NumParticipants,
                maxParticipants = Theater.MaxParticipants,
                createdAt = DateTimeOffset.FromUnixTimeSeconds(r.CreationTime).ToString("o"),
            });
        }

        return Ok(ApiResponse<object>.Ok(new { theaters }));
    }

    // ============================================================
    //  DELETE /api/theater/{roomName}
    //  The room's creator closes it for everyone.
    //
    //  This used to delete ANY LiveKit room for ANY signed-in user — not
    //  even limited to theater rooms — so anyone could end other people's
    //  group calls, PYAAR couple rooms or direct calls by name.
    // ============================================================
    [HttpDelete("{roomName}")]
    public async Task<IActionResult> End(string roomName)
    {
        var userId = JwtService.GetUserId(User).ToString();
        if (string.IsNullOrWhiteSpace(roomName) || !roomName.StartsWith(Theater.SlugPrefix))
            return BadRequest(ApiResponse.Fail("Invalid theater room name"));
        var (creatorId, _) = Theater.CreatorFromMeta(await _redis.GetStringAsync(TheaterKey(roomName)));
        if (string.IsNullOrEmpty(creatorId))
            return NotFound(ApiResponse.Fail("This theater has ended or doesn't exist."));
        if (creatorId != userId)
            return StatusCode(403, ApiResponse.Fail("Only the room creator can close it."));

        await _chatHub.Clients.Group($"theater:{roomName}").SendAsync("TheaterEnded", new
        {
            reason = "creator_ended",
            byUsername = JwtService.GetUsername(User),
            at = DateTime.UtcNow,
        });
        await _liveKit.DeleteRoomAsync(roomName);
        await _redis.DeleteKeyAsync(TheaterKey(roomName));
        foreach (var k in new[] { $"theater:state:{roomName}", $"theater:creator:{roomName}", $"theater:{roomName}" })
            await _redis.DeleteKeyAsync(k);
        _logger.LogInformation("Theater room closed: {Room} by {User}", roomName, userId);
        return Ok(ApiResponse.Ok("Theater closed"));
    }

    // ── Helpers ─────────────────────────────────────────────────
    private static string SanitizeRoomName(string raw)
    {
        var s = new string(raw.ToLowerInvariant().Replace(' ', '-')
            .Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());
        return s.Length > 40 ? s[..40] : s;
    }
}

public record CreateTheaterRequest(string Title);
public record JoinTheaterRequest(string RoomName);
