using System.Numerics;

namespace ArbitrumBot.Dex;

/// <summary>
/// Parses on-chain Swap event log data into token prices using the same formula
/// each DEX uses internally.
/// </summary>
public static class SwapEventParser
{
    // keccak256("Swap(address,address,int256,int256,uint160,uint128,int24)")
    public const string V3SwapTopic =
        "0xc42079f94a6350d7e6235f29174924f928cc2ac818eb64fed8004e115fbcca67";

    // keccak256("Swap(address,uint256,uint256,uint256,uint256,address)")
    public const string V2SwapTopic =
        "0xd78ad95fa46c994b6551d0da85fc275fe613ce37657fb8d5e3d130840159d822";

    // keccak256("Swap(address,address,int256,int256,uint160,uint128,int24,uint128,uint128)")
    // PancakeSwap V3 appends protocolFeesToken0 and protocolFeesToken1 vs the Uniswap V3 signature.
    // sqrtPriceX96 is still at data[128..192], so ParseV3Swap handles both correctly.
    public static readonly string PancakeSwapV3SwapTopic =
        Keccak256.HashHex("Swap(address,address,int256,int256,uint160,uint128,int24,uint128,uint128)");

    // keccak256("Swap(bytes32,address,int128,int128,uint160,uint128,int24,uint24)")
    // Computed at runtime so the signature is self-documenting and type-checked.
    public static readonly string V4SwapTopic =
        Keccak256.HashHex("Swap(bytes32,address,int128,int128,uint160,uint128,int24,uint24)");

    /// <summary>
    /// Parses a UniswapV3 / PancakeSwap V3 Swap event.
    /// Non-indexed data layout (each field = 32 bytes):
    ///   [0]  amount0      int256
    ///   [1]  amount1      int256
    ///   [2]  sqrtPriceX96 uint160  ← used for price
    ///   [3]  liquidity    uint128
    ///   [4]  tick         int24
    /// </summary>
    public static double ParseV3Swap(string data, DexPool pool)
    {
        var hex = data.Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        if (hex.Length < 192) return -1;   // need at least 3 × 64 chars

        var sqrtPriceX96 = PriceCalculator.ParseHex(hex[128..192]);
        double price0In1 = PriceCalculator.V3FromSqrtX96(sqrtPriceX96, pool.Token0Decimals, pool.Token1Decimals);

        return ToTrackedPrice(price0In1, pool);
    }

    /// <summary>
    /// Parses a UniswapV2 / SushiSwap Swap event.
    /// Non-indexed data layout (each field = 32 bytes):
    ///   [0]  amount0In  uint256
    ///   [1]  amount1In  uint256
    ///   [2]  amount0Out uint256
    ///   [3]  amount1Out uint256
    ///
    /// Price is derived from the swap amounts (instantaneous execution price).
    /// This matches the AMM invariant x*y=k: price = ΔY / ΔX.
    /// </summary>
    public static double ParseV2Swap(string data, DexPool pool)
    {
        var hex = data.Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        if (hex.Length < 256) return -1;

        var amount0In  = PriceCalculator.ParseHex(hex[..64]);
        var amount1In  = PriceCalculator.ParseHex(hex[64..128]);
        var amount0Out = PriceCalculator.ParseHex(hex[128..192]);
        var amount1Out = PriceCalculator.ParseHex(hex[192..256]);

        // Determine direction and compute marginal price of token0 in token1
        BigInteger num, denom;
        if (!amount0In.IsZero && !amount1Out.IsZero)
        {
            // Selling token0, buying token1: price = amount1Out / amount0In
            num   = amount1Out;
            denom = amount0In;
        }
        else if (!amount1In.IsZero && !amount0Out.IsZero)
        {
            // Selling token1, buying token0: price = amount1In / amount0Out
            num   = amount1In;
            denom = amount0Out;
        }
        else return -1;

        double rawPrice  = (double)num / (double)denom;
        double price0In1 = rawPrice * Math.Pow(10, pool.Token0Decimals - pool.Token1Decimals);

        return ToTrackedPrice(price0In1, pool);
    }

    /// <summary>
    /// Parses a Uniswap V4 Swap event.
    /// Non-indexed data layout (each field = 32 bytes):
    ///   [0]  amount0      int128
    ///   [1]  amount1      int128
    ///   [2]  sqrtPriceX96 uint160  ← same offset as V3
    ///   [3]  liquidity    uint128
    ///   [4]  tick         int24
    ///   [5]  fee          uint24
    /// The indexed fields (id, sender) are in topics[1] and topics[2], not in data.
    /// </summary>
    public static double ParseV4Swap(string data, DexPool pool) =>
        ParseV3Swap(data, pool); // sqrtPriceX96 is at the same hex offset (data[128:192])

    private static double ToTrackedPrice(double price0In1, DexPool pool) =>
        price0In1 <= 0 ? -1
        : pool.TrackedIsToken0 ? price0In1
        : 1.0 / price0In1;
}
