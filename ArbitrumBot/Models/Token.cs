namespace ArbitrumBot.Models;

public record Token(string Symbol, string Address, int Decimals)
{
    public string AddressLower => Address.ToLowerInvariant();
}
