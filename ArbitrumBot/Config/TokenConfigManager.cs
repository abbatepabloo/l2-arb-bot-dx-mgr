using ArbitrumBot.Models;

namespace ArbitrumBot.Config;

public static class TokenConfigManager
{
    private const string FilePath = "tokens.txt";

    private static readonly string DefaultContent =
        """
        # Symbol,ContractAddress,Decimals
        WETH,0x82aF49447D8a07e3bd95BD0d56f35241523fBab1,18
        ARB,0x912CE59144191C1204E64559FE8253a0e49E6548,18
        USDC,0xaf88d065e77c8cC2239327C5EDb3A432268e5831,6
        USDT,0xFd086bC7CD5C481DCC9C85ebE478A1C0b69FCbb9,6
        WBTC,0x2f2a2543B76A4166549F7aaB2e75Bef0aefC5B0f,8
        GMX,0xfc5A1A6EB076a2C7aD06eD22C90d7E710E35ad0A,18
        LINK,0xf97f4df75117a78c1A5a0DBb814Af92458539FB4,18
        UNI,0xFa7F8980b0f1E64A2062791cc3b0871572f1F7f0,18
        RDNT,0x3082CC23568eA640225c2467653dB90e9250AaA0,18
        MAGIC,0x539bdE0d7Dbd336b79148AA742883198BBF60342,18
        """;

    public static List<Token> LoadOrCreate()
    {
        if (!File.Exists(FilePath))
        {
            File.WriteAllText(FilePath, DefaultContent);
            Console.WriteLine($"Created default token list: {FilePath}");
        }

        return File.ReadAllLines(FilePath)
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('#'))
            .Select(ParseLine)
            .OfType<Token>()
            .ToList();
    }

    private static Token? ParseLine(string line)
    {
        var parts = line.Split(',');
        if (parts.Length < 3) return null;
        if (!int.TryParse(parts[2].Trim(), out var decimals)) return null;
        return new Token(parts[0].Trim(), parts[1].Trim(), decimals);
    }
}
