using ArbitrumBot.Dex;

namespace ArbitrumBot.Models;

public record SwapEventInfo(
    DexPool  Pool,
    string   Symbol,
    double   PriceInQuote,
    double   PriceUsd,
    bool     QuoteIsUsd,
    DateTime Timestamp
);
