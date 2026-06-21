using System.Text;
using ArbitrumBot.Data;
using ArbitrumBot.Dex;
using ArbitrumBot.Display;
using ArbitrumBot.Tracking;

Console.OutputEncoding = Encoding.UTF8;

// ── CLI flags ─────────────────────────────────────────────────────────────
bool updatePools = args.Contains("--update-pools");
bool showEvents  = args.Contains("--events");

if (!showEvents) Console.CursorVisible = false;

// ── Infura endpoints ──────────────────────────────────────────────────────
var projectId = Environment.GetEnvironmentVariable("INFURA_PROJECT_ID");
if (string.IsNullOrWhiteSpace(projectId))
{
    Console.WriteLine("Error: INFURA_PROJECT_ID environment variable is not set.");
    Console.WriteLine("  PowerShell: $env:INFURA_PROJECT_ID = \"your_project_id\"");
    Console.CursorVisible = true;
    return;
}

var httpUrl = $"https://arbitrum-mainnet.infura.io/v3/{projectId}";
var wsUrl   = $"wss://arbitrum-mainnet.infura.io/ws/v3/{projectId}";
var rpc     = new EthRpc(httpUrl);

// ── Database ──────────────────────────────────────────────────────────────
using var db     = new PoolDb("arbitrumbot.db");
bool      isEmpty = db.CountAll() == 0;

if (isEmpty && !updatePools)
{
    Console.WriteLine("Database is empty. Run with --update-pools to fetch pools from Bitquery.\n");
    Console.WriteLine("  dotnet run -- --update-pools");
    Console.CursorVisible = true;
    return;
}

// ── Pool ingestion (Scenario B) ───────────────────────────────────────────
if (updatePools)
{
    var clientId     = Environment.GetEnvironmentVariable("BITQUERY_CLIENT_ID")     ?? "";
    var clientSecret = Environment.GetEnvironmentVariable("BITQUERY_CLIENT_SECRET") ?? "";

    Console.WriteLine("ClientId: " + (string.IsNullOrEmpty(clientId) ? "<not set>" : clientId));
    Console.WriteLine("ClientSecret: " + (string.IsNullOrEmpty(clientSecret) ? "<not set>" : clientSecret));
    
    if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
    {
        Console.WriteLine("Error: set BITQUERY_CLIENT_ID and BITQUERY_CLIENT_SECRET to use --update-pools.");
        Console.WriteLine("  PowerShell: $env:BITQUERY_CLIENT_ID = \"...\"; $env:BITQUERY_CLIENT_SECRET = \"...\"");
        if (isEmpty) { Console.CursorVisible = true; return; }
        Console.WriteLine("Skipping pool update — continuing with existing database.\n");
    }
    else
    {
        var bq       = new BitqueryClient(clientId, clientSecret);
        var ingester = new PoolIngestionService(bq, db, rpc);
        await ingester.RunAsync();
        Console.WriteLine();
    }
}

// ── Load enabled pools (Scenario A) ──────────────────────────────────────
var records  = db.GetEnabledPools();
var dexPools = records.Select(PoolMapper.ToDexPool).OfType<DexPool>().ToList();

if (dexPools.Count == 0)
{
    Console.WriteLine("No enabled pools found. Enable pools with:");
    Console.WriteLine("  sqlite3 arbitrumbot.db \"UPDATE liquidity_pools SET enabled=1 WHERE token1_symbol='USDC';\"");
    Console.CursorVisible = true;
    return;
}

Console.WriteLine($"Loaded {dexPools.Count} pool(s) from database.\n");

// ── Build shared services ─────────────────────────────────────────────────
var priceFetcher = new InitialPriceFetcher(rpc);
var store        = new PriceStore();

// Register any stablecoins that appear as tracked tokens (rare but valid)
foreach (var pool in dexPools.Where(p => PoolMapper.IsStablecoin(p.TrackedSymbol)))
    store.RegisterStablecoin(pool.TrackedSymbol);

// ── Fetch initial prices ──────────────────────────────────────────────────
Console.WriteLine("Fetching initial prices...\n");

foreach (var pool in dexPools)
{
    Console.Write($"  [{pool.TrackedSymbol,-6}] {pool.DexName,-13} ");

    var price = await priceFetcher.GetPriceAsync(pool);
    if (price < 0)
    {
        // Transient RPC error — leave the pool enabled, skip it this run
        Console.WriteLine("RPC error — skipped");
        continue;
    }
    if (price == 0)
    {
        db.DisablePool(pool.Address);
        Console.WriteLine("not found / no liquidity — disabled in DB");
        continue;
    }

    store.RegisterPool(pool);
    store.SetInitialPrice(pool.TrackedSymbol, price, pool);

    // Trigger WETH → USD propagation for WETH-priced tokens
    if (pool.TrackedSymbol == "WETH" && pool.QuoteIsUsd)
    {
        var wethKey = pool.IsV4 ? pool.PoolId! : pool.Address;
        store.TryUpdateFromEvent(wethKey, price);
    }

    var label = pool.QuoteIsUsd ? $"${price:N4} USD" : $"{price:N6} WETH";
    Console.WriteLine(label);
}

if (store.Snapshot().Count == 0)
{
    Console.WriteLine("\nNo live pools found — all pools returned no price and have been disabled.");
    Console.CursorVisible = true;
    return;
}

// ── Start display ─────────────────────────────────────────────────────────
Console.WriteLine();

if (showEvents)
{
    Console.WriteLine($"Streaming swap events for {store.Snapshot().Count} token(s). Press Enter to exit.\n");
    EventPrinter.PrintHeader();
    store.PriceChanged += EventPrinter.Print;
}
else
{
    var dashboard = new Dashboard();
    store.PriceChanged += _ => dashboard.Render(store.Snapshot());
    dashboard.Render(store.Snapshot());
}

// ── Start WebSocket event listener ────────────────────────────────────────
var cts      = new CancellationTokenSource();
var listener = new EventListener(wsUrl, store);
var wsTask   = listener.ListenAsync(cts.Token);

Console.ReadLine();
cts.Cancel();
try { await wsTask; } catch { }

Console.CursorVisible = true;
Console.WriteLine("\nDisconnected. Goodbye.");
