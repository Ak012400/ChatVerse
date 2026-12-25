using Microsoft.Extensions.Options;

namespace ChatVerse.API.Moderation;

// ============================================================
//  ModerationPolicy — ONE place that decides where moderation runs.
//
//  Every moderation check in the app asks this service first, so a
//  surface can be switched on/off from configuration without a code
//  change or redeploy of logic. On Render, set environment variables
//  (double underscore = nesting), then redeploy/restart:
//
//    Moderation__Enabled=false                       master kill-switch
//    Moderation__PublicChat__AiText=true             public rooms + public events
//    Moderation__PrivateChat__AiText=false           private rooms + private events
//    Moderation__RandomVideo__TrustGate=false        random 1-on-1: low-trust block
//    Moderation__RandomVideo__NsfwScan=false         random 1-on-1: camera NSFW scan
//    Moderation__RandomGroupVideo__TrustGate=true    random group: low-trust block
//    Moderation__RandomGroupVideo__NsfwScan=true     random group: camera NSFW scan
//
//  The defaults below are the current product decision (Dec 2026):
//  moderate public chats and public events, leave private rooms/events
//  and random 1-on-1 video unmoderated for now, keep random group video
//  as it was. The NsfwScan flags run in the browser — the frontend reads
//  them from GET /api/moderation/policy.
//
//  Adding a new surface: add a property here, check it at the call site,
//  and (if the browser needs it) include it in ToClientDto().
// ============================================================

public sealed class ModerationPolicyOptions
{
    /// <summary>Master switch. false = no moderation anywhere.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Public chat rooms and public events (Mehfil, Debate, Roast…).</summary>
    public TextSurfaceOptions PublicChat { get; set; } = new() { AiText = true };

    /// <summary>Private (invite-only) chat rooms and private events.</summary>
    public TextSurfaceOptions PrivateChat { get; set; } = new() { AiText = false };

    /// <summary>Random 1-on-1 video with strangers.</summary>
    public VideoSurfaceOptions RandomVideo { get; set; } = new() { TrustGate = false, NsfwScan = false };

    /// <summary>Random group video with strangers.</summary>
    public VideoSurfaceOptions RandomGroupVideo { get; set; } = new() { TrustGate = true, NsfwScan = true };

    /// <summary>Dating features (Ghost Date, PYAAR LIVE, Love Triangle, Ghost
    /// room pairing) only for age-verified adults. OFF for now (Dec 2026
    /// decision); env <c>Moderation__DatingAdultsOnly=true</c> turns it on.
    /// Independent of the Enabled master switch — it's a safety gate.</summary>
    public bool DatingAdultsOnly { get; set; } = false;
}

/// <summary>Refuses dating-feature sign-ups from people who aren't
/// age-verified, when Moderation__DatingAdultsOnly is on.</summary>
public sealed class DatingAgeGate
{
    private readonly ModerationPolicy _policy;
    private readonly ChatVerse.Infrastructure.Services.UserState.UserStateService _userState;

    public DatingAgeGate(ModerationPolicy policy, ChatVerse.Infrastructure.Services.UserState.UserStateService userState)
    {
        _policy = policy;
        _userState = userState;
    }

    public async Task EnsureAllowedAsync(System.Security.Claims.ClaimsPrincipal user, string feature)
    {
        if (!_policy.DatingAdultsOnly) return;
        if (ChatVerse.API.Extensions.JwtService.GetIsGuest(user)
            || !await _userState.GetAgeVerifiedAsync(ChatVerse.API.Extensions.JwtService.GetUserId(user)))
            throw new Microsoft.AspNetCore.SignalR.HubException(
                $"{feature} is for verified adults (18+). Verify your age in Profile to join.");
    }
}

public sealed class TextSurfaceOptions
{
    /// <summary>Run AI text moderation (block / flag + trust penalty).</summary>
    public bool AiText { get; set; }
}

public sealed class VideoSurfaceOptions
{
    /// <summary>Refuse users below the "restricted" trust band.</summary>
    public bool TrustGate { get; set; }

    /// <summary>Browser-side NSFW self-scan of the user's own camera.</summary>
    public bool NsfwScan { get; set; }
}

public sealed class ModerationPolicy
{
    private readonly IOptionsMonitor<ModerationPolicyOptions> _options;

    public ModerationPolicy(IOptionsMonitor<ModerationPolicyOptions> options) => _options = options;

    private ModerationPolicyOptions O => _options.CurrentValue;

    /// <summary>Should AI text moderation run for a chat message?</summary>
    public bool ModerateChatText(bool isPrivate) =>
        O.Enabled && (isPrivate ? O.PrivateChat.AiText : O.PublicChat.AiText);

    public bool RandomVideoTrustGate => O.Enabled && O.RandomVideo.TrustGate;
    public bool RandomGroupVideoTrustGate => O.Enabled && O.RandomGroupVideo.TrustGate;
    public bool DatingAdultsOnly => O.DatingAdultsOnly;

    /// <summary>The flags the browser needs (non-sensitive).</summary>
    public object ToClientDto() => new
    {
        enabled = O.Enabled,
        randomVideo = new { nsfwScan = O.Enabled && O.RandomVideo.NsfwScan },
        randomGroupVideo = new { nsfwScan = O.Enabled && O.RandomGroupVideo.NsfwScan },
        datingAdultsOnly = O.DatingAdultsOnly,
    };
}
