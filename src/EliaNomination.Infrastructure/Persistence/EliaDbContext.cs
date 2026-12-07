using EliaNomination.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EliaNomination.Infrastructure.Persistence;

public sealed class EliaDbContext(DbContextOptions<EliaDbContext> options) : DbContext(options)
{
    public DbSet<BrpSettings> BrpSettings => Set<BrpSettings>();
    public DbSet<AccessPoint> AccessPoints => Set<AccessPoint>();
    public DbSet<OfftakeSchedule> OfftakeSchedules => Set<OfftakeSchedule>();
    public DbSet<OfftakeScheduleRevision> OfftakeScheduleRevisions => Set<OfftakeScheduleRevision>();
    public DbSet<QuarterHourPoint> QuarterHourPoints => Set<QuarterHourPoint>();
    public DbSet<B2BMessageAudit> B2BMessageAudits => Set<B2BMessageAudit>();
    public DbSet<PurchaseIngestionRecord> PurchaseIngestionRecords => Set<PurchaseIngestionRecord>();
    public DbSet<ApiKeyCredential> ApiKeyCredentials => Set<ApiKeyCredential>();
    public DbSet<SystemAlert> SystemAlerts => Set<SystemAlert>();
    public DbSet<DistributedJobLease> DistributedJobLeases => Set<DistributedJobLease>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BrpSettings>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.BrpName).HasMaxLength(150);
            b.Property(x => x.BrpEic).HasMaxLength(16);
            b.Property(x => x.ControlAreaEic).HasMaxLength(16);
            b.Property(x => x.EliaReceiverEic).HasMaxLength(16);
            b.Property(x => x.MaxSafetyDeltaPercent).HasPrecision(9, 2);
        });

        modelBuilder.Entity<AccessPoint>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Ean18Code).HasMaxLength(18).IsRequired();
            b.HasIndex(x => x.Ean18Code).IsUnique();
            b.Property(x => x.Name).HasMaxLength(150).IsRequired();
            b.Property(x => x.DsoName).HasMaxLength(100);
            b.Property(x => x.MinExpectedMw).HasPrecision(12, 3);
            b.Property(x => x.MaxExpectedMw).HasPrecision(12, 3);
        });

        modelBuilder.Entity<OfftakeSchedule>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => new { x.DeliveryDate, x.AccessPointId }).IsUnique();
            b.Property(x => x.ConcurrencyToken).IsConcurrencyToken();
            b.HasOne(x => x.AccessPoint)
                .WithMany()
                .HasForeignKey(x => x.AccessPointId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasMany(x => x.Revisions)
                .WithOne(r => r.OfftakeSchedule)
                .HasForeignKey(r => r.OfftakeScheduleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OfftakeScheduleRevision>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => new { x.OfftakeScheduleId, x.RevisionNumber }).IsUnique();
            b.Property(x => x.DocumentMrid).HasMaxLength(35).IsRequired();
            b.Property(x => x.SourceDescription).HasMaxLength(200);
            b.Property(x => x.CreatedBy).HasMaxLength(100);
            b.Property(x => x.ApprovedBy).HasMaxLength(100);
            b.Property(x => x.EliaReasonCode).HasMaxLength(35);
            b.Property(x => x.EliaReasonText).HasMaxLength(1000);
            b.Property(x => x.ValidationWarnings).HasMaxLength(2000);
            b.Property(x => x.RawTotalPurchasedMwh).HasPrecision(14, 4);
            b.Property(x => x.NominatedTotalMwh).HasPrecision(14, 4);
            b.Property(x => x.PeakMw).HasPrecision(12, 3);
            b.HasMany(x => x.Points)
                .WithOne()
                .HasForeignKey(p => p.OfftakeScheduleRevisionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<QuarterHourPoint>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => new { x.OfftakeScheduleRevisionId, x.Position }).IsUnique();
            b.Property(x => x.LocalLabel).HasMaxLength(32);
            b.Property(x => x.RawPurchasedMw).HasPrecision(12, 4);
            b.Property(x => x.NominatedMw).HasPrecision(12, 2);
        });

        modelBuilder.Entity<B2BMessageAudit>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.OfftakeScheduleId);
            b.HasIndex(x => x.SentAtUtc);
            b.Property(x => x.DocumentMrid).HasMaxLength(35);
            b.Property(x => x.TargetEndpoint).HasMaxLength(300);
            b.Property(x => x.OutboundSha256).HasMaxLength(64);
            b.Property(x => x.ReasonCode).HasMaxLength(35);
            b.Property(x => x.ReasonText).HasMaxLength(1000);
        });

        modelBuilder.Entity<PurchaseIngestionRecord>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.IdempotencyKey);
            b.Property(x => x.IdempotencyKey).HasMaxLength(120);
            b.Property(x => x.AccessPointEan).HasMaxLength(18);
            b.Property(x => x.Channel).HasMaxLength(50);
        });

        modelBuilder.Entity<ApiKeyCredential>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.KeySha256Hash).IsUnique();
            b.Property(x => x.Name).HasMaxLength(120);
            b.Property(x => x.KeyPrefix).HasMaxLength(16);
            b.Property(x => x.KeySha256Hash).HasMaxLength(64);
        });

        modelBuilder.Entity<SystemAlert>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasIndex(x => new { x.IsAcknowledged, x.CreatedAtUtc });
            b.Property(x => x.Category).HasMaxLength(50);
            b.Property(x => x.Title).HasMaxLength(200);
            b.Property(x => x.Message).HasMaxLength(1500);
            b.Property(x => x.AcknowledgedBy).HasMaxLength(100);
        });

        modelBuilder.Entity<DistributedJobLease>(b =>
        {
            b.HasKey(x => x.LeaseName);
            b.Property(x => x.LeaseName).HasMaxLength(100);
            b.Property(x => x.HolderInstanceId).HasMaxLength(120);
        });

        // Enable native ORDER BY and comparison on DateTimeOffset columns when running against SQLite in local dev/tests
        if (Database.IsSqlite())
        {
            var converter = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter();
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                var dtProps = entityType.ClrType.GetProperties()
                    .Where(p => p.PropertyType == typeof(DateTimeOffset) || p.PropertyType == typeof(DateTimeOffset?));
                foreach (var prop in dtProps)
                {
                    modelBuilder.Entity(entityType.Name).Property(prop.Name).HasConversion(converter);
                }
            }
        }
    }
}
