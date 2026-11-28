using System.Data;
using TsqlInspect.Data;

namespace TsqlInspect.Features.Query;

public sealed class BatchResult
{
    public int Index { get; init; }
    public List<ResultSet> ResultSets { get; } = [];
    public int RecordsAffected { get; set; } = -1;
}

public sealed class ExecutionResult
{
    public List<BatchResult> Batches { get; } = [];
}

/// <summary>
/// Executes one or more SQL batches sequentially with optional before/after session statements (e.g. SET STATISTICS XML ON/OFF).
/// </summary>
public static class BatchExecutor
{
    public static async Task<ExecutionResult> ExecuteAsync(
        SqlSession s,
        IReadOnlyList<string> batches,
        IReadOnlyDictionary<string, object?>? parameters,
        int? maxRows,
        CancellationToken ct,
        string? beforeBatches = null,
        string? afterBatches = null)
    {
        var result = new ExecutionResult();
        if (beforeBatches is not null) await s.ExecuteAsync(beforeBatches, ct);
        try
        {
            for (var i = 0; i < batches.Count; i++)
            {
                var batch = new BatchResult { Index = i };
                result.Batches.Add(batch);
                await using var cmd = s.CreateCommand(batches[i], parameters, userSql: true);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                batch.ResultSets.AddRange(await SqlSession.ReadAllResultSetsAsync(reader, maxRows, ct));
                await reader.CloseAsync();
                batch.RecordsAffected = reader.RecordsAffected;
            }
        }
        finally
        {
            if (afterBatches is not null && s.Connection.State == ConnectionState.Open)
            {
                try { await s.ExecuteAsync(afterBatches, CancellationToken.None); } catch { /* session cleanup */ }
            }
        }
        return result;
    }
}
