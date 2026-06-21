using ArbitrumBot.Models;

namespace ArbitrumBot.Display;

public static class EventPrinter
{
    public static void Print(SwapEventInfo e)
    {
        var time  = e.Timestamp.ToString("HH:mm:ss.fff");
        var pair  = $"{e.Symbol}/{e.Pool.QuoteSymbol}";
        var price = e.QuoteIsUsd
                  ? $"${e.PriceInQuote:N4}"
                  : $"{e.PriceInQuote:N6} WETH";
        var usdSuffix = e.QuoteIsUsd ? "" : $"  (${e.PriceUsd:N4} USD)";

        // Shorten pool address to 0x1234…abcd for readability
        var addr = e.Pool.Address.Length >= 10
                 ? $"{e.Pool.Address[..6]}…{e.Pool.Address[^4..]}"
                 : e.Pool.Address;

        Console.WriteLine($"[{time}]  {e.Pool.DexName,-13}  {pair,-12}  {price}{usdSuffix}  pool {addr}");
    }

    public static void PrintHeader()
    {
        Console.WriteLine($"{"Time",-15}  {"DEX",-13}  {"Pair",-12}  Price");
        Console.WriteLine(new string('─', 70));
    }
}
