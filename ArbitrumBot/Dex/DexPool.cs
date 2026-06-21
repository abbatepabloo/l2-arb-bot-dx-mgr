namespace ArbitrumBot.Dex;

public enum DexType { UniswapV3, SushiSwapV2, PancakeSwapV3, UniswapV4 }

public class DexPool
{
    public string  Address         { get; init; } = "";  // pool address (V2/V3) or PoolManager (V4)
    public string? PoolId          { get; init; }        // V4 only: keccak256(abi.encode(PoolKey))
    public DexType Type            { get; init; }
    public string  Token0          { get; init; } = "";  // lower address
    public string  Token1          { get; init; } = "";  // higher address
    public int     Token0Decimals  { get; init; }
    public int     Token1Decimals  { get; init; }
    public string  TrackedSymbol   { get; init; } = "";  // token being priced
    public string  QuoteSymbol     { get; init; } = "";  // USDC or WETH
    public bool    TrackedIsToken0 { get; init; }        // true if tracked == token0
    public bool    QuoteIsUsd      { get; init; }        // true if quote is a stablecoin

    public bool    IsV4        => Type == DexType.UniswapV4;
    public string? DisplayName { get; init; }  // overrides DexName when set (e.g. from DB dex_name)

    public string DexName => DisplayName ?? Type switch
    {
        DexType.UniswapV3     => "Uniswap V3",
        DexType.UniswapV4     => "Uniswap V4",
        DexType.SushiSwapV2   => "SushiSwap",
        DexType.PancakeSwapV3 => "PancakeSwap",
        _                     => "Unknown"
    };
}
