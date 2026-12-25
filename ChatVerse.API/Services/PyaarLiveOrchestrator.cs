using ChatVerse.API.Hubs;
using ChatVerse.Domain.Entities;
using ChatVerse.Infrastructure.Persistence.MongoDB;
using ChatVerse.Infrastructure.Persistence.PostgreSQL;
using Microsoft.AspNetCore.SignalR;

namespace ChatVerse.API.Services;

// ============================================================
//  PyaarLiveOrchestrator — Saturday 8pm IST show lifecycle.
//
//  Minute tick handles:
//    A) FORM at Saturday 8pm IST. Picks 20 from pending pool,
//       random-shuffles, pairs into 10 couples, opens show with
//       Round 1 (Icebreaker, 30 min). Push ShowStarted to all.
//    B) ADVANCE rounds when current round window closes:
//       Round 1 → Round 2 (Free chat, 45 min)
//       Round 2 → ELIMINATION (bottom 3 by votes) → Round 3 (Deeper Q's, 30 min)
//       Round 3 → Round 4 (Final pitch, 15 min)
//       Round 4 → COMPLETION (top 3 by votes + ShowEnded push)
//    C) Idempotent — each phase only fires once per show.
//
//  MVP: single region (IST). Multi-region (USA/EU/APAC) folds in
//  by repeating this loop with different cron windows + a region
//  field on the show row. Documented in PROGRESS.
// ============================================================

public sealed class PyaarLiveOrchestrator : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<PyaarLiveHub> _hub;
    private readonly ILogger<PyaarLiveOrchestrator> _logger;

    private static readonly TimeSpan Cadence = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    // Round timings — keep in one place so future tuning is easy.
    private const int Round1Minutes = 30;   // Icebreaker
    private const int Round2Minutes = 45;   // Free chat
    private const int Round3Minutes = 30;   // Deeper Q's
    private const int Round4Minutes = 15;   // Final pitch

    private string _lastFormedEvent = "";

    public PyaarLiveOrchestrator(
        IServiceScopeFactory scopeFactory,
        IHubContext<PyaarLiveHub> hub,
        ILogger<PyaarLiveOrchestrator> logger)
    {
        _scopeFactory = scopeFactory;
        _hub = hub;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _logger.LogInformation("PyaarLiveOrchestrator started (cadence: {Sec}s)", Cadence.TotalSeconds);
        try { await Task.Delay(StartupDelay, ct); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogError(ex, "PYAAR LIVE tick failed; will retry"); }
            try { await Task.Delay(Cadence, ct); }
            catch (OperationCanceledException) { break; }
        }
        _logger.LogInformation("PyaarLiveOrchestrator stopping");
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var ist    = nowUtc.AddHours(5).AddMinutes(30);

        using var scope = _scopeFactory.CreateScope();
        var mongo    = scope.ServiceProvider.GetRequiredService<MongoService>();
        var postgres = scope.ServiceProvider.GetRequiredService<PostgresProcService>();

        // A) Saturday 8pm IST formation — with catch-up.
        //    Previously this fired only during the 20:xx hour and relied on
        //    an in-memory "already formed" flag:
        //      • Render's free tier sleeps when idle and restarts on every
        //        deploy, so if the service wasn't awake in that exact hour
        //        the week's show never formed;
        //      • after a restart inside the hour the flag was empty and
        //        late registrants could form a SECOND show.
        //    Now: any time on Saturday from 20:00 until 23:00 IST, form if no
        //    show exists yet for today's event date (checked in the DB).
        if (ist.DayOfWeek == DayOfWeek.Saturday && ist.Hour >= 20 && ist.Hour < 23)
        {
            var eventDate = ist.Date.ToString("yyyy-MM-dd");
            if (_lastFormedEvent != eventDate
                && await mongo.GetPyaarShowByEventDateAsync(eventDate) is null)
            {
                var scheduledFor = ist.Date.AddHours(20).AddHours(-5).AddMinutes(-30);
                await FormShowAsync(mongo, postgres, eventDate, scheduledFor, ct);
            }
            _lastFormedEvent = eventDate;
        }

        // B) Round advancement for any show whose current round window expired.
        var needAdvance = await mongo.GetPyaarShowsNeedingAdvanceAsync();
        foreach (var show in needAdvance)
        {
            await AdvanceShowAsync(mongo, show, ct);
        }
    }

    // ─── Formation ─────────────────────────────────────────────

    /// <summary>Admin-only test trigger — fires show formation NOW
    /// (bypassing the Saturday 8pm IST guard). Uses a unique
    /// `test-{ts}` event-date so the duplicate-formation guard
    /// doesn't block successive test runs. Audience users still need
    /// to register first (POST /api/pyaar-live/register).</summary>
    public async Task ForceFormationNowAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var mongo    = scope.ServiceProvider.GetRequiredService<MongoService>();
        var postgres = scope.ServiceProvider.GetRequiredService<PostgresProcService>();

        var nowUtc = DateTime.UtcNow;
        // Look first for any pending registration on today's IST date
        // so existing testers don't have to re-register. Otherwise
        // fall back to a fresh test-{ts} bucket.
        var todayIst = nowUtc.AddHours(5).AddMinutes(30).Date.ToString("yyyy-MM-dd");
        // People who tap "I'm in" register for the UPCOMING Saturday, so on
        // any other day a force-run that only looked at today found an empty
        // pool and did nothing. Try today (seed-pool) first, then the
        // upcoming event date the hub registers for.
        var upcoming = ChatVerse.API.Hubs.PyaarLiveHub.NextSaturdayEightPmIst(nowUtc)
            .AddHours(5).AddMinutes(30).ToString("yyyy-MM-dd");
        string eventDate = $"test-{nowUtc:yyyy-MM-dd-HH-mm}";
        foreach (var candidate in new[] { todayIst, upcoming }.Distinct())
        {
            if ((await mongo.GetPendingPyaarRegistrationsAsync(candidate)).Count > 0) { eventDate = candidate; break; }
        }
        _logger.LogInformation("PYAAR LIVE admin force-formation triggered (eventDate={Date})", eventDate);
        await FormShowAsync(mongo, postgres, eventDate, nowUtc, ct);
    }

    private async Task FormShowAsync(
        MongoService mongo, PostgresProcService postgres,
        string eventDate, DateTime scheduledFor, CancellationToken ct)
    {
        var rawPool = await mongo.GetPendingPyaarRegistrationsAsync(eventDate);
        // One entry per user: a double-click on Register could create two
        // pending rows (the check-then-insert isn't atomic) and the
        // shuffle could then pair a user with THEMSELVES.
        var pool = rawPool.GroupBy(r => r.UserId).Select(g => g.First()).ToList();
        foreach (var dup in rawPool.Except(pool))
            await mongo.UpdatePyaarRegistrationStatusAsync(dup.Id!, "no_match", null, null);
        if (pool.Count < 2)
        {
            _logger.LogInformation("PYAAR LIVE formation on {Date}: pool too small ({N})", eventDate, pool.Count);
            foreach (var r in pool) await mongo.UpdatePyaarRegistrationStatusAsync(r.Id!, "no_match", null, null);
            return;
        }

        // Cap to 20 participants (10 couples). Shuffle and slice.
        var rng = new Random();
        for (int i = pool.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (pool[i], pool[j]) = (pool[j], pool[i]);
        }
        var maxParticipants = MongoService.PyaarCoupleCount * 2;
        var participants = pool.Take(Math.Min(pool.Count - pool.Count % 2, maxParticipants)).ToList();
        var coupleCount  = participants.Count / 2;

        // Rounds are timed from when the show ACTUALLY starts. Using the
        // scheduled 8pm made a late (catch-up) formation start with round 1
        // already expired, so rounds raced past one tick at a time.
        var startedAt = DateTime.UtcNow > scheduledFor ? DateTime.UtcNow : scheduledFor;

        // Create the show first.
        var show = new PyaarShow
        {
            Region        = "IST",
            EventDate     = eventDate,
            ScheduledFor  = scheduledFor,
            StartedAt     = startedAt,
            Status        = "live",
            CurrentRound  = 1,
            CurrentRoundLabel = "Icebreaker",
            CurrentRoundEndsAt = startedAt.AddMinutes(Round1Minutes),
            PrizePool     = 0,
            // Auto-orchestrated shows belong to the system. v2 user-MC
            // role would replace this with a username at formation time.
            HostedBy      = "ChatVerse System",
        };
        var savedShow = await mongo.InsertPyaarShowAsync(show);

        // Build couples + look up usernames.
        var couples = new List<PyaarCouple>();
        for (int i = 0; i < participants.Count; i += 2)
        {
            var a = participants[i];
            var b = participants[i + 1];
            string aName = "Voyager", bName = "Voyager";
            try
            {
                if (Guid.TryParse(a.UserId, out var gA))
                    aName = (await postgres.GetUserAuthByIdAsync(gA))?.Username ?? aName;
                if (Guid.TryParse(b.UserId, out var gB))
                    bName = (await postgres.GetUserAuthByIdAsync(gB))?.Username ?? bName;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Username lookup failed during PYAAR LIVE formation");
            }
            var coupleNum = (i / 2) + 1;
            couples.Add(new PyaarCouple
            {
                ShowId        = savedShow.Id!,
                UserAId       = a.UserId, UserAUsername = aName,
                UserBId       = b.UserId, UserBUsername = bName,
                Codename      = $"Couple {coupleNum}",
                CoupleNumber  = coupleNum,
            });
        }
        await mongo.InsertPyaarCouplesAsync(couples);

        // Refresh: get inserted couples with their IDs.
        var insertedCouples = await mongo.GetCouplesForShowAsync(savedShow.Id!);

        // Mark registrations matched.
        for (int i = 0; i < participants.Count; i++)
        {
            var couple = insertedCouples[i / 2];
            await mongo.UpdatePyaarRegistrationStatusAsync(participants[i].Id!, "matched", savedShow.Id, couple.Id);
        }

        // Anyone left over → no_match.
        for (int i = participants.Count; i < pool.Count; i++)
        {
            await mongo.UpdatePyaarRegistrationStatusAsync(pool[i].Id!, "no_match", null, null);
        }

        _logger.LogInformation(
            "PYAAR LIVE show {ShowId} formed: {Couples} couples on {Date}",
            savedShow.Id, coupleCount, eventDate);

        // Broadcast ShowStarted to everyone.
        await _hub.Clients.All.SendAsync("ShowStarted", new
        {
            showId        = savedShow.Id,
            eventDate     = savedShow.EventDate,
            scheduledFor  = savedShow.ScheduledFor,
            currentRound  = savedShow.CurrentRound,
            currentRoundLabel = savedShow.CurrentRoundLabel,
            currentRoundEndsAt = savedShow.CurrentRoundEndsAt,
            coupleCount   = coupleCount,
        }, ct);
    }

    // ─── Round advancement ─────────────────────────────────────

    private async Task AdvanceShowAsync(MongoService mongo, PyaarShow show, CancellationToken ct)
    {
        // Each transition is CLAIMED atomically first (current round must
        // still match). Two overlapping app instances (zero-downtime
        // deploy) used to both advance the same show — running the
        // elimination twice and skipping a round.
        switch (show.CurrentRound)
        {
            case 1:
                // → Round 2 (Free chat, 45 min)
                var r2EndsAt = DateTime.UtcNow.AddMinutes(Round2Minutes);
                if (!await mongo.TryAdvancePyaarShowRoundAsync(show.Id!, 1, 2, "Free chat", r2EndsAt, "live")) return;
                await PushRoundAdvancedAsync(show.Id!, 2, "Free chat", r2EndsAt, ct);
                break;

            case 2:
                // → Round 3, with the mid-show elimination.
                var r3EndsAt = DateTime.UtcNow.AddMinutes(Round3Minutes);
                if (!await mongo.TryAdvancePyaarShowRoundAsync(show.Id!, 2, 3, "Deeper questions", r3EndsAt, "live")) return;
                await EliminateBottomAsync(mongo, show, ct);
                await PushRoundAdvancedAsync(show.Id!, 3, "Deeper questions", r3EndsAt, ct);
                break;

            case 3:
                // → Round 4 (Final pitch, 15 min)
                var r4EndsAt = DateTime.UtcNow.AddMinutes(Round4Minutes);
                if (!await mongo.TryAdvancePyaarShowRoundAsync(show.Id!, 3, 4, "Final pitch", r4EndsAt, "live")) return;
                await PushRoundAdvancedAsync(show.Id!, 4, "Final pitch", r4EndsAt, ct);
                break;

            case 4:
                // → Completion + winners
                if (!await mongo.TryAdvancePyaarShowRoundAsync(show.Id!, 4, 5, "Wrapped", null, "completed")) return;
                await CompleteShowAsync(mongo, show, ct);
                break;
        }
    }

    private async Task EliminateBottomAsync(MongoService mongo, PyaarShow show, CancellationToken ct)
    {
        var couples = await mongo.GetCouplesForShowAsync(show.Id!);
        // Bottom 3 by vote count; ties broken by higher coupleNumber (arbitrary stable).
        var ranked = couples
            .Where(c => c.EliminatedAt is null)
            .OrderBy(c => c.VoteCount)
            .ThenByDescending(c => c.CoupleNumber)
            .ToList();
        // Never eliminate so many that the finale can't crown its winners:
        // a small show (say 3 couples) used to lose ALL its couples here
        // and ended with no winners at all.
        var kickCount = Math.Max(0, Math.Min(MongoService.PyaarEliminationCount, ranked.Count - MongoService.PyaarWinnerCount));
        var kicked = ranked.Take(kickCount).Select(c => c.Id!).ToList();
        if (kicked.Count > 0)
        {
            await mongo.EliminatePyaarCouplesAsync(kicked, 2);
            await mongo.SetPyaarShowEliminationAsync(show.Id!, kicked);
            await TakeOffAirAsync(mongo, show, ranked.Where(c => kicked.Contains(c.Id!)).ToList(), ct);
        }
        if (kicked.Count == 0) return; // tiny show — nobody to eliminate
        await _hub.Clients.All.SendAsync("EliminationAnnounced", new
        {
            showId             = show.Id,
            eliminatedCoupleIds = kicked,
        }, ct);
    }

    /// <summary>Eliminated (or finished) couples leave the air: flag off,
    /// "who is live" set cleared, and both members' publish right revoked
    /// in their LiveKit room. Before, an eliminated couple stayed "on air"
    /// — and their mic kept working on the token they already had.</summary>
    private async Task TakeOffAirAsync(MongoService mongo, PyaarShow show, List<PyaarCouple> couples, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var redis = scope.ServiceProvider.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>();
        var liveKit = scope.ServiceProvider.GetRequiredService<ChatVerse.Infrastructure.Services.LiveKit.LiveKitService>();
        foreach (var c in couples)
        {
            try
            {
                await redis.GetDatabase().KeyDeleteAsync($"pyaar:c:{c.Id}:live");
                var room = $"pyaar-{show.Id}-{c.Id}";
                await liveKit.SetCanPublishAsync(room, c.UserAId, false);
                await liveKit.SetCanPublishAsync(room, c.UserBId, false);
                if (!c.VideoActive) continue;
                await mongo.SetPyaarCoupleVideoActiveAsync(c.Id!, false, null);
                await _hub.Clients.All.SendAsync("CoupleVideoStateChanged", new
                {
                    coupleId = c.Id,
                    videoActive = false,
                    livekitRoomName = (string?)null,
                }, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PYAAR LIVE: taking couple {CoupleId} off air failed", c.Id);
            }
        }
    }

    private async Task CompleteShowAsync(MongoService mongo, PyaarShow show, CancellationToken ct)
    {
        var couples = await mongo.GetCouplesForShowAsync(show.Id!);
        // Top 3 from couples NOT eliminated, by vote count desc; ties → lower coupleNumber wins.
        var contenders = couples
            .Where(c => c.EliminatedAt is null)
            .OrderByDescending(c => c.VoteCount)
            .ThenBy(c => c.CoupleNumber)
            .Take(MongoService.PyaarWinnerCount)
            .ToList();
        await mongo.SetPyaarShowWinnersAsync(show.Id!, contenders.Select(c => c.Id!).ToList());
        await mongo.SetPyaarCoupleRanksAsync(contenders.Select((c, i) => (c.Id!, i + 1)));
        // Show over → everyone off air.
        await TakeOffAirAsync(mongo, show, couples.Where(c => c.EliminatedAt is null).ToList(), ct);
        // (status → "completed" was already claimed in AdvanceShowAsync)

        await _hub.Clients.All.SendAsync("ShowEnded", new
        {
            showId       = show.Id,
            winners      = contenders.Select((c, i) => new
            {
                coupleId   = c.Id,
                codename   = c.Codename,
                rank       = i + 1,
                voteCount  = c.VoteCount,
            }).ToList(),
        }, ct);
    }

    private async Task PushRoundAdvancedAsync(string showId, int round, string label, DateTime endsAt, CancellationToken ct)
    {
        await _hub.Clients.All.SendAsync("RoundAdvanced", new
        {
            showId,
            currentRound       = round,
            currentRoundLabel  = label,
            currentRoundEndsAt = endsAt,
        }, ct);
    }
}
