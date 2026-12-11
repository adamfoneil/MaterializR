using Demo.Cache;
using MaterializR.Core;
using Microsoft.EntityFrameworkCore;

namespace Demo;

public class ApplicationDbContext(
    DbContextOptions<ApplicationDbContext> options,
    PointsSetCache pointsRollup,
    AppointmentPriceRowCache priceCacheConfig) : DbContext(options)
{
    private readonly PointsSetCache _pointsRollup = pointsRollup;
    private readonly AppointmentPriceRowCache _priceCache = priceCacheConfig;

    /// <summary>
    /// rollup/view entity
    /// </summary>
    public DbSet<PointsCache> PointsCache { get; set; }
    public DbSet<Appointment> Appointments { get; set; }
    public DbSet<DailyLimitDefault> DailyLimitDefaults { get; set; }
    public DbSet<DailyLimitOverride> DailyLimitOverrides { get; set; }
    public DbSet<AppointmentItem> AppointmentItems { get; set; }
    public DbSet<AppointmentPriceCache> AppointmentPrices { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AppointmentPriceCache>().HasIndex(row => new { row.TenantId, row.AppointmentId }).IsUnique();
        modelBuilder.Entity<PointsCache>().HasIndex(row => new { row.TenantId, row.Date, row.TransportId }).IsUnique();
    }

    /// <summary>
    /// Saves changes and marks the affected cache rows of <paramref name="tenantId"/> as stale.
    /// Clients that want to prevent cache rows being missed can disable the parameterless SaveChanges methods
    /// </summary>
    public async Task<int> SaveChangesAsync(int tenantId, CancellationToken cancellationToken = default)
    {
        // capture SetCache changes, doesn't depend on any inserted PK values, so can be done before SaveChanges
        var apptChanges = ChangeTracker.GetTouchedDimensions<Appointment, PointsCache.Dimensions>(
            a => new PointsCache.Dimensions(a.Date, a.TransportId ?? 0));

        // Save first so generated keys are available, while retaining entity states.
        var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken);

        var priceChanges = ChangeTracker.GetTouchedKeys(e => e switch
        {
            Appointment a => ChangeTracker.CurrentKey(a, x => x.Id),
            AppointmentItem ai => ChangeTracker.CurrentKey(ai, x => x.AppointmentId),
            _ => 0
        });
        ChangeTracker.AcceptAllChanges();

        await _pointsRollup.MarkStaleDimensionsAsync(this, tenantId, apptChanges, cancellationToken: cancellationToken);

        await _priceCache.MarkStaleKeysAsync(this, tenantId, priceChanges, cancellationToken);

        return result;
    }
}
