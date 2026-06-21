using ArbitrumBot.Models;

namespace ArbitrumBot.Dex;

/// <summary>
/// Queries DEX factory / pool-manager contracts on Arbitrum to find the best liquidity pool.
/// Priority per quote token: Uniswap V4 > Uniswap V3 > PancakeSwap V3 > SushiSwap V2.
/// </summary>
public class PoolFinder(EthRpc rpc)
{
    // ── Arbitrum contract addresses ─────────────────────────────────────────
    private const string UniswapV4PoolManager  = "0x360E68faCcca8cA495c1B759Fd9EEe466db9FB32";
    private const string UniswapV3Factory      = "0x1F98431c8aD98523631AE4a59f267346ea31F984";
    private const string PancakeSwapV3Factory  = "0x0BFbCF9fa4f9C56B0F40a671Ad40E0805A091865";
    private const string SushiSwapV2Factory    = "0xc35DADB65012eC5796536bD9864eD8773aBc74C4";

    // ── Quote tokens ────────────────────────────────────────────────────────
    private const string USDC  = "0xaf88d065e77c8cC2239327C5EDb3A432268e5831";
    private const string USDCe = "0xFF970A61A04b1cA14834A43f5dE4533eBDDB5CC8";
    private const string USDT  = "0xFd086bC7CD5C481DCC9C85ebE478A1C0b69FCbb9";
    private const string WETH  = "0x82aF49447D8a07e3bd95BD0d56f35241523fBab1";

    // V4 fee tiers with their canonical tick spacings
    private static readonly (int fee, int tickSpacing)[] V4FeeTiers =
        [(100, 1), (500, 10), (3000, 60), (10000, 200)];

    // V3 fee tiers in search order (most liquid first)
    private static readonly int[] V3Fees = [500, 3000, 100, 10000];

    private static readonly (string addr, string symbol, int decimals, bool isUsd)[] QuoteTokens =
    [
        (USDC,  "USDC", 6,  true),
        (USDCe, "USDC", 6,  true),
        (USDT,  "USDT", 6,  true),
        (WETH,  "WETH", 18, false),
    ];

    // Selectors computed at startup via Keccak-256 to avoid hardcoding errors
    private static readonly string GetSlot0V4   = Keccak256.Selector("getSlot0(bytes32)");
    private static readonly string GetPoolSel   = Keccak256.Selector("getPool(address,address,uint24)");
    private static readonly string GetPairSel   = Keccak256.Selector("getPair(address,address)");
    private static readonly string Token0Sel    = Keccak256.Selector("token0()");

    public async Task<DexPool?> FindBestPoolAsync(Token token)
    {
        foreach (var (quoteAddr, quoteSym, quoteDecimals, quoteIsUsd) in QuoteTokens)
        {
            if (token.Address.Equals(quoteAddr, StringComparison.OrdinalIgnoreCase))
                continue;

            // Uniswap V4 (checked first — newer and often preferred)
            foreach (var (fee, tickSpacing) in V4FeeTiers)
            {
                var pool = await TryV4Async(token, quoteAddr, quoteSym, quoteDecimals, quoteIsUsd, fee, tickSpacing);
                if (pool != null) return pool;
            }

            // Uniswap V3
            foreach (var fee in V3Fees)
            {
                var pool = await TryV3Async(UniswapV3Factory, DexType.UniswapV3,
                    token, quoteAddr, quoteSym, quoteDecimals, quoteIsUsd, fee);
                if (pool != null) return pool;
            }

            // PancakeSwap V3
            foreach (var fee in V3Fees)
            {
                var pool = await TryV3Async(PancakeSwapV3Factory, DexType.PancakeSwapV3,
                    token, quoteAddr, quoteSym, quoteDecimals, quoteIsUsd, fee);
                if (pool != null) return pool;
            }

            // SushiSwap V2
            {
                var pool = await TryV2Async(SushiSwapV2Factory,
                    token, quoteAddr, quoteSym, quoteDecimals, quoteIsUsd);
                if (pool != null) return pool;
            }
        }

        return null;
    }

    // ── Uniswap V4 ──────────────────────────────────────────────────────────

    private async Task<DexPool?> TryV4Async(
        Token tracked, string quoteAddr, string quoteSym, int quoteDecimals, bool quoteIsUsd,
        int fee, int tickSpacing)
    {
        // V4 always sorts currency0 < currency1 by raw address value
        var tLow = tracked.Address.Replace("0x", "").ToLowerInvariant();
        var qLow = quoteAddr.Replace("0x", "").ToLowerInvariant();
        bool trackedIsToken0 = string.Compare(tLow, qLow, StringComparison.Ordinal) < 0;
        var cur0 = trackedIsToken0 ? tracked.Address : quoteAddr;
        var cur1 = trackedIsToken0 ? quoteAddr       : tracked.Address;

        var poolId   = ComputeV4PoolId(cur0, cur1, fee, tickSpacing);
        var callData = GetSlot0V4 + poolId[2..]; // selector + 32-byte poolId
        var result   = await rpc.CallAsync(UniswapV4PoolManager, callData);
        if (result == null) return null;

        var hex = result.Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        if (hex.Length < 64) return null;

        var sqrtPriceX96 = PriceCalculator.ParseHex(hex[..64]);
        if (sqrtPriceX96.IsZero) return null; // pool not initialised

        return new DexPool
        {
            Address         = UniswapV4PoolManager.ToLowerInvariant(),
            PoolId          = poolId,
            Type            = DexType.UniswapV4,
            Token0          = cur0.ToLowerInvariant(),
            Token1          = cur1.ToLowerInvariant(),
            Token0Decimals  = trackedIsToken0 ? tracked.Decimals : quoteDecimals,
            Token1Decimals  = trackedIsToken0 ? quoteDecimals    : tracked.Decimals,
            TrackedSymbol   = tracked.Symbol,
            QuoteSymbol     = quoteSym,
            TrackedIsToken0 = trackedIsToken0,
            QuoteIsUsd      = quoteIsUsd,
        };
    }

    /// <summary>
    /// poolId = keccak256(abi.encode(currency0, currency1, fee, tickSpacing, hooks=address(0)))
    /// Each field is ABI-padded to 32 bytes (addresses right-aligned, uints right-aligned).
    /// </summary>
    private static string ComputeV4PoolId(string cur0, string cur1, int fee, int tickSpacing)
    {
        var encoded = new byte[160]; // 5 × 32 bytes
        WriteAddress(encoded, 0,   cur0);
        WriteAddress(encoded, 32,  cur1);
        WriteUint256(encoded, 64,  (ulong)fee);
        WriteUint256(encoded, 96,  (ulong)tickSpacing);
        // hooks = address(0): already zero-initialised
        return Keccak256.HashHex(encoded);
    }

    private static void WriteAddress(byte[] buf, int offset, string addr)
    {
        var bytes = Convert.FromHexString(
            addr.Replace("0x", "", StringComparison.OrdinalIgnoreCase).PadLeft(40, '0'));
        Buffer.BlockCopy(bytes, 0, buf, offset + 12, 20); // right-align in 32-byte word
    }

    private static void WriteUint256(byte[] buf, int offset, ulong value)
    {
        var bytes = BitConverter.GetBytes(value);
        if (BitConverter.IsLittleEndian) Array.Reverse(bytes); // big-endian for ABI
        Buffer.BlockCopy(bytes, 0, buf, offset + 24, 8); // place in last 8 bytes of word
    }

    // ── Uniswap V3 / PancakeSwap V3 ─────────────────────────────────────────

    private async Task<DexPool?> TryV3Async(
        string factory, DexType dexType,
        Token tracked, string quoteAddr, string quoteSym, int quoteDecimals, bool quoteIsUsd,
        int fee)
    {
        var data   = GetPoolSel
                   + EthRpc.EncodeAddress(tracked.Address)
                   + EthRpc.EncodeAddress(quoteAddr)
                   + EthRpc.EncodeUint24(fee);

        var result = await rpc.CallAsync(factory, data);
        if (result == null) return null;

        var hex64    = result.Replace("0x", "", StringComparison.OrdinalIgnoreCase).PadLeft(64, '0');
        var poolAddr = EthRpc.DecodeAddress(hex64);
        if (EthRpc.IsZeroAddress(poolAddr)) return null;

        var token0 = await GetToken0Async(poolAddr);
        if (token0 == null) return null;

        bool trackedIsToken0 = token0.Equals(tracked.Address, StringComparison.OrdinalIgnoreCase);

        return new DexPool
        {
            Address         = poolAddr,
            Type            = dexType,
            Token0          = trackedIsToken0 ? tracked.AddressLower : quoteAddr.ToLower(),
            Token1          = trackedIsToken0 ? quoteAddr.ToLower()  : tracked.AddressLower,
            Token0Decimals  = trackedIsToken0 ? tracked.Decimals     : quoteDecimals,
            Token1Decimals  = trackedIsToken0 ? quoteDecimals        : tracked.Decimals,
            TrackedSymbol   = tracked.Symbol,
            QuoteSymbol     = quoteSym,
            TrackedIsToken0 = trackedIsToken0,
            QuoteIsUsd      = quoteIsUsd,
        };
    }

    // ── SushiSwap V2 ────────────────────────────────────────────────────────

    private async Task<DexPool?> TryV2Async(
        string factory,
        Token tracked, string quoteAddr, string quoteSym, int quoteDecimals, bool quoteIsUsd)
    {
        var data   = GetPairSel
                   + EthRpc.EncodeAddress(tracked.Address)
                   + EthRpc.EncodeAddress(quoteAddr);

        var result = await rpc.CallAsync(factory, data);
        if (result == null) return null;

        var hex64    = result.Replace("0x", "", StringComparison.OrdinalIgnoreCase).PadLeft(64, '0');
        var pairAddr = EthRpc.DecodeAddress(hex64);
        if (EthRpc.IsZeroAddress(pairAddr)) return null;

        var token0 = await GetToken0Async(pairAddr);
        if (token0 == null) return null;

        bool trackedIsToken0 = token0.Equals(tracked.Address, StringComparison.OrdinalIgnoreCase);

        return new DexPool
        {
            Address         = pairAddr,
            Type            = DexType.SushiSwapV2,
            Token0          = trackedIsToken0 ? tracked.AddressLower : quoteAddr.ToLower(),
            Token1          = trackedIsToken0 ? quoteAddr.ToLower()  : tracked.AddressLower,
            Token0Decimals  = trackedIsToken0 ? tracked.Decimals     : quoteDecimals,
            Token1Decimals  = trackedIsToken0 ? quoteDecimals        : tracked.Decimals,
            TrackedSymbol   = tracked.Symbol,
            QuoteSymbol     = quoteSym,
            TrackedIsToken0 = trackedIsToken0,
            QuoteIsUsd      = quoteIsUsd,
        };
    }

    private async Task<string?> GetToken0Async(string poolAddr)
    {
        var result = await rpc.CallAsync(poolAddr, Token0Sel);
        if (result == null) return null;
        var hex64 = result.Replace("0x", "", StringComparison.OrdinalIgnoreCase).PadLeft(64, '0');
        return EthRpc.DecodeAddress(hex64);
    }
}
