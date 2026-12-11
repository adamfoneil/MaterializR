using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace MaterializR.Core;

/// <summary>
/// caches calculations derived from a single row, isolated per tenant
/// </summary>
public abstract class RowCache<TDbContext, TCacheEntity, TKey, TTenantKey>(
    ILogger<RowCache<TDbContext, TCacheEntity, TKey, TTenantKey>> logger,
    IDbContextFactory<TDbContext> dbFactory)
    where TDbContext : DbContext
    where TCacheEntity : class, ITenantCacheEntity<TTenantKey>, new()
    where TKey : notnull
    where TTenantKey : notnull
{
    protected readonly ILogger<RowCache<TDbContext, TCacheEntity, TKey, TTenantKey>> Logger = logger;

    protected readonly IDbContextFactory<TDbContext> DbFactory = dbFactory;

    protected abstract DbSet<TCacheEntity> CacheDbSet(TDbContext db);

    /// <summary>Atomically inserts stale rows or marks existing rows stale without changing their facts.</summary>
    /// <remarks>Scope to the supplied tenant and transaction, accept empty input, and do not use EF tracking.</remarks>
    protected abstract Task UpsertStaleAsync(TDbContext dbContext, TTenantKey tenantId, TCacheEntity[] rows, CancellationToken cancellationToken);

    /// <summary>Atomically upserts live facts and clears the stale flag for the supplied tenant.</summary>
    /// <remarks>Scope to the supplied tenant and transaction, accept empty input, and do not use EF tracking.</remarks>
    protected abstract Task UpsertFactsAsync(TDbContext dbContext, TTenantKey tenantId, TCacheEntity[] rows, CancellationToken cancellationToken);

    /// <summary>Selects stale rows inside the refresh transaction. Providers can override this to lock them.</summary>
    protected virtual Task<TCacheEntity[]> LockStaleRowsAsync(TDbContext dbContext, TTenantKey tenantId, CancellationToken cancellationToken) =>
        CacheDbSet(dbContext).AsNoTracking().ForTenant(tenantId).Where(row => row.IsStale).ToArrayAsync(cancellationToken);

    /// <summary>
    /// query that returns the live data for a set of keys. Source queries must be scoped to the tenant
    /// </summary>
    protected abstract Task<TCacheEntity[]> QueryLiveAsync(TDbContext dbContext, TTenantKey tenantId, TKey[] keys, CancellationToken cancellationToken);

    /// <summary>
    /// create a new cache row for a key. <see cref="ITenantCacheEntity{TTenantKey}.TenantId"/> is set for you
    /// </summary>
    protected abstract TCacheEntity FromKey(TKey key);

    protected abstract Expression<Func<TCacheEntity, TKey>> KeySelector { get; }

    /// <summary>
    /// changes updated from the last Update call
    /// </summary>
    public Dictionary<TKey, TCacheEntity> UpdatedRows { get; private set; } = [];

    public async Task MarkStaleKeysAsync(TDbContext dbContext, TTenantKey tenantId, TKey[] keys, CancellationToken cancellationToken = default, [CallerMemberName] string? callerMemberName = null)
    {
        if (!keys.Any()) return;

        await Util.LogDuration(Logger, async () =>
        {
            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation("Marking stale keys: {keys}", string.Join(", ", keys));
            }

            var rows = keys.Distinct().Select(key =>
            {
                var row = FromKey(key);
                row.TenantId = tenantId;
                row.IsStale = true;
                return row;
            }).ToArray();

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("Upserting {count} stale rows for tenant {tenantId}, keys: {keys}", rows.Length, tenantId, string.Join(", ", keys.Distinct()));
            }

            await UpsertStaleAsync(dbContext, tenantId, rows, cancellationToken);
        }, GetCallerName(callerMemberName));
    }

    private const int KeyChunkSize = 1000;

    /// <summary>
    /// upserts cache rows for every source row returned by <paramref name="query"/>, flagging them stale.
    /// Inserted rows have default fact values until <see cref="UpdateAsync"/> runs. The query must be scoped to the tenant
    /// </summary>
    public async Task MarkStaleWhereAsync<TEntity>(
        TDbContext dbContext, TTenantKey tenantId,
        IQueryable<TEntity> query, Expression<Func<TEntity, TKey>> sourceKey,
        CancellationToken cancellationToken = default, [CallerMemberName] string? callerMemberName = null) =>
        await Util.LogDuration(Logger, async () =>
        {
            var keys = await query.Select(sourceKey).Distinct().ToArrayAsync(cancellationToken);
            if (keys.Length == 0) return;

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("Upserting {count} stale rows for tenant {tenantId}, keys: {keys}", keys.Length, tenantId, string.Join(", ", keys));
            }

            var ownsTransaction = dbContext.Database.CurrentTransaction is null;
            await using var txn = ownsTransaction ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;

            foreach (var chunk in keys.Chunk(KeyChunkSize))
            {
                var rows = chunk.Select(key =>
                {
                    var row = FromKey(key);
                    row.TenantId = tenantId;
                    row.IsStale = true;
                    return row;
                }).ToArray();
                await UpsertStaleAsync(dbContext, tenantId, rows, cancellationToken);
            }

            if (txn is not null) await txn.CommitAsync(cancellationToken);
        }, GetCallerName(callerMemberName));


    /// <summary>
    /// marks the source rows returned by <paramref name="query"/> stale (see <see cref="MarkStaleWhereAsync{TEntity}"/>),
    /// then refreshes all stale rows of the tenant
    /// </summary>
    /// <returns>number of cache rows refreshed or deleted</returns>
    public async Task<int> MarkAndUpdateWhereAsync<TEntity>(
        TDbContext dbContext, TTenantKey tenantId,
        IQueryable<TEntity> query, Expression<Func<TEntity, TKey>> sourceKey,
        CancellationToken cancellationToken = default)
    {
        await MarkStaleWhereAsync(dbContext, tenantId, query, sourceKey, cancellationToken);
        return await UpdateAsync(dbContext, tenantId, cancellationToken);
    }

    /// <summary>
    /// refreshes the stale rows of a single tenant using a new context
    /// </summary>
    public async Task<int> UpdateAsync(TTenantKey tenantId, CancellationToken cancellationToken = default, [CallerMemberName] string? callerMemberName = null)
    {
        using var db = DbFactory.CreateDbContext();
        return await UpdateAsync(db, tenantId, cancellationToken, callerMemberName);
    }

    /// <summary>
    /// refreshes the stale rows of a single tenant using the supplied context
    /// </summary>
    /// <remarks>Uses an existing transaction if present; otherwise checks for stale rows before creating a refresh transaction. Rows are selected again within that transaction. The caller retains ownership of the context and any existing transaction.</remarks>
    public async Task<int> UpdateAsync(TDbContext db, TTenantKey tenantId, CancellationToken cancellationToken = default, [CallerMemberName] string? callerMemberName = null)
        => await Util.LogDuration(Logger, async () =>
        {
            var ownsTransaction = db.Database.CurrentTransaction is null;
            if (ownsTransaction && !await CacheDbSet(db).AsNoTracking().ForTenant(tenantId)
                .AnyAsync(row => row.IsStale, cancellationToken))
                return 0;

            await using var txn = ownsTransaction ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
            try
            {
                var staleRows = await LockStaleRowsAsync(db, tenantId, cancellationToken);

                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("LockStaleRowsAsync returned {count} rows for tenant {tenantId}", staleRows.Length, tenantId);
                }

                if (staleRows.Length == 0)
                {
                    if (txn is not null) await txn.CommitAsync(cancellationToken);
                    return 0;
                }

                var keySelector = KeySelector.Compile();
                var keys = staleRows.Select(keySelector).ToHashSet();
                var liveData = (await QueryLiveAsync(db, tenantId, [.. keys], cancellationToken))
                    .Where(row => keys.Contains(keySelector(row)))
                    .GroupBy(keySelector).Select(group => group.Last()).ToArray();

                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("QueryLiveAsync returned {count} rows for tenant {tenantId}, keys: {keys}", liveData.Length, tenantId, string.Join(", ", keys));
                }

                await UpsertFactsAsync(db, tenantId, liveData, cancellationToken);

                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("UpsertFactsAsync upserted {count} rows for tenant {tenantId}, keys: {keys}", liveData.Length, tenantId, string.Join(", ", liveData.Select(keySelector)));
                }

                var refreshed = liveData.Select(keySelector).ToHashSet();

                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("Live Ids: {liveIds}, Stale Ids: {staleIds}, Refreshed Ids: {refreshedIds}",
                        string.Join(", ", liveData.Select(keySelector)),
                        string.Join(", ", staleRows.Select(keySelector)),
                        string.Join(", ", refreshed));
                }

                var orphans = staleRows.Where(row => !refreshed.Contains(keySelector(row))).ToArray();
                var deleted = await Util.DeleteStaleRowsAsync(db, CacheDbSet(db), tenantId, orphans, cancellationToken);

                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("Deleted {deleted} orphaned cache rows for tenant {tenantId}, keys: {keys}",
                        deleted, tenantId, string.Join(", ", orphans.Select(keySelector)));
                }

                if (txn is not null) await txn.CommitAsync(cancellationToken);

                UpdatedRows = liveData.ToDictionary(keySelector, row => row);

                return liveData.Length + deleted;
            }
            catch (Exception exc)
            {
                if (txn is not null) await txn.RollbackAsync(CancellationToken.None);
                Logger.LogError(exc, "Error in UpdateAsync");
                throw;
            }
        }, GetCallerName(callerMemberName));

    public async Task<TCacheEntity?> GetAsync(TTenantKey tenantId, TKey key, CancellationToken cancellationToken = default, [CallerMemberName] string? callerMemberName = null) =>
        await Util.LogDuration(Logger, async () =>
        {
            using var db = DbFactory.CreateDbContext();

            var selector = KeySelector;
            var predicate = Expression.Lambda<Func<TCacheEntity, bool>>(
                Expression.Equal(selector.Body, Expression.Constant(key, typeof(TKey))),
                selector.Parameters);
            var result = await CacheDbSet(db).AsNoTracking().ForTenant(tenantId).SingleOrDefaultAsync(predicate, cancellationToken);
            if (result is null || !result.IsStale) return result;

            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation("GetAsync: cache row {key} is stale, refreshing", key);
            }

            await using var txn = await db.Database.BeginTransactionAsync(cancellationToken);
            var staleRows = await LockStaleRowsAsync(db, tenantId, cancellationToken);
            var keySelector = KeySelector.Compile();
            if (staleRows.Any(row => EqualityComparer<TKey>.Default.Equals(keySelector(row), key)))
            {
                var liveData = (await QueryLiveAsync(db, tenantId, [key], cancellationToken))
                    .Where(row => EqualityComparer<TKey>.Default.Equals(keySelector(row), key)).ToArray();
                if (liveData.Length == 1)
                {
                    await UpsertFactsAsync(db, tenantId, liveData, cancellationToken);
                }
                else
                {
                    Logger.LogWarning("GetAsync: expected one live row for stale cache row {key}, found {count}", key, liveData.Length);
                }
            }
            result = await CacheDbSet(db).AsNoTracking().ForTenant(tenantId).SingleOrDefaultAsync(predicate, cancellationToken);
            await txn.CommitAsync(cancellationToken);
            return result;
        }, GetCallerName(callerMemberName));

    private static string GetCallerName(string? memberName)
    {
        if (string.IsNullOrEmpty(memberName)) return "Unknown";
        var frame = new System.Diagnostics.StackFrame(2);
        var typeName = frame.GetMethod()?.DeclaringType?.Name ?? "Unknown";
        return $"{typeName}.{memberName}";
    }
}
