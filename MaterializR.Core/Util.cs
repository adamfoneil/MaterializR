using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace MaterializR.Core;

internal static class Util
{
    internal static async Task<int> DeleteStaleRowsAsync<TCacheEntity, TTenantKey>(
        DbContext db, DbSet<TCacheEntity> cache, TTenantKey tenantId, TCacheEntity[] rows, CancellationToken cancellationToken)
        where TCacheEntity : class, ITenantCacheEntity<TTenantKey>
        where TTenantKey : notnull
    {
        if (rows.Length == 0) return 0;
        var entityType = db.Model.FindEntityType(typeof(TCacheEntity))
            ?? throw new InvalidOperationException($"Entity type {typeof(TCacheEntity).Name} is not in the EF model.");
        var key = entityType.FindPrimaryKey()
            ?? throw new InvalidOperationException($"Entity type {typeof(TCacheEntity).Name} needs a primary key to delete orphaned cache rows.");
        if (key.Properties.Any(property => property.IsShadowProperty()))
            throw new InvalidOperationException($"The primary key of {typeof(TCacheEntity).Name} cannot contain shadow properties when deleting orphaned cache rows.");

        var deleted = 0;
        foreach (var batch in rows.Chunk(100))
        {
            var parameter = Expression.Parameter(typeof(TCacheEntity), "row");
            Expression? anyRow = null;
            foreach (var row in batch)
            {
                Expression? allKeys = null;
                foreach (var property in key.Properties)
                {
                    var member = Expression.Call(typeof(EF), nameof(EF.Property), [property.ClrType], parameter, Expression.Constant(property.Name));
                    var value = Expression.Constant(property.GetGetter().GetClrValue(row), property.ClrType);
                    var equal = Expression.Equal(member, value);
                    allKeys = allKeys is null ? equal : Expression.AndAlso(allKeys, equal);
                }
                anyRow = anyRow is null ? allKeys : Expression.OrElse(anyRow, allKeys!);
            }
            var predicate = Expression.Lambda<Func<TCacheEntity, bool>>(anyRow!, parameter);
            deleted += await cache.ForTenant(tenantId).Where(row => row.IsStale).Where(predicate).ExecuteDeleteAsync(cancellationToken);
        }
        return deleted;
    }

    /// <summary>
    /// use in public methods only - accepts explicit caller member name
    /// </summary>
    internal static async Task LogDuration<TClass>(ILogger<TClass> logger, Func<Task> action, string? parentMethod, [CallerMemberName]string? directMethod = null)
    {
        var stopwatch = Stopwatch.StartNew();
        string status = "failed";

        using var scope = logger.BeginScope("{ParentMethod}", parentMethod);

        try
        {
            await action();
            status = "succeeded";
        }
        finally
        {
            stopwatch.Stop();
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("{DirectMethod} from {ParentMethod} {Status} in {ElapsedMilliseconds} ms", directMethod, parentMethod, status, stopwatch.ElapsedMilliseconds);
            }
        }
    }

    /// <summary>
    /// Gets the calling method's declaring type and member name, skipping async/compiler frames.
    /// Used to populate LogDuration's parentMethod parameter with full context.
    /// </summary>
    internal static string GetCallerName(string? memberName)
    {
        if (string.IsNullOrEmpty(memberName)) return "Unknown";

        var stackTrace = new StackTrace();
        // Walk up the stack to find the actual caller (skip compiler/async frames and display classes)
        for (int i = 1; i < stackTrace.FrameCount; i++)
        {
            var frame = stackTrace.GetFrame(i);
            var method = frame?.GetMethod();
            var typeName = method?.DeclaringType?.Name;

            // Skip various internal/compiler types
            if (method?.DeclaringType?.FullName?.Contains("AsyncMethodBuilderCore") == true)
                continue;
            if (method?.DeclaringType?.Namespace?.StartsWith("System.Runtime") == true)
                continue;
            if (method?.DeclaringType?.Name == "Util")
                continue;
            // Skip compiler-generated display classes (contain < and >)
            if (typeName?.Contains('<') == true || typeName?.Contains('>') == true)
                continue;

            return $"{typeName ?? "Unknown"}.{memberName}";
        }

        return $"Unknown.{memberName}";
    }

    /// <summary>
    /// use in public methods only - accepts explicit caller member name
    /// </summary>
    internal static async Task<TResult> LogDuration<TResult, TClass>(ILogger<TClass> logger, Func<Task<TResult>> action, string? parentMethod, [CallerMemberName]string? directMethod = null)
    {
        var stopwatch = Stopwatch.StartNew();
        string status = "failed";

        using var scope = logger.BeginScope("{ParentMethod}", parentMethod);

        try
        {
            var result = await action();
            status = "succeeded";
            return result;
        }
        finally
        {
            stopwatch.Stop();
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("{DirectMethod} from {ParentMethod} {Status} in {ElapsedMilliseconds} ms", directMethod, parentMethod, status, stopwatch.ElapsedMilliseconds);
            }
        }
    }
}
