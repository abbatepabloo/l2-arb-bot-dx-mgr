using ArbitrumBot.Dex;

namespace ArbitrumBot.Data;

/// <summary>
/// Maps a PoolRecord (from the database) to a DexPool (used by price fetching and event parsing).
/// Determines which token is "tracked" vs "quote" based on well-known stable / WETH symbols.
/// </summary>
public static class PoolMapper
{
    private static readonly HashSet<string> Stables = new(StringComparer.OrdinalIgnoreCase)
        { "USDC", "USDT", "DAI", "BUSD", "USDCe", "USDC.e", "FRAX", "LUSD" };

    // Arbitrum Uniswap V4 PoolManager (singleton — all V4 pools share this address).
    // pool_address in the DB stores the bytes32 poolId for V4 rows.
    private const string V4PoolManager = "0x360E68faCcca8cA495c1B759Fd9EEe466db9FB32";

    public static DexPool? ToDexPool(PoolRecord r)
    {
        bool t0Stable = Stables.Contains(r.Token0Symbol);
        bool t1Stable = Stables.Contains(r.Token1Symbol);
        bool t0Weth   = r.Token0Symbol.Equals("WETH", StringComparison.OrdinalIgnoreCase);
        bool t1Weth   = r.Token1Symbol.Equals("WETH", StringComparison.OrdinalIgnoreCase);

        // Priority: stable quote > WETH quote > token0 as tracked (fallback)
        string trackedSym, quoteSym;
        bool   trackedIsToken0, quoteIsUsd;

        if      (t1Stable && !t0Stable) (trackedSym, trackedIsToken0, quoteSym, quoteIsUsd) = (r.Token0Symbol, true,  r.Token1Symbol, true);
        else if (t0Stable && !t1Stable) (trackedSym, trackedIsToken0, quoteSym, quoteIsUsd) = (r.Token1Symbol, false, r.Token0Symbol, true);
        else if (t1Weth   && !t0Weth)   (trackedSym, trackedIsToken0, quoteSym, quoteIsUsd) = (r.Token0Symbol, true,  r.Token1Symbol, false);
        else if (t0Weth   && !t1Weth)   (trackedSym, trackedIsToken0, quoteSym, quoteIsUsd) = (r.Token1Symbol, false, r.Token0Symbol, false);
        else                             (trackedSym, trackedIsToken0, quoteSym, quoteIsUsd) = (r.Token0Symbol, true,  r.Token1Symbol, false);

        if (string.IsNullOrEmpty(trackedSym) || string.IsNullOrEmpty(r.PoolAddress))
            return null;

        bool isV4 = r.DexName is "Uniswap_V4" or "Uniswap_4";

        return new DexPool
        {
            // V4: pool_address column holds the bytes32 poolId; the actual call target is the PoolManager.
            Address         = isV4 ? V4PoolManager : r.PoolAddress,
            PoolId          = isV4 ? r.PoolAddress : null,
            Type            = MapDexType(r.DexName),
            DisplayName     = MapDisplayName(r.DexName),
            Token0          = r.Token0Address,
            Token1          = r.Token1Address,
            Token0Decimals  = r.Token0Decimals,
            Token1Decimals  = r.Token1Decimals,
            TrackedSymbol   = trackedSym,
            QuoteSymbol     = quoteSym,
            TrackedIsToken0 = trackedIsToken0,
            QuoteIsUsd      = quoteIsUsd,
        };
    }

    // DexType controls which price-parsing path (V3 sqrtPriceX96 vs V2 reserves) is used.
    // Handles both canonical names (Uniswap_V3) and legacy names stored before the fix (Uniswap_3).
    private static DexType MapDexType(string dexName) => dexName switch
    {
        "Uniswap_V3"  or "Uniswap_3"                          => DexType.UniswapV3,
        "PancakeSwap_V3" or "PancakeSwap_3"                   => DexType.PancakeSwapV3,
        "Sushiswap"   or "Uniswap_V2" or "Uniswap_2"
                      or "PancakeSwap_V2" or "PancakeSwap_2"  => DexType.SushiSwapV2,
        _ when dexName.EndsWith("_V3", StringComparison.OrdinalIgnoreCase) => DexType.UniswapV3,
        _ when dexName.EndsWith("_V2", StringComparison.OrdinalIgnoreCase) => DexType.SushiSwapV2,
        _             => DexType.UniswapV3,
    };

    // Returns null for known names so DexPool.DexName uses its enum-based default.
    private static string? MapDisplayName(string dexName) => dexName switch
    {
        "Uniswap_V3"  or "Uniswap_3"      => null,
        "PancakeSwap_V3" or "PancakeSwap_3" => null,
        "Sushiswap"                        => null,
        "Uniswap_V2"  or "Uniswap_2"      => "Uniswap V2",
        "PancakeSwap_V2" or "PancakeSwap_2" => "PancakeSwap V2",
        _                                  => dexName.Replace("_", " "),
    };

    // Also exposes the stable symbol set so Program.cs can register stablecoins.
    public static bool IsStablecoin(string symbol) => Stables.Contains(symbol);
}
