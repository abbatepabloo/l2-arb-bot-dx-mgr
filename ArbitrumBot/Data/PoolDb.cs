using Microsoft.Data.Sqlite;

namespace ArbitrumBot.Data;

public sealed class PoolDb : IDisposable
{
    private readonly SqliteConnection _conn;

    public PoolDb(string path = "arbitrumbot.db")
    {
        _conn = new SqliteConnection($"Data Source={path}");
        _conn.Open();
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS liquidity_pools (
                pool_address    TEXT    PRIMARY KEY,
                dex_name        TEXT    NOT NULL,
                token0_address  TEXT    NOT NULL,
                token1_address  TEXT    NOT NULL,
                token0_decimals INTEGER NOT NULL DEFAULT 18,
                token1_decimals INTEGER NOT NULL DEFAULT 18,
                token0_symbol   TEXT    NOT NULL DEFAULT '',
                token1_symbol   TEXT    NOT NULL DEFAULT '',
                fee_tier        INTEGER NOT NULL DEFAULT 0,
                tick_spacing    INTEGER NOT NULL DEFAULT 0,
                enabled         INTEGER NOT NULL DEFAULT 0
            );
            """;
        cmd.ExecuteNonQuery();
    }

    // Inserts new pools with enabled=0. Updates metadata for existing pools (dex_name, symbols,
    // decimals, fee tier) but does NOT touch the enabled flag — preserves manual changes.
    // Returns 1 if the row was newly inserted, 0 if it already existed.
    public int Upsert(PoolRecord r)
    {
        var addr = r.PoolAddress.ToLowerInvariant();

        using var check = _conn.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM liquidity_pools WHERE pool_address = $addr;";
        check.Parameters.AddWithValue("$addr", addr);
        var existed = (long)check.ExecuteScalar()! > 0;

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO liquidity_pools
                (pool_address, dex_name, token0_address, token1_address,
                 token0_decimals, token1_decimals, token0_symbol, token1_symbol,
                 fee_tier, tick_spacing, enabled)
            VALUES
                ($addr, $dex, $t0a, $t1a, $t0d, $t1d, $t0s, $t1s, $fee, $tick, 0)
            ON CONFLICT(pool_address) DO UPDATE SET
                dex_name        = excluded.dex_name,
                token0_address  = excluded.token0_address,
                token1_address  = excluded.token1_address,
                token0_decimals = excluded.token0_decimals,
                token1_decimals = excluded.token1_decimals,
                token0_symbol   = excluded.token0_symbol,
                token1_symbol   = excluded.token1_symbol,
                fee_tier        = excluded.fee_tier,
                tick_spacing    = excluded.tick_spacing;
            """;
        cmd.Parameters.AddWithValue("$addr", addr);
        cmd.Parameters.AddWithValue("$dex",  r.DexName);
        cmd.Parameters.AddWithValue("$t0a",  r.Token0Address.ToLowerInvariant());
        cmd.Parameters.AddWithValue("$t1a",  r.Token1Address.ToLowerInvariant());
        cmd.Parameters.AddWithValue("$t0d",  r.Token0Decimals);
        cmd.Parameters.AddWithValue("$t1d",  r.Token1Decimals);
        cmd.Parameters.AddWithValue("$t0s",  r.Token0Symbol);
        cmd.Parameters.AddWithValue("$t1s",  r.Token1Symbol);
        cmd.Parameters.AddWithValue("$fee",  r.FeeTier);
        cmd.Parameters.AddWithValue("$tick", r.TickSpacing);
        cmd.ExecuteNonQuery();

        return existed ? 0 : 1;
    }

    public IReadOnlyList<PoolRecord> GetEnabledPools()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM liquidity_pools WHERE enabled = 1 ORDER BY dex_name, token0_symbol;";
        using var reader = cmd.ExecuteReader();
        var list = new List<PoolRecord>();
        while (reader.Read()) list.Add(ReadRecord(reader));
        return list;
    }

    public int CountAll()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM liquidity_pools;";
        return (int)(long)cmd.ExecuteScalar()!;
    }

    private static PoolRecord ReadRecord(SqliteDataReader r) => new()
    {
        PoolAddress    = r.GetString(r.GetOrdinal("pool_address")),
        DexName        = r.GetString(r.GetOrdinal("dex_name")),
        Token0Address  = r.GetString(r.GetOrdinal("token0_address")),
        Token1Address  = r.GetString(r.GetOrdinal("token1_address")),
        Token0Decimals = r.GetInt32(r.GetOrdinal("token0_decimals")),
        Token1Decimals = r.GetInt32(r.GetOrdinal("token1_decimals")),
        Token0Symbol   = r.GetString(r.GetOrdinal("token0_symbol")),
        Token1Symbol   = r.GetString(r.GetOrdinal("token1_symbol")),
        FeeTier        = r.GetInt32(r.GetOrdinal("fee_tier")),
        TickSpacing    = r.GetInt32(r.GetOrdinal("tick_spacing")),
        Enabled        = r.GetInt32(r.GetOrdinal("enabled")) == 1,
    };

    public void DisablePool(string address)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE liquidity_pools SET enabled = 0 WHERE pool_address = $addr;";
        cmd.Parameters.AddWithValue("$addr", address.ToLowerInvariant());
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyDictionary<string, int> CountByDex()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT dex_name, COUNT(*) FROM liquidity_pools GROUP BY dex_name ORDER BY COUNT(*) DESC;";
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) result[reader.GetString(0)] = reader.GetInt32(1);
        return result;
    }

    public int CountEnabledByDex(string dexName)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM liquidity_pools WHERE enabled = 1 AND dex_name = $dex;";
        cmd.Parameters.AddWithValue("$dex", dexName);
        return (int)(long)cmd.ExecuteScalar()!;
    }

    // Enables newly-inserted pools (enabled=0) whose quote token is a stablecoin or WETH.
    // Pools that were explicitly disabled by the app (no liquidity) stay disabled until
    // re-enabled by a future --update-pools run that finds them valid again.
    // Returns the number of pools enabled.
    public int EnableQualifyingPools()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            UPDATE liquidity_pools
            SET enabled = 1
            WHERE enabled = 0
              AND (
                token0_symbol IN ('USDC','USDT','DAI','BUSD','USDCe','USDC.e','FRAX','LUSD','WETH')
                OR
                token1_symbol IN ('USDC','USDT','DAI','BUSD','USDCe','USDC.e','FRAX','LUSD','WETH')
              )
              AND dex_name IN ('Uniswap_V3','Uniswap_V2','Uniswap_V4','Sushiswap','PancakeSwap_V3','PancakeSwap_V2');
            """;
        return cmd.ExecuteNonQuery();
    }

    public void Dispose() => _conn.Dispose();
}
