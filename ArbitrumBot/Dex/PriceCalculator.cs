using System.Numerics;

namespace ArbitrumBot.Dex;

public static class PriceCalculator
{
    private static readonly double Q96 = Math.Pow(2, 96);

    /// <summary>
    /// Computes the price of token0 denominated in token1 from a V3 sqrtPriceX96.
    /// Returns human-readable price (adjusted for decimals).
    /// </summary>
    public static double V3FromSqrtX96(BigInteger sqrtPriceX96, int decimals0, int decimals1)
    {
        if (sqrtPriceX96.IsZero) return 0;

        // sqrtPriceX96 encodes: sqrt(amount1_raw / amount0_raw) * 2^96
        double sqrtPrice = (double)sqrtPriceX96 / Q96;
        double rawPrice  = sqrtPrice * sqrtPrice;              // amount1_raw / amount0_raw

        // Adjust: 1 human token0 = 10^decimals0 raw units
        // price_human = rawPrice * 10^decimals0 / 10^decimals1
        return rawPrice * Math.Pow(10, decimals0 - decimals1);
    }

    /// <summary>
    /// Computes the price of token0 denominated in token1 from V2 reserves.
    /// </summary>
    public static double V2FromReserves(BigInteger reserve0, BigInteger reserve1,
                                        int decimals0, int decimals1)
    {
        if (reserve0.IsZero) return 0;
        double rawPrice = (double)reserve1 / (double)reserve0;
        return rawPrice * Math.Pow(10, decimals0 - decimals1);
    }

    /// <summary>
    /// Parses a hex string (with or without 0x) into a non-negative BigInteger.
    /// </summary>
    public static BigInteger ParseHex(string hex)
    {
        hex = hex.Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(hex)) return BigInteger.Zero;
        // Prepend "0" to ensure positive parse
        return BigInteger.Parse("0" + hex, System.Globalization.NumberStyles.HexNumber);
    }
}
