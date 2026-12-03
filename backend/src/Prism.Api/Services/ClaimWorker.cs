using Microsoft.EntityFrameworkCore;
using Prism.Api.Data;
using Prism.Core.Workflow;

namespace Prism.Api.Services;

/// <summary>
/// Database-backed outbox worker. The claim's own state is the outbox: Received claims are adjudicated,
/// Adjudicated claims whose retry time has come are scored and routed, stale AwaitingDocuments claims are closed.
/// Claims are taken in submission order so that sum-insured balances accumulate chronologically.
/// Also runs the initial risk scoring + care-gap build, and dynamic re-scoring after new admissions.
/// </summary>
/// <summary>
/// Wakes the worker as soon as a claim is submitted or documents arrive, so a claim does not wait for the next
/// poll. The poll interval remains as the fallback (retries, timeouts, and claims written by another instance).
/// </summary>
public sealed class WorkerSignal
{
    private readonly SemaphoreSlim _sem = new(0, 1);
    public void Notify() { try { _sem.Release(); } catch (SemaphoreFullException) { /* already signalled */ } }
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _sem.WaitAsync(timeout, ct);
}

public class ClaimWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ClaimWorker> _log;
    private readonly TimeSpan _interval;
    private readonly WorkerSignal _signal;

    public ClaimWorker(IServiceScopeFactory scopes, ILogger<ClaimWorker> log, IConfiguration cfg, WorkerSignal signal)
    {
        _scopes = scopes;
        _log = log;
        _signal = signal;
        _interval = TimeSpan.FromSeconds(double.Parse(cfg["Worker:IntervalSeconds"] ?? "5"));
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var busy = await TickAsync(ct);
                if (!busy) await _signal.WaitAsync(_interval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _log.LogError(ex, "Worker tick failed");
                await Task.Delay(_interval, ct);
            }
        }
    }

    /// <summary>Returns true if it did work (so the loop continues without sleeping).</summary>
    public async Task<bool> TickAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<PrismDbContext>();
        var clock = sp.GetRequiredService<Clock>();
        var now = clock.Now;

        var due = await db.Claims.AsNoTracking()
            .Where(c => c.State == ClaimState.Received || (c.State == ClaimState.Adjudicated && (c.NextAttemptAt == null || c.NextAttemptAt <= now)))
            .OrderBy(c => c.SubmittedOn).ThenBy(c => c.Id).Select(c => c.Id).Take(100).ToListAsync(ct);
        var moved = 0;
        foreach (var id in due)
        {
            using var s = _scopes.CreateScope();
            var outcome = await s.ServiceProvider.GetRequiredService<ClaimProcessor>().ProcessAsync(id, ct);
            if (outcome is not null && outcome.From != outcome.To) moved++;
            if (outcome is not null && ClaimStateMachine.IsFinal(outcome.To))
                await MaybeRescoreAsync(s.ServiceProvider, id, ct);
        }

        var cutoff = clock.Today.AddDays(-int.Parse(await sp.GetRequiredService<SettingsService>().GetAsync(SettingsService.DocumentTimeoutDays)));
        var stale = await db.Claims.AsNoTracking().Where(c => c.State == ClaimState.AwaitingDocuments && c.SubmittedOn < cutoff)
            .Select(c => c.Id).Take(200).ToListAsync(ct);
        foreach (var id in stale)
        {
            using var s = _scopes.CreateScope();
            await s.ServiceProvider.GetRequiredService<ClaimProcessor>().ProcessAsync(id, ct);
            moved++;
        }

        await BootstrapMemberPipelineAsync(sp, ct);
        return moved > 0;
    }

    private async Task BootstrapMemberPipelineAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<PrismDbContext>();
        if (await db.RiskAssessments.AnyAsync(ct) || !await db.Members.AnyAsync(ct)) return;
        var ml = sp.GetRequiredService<MlClient>();
        var health = await ml.HealthAsync(ct);
        if (health?.RiskModel is null) return;
        _log.LogInformation("Initial batch risk scoring of all members");
        var pipeline = sp.GetRequiredService<MemberPipeline>();
        var ids = await db.Members.Select(m => m.Id).ToListAsync(ct);
        await pipeline.ScoreMembersAsync(ids, "initial batch", "system", ct);
        await pipeline.RebuildCareGapsAsync("system", ct);
    }

    /// <summary>Dynamic re-scoring (M8): a newly finalised admission changes the member's history.</summary>
    private static async Task MaybeRescoreAsync(IServiceProvider sp, string claimId, CancellationToken ct)
    {
        var db = sp.GetRequiredService<PrismDbContext>();
        var claim = await db.Claims.AsNoTracking().FirstAsync(c => c.Id == claimId, ct);
        if (claim.Source == "SEED" || !await sp.GetRequiredService<SettingsService>().GetBoolAsync(SettingsService.RescoreOnAdmission)) return;
        try
        {
            await sp.GetRequiredService<MemberPipeline>().ScoreMembersAsync(new[] { claim.MemberId }, $"new admission (claim {claim.ClaimNumber})", "system", ct);
        }
        catch (Exception ex) when (ex is MlServiceException or HttpRequestException or TaskCanceledException)
        {
            sp.GetRequiredService<ILogger<ClaimWorker>>().LogWarning("Re-scoring skipped for {Member}: {Err}", claim.MemberId, ex.Message);
        }
    }
}
