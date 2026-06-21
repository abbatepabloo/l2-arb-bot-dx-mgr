namespace ArbitrumBot.Models;

public class TokenPriceEntry
{
    public string Symbol       { get; }
    public double PriceInQuote { get; set; }
    public double PriceUsd     { get; set; }
    public bool   QuoteIsUsd   { get; set; }
    public string DexName      { get; set; } = "";
    public DateTime LastUpdated { get; set; } = DateTime.MinValue;

    public TokenPriceEntry(string symbol) => Symbol = symbol;
}
