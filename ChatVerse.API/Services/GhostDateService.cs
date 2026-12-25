using ChatVerse.API.Hubs;
using ChatVerse.Domain.Entities;
using ChatVerse.Infrastructure.Persistence.MongoDB;
using ChatVerse.Infrastructure.Persistence.PostgreSQL;
using Microsoft.AspNetCore.SignalR;

namespace ChatVerse.API.Services;

// ============================================================
//  GhostDateService — Thursday 9pm IST pairing + lifecycle ticker.
//
//  Three responsibilities, each idempotent:
//    1. PAIR at Thursday 9pm IST. Pull all pending registrations
//       for today's IST date, shuffle, pair atomically. Push
//       GhostDateMatched to each side. Odd-one-out flips to
//       no_match status.
//    2. END chat at +30 min. Push GhostDateEnded to both sides
//       so their UI swaps to the decision modal.
//    3. EXPIRE at +35 min (= decision deadline). Resolve any
//       still-undecided dates as "expired" and push outcome.
//
//  Cadence: 60 seconds — fine-grained enough that all three time
//  anchors fire within a minute of their target.
//
//  Author-name lookup: we need real usernames in the GhostDate
//  row at pairing time (so reveal can show them later). The
//  PostgresProcService already exposes a username lookup helper —
//  we batch by hitting `GetUserByIdAsync` for each user in the
//  pair (cheap; <50 round-trips on a busy Thursday).
// ============================================================

public sealed class GhostDateService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<GhostDateHub> _hub;
    private readonly ILogger<GhostDateService> _logger;

    private static readonly TimeSpan Cadence = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);

    private string _lastPairedDate = "";   // event-date string we last ran pairing for

    public GhostDateService(
        IServiceScopeFactory scopeFactory,
        IHubContext<GhostDateHub> hub,
        ILogger<GhostDateService> logger)
    {
        _scopeFactory = scopeFactory;
        _hub = hub;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _logger.LogInformation(
            "GhostDateService started (cadence: {Seconds}s)",
            Cadence.TotalSeconds);

        try { await Task.Delay(StartupDelay, ct); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ghost date tick failed; will retry");
            }
            try { await Task.Delay(Cadence, ct); }
            catch (OperationCanceledException) { break; }
        }

        _logger.LogInformation("GhostDateService stopping");
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var ist    = nowUtc.AddHours(5).AddMinutes(30);

        using var scope = _scopeFactory.CreateScope();
        var mongo    = scope.ServiceProvider.GetRequiredService<MongoService>();
        var postgres = scope.ServiceProvider.GetRequiredService<PostgresProcService>();

        // 1) PAIRING at Thursday 9pm IST — with catch-up.
        //    It used to run only during the 21:xx hour, so a Render free
        //    instance that was asleep (or restarting for a deploy) in that
        //    hour skipped the whole week. Pending registrations for today
        //    are now paired any time from 21:00 until 23:00 IST; pairing is
        //    idempotent through the registration status, so re-running
        //    after a restart only picks up whoever is still pending.
        if (ist.DayOfWeek == DayOfWeek.Thursday
            && ist.Hour >= 21 && ist.Hour < 23
            && _lastPairedDate != ist.Date.ToString("yyyy-MM-dd"))
        {
            var eventDate = ist.Date.ToString("yyyy-MM-dd");
            var scheduledFor = ist.Date.AddHours(21).AddHours(-5).AddMinutes(-30); // back to UTC
            await PairAsync(mongo, postgres, eventDate, scheduledFor, ct);
            _lastPairedDate = eventDate;
        }

        // 2) END CHAT — push GhostDateEnded exactly once per date whose
        //    chat window is over. The old "ExpiresAt within the last 60 s"
        //    window skipped the push whenever a tick ran late or the
        //    instance had been asleep, leaving both users stuck in chat.
        var awaiting = await mongo.GetDatesAwaitingDecisionAsync();
        foreach (var d in awaiting)
        {
            if (d.ChatEndedNotifiedAt is null && await mongo.TryMarkGhostDateChatEndedNotifiedAsync(d.Id!))
                await PushEndedAsync(d, ct);
        }

        // 3) EXPIRE force-resolve.
        var expired = await mongo.GetExpiredUndecidedDatesAsync();
        foreach (var d in expired)
        {
            var resolved = await mongo.MarkGhostDateExpiredAsync(d.Id!);
            if (resolved is not null && resolved.Outcome is not null)
            {
                await _hub.Clients.User(resolved.UserAId)
                    .SendAsync("GhostDateOutcome", new
                    {
                        id        = resolved.Id,
                        outcome   = resolved.Outcome,
                        outcomeAt = resolved.OutcomeAt,
                        theirDisplay = resolved.Outcome == "mutual_reveal"
                            ? resolved.UserBUsername : (string?)null,
                        nextEligibleMatchAt = resolved.NextEligibleMatchAt,
                    }, ct);
                await _hub.Clients.User(resolved.UserBId)
                    .SendAsync("GhostDateOutcome", new
                    {
                        id        = resolved.Id,
                        outcome   = resolved.Outcome,
                        outcomeAt = resolved.OutcomeAt,
                        theirDisplay = resolved.Outcome == "mutual_reveal"
                            ? resolved.UserAUsername : (string?)null,
                        nextEligibleMatchAt = resolved.NextEligibleMatchAt,
                    }, ct);
            }
        }
    }

    /// <summary>Admin-only test trigger — fires Ghost Date pairing NOW
    /// (bypassing the Thursday 9pm IST guard). Pool comes from the
    /// today-IST event-date if registrations exist there, else a
    /// fresh test-{ts} bucket. Audience users register normally.</summary>
    public async Task ForcePairingNowAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var mongo    = scope.ServiceProvider.GetRequiredService<MongoService>();
        var postgres = scope.ServiceProvider.GetRequiredService<PostgresProcService>();

        var nowUtc = DateTime.UtcNow;
        var todayIst = nowUtc.AddHours(5).AddMinutes(30).Date.ToString("yyyy-MM-dd");
        // "I'm in" registers for the UPCOMING Thursday — on other days the
        // old today-only lookup found nobody. Try today, then upcoming.
        var upcoming = ChatVerse.API.Hubs.GhostDateHub.NextThursdayNinePmIst(nowUtc).ToString("yyyy-MM-dd");
        string eventDate = $"test-{nowUtc:yyyy-MM-dd-HH-mm}";
        foreach (var candidate in new[] { todayIst, upcoming }.Distinct())
        {
            if ((await mongo.GetPendingRegistrationsAsync(candidate)).Count > 0) { eventDate = candidate; break; }
        }
        _logger.LogInformation("GhostDate admin force-pairing triggered (eventDate={Date})", eventDate);
        await PairAsync(mongo, postgres, eventDate, nowUtc, ct);
    }

    private async Task PairAsync(
        MongoService mongo, PostgresProcService postgres,
        string eventDate, DateTime scheduledFor, CancellationToken ct)
    {
        var rawPool = await mongo.GetPendingRegistrationsAsync(eventDate);
        if (rawPool.Count == 0)
        {
            _logger.LogInformation("GhostDate pairing on {Date}: empty pool", eventDate);
            return;
        }

        // One entry per user — a double-click on Register can create two
        // pending rows, and the shuffle could then pair someone with
        // themselves.
        var pool = rawPool.GroupBy(r => r.UserId).Select(g => g.First()).ToList();
        foreach (var dup in rawPool.Except(pool))
            await mongo.MarkRegistrationNoMatchAsync(dup.Id!);

        // Fisher-Yates shuffle for unbiased pairing.
        var rng = new Random();
        for (int i = pool.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (pool[i], pool[j]) = (pool[j], pool[i]);
        }

        // The 30-min chat starts when we actually pair. Timing it from the
        // scheduled 9pm meant a late (catch-up) pairing got a shortened —
        // or already-over — chat window.
        var startAt          = DateTime.UtcNow > scheduledFor ? DateTime.UtcNow : scheduledFor;
        var expiresAt        = startAt.AddMinutes(MongoService.GhostDateChatMinutes);
        var decisionDeadline = expiresAt.AddMinutes(MongoService.GhostDateDecisionMinutes);

        // Greedy pairing that skips forbidden pairs: people who blocked
        // each other (an anonymous 30-min date with someone you blocked is
        // exactly what blocking should prevent) and pairs still inside the
        // 60-day re-pair cooldown after a mutual pass.
        var pairs = new List<(GhostDateRegistration A, GhostDateRegistration B)>();
        var remaining = new List<GhostDateRegistration>(pool);
        while (remaining.Count >= 2)
        {
            var first = remaining[0];
            remaining.RemoveAt(0);
            var partnerIdx = -1;
            for (var j = 0; j < remaining.Count; j++)
            {
                var other = remaining[j];
                if (await mongo.IsBlockedAsync(first.UserId, other.UserId)) continue;
                if (await mongo.IsBlockedAsync(other.UserId, first.UserId)) continue;
                if (await mongo.IsGhostDateRepairBlockedAsync(first.UserId, other.UserId)) continue;
                partnerIdx = j;
                break;
            }
            if (partnerIdx < 0)
            {
                await mongo.MarkRegistrationNoMatchAsync(first.Id!);
                continue;
            }
            pairs.Add((first, remaining[partnerIdx]));
            remaining.RemoveAt(partnerIdx);
        }

        int paired = 0;
        foreach (var (a, b) in pairs)
        {

            string? aName = null, bName = null;
            try
            {
                if (Guid.TryParse(a.UserId, out var aGuid))
                    aName = (await postgres.GetUserAuthByIdAsync(aGuid))?.Username;
                if (Guid.TryParse(b.UserId, out var bGuid))
                    bName = (await postgres.GetUserAuthByIdAsync(bGuid))?.Username;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Username lookup failed for ghost-date pair");
            }

            var date = new GhostDate
            {
                UserAId           = a.UserId,
                UserBId           = b.UserId,
                UserAUsername     = aName ?? "Voyager",
                UserBUsername     = bName ?? "Voyager",
                EventDate         = eventDate,
                ScheduledFor      = startAt,
                ExpiresAt         = expiresAt,
                DecisionDeadline  = decisionDeadline,
            };
            var saved = await mongo.InsertGhostDateAsync(date);

            await mongo.MarkRegistrationMatchedAsync(a.Id!, saved.Id!);
            await mongo.MarkRegistrationMatchedAsync(b.Id!, saved.Id!);

            // Per-user push — neither side sees the other's userId
            // anywhere in the payload.
            await _hub.Clients.User(a.UserId).SendAsync("GhostDateMatched", new
            {
                dateId           = saved.Id,
                scheduledFor     = saved.ScheduledFor,
                expiresAt        = saved.ExpiresAt,
                decisionDeadline = saved.DecisionDeadline,
            }, ct);
            await _hub.Clients.User(b.UserId).SendAsync("GhostDateMatched", new
            {
                dateId           = saved.Id,
                scheduledFor     = saved.ScheduledFor,
                expiresAt        = saved.ExpiresAt,
                decisionDeadline = saved.DecisionDeadline,
            }, ct);

            paired++;
        }

        // Anyone left unpaired (odd pool) — mark no_match.
        foreach (var orphan in remaining)
        {
            await mongo.MarkRegistrationNoMatchAsync(orphan.Id!);
            _logger.LogInformation(
                "GhostDate pairing on {Date}: {User} got no match (odd pool)",
                eventDate, orphan.UserId);
        }

        _logger.LogInformation(
            "GhostDate pairing on {Date}: {Paired} pairs from {Pool} registrations",
            eventDate, paired, pool.Count);
    }

    private async Task PushEndedAsync(GhostDate d, CancellationToken ct)
    {
        await _hub.Clients.User(d.UserAId).SendAsync("GhostDateEnded", new
        {
            dateId           = d.Id,
            decisionDeadline = d.DecisionDeadline,
        }, ct);
        await _hub.Clients.User(d.UserBId).SendAsync("GhostDateEnded", new
        {
            dateId           = d.Id,
            decisionDeadline = d.DecisionDeadline,
        }, ct);
    }
}
