using ChatVerse.API.Extensions;
using ChatVerse.API.Hubs;
using ChatVerse.Domain.Entities;
using ChatVerse.Infrastructure.Persistence.MongoDB;
using ChatVerse.Infrastructure.Persistence.PostgreSQL;
using ChatVerse.Infrastructure.Persistence.Redis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;

namespace ChatVerse.API.Controllers;

// ============================================================
//  Connections — two people agree to be connected.
//
//  A direct call (ChatHub.InviteToCall) only rings someone you're
//  connected with, unless they set "calls from: everyone". Random 1-on-1,
//  random group and hosted group calls are NOT affected — matching stays
//  open to all. DMs stay open too.
//
//    GET    /api/connections                 → my connections + requests
//    GET    /api/connections/status/{userId} → none|outgoing|incoming|connected + canCall
//    POST   /api/connections/{userId}/request  body { source?: "direct"|"random" }
//    POST   /api/connections/{userId}/accept
//    POST   /api/connections/{userId}/decline
//    DELETE /api/connections/{userId}        → remove / cancel my request
//    GET|PUT /api/connections/settings       → { callsFrom: "connections"|"everyone" }
//
//  Live pushes on ChatHub (to the other person):
//    ConnectionRequest  { userId, username, source, requestedAt }
//    ConnectionAccepted { userId, username }
//    ConnectionChanged  { userId }   (lists should refresh; no toast)
// ============================================================
[ApiController]
[Route("api/connections")]
[Authorize]
public class ConnectionsController : ControllerBase
{
    private readonly MongoService _mongo;
    private readonly RedisService _redis;
    private readonly PostgresProcService _postgres;
    private readonly IHubContext<ChatHub> _chatHub;
    private readonly ILogger<ConnectionsController> _logger;

    private const int MaxRequestsPerDay = 20;
    private static readonly TimeSpan DeclineCooldown = TimeSpan.FromDays(3);
    private static readonly HashSet<string> CallsFromValues = new() { "connections", "everyone" };

    public ConnectionsController(
        MongoService mongo, RedisService redis, PostgresProcService postgres,
        IHubContext<ChatHub> chatHub, ILogger<ConnectionsController> logger)
    {
        _mongo = mongo;
        _redis = redis;
        _postgres = postgres;
        _chatHub = chatHub;
        _logger = logger;
    }

    private string MeId => JwtService.GetUserId(User).ToString();

    // ─── List ─────────────────────────────────────────────────

    [HttpGet("")]
    public async Task<IActionResult> List()
    {
        var me = MeId;
        var rows = await _mongo.GetConnectionsForUserAsync(me);
        var connections = rows.Where(c => c.Status == "accepted").Select(c => new
        {
            userId   = c.RequesterId == me ? c.AddresseeId : c.RequesterId,
            username = c.RequesterId == me ? c.AddresseeUsername : c.RequesterUsername,
            since    = c.RespondedAt ?? c.RequestedAt,
        });
        var incoming = rows.Where(c => c.Status == "pending" && c.AddresseeId == me).Select(c => new
        {
            userId      = c.RequesterId,
            username    = c.RequesterUsername,
            source      = c.Source,
            requestedAt = c.RequestedAt,
        });
        var outgoing = rows.Where(c => c.Status == "pending" && c.RequesterId == me).Select(c => new
        {
            userId = c.AddresseeId,
            // A random-call partner stays anonymous until they accept.
            username    = c.Source == "random" ? null : c.AddresseeUsername,
            source      = c.Source,
            requestedAt = c.RequestedAt,
        });
        return Ok(ApiResponse<object>.Ok(new { connections, incoming, outgoing }));
    }

    // ─── Status with one person ───────────────────────────────

    [HttpGet("status/{userId}")]
    public async Task<IActionResult> Status(string userId)
    {
        if (!Guid.TryParse(userId, out _)) return BadRequest(ApiResponse.Fail("Invalid user id"));
        var me = MeId;
        var c = await _mongo.GetConnectionAsync(me, userId);
        var status = StatusFor(c, me);
        var prefs = await _mongo.GetUserPrefsAsync(userId);
        var canCall = status == "connected" || prefs.CallsFrom == "everyone";
        return Ok(ApiResponse<object>.Ok(new { userId, status, canCall }));
    }

    private static string StatusFor(UserConnection? c, string me) => c switch
    {
        null => "none",
        { Status: "accepted" } => "connected",
        { Status: "pending" } when c.RequesterId == me => "outgoing",
        { Status: "pending" } => "incoming",
        _ => "none",   // declined looks like "none" to both sides
    };

    // ─── Request ──────────────────────────────────────────────

    public record ConnectRequestBody(string? Source);

    [HttpPost("{userId}/request")]
    public async Task<IActionResult> SendRequest(string userId, [FromBody] ConnectRequestBody? body)
    {
        if (JwtService.GetIsGuest(User))
            return StatusCode(403, ApiResponse.Fail("Sign up to connect with people."));
        if (!Guid.TryParse(userId, out var targetGuid)) return BadRequest(ApiResponse.Fail("Invalid user id"));
        var me = MeId;
        var meName = JwtService.GetUsername(User);
        if (userId == me) return BadRequest(ApiResponse.Fail("You can't connect with yourself."));
        var source = body?.Source == "random" ? "random" : "direct";

        if (!await _postgres.IsActiveRegisteredUserAsync(targetGuid))
            return NotFound(ApiResponse.Fail("That person can't receive connection requests (guest or inactive account)."));
        if (await _mongo.IsBlockedAsync(me, userId))
            return BadRequest(ApiResponse.Fail("You've blocked this person — unblock them first."));

        // From a random call, only to the person you're matched with RIGHT NOW.
        if (source == "random")
        {
            var partner = await _redis.GetStringAsync($"match:partner:{me}");
            if (partner != userId) return BadRequest(ApiResponse.Fail("That call has ended."));
        }

        var existing = await _mongo.GetConnectionAsync(me, userId);
        var status = StatusFor(existing, me);
        if (status == "connected" || status == "outgoing")
            return Ok(ApiResponse<object>.Ok(new { userId, status }));

        // They already asked me → asking back = accepting.
        if (status == "incoming")
        {
            var accepted = await _mongo.RespondToConnectionAsync(userId, me, accept: true);
            if (accepted is not null)
            {
                await _chatHub.Clients.User(userId).SendAsync("ConnectionAccepted", new { userId = me, username = meName });
                return Ok(ApiResponse<object>.Ok(new { userId, status = "connected" }));
            }
        }

        // If THEY blocked ME: look like it went through, change nothing
        // (same opaque behaviour as calls and DMs).
        if (await _mongo.IsBlockedAsync(userId, me))
            return Ok(ApiResponse<object>.Ok(new { userId, status = "outgoing" }));

        // I asked before and they said no → wait a few days.
        if (existing is { Status: "declined" } && existing.RequesterId == me
            && existing.RespondedAt is { } at && DateTime.UtcNow - at < DeclineCooldown)
            return StatusCode(429, ApiResponse.Fail("They declined recently. You can ask again in a few days."));

        var rateKey = $"conn:req:{me}";
        if (await _redis.GetCounterAsync(rateKey) >= MaxRequestsPerDay)
            return StatusCode(429, ApiResponse.Fail("You've sent a lot of requests today. Try again tomorrow."));
        await _redis.IncrementCounterAsync(rateKey, TimeSpan.FromDays(1));

        var target = await _postgres.GetUserAuthByIdAsync(targetGuid);
        var saved = await _mongo.PutConnectionRequestAsync(new UserConnection
        {
            RequesterId = me,
            RequesterUsername = meName,
            AddresseeId = userId,
            AddresseeUsername = target?.Username ?? "",
            Source = source,
        });

        await _chatHub.Clients.User(userId).SendAsync("ConnectionRequest", new
        {
            userId = me,
            username = meName,
            source,
            requestedAt = saved.RequestedAt,
        });
        _logger.LogInformation("Connection request {From} -> {To} ({Source})", me, userId, source);
        return Ok(ApiResponse<object>.Ok(new { userId, status = "outgoing" }));
    }

    // ─── Answer ───────────────────────────────────────────────

    [HttpPost("{userId}/accept")]
    public async Task<IActionResult> Accept(string userId)
    {
        var me = MeId;
        var row = await _mongo.RespondToConnectionAsync(userId, me, accept: true);
        if (row is null) return NotFound(ApiResponse.Fail("No pending request from this person."));
        await _chatHub.Clients.User(userId).SendAsync("ConnectionAccepted", new
        {
            userId = me,
            username = JwtService.GetUsername(User),
        });
        return Ok(ApiResponse<object>.Ok(new { userId, status = "connected", username = row.RequesterUsername }));
    }

    [HttpPost("{userId}/decline")]
    public async Task<IActionResult> Decline(string userId)
    {
        var me = MeId;
        var row = await _mongo.RespondToConnectionAsync(userId, me, accept: false);
        if (row is null) return NotFound(ApiResponse.Fail("No pending request from this person."));
        // Soft decline — the requester isn't told, their request just ends.
        await _chatHub.Clients.User(userId).SendAsync("ConnectionChanged", new { userId = me });
        return Ok(ApiResponse<object>.Ok(new { userId, status = "none" }));
    }

    // ─── Remove / cancel ──────────────────────────────────────

    [HttpDelete("{userId}")]
    public async Task<IActionResult> Remove(string userId)
    {
        var me = MeId;
        var c = await _mongo.GetConnectionAsync(me, userId);
        var status = StatusFor(c, me);
        // Remove a connection, or take back MY pending request. (A declined
        // row is kept so the decline cooldown still applies.)
        if (status is not ("connected" or "outgoing"))
            return NotFound(ApiResponse.Fail("Nothing to remove."));
        await _mongo.DeleteConnectionAsync(me, userId);
        await _chatHub.Clients.User(userId).SendAsync("ConnectionChanged", new { userId = me });
        return Ok(ApiResponse<object>.Ok(new { userId, status = "none" }));
    }

    // ─── Privacy setting ──────────────────────────────────────

    public record CallSettingsBody(string CallsFrom);

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings()
    {
        var prefs = await _mongo.GetUserPrefsAsync(MeId);
        return Ok(ApiResponse<object>.Ok(new { callsFrom = prefs.CallsFrom }));
    }

    [HttpPut("settings")]
    public async Task<IActionResult> PutSettings([FromBody] CallSettingsBody body)
    {
        var value = body?.CallsFrom ?? "";
        if (!CallsFromValues.Contains(value))
            return BadRequest(ApiResponse.Fail("callsFrom must be 'connections' or 'everyone'."));
        await _mongo.SetCallsFromAsync(MeId, value);
        return Ok(ApiResponse<object>.Ok(new { callsFrom = value }));
    }
}
