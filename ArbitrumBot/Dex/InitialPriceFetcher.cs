using System.Numerics;

namespace ArbitrumBot.Dex;

/// <summary>
/// Fetches the current on-chain price for a pool via eth_call.
/// V4: calls getSlot0(bytes32) on the PoolManager with the poolId.
/// V3: calls slot0() on the pool contract.
/// V2: calls getReserves() on the pair contract.
/// </summary>
public class InitialPriceFetcher(EthRpc rpc)
{
    private static readonly string Slot0V3Selector   = Keccak256.Selector("slot0()");
    private static readonly string Slot0V4Selector   = Keccak256.Selector("getSlot0(bytes32)");
    private static readonly string GetReservesSel    = Keccak256.Selector("getReserves()");

    public Task<double> GetPriceAsync(DexPool pool) => pool.Type switch
    {
        DexType.UniswapV4                                        => GetV4PriceAsync(pool),
        DexType.UniswapV3 or DexType.PancakeSwapV3               => GetV3PriceAsync(pool),
        _                                                        => GetV2PriceAsync(pool),
    };

    // Sentinel: -1 = RPC/network error (transient, do NOT disable the pool).
    //            0 = pool exists but has no liquidity / is uninitialized (disable it).
    //          > 0 = valid price.

    private async Task<double> GetV4PriceAsync(DexPool pool)
    {
        // getSlot0(bytes32 poolId) → (uint160 sqrtPriceX96, int24 tick, uint24 protocolFee, uint24 lpFee)
        var callData = Slot0V4Selector + pool.PoolId![2..]; // selector + 32-byte poolId (strip "0x")
        var result   = await rpc.CallAsync(pool.Address, callData);
        if (result == null) return -1; // RPC error — don't disable

        var hex = result.Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        if (hex.Length < 64) return 0; // REVERT: pool address wrong / not a PoolManager

        var sqrtPriceX96 = PriceCalculator.ParseHex(hex[..64]);
        if (sqrtPriceX96.IsZero) return 0; // pool not yet initialised

        return PriceInTrackedToken(
            PriceCalculator.V3FromSqrtX96(sqrtPriceX96, pool.Token0Decimals, pool.Token1Decimals), pool);
    }

    private async Task<double> GetV3PriceAsync(DexPool pool)
    {
        // slot0() → (uint160 sqrtPriceX96, int24 tick, ...)
        var result = await rpc.CallAsync(pool.Address, Slot0V3Selector);
        if (result == null) return -1; // RPC error — don't disable

        var hex = result.Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        if (hex.Length < 64) return 0; // REVERT: not a V3 pool or wrong address

        var sqrtPriceX96 = PriceCalculator.ParseHex(hex[..64]);
        if (sqrtPriceX96.IsZero) return 0; // pool uninitialised

        return PriceInTrackedToken(
            PriceCalculator.V3FromSqrtX96(sqrtPriceX96, pool.Token0Decimals, pool.Token1Decimals), pool);
    }

    private async Task<double> GetV2PriceAsync(DexPool pool)
    {
        // getReserves() → (uint112 reserve0, uint112 reserve1, uint32 blockTimestampLast)
        var result = await rpc.CallAsync(pool.Address, GetReservesSel);
        if (result == null) return -1; // RPC error — don't disable

        var hex = result.Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        if (hex.Length < 128) return 0; // REVERT: not a V2 pair or wrong address

        var reserve0 = PriceCalculator.ParseHex(hex[..64]);
        var reserve1 = PriceCalculator.ParseHex(hex[64..128]);
        if (reserve0.IsZero) return 0; // pair has no liquidity

        return PriceInTrackedToken(
            PriceCalculator.V2FromReserves(reserve0, reserve1, pool.Token0Decimals, pool.Token1Decimals), pool);
    }

    private static double PriceInTrackedToken(double price0In1, DexPool pool) =>
        price0In1 == 0 ? 0
        : pool.TrackedIsToken0 ? price0In1
        : 1.0 / price0In1;
}
