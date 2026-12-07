using EliaNomination.Application.Abstractions;
using EliaNomination.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EliaNomination.Infrastructure.Persistence;

public sealed class SqlDistributedLeaseManager(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider) : IDistributedLeaseManager
{
    public async Task<bool> TryAcquireOrRenewAsync(
        string leaseName,
        string instanceId,
        TimeSpan leaseDuration,
        CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EliaDbContext>();
        var now = timeProvider.GetUtcNow();
        var expires = now.Add(leaseDuration);

        var existing = await db.DistributedJobLeases
            .FirstOrDefaultAsync(l => l.LeaseName == leaseName, ct);

        if (existing is null)
        {
            db.DistributedJobLeases.Add(new DistributedJobLease
            {
                LeaseName = leaseName,
                HolderInstanceId = instanceId,
                AcquiredAtUtc = now,
                ExpiresAtUtc = expires
            });

            try
            {
                await db.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateException)
            {
                return false;
            }
        }

        if (existing.HolderInstanceId == instanceId || existing.ExpiresAtUtc <= now)
        {
            existing.HolderInstanceId = instanceId;
            existing.AcquiredAtUtc = now;
            existing.ExpiresAtUtc = expires;
            await db.SaveChangesAsync(ct);
            return true;
        }

        return false;
    }

    public async Task ReleaseAsync(string leaseName, string instanceId, CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EliaDbContext>();
        var existing = await db.DistributedJobLeases
            .FirstOrDefaultAsync(l => l.LeaseName == leaseName && l.HolderInstanceId == instanceId, ct);

        if (existing is not null)
        {
            db.DistributedJobLeases.Remove(existing);
            await db.SaveChangesAsync(ct);
        }
    }
}
