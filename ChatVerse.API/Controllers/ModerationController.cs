using ChatVerse.API.Extensions;
using ChatVerse.API.Moderation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ChatVerse.API.Controllers;

// ============================================================
//  GET /api/moderation/policy
//  The moderation switches the browser needs (today: whether to run
//  the camera NSFW self-scan in random 1-on-1 / random group video).
//  Non-sensitive, so anonymous is fine. See Moderation/ModerationPolicy.cs.
// ============================================================

[ApiController]
[Route("api/moderation")]
public class ModerationController : ControllerBase
{
    private readonly ModerationPolicy _policy;

    public ModerationController(ModerationPolicy policy) => _policy = policy;

    [HttpGet("policy")]
    [AllowAnonymous]
    public IActionResult GetPolicy() => Ok(ApiResponse<object>.Ok(_policy.ToClientDto()));
}
