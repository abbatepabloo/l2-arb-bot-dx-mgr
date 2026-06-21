namespace ArbitrumBot.Data;

public sealed class PoolRecord
{
    public string PoolAddress    { get; set; } = "";
    public string DexName        { get; set; } = "";
    public string Token0Address  { get; set; } = "";
    public string Token1Address  { get; set; } = "";
    public int    Token0Decimals { get; set; } = 18;
    public int    Token1Decimals { get; set; } = 18;
    public string Token0Symbol   { get; set; } = "";
    public string Token1Symbol   { get; set; } = "";
    public int    FeeTier        { get; set; }
    public int    TickSpacing    { get; set; }
    public bool   Enabled        { get; set; }
}
