using System.Numerics;
using ArbitrumBot.Dex;

namespace ArbitrumBot.Data;

/// <summary>
/// Orchestrates a full pool update cycle:
///   1. Fetch pools from Bitquery (two parallel queries: all + PancakeSwap-specific).
///   2. Enrich V3 pools with fee_tier + tick_spacing via a fee() RPC call.
///   3. Resolve V4 token pairs to real poolIds by probing the PoolManager.
///   4. Upsert all pools into the DB (updates metadata, preserves enabled flag).
///   5. Auto-enable pools with USDC/USDT/WETH as quote token.
/// </summary>
public sealed class PoolIngestionService(BitqueryClient bitquery, PoolDb db, EthRpc rpc)
{
    private const  string PoolManagerAddress = "0x360E68faCcca8cA495c1B759Fd9EEe466db9FB32";

    private static readonly string FeeSel     = Keccak256.Selector("fee()");
    private static readonly string GetSlot0V4 = Keccak256.Selector("getSlot0(bytes32)");

    // Standard V4 fee tiers and their paired tick spacings.
    private static readonly (int Fee, int TickSpacing)[] V4FeeTiers =
        [(100, 1), (500, 10), (2500, 50), (3000, 60), (10000, 200)];

    public async Task RunAsync(CancellationToken ct = default)
    {
        Console.Write("Fetching pools from Bitquery... ");
        List<PoolRecord> pools;
        try
        {
            pools = await bitquery.FetchPoolsAsync(ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAILED\n  {ex.Message}");
            return;
        }
        Console.WriteLine($"{pools.Count} unique pool(s) (before V4 resolution).");

        // ── Enrich V3/PancakeSwap V3 pools with fee tiers ────────────────────
        var v3Pools = pools
            .Where(p => p.DexName is "Uniswap_V3" or "PancakeSwap_V3")
            .ToList();

        if (v3Pools.Count > 0)
        {
            Console.Write($"Enriching {v3Pools.Count} V3 pool(s) with fee tiers... ");
            await EnrichV3FeeAsync(v3Pools, ct);
            Console.WriteLine("done.");
        }

        // ── Resolve V4 token pairs → real poolIds via PoolManager probing ────
        var v4Pending = pools.Where(p => p.DexName == "Uniswap_V4").ToList();
        var v4Resolved = new List<PoolRecord>();

        if (v4Pending.Count > 0)
        {
            Console.Write($"Resolving {v4Pending.Count} V4 pair(s) via PoolManager... ");
            v4Resolved = await ResolveV4PoolsAsync(v4Pending, ct);
            Console.WriteLine($"{v4Resolved.Count} pool(s) found.");
        }

        // ── V2 pools: fixed 0.3 % fee, tick_spacing unused ───────────────────
        foreach (var p in pools.Where(p => p.DexName is "Uniswap_V2" or "Sushiswap" or "PancakeSwap_V2"))
        {
            p.FeeTier    = 3000;
            p.TickSpacing = 0;
        }

        // ── Upsert: V2/V3 pools + resolved V4 pools (skip unresolved placeholders) ──
        var toUpsert = pools
            .Where(p => p.DexName != "Uniswap_V4")   // drop unresolved V4 placeholders
            .Concat(v4Resolved)
            .ToList();

        Console.WriteLine($"Upserting {toUpsert.Count} pool(s) to DB...");

        int inserted = 0, updated = 0, failed = 0;
        foreach (var p in toUpsert)
        {
            try
            {
                int isNew = db.Upsert(p);
                inserted += isNew;
                updated  += 1 - isNew;
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  [ERROR] {p.DexName} {p.PoolAddress[..10]}… {ex.Message}");
            }
        }

        var failedMsg = failed > 0 ? $", {failed} failed" : "";
        Console.WriteLine($"DB: {inserted} new pool(s) inserted, {updated} updated{failedMsg}.");

        int enabled = db.EnableQualifyingPools();
        Console.WriteLine($"DB: {enabled} pool(s) auto-enabled (have USDC/USDT/WETH as quote token).");

        // ── Print DB summary so it's easy to verify what was stored ──────────
        Console.WriteLine("\nDB summary (all pools, enabled/total):");
        foreach (var (dex, total) in db.CountByDex())
        {
            var en = db.CountEnabledByDex(dex);
            Console.WriteLine($"  {dex,-20} {en,3} / {total,3}");
        }
    }

    // Calls fee() on each V3 pool contract with up to 10 concurrent RPC calls.
    private async Task EnrichV3FeeAsync(List<PoolRecord> pools, CancellationToken ct)
    {
        var sem = new SemaphoreSlim(10, 10);
        await Task.WhenAll(pools.Select(async pool =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var result = await rpc.CallAsync(pool.PoolAddress, FeeSel);
                if (result == null) return;
                var hex = result.Replace("0x", "", StringComparison.OrdinalIgnoreCase);
                if (hex.Length < 64) return;
                pool.FeeTier    = (int)Convert.ToUInt32(hex[56..64], 16);
                pool.TickSpacing = FeeTierToTickSpacing(pool.FeeTier);
            }
            catch { /* best-effort */ }
            finally { sem.Release(); }
        }));
    }

    // For each V4 token pair, try every standard fee tier to find active pools.
    // A pool is "found" when getSlot0(poolId) returns sqrtPriceX96 > 0.
    private async Task<List<PoolRecord>> ResolveV4PoolsAsync(List<PoolRecord> pending, CancellationToken ct)
    {
        var resolved = new List<PoolRecord>();
        var sem = new SemaphoreSlim(8, 8);

        await Task.WhenAll(pending.Select(async pair =>
        {
            await sem.WaitAsync(ct);
            try
            {
                foreach (var (fee, tickSpacing) in V4FeeTiers)
                {
                    var poolId = ComputeV4PoolId(pair.Token0Address, pair.Token1Address, fee, tickSpacing);
                    var call   = GetSlot0V4 + poolId[2..]; // selector + 32-byte poolId (strip 0x)
                    var result = await rpc.CallAsync(PoolManagerAddress, call);
                    if (result == null) continue;

                    var hex = result.Replace("0x", "", StringComparison.OrdinalIgnoreCase);
                    if (hex.Length < 64) continue;

                    // sqrtPriceX96 is the first 32-byte word; if zero the pool isn't initialized
                    var sqrtX96 = new BigInteger(Convert.FromHexString(hex[..64]), isUnsigned: true, isBigEndian: true);
                    if (sqrtX96.IsZero) continue;

                    lock (resolved)
                    {
                        resolved.Add(new PoolRecord
                        {
                            PoolAddress    = poolId,   // bytes32 poolId stored as pool_address for V4
                            DexName        = "Uniswap_V4",
                            Token0Address  = pair.Token0Address,
                            Token1Address  = pair.Token1Address,
                            Token0Decimals = pair.Token0Decimals,
                            Token1Decimals = pair.Token1Decimals,
                            Token0Symbol   = pair.Token0Symbol,
                            Token1Symbol   = pair.Token1Symbol,
                            FeeTier        = fee,
                            TickSpacing    = tickSpacing,
                        });
                    }
                }
            }
            catch { /* best-effort */ }
            finally { sem.Release(); }
        }));

        return resolved;
    }

    // Computes keccak256(abi.encode(PoolKey{currency0, currency1, fee, tickSpacing, hooks=address(0)}))
    // Each PoolKey field is ABI-encoded as a 32-byte slot (5 slots = 160 bytes total).
    private static string ComputeV4PoolId(string token0, string token1, int fee, int tickSpacing)
    {
        var data = new byte[160]; // 5 × 32 bytes

        // currency0 (address = 20 bytes, left-padded to 32): stored at offset 12
        var t0 = Convert.FromHexString(token0.Replace("0x", "", StringComparison.OrdinalIgnoreCase).PadLeft(40, '0'));
        Buffer.BlockCopy(t0, 0, data, 12, 20);

        // currency1 at offset 44 (32 + 12)
        var t1 = Convert.FromHexString(token1.Replace("0x", "", StringComparison.OrdinalIgnoreCase).PadLeft(40, '0'));
        Buffer.BlockCopy(t1, 0, data, 44, 20);

        // fee (uint24, right-aligned in 32-byte slot at offset 64)
        data[93] = (byte)(fee >> 16);
        data[94] = (byte)(fee >>  8);
        data[95] = (byte) fee;

        // tickSpacing (int24, positive values right-aligned same as uint24, offset 96)
        data[125] = (byte)(tickSpacing >> 16);
        data[126] = (byte)(tickSpacing >>  8);
        data[127] = (byte) tickSpacing;

        // hooks = address(0) → already zero in the array (offset 128–159)

        return Keccak256.HashHex(data);
    }

    private static int FeeTierToTickSpacing(int fee) => fee switch
    {
        100   => 1,
        500   => 10,
        2500  => 50,
        3000  => 60,
        10000 => 200,
        _     => 0,
    };
}
