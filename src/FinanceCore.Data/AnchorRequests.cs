using FinanceCore.Core.Closing;
using Npgsql;
using NpgsqlTypes;

namespace FinanceCore.Data;

/// <summary>
/// The anchor requests (02, 9.5, A2): one row PENDING with its digest for a chain head of the company. A close writes one for every chain head of the company in its
/// transaction (periods:hard-close, year-end:close), anchors:create writes them for one chain type. The timestamp token is fetched after commit by AnchorJobs, so a
/// command needs the request and not the response. The heads were locked by the command, so the digests match a committed head.
/// </summary>
internal static class AnchorRequests
{
    public static async Task<int> WriteAsync(TenantTransaction tx, Guid tenantId, Guid companyId, CancellationToken ct) =>
        (await WriteAsync(tx, tenantId, companyId, null, null, false, ct)).Written.Count;

    /// <summary>Anchors the heads of a chain type (all heads when null) and, for a scope key, only that head. With <paramref name="skipUnchanged"/> a head that
    /// has an anchor at its sequence and hash already gets none, and is counted as unchanged.</summary>
    public static async Task<(List<AnchorRef> Written, int Unchanged)> WriteAsync(
        TenantTransaction tx, Guid tenantId, Guid companyId, string? chainType, string? scopeKey, bool skipUnchanged, CancellationToken ct)
    {
        var heads = new List<(string Type, string Scope, long Seq, byte[] Hash)>();
        await using (var cmd = tx.Command(
            "select chain_type, scope_key, last_seq, last_hash from core.chain_head where tenant_id = @t and company_id = @c " +
            "and (@type::text is null or chain_type = @type) and (@scope::text is null or scope_key = @scope) order by chain_type, scope_key"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId);
            cmd.Parameters.Add(new NpgsqlParameter("type", NpgsqlDbType.Text) { Value = (object?)chainType ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Text) { Value = (object?)scopeKey ?? DBNull.Value });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) heads.Add((r.GetString(0), r.GetString(1), r.GetInt64(2), (byte[])r[3]));
        }
        DateTime now = DateTime.UtcNow;
        DateTime at = new(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
        var written = new List<AnchorRef>();
        int unchanged = 0;
        foreach (var (type, scope, seq, hash) in heads)
        {
            if (skipUnchanged)
            {
                await using var exists = tx.Command(
                    "select 1 from core.chain_anchor where tenant_id = @t and company_id = @c and chain_type = @type and scope_key = @scope and chain_seq = @seq and row_hash = @hash limit 1");
                exists.Parameters.AddWithValue("t", tenantId); exists.Parameters.AddWithValue("c", companyId); exists.Parameters.AddWithValue("type", type);
                exists.Parameters.AddWithValue("scope", scope); exists.Parameters.AddWithValue("seq", seq); exists.Parameters.AddWithValue("hash", hash);
                if (await exists.ExecuteScalarAsync(ct) is not null) { unchanged++; continue; }
            }
            Guid anchorId = Guid.NewGuid();
            await using var cmd = tx.Command(
                "insert into core.chain_anchor (tenant_id, anchor_id, company_id, chain_type, scope_key, chain_seq, row_hash, anchored_at, anchor_digest, anchor_state) " +
                "values (@t, @id, @c, @type, @scope, @seq, @hash, @at, @digest, 'PENDING')");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("id", anchorId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("type", type);
            cmd.Parameters.AddWithValue("scope", scope); cmd.Parameters.AddWithValue("seq", seq); cmd.Parameters.AddWithValue("hash", hash);
            cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
            cmd.Parameters.AddWithValue("digest", AnchorHash.Digest(tenantId, companyId, type, scope, seq, hash, at));
            await cmd.ExecuteNonQueryAsync(ct);
            written.Add(new AnchorRef(anchorId, type, scope, seq, "PENDING"));
        }
        return (written, unchanged);
    }
}
