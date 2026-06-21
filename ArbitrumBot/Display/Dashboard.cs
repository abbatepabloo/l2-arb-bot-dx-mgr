using ArbitrumBot.Models;

namespace ArbitrumBot.Display;

/// <summary>
/// Renders an in-place price table to the console.
/// Tracks the starting cursor row and overwrites it on each refresh.
/// </summary>
public class Dashboard
{
    private int  _topRow      = -1;
    private int  _lastLines   = 0;
    private readonly object _lock = new();

    // Row widths
    private const int W = 68;   // total inner width

    public void Render(IReadOnlyList<TokenPriceEntry> entries)
    {
        lock (_lock)
        {
            var rows    = BuildRows(entries);
            int newTop  = _topRow < 0 ? Console.CursorTop : _topRow;

            // Clamp to avoid ArgumentOutOfRangeException on small terminals
            newTop = Math.Min(newTop, Math.Max(0, Console.BufferHeight - rows.Count - 2));
            _topRow = newTop;

            try { Console.SetCursorPosition(0, _topRow); }
            catch { return; }

            int w = Math.Min(Console.WindowWidth - 1, W);
            foreach (var row in rows)
            {
                var line = row.Length > w ? row[..w] : row.PadRight(w);
                Console.WriteLine(line);
            }

            _lastLines = rows.Count;
        }
    }

    private static List<string> BuildRows(IReadOnlyList<TokenPriceEntry> entries)
    {
        var rows = new List<string>
        {
            "┌──────────┬────────────────┬──────────────┬────────────────┐",
            "│  Token   │   Price (USD)  │    Source    │  Last Update   │",
            "├──────────┼────────────────┼──────────────┼────────────────┤",
        };

        foreach (var e in entries.OrderBy(x => x.Symbol))
        {
            string price = FormatPrice(e.PriceUsd);
            string dex   = e.DexName.Length > 12 ? e.DexName[..12] : e.DexName;
            string time  = e.LastUpdated == DateTime.MinValue ? "   --:--:--   "
                         : e.LastUpdated.ToString("HH:mm:ss.fff");

            rows.Add($"│ {e.Symbol,-8} │ {price,14} │ {dex,-12} │ {time,-14} │");
        }

        rows.Add("└──────────┴────────────────┴──────────────┴────────────────┘");
        rows.Add($"  Tracking {entries.Count} tokens on Arbitrum  —  press Enter to exit");
        return rows;
    }

    private static string FormatPrice(double p)
    {
        if (p <= 0)       return "    -.--";
        if (p >= 10_000)  return $"${p:N0}";
        if (p >= 1_000)   return $"${p:N2}";
        if (p >= 1)       return $"${p:N4}";
        if (p >= 0.0001)  return $"${p:N6}";
        return                    $"${p:E3}";
    }
}
