using Microsoft.EntityFrameworkCore;

namespace Atm360.Server.Data;

/// <summary>
/// Maps the Phase 3 schema. It never creates or migrates the database: the SQL scripts own the schema (partitioning, columnstore, temporal and
/// hash-chain features are not expressible in EF migrations), and this model is verified against the deployed schema by the integration tests.
/// </summary>
public sealed class Atm360DbContext(DbContextOptions<Atm360DbContext> options) : DbContext(options)
{
    public DbSet<Atm> Atms => Set<Atm>();

    public DbSet<AtmVendor> Vendors => Set<AtmVendor>();

    public DbSet<AtmDevice> Devices => Set<AtmDevice>();

    public DbSet<DeviceStatus> DeviceStatuses => Set<DeviceStatus>();

    public DbSet<CashCassette> Cassettes => Set<CashCassette>();

    public DbSet<AtmHealth> Health => Set<AtmHealth>();

    public DbSet<AtmHealthHistory> HealthHistory => Set<AtmHealthHistory>();

    public DbSet<CashLevelHistory> CashHistory => Set<CashLevelHistory>();

    public DbSet<AtmStatusHistory> StatusHistory => Set<AtmStatusHistory>();

    public DbSet<DashboardSession> DashboardSessions => Set<DashboardSession>();

    public DbSet<Heartbeat> Heartbeats => Set<Heartbeat>();

    public DbSet<HostTelemetry> HostTelemetries => Set<HostTelemetry>();

    public DbSet<HardwareEvent> Events => Set<HardwareEvent>();

    public DbSet<QuarantinedEvent> QuarantinedEvents => Set<QuarantinedEvent>();

    public DbSet<Alert> Alerts => Set<Alert>();

    public DbSet<AlertHistoryEntry> AlertHistory => Set<AlertHistoryEntry>();

    public DbSet<AlertComment> AlertComments => Set<AlertComment>();

    public DbSet<AtmCurrentState> AtmCurrentStates => Set<AtmCurrentState>();

    public DbSet<CashAttentionRow> CashAttention => Set<CashAttentionRow>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // datetime2 values come back with Kind Unspecified; everything in this database is UTC
        configurationBuilder.Properties<DateTime>().HaveColumnType("datetime2(3)").HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveColumnType("datetime2(3)").HaveConversion<NullableUtcDateTimeConverter>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AtmVendor>(e =>
        {
            e.ToTable("ATMVendor", "core");
            e.HasKey(x => x.VendorId);
            e.Property(x => x.Name).HasMaxLength(100);
        });

        b.Entity<Atm>(e =>
        {
            e.ToTable("ATM", "core");
            e.HasKey(x => x.AtmId);
            e.Property(x => x.TerminalId).HasMaxLength(32);
            e.Property(x => x.Latitude).HasColumnType("decimal(9,6)");
            e.Property(x => x.Longitude).HasColumnType("decimal(9,6)");
            e.Property(x => x.Country).HasColumnType("char(2)");
            e.Property(x => x.XfsVersion).HasColumnType("varchar(16)");
            e.Property(x => x.AgentVersion).HasColumnType("varchar(32)");
            e.HasOne(x => x.Vendor).WithMany().HasForeignKey(x => x.VendorId);
            e.HasMany(x => x.Devices).WithOne().HasForeignKey(x => x.AtmId);
            e.HasOne(x => x.Health).WithOne().HasForeignKey<AtmHealth>(x => x.AtmId);
            e.HasOne(x => x.Heartbeat).WithOne().HasForeignKey<Heartbeat>(x => x.AtmId);
        });

        b.Entity<AtmDevice>(e =>
        {
            e.ToTable("ATMDevice", "core");
            e.HasKey(x => x.DeviceId);
            e.HasOne(x => x.Status).WithOne().HasForeignKey<DeviceStatus>(x => x.DeviceId);
            e.HasMany(x => x.Cassettes).WithOne().HasForeignKey(x => x.DeviceId);
        });

        b.Entity<DeviceStatus>(e =>
        {
            e.ToTable("DeviceStatus", "core");
            e.HasKey(x => x.DeviceId);
        });

        b.Entity<CashCassette>(e =>
        {
            e.ToTable("CashCassette", "core");
            e.HasKey(x => x.CassetteId);
            e.Property(x => x.CurrencyCode).HasColumnType("char(3)");
            e.Property(x => x.PercentFull).HasColumnType("decimal(6,1)").ValueGeneratedOnAddOrUpdate();
        });

        b.Entity<AtmHealth>(e =>
        {
            e.ToTable("ATMHealth", "core");
            e.HasKey(x => x.AtmId);
            e.Property(x => x.AlgorithmVersion).HasColumnType("varchar(16)");
        });

        b.Entity<AtmHealthHistory>(e =>
        {
            e.ToTable("ATMHealthHistory", "core");
            e.HasKey(x => new { x.CalculatedUtc, x.AtmId });
        });

        b.Entity<DashboardSession>(e =>
        {
            e.ToTable("DashboardSession", "core");
            e.HasKey(x => new { x.NodeName, x.ConnectionId });
        });

        b.Entity<AtmStatusHistory>(e =>
        {
            e.ToTable("ATMStatusHistory", "core");
            e.HasKey(x => x.HistoryId);
            e.Property(x => x.HistoryId).ValueGeneratedOnAdd();
        });

        b.Entity<CashLevelHistory>(e =>
        {
            e.ToTable("CashLevelHistory", "core");
            e.HasKey(x => new { x.ObservedUtc, x.CassetteId });
        });

        b.Entity<QuarantinedEvent>(e =>
        {
            e.ToTable("QuarantinedEvents", "evt");
            e.HasKey(x => x.QuarantineId);
            e.Property(x => x.ReasonCode).HasMaxLength(40).IsUnicode(false);
            e.Property(x => x.Details).HasMaxLength(500);
        });

        b.Entity<Heartbeat>(e =>
        {
            e.ToTable("Heartbeat", "core");
            e.HasKey(x => x.AtmId);
        });

        b.Entity<HostTelemetry>(e =>
        {
            e.ToTable("HostTelemetry", "core");
            e.HasKey(x => x.AtmId);
            e.Property(x => x.AmtProvisioning).HasColumnType("varchar(20)");
        });

        b.Entity<HardwareEvent>(e =>
        {
            e.ToTable("HardwareEvents", "evt");
            e.HasKey(x => new { x.OccurredUtc, x.AtmId, x.AgentSequence });
            e.Property(x => x.EventType).HasColumnType("varchar(64)");
            e.Property(x => x.CorrelationKey).HasColumnType("varchar(64)");
            e.Property(x => x.Attributes).HasColumnType("nvarchar(2000)");
        });

        b.Entity<Alert>(e =>
        {
            e.ToTable("Alerts", "alr");
            e.HasKey(x => x.AlertId);
            e.Property(x => x.AlertId).ValueGeneratedOnAdd();
            e.Property(x => x.AlertType).HasColumnType("varchar(64)");
            e.Property(x => x.CorrelationKey).HasColumnType("varchar(64)");
            e.Property(x => x.RowVer).IsRowVersion();
            e.HasOne(x => x.Atm).WithMany().HasForeignKey(x => x.AtmId);
            e.HasOne(x => x.Device).WithMany().HasForeignKey(x => x.DeviceId);
            e.HasMany(x => x.History).WithOne().HasForeignKey(x => x.AlertId);
        });

        b.Entity<AlertHistoryEntry>(e =>
        {
            e.ToTable("AlertHistory", "alr");
            e.HasKey(x => new { x.AlertId, x.HistoryId });
            e.Property(x => x.HistoryId).ValueGeneratedOnAdd();
            e.Property(x => x.AtUtc).HasDefaultValueSql("SYSUTCDATETIME()");
        });

        b.Entity<AlertComment>(e =>
        {
            e.ToTable("AlertComments", "alr");
            e.HasKey(x => x.CommentId);
            e.Property(x => x.CommentId).ValueGeneratedOnAdd();
            e.Property(x => x.CreatedUtc).HasDefaultValueSql("SYSUTCDATETIME()");
            e.Property(x => x.Kind).HasColumnType("varchar(16)");
        });

        b.Entity<AtmCurrentState>(e =>
        {
            e.HasNoKey();
            e.ToView("vw_AtmCurrentState", "core");
        });

        b.Entity<CashAttentionRow>(e =>
        {
            e.HasNoKey();
            e.ToView("vw_CashAttention", "core");
            e.Property(x => x.PercentFull).HasColumnType("decimal(6,1)");
        });
    }
}

internal sealed class UtcDateTimeConverter() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
    v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
    v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

internal sealed class NullableUtcDateTimeConverter() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
    v => v == null ? null : (v.Value.Kind == DateTimeKind.Utc ? v : v.Value.ToUniversalTime()),
    v => v == null ? null : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc));
