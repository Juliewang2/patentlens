using Npgsql;

namespace PatentLens.Api.Data;

/// <summary>
/// Opens tenant-scoped transactions. Every query runs inside a transaction where
/// <c>app.tenant_id</c> is set locally, so PostgreSQL row-level security filters the rows.
/// The setting is transaction-local and disappears on commit, so pooled connections never leak a tenant.
/// </summary>
public sealed class Db(NpgsqlDataSource dataSource)
{
    public async Task<T> InTenantAsync<T>(
        string tenant,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tenant))
            throw new ArgumentException("A tenant is required.", nameof(tenant));

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var set = new NpgsqlCommand("SELECT set_config('app.tenant_id', @t, true)", conn, tx))
        {
            set.Parameters.AddWithValue("t", tenant);
            await set.ExecuteScalarAsync(ct);
        }

        var result = await work(conn, tx);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try
        {
            await using var cmd = dataSource.CreateCommand("SELECT 1");
            return (int)(await cmd.ExecuteScalarAsync(ct))! == 1;
        }
        catch (NpgsqlException)
        {
            return false;
        }
    }
}
