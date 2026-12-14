using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;

// One find on the website. Everything in here is public: no seller names or ids, and no distances
// (a distance would give away the postcode of whoever runs this).
public class WebDeal
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Product { get; set; } = "";
    public string Kind { get; set; } = "";        // gpu, pc, cpu... or laptop
    public string Grade { get; set; } = "";       // STEAL, BARGAIN, GOOD DEAL, CHECK, BID, IN BUDGET
    public double Price { get; set; }
    public double OldPrice { get; set; }          // > 0 when the seller lowered the price
    public bool Bids { get; set; }                // open to bids: Price is the asking price
    public double HighestBid { get; set; }
    public double Typical { get; set; }           // normal used price, 0 = unknown (laptops)
    public int Score { get; set; }
    public string City { get; set; } = "";
    public bool Ships { get; set; }
    public string Condition { get; set; } = "";
    public string Photo { get; set; } = "";
    public string Url { get; set; } = "";
    public string Note { get; set; } = "";
    public List<string> Warnings { get; set; } = new List<string>();
    public DateTime Found { get; set; }           // UTC
}

// What the bot remembers about a find between runs. Never published.
public class WebRecord
{
    public WebDeal Deal { get; set; } = new WebDeal();
    public string Search { get; set; } = "";
    public DateTime CheckedAt { get; set; }       // UTC
    public bool Reserved { get; set; }            // hidden for now, the sale can still fall through
}

// Website mode (MARKTPLAATS_WEB=output file): one round with the same rules as the Discord bot, then close.
// GitHub runs it on a schedule. It judges every listing it hasn't judged before, re-checks older finds, and writes the file
// the website reads. It stops by itself after MARKTPLAATS_WEB_MINUTES (default 20), or at the first block by Marktplaats.
public partial class Watcher
{
    const string WebRecordsFile = "web-deals.json";
    const string WebCursorFile = "web-cursor.txt";
    const int WebSearchesPerRun = 6;              // word searches without a category feed (controllers, keyboards...) take turns
    const int WebRechecksPerRun = 20;
    const int WebKeepDays = 7;
    static readonly TimeSpan WebRecheckTime = TimeSpan.FromMinutes(2);

    public bool Web { get; set; }
    private DateTime webDeadline = DateTime.MaxValue;
    private bool WebStop => Web && webLiveFile == "" && (DateTime.Now > webDeadline || Marktplaats.Limiter.WasBlocked);
    private List<WebRecord> webRecords = new List<WebRecord>();

    public async Task WebRound(string outputFile)
    {
        Stopwatch timer = Stopwatch.StartNew();
        if (!double.TryParse(Environment.GetEnvironmentVariable("MARKTPLAATS_WEB_MINUTES"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double minutes) || minutes <= 0)
        {
            minutes = 20;
        }

        webDeadline = DateTime.Now.AddMinutes(minutes);
        Marktplaats.Limiter.StopWhenBlocked = true;
        webRecords = ReadJson<List<WebRecord>>(WebRecordsFile) ?? new List<WebRecord>();

        // Older finds first, so a sold one disappears even when there's a lot of new stuff to judge.
        await RecheckWebDeals();

        // Every run starts at the next category and the next word searches, so a run that's cut short never skips the same ones.
        int cursor = 0;
        try { if (File.Exists(WebCursorFile)) { int.TryParse(File.ReadAllText(WebCursorFile).Trim(), out cursor); } } catch { }
        List<Search> searches = searchList.Snapshot();
        PlanFeeds(searches);
        List<Feed> feedList = feeds.Values.OrderBy(f => f.Priority).ToList();
        int feedsRead = 0, searchesRead = 0;
        foreach (Feed feed in Rotate(feedList, cursor))
        {
            if (WebStop) { break; }
            int pagesBefore = roundCache.Count;
            await CheckFeed(feed);
            if (roundCache.Count > pagesBefore) { feedsRead++; }
            if (WebStop)
            {
                // Cut short: forget how far this list was read, so the next run reads it again.
                ListState cut = lists.Get(feed.Key);
                cut.Known.Clear();
                cut.ReadAt = DateTime.MinValue;
            }
        }

        List<Search> words = searches.Where(s => !Covered(s)).ToList();
        foreach (Search search in Rotate(words, cursor * WebSearchesPerRun).Take(WebSearchesPerRun))
        {
            if (WebStop) { break; }
            await CheckSearch(search);
            searchesRead++;
        }

        // Finds whose page didn't open: the next run judges them again.
        foreach ((Listing ad, Search search) in again)
        {
            seen.Remove(KeyFor(search, ad.Id));
            judged.Remove(KeyFor(search, ad.Id));
        }

        bool blocked = Marktplaats.Limiter.WasBlocked;
        bool ok = roundCache.Count > 0 && !blocked;
        SafeFile.WriteLines("seen.txt", seen);
        SafeFile.WriteLines(JudgedFile, judged);
        SafeFile.WriteText(WebCursorFile, ((cursor + 1) % 100000).ToString());
        SaveNewest();
        lists.Save();
        SaveWeb(outputFile, ok, blocked);

        Console.WriteLine($"WEB ROUND DONE in {timer.Elapsed.TotalSeconds:0} s: {feedsRead} of {feedList.Count} categories, {searchesRead} word searches, " +
                          $"{roundCache.Count} pages, {SentSinceStart} new finds, {webRecords.Count} on the site" +
                          (blocked ? ". STOPPED: Marktplaats blocked this run." : WebStop ? ". Time was up, the rest is for the next run." : "."));
        PrintSkipSummary();
    }

    // ---------- Live: checks every minute and shows the website on this PC ----------
    // MARKTPLAATS_WEB_LIVE=site folder. Uses the normal loop of the Discord bot (a round starts at most once a minute).
    const int WebLiveRechecksPerRound = 4;
    private string webLiveFile = "";
    private int webRechecks = WebRechecksPerRun;

    public async Task WebLive(string siteFolder, int port)
    {
        siteFolder = Path.GetFullPath(siteFolder);
        webLiveFile = Path.Combine(siteFolder, "data", "deals.json");
        webRechecks = WebLiveRechecksPerRound;
        webRecords = ReadJson<List<WebRecord>>(WebRecordsFile) ?? new List<WebRecord>();
        settings.ChannelId = 1; // only says "set up"; website mode never uses a channel

        System.Net.HttpListener server = new System.Net.HttpListener();
        server.Prefixes.Add($"http://localhost:{port}/"); // this PC only, not the rest of the network
        try
        {
            server.Start();
        }
        catch (System.Net.HttpListenerException)
        {
            Console.WriteLine($"It's already running (or another program uses port {port}): open http://localhost:{port}");
            return;
        }

        _ = Task.Run(() => ServeSite(server, siteFolder));
        Console.WriteLine($"Your website: http://localhost:{port}");
        Console.WriteLine("Checking Marktplaats every minute. The first check takes a few minutes. Close this window to stop.");
        await RunForever();
    }

    private async Task WebAfterRound()
    {
        await RecheckWebDeals();
        SaveWeb(webLiveFile, ErrorsInARow == 0, Marktplaats.Limiter.PausedUntil > DateTime.Now);
    }

    static readonly Dictionary<string, string> SiteTypes = new Dictionary<string, string>
    {
        [".html"] = "text/html; charset=utf-8", [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8", [".json"] = "application/json; charset=utf-8"
    };

    private static async Task ServeSite(System.Net.HttpListener server, string folder)
    {
        while (true)
        {
            System.Net.HttpListenerContext request = await server.GetContextAsync();
            try
            {
                string path = request.Request.Url.AbsolutePath.TrimStart('/');
                string file = Path.GetFullPath(Path.Combine(folder, path == "" ? "index.html" : Uri.UnescapeDataString(path)));
                bool allowed = file.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (!allowed || !SiteTypes.TryGetValue(Path.GetExtension(file), out string type) || !File.Exists(file))
                {
                    request.Response.StatusCode = 404;
                }
                else
                {
                    byte[] bytes = await File.ReadAllBytesAsync(file);
                    request.Response.ContentType = type;
                    request.Response.Headers["Cache-Control"] = "no-cache";
                    await request.Response.OutputStream.WriteAsync(bytes);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Couldn't show a page: {ex.Message}");
            }
            finally
            {
                try { request.Response.Close(); } catch { }
            }
        }
    }

    private static IEnumerable<T> Rotate<T>(List<T> list, int start)
    {
        return list.Count == 0 ? list : list.Skip(start % list.Count).Concat(list.Take(start % list.Count));
    }

    private static T ReadJson<T>(string file) where T : class
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllText(file)) : null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{file} couldn't be read, starting fresh: {ex.Message}");
            return null;
        }
    }

    // Called by PostListing instead of posting to Discord.
    private void AddWebDeal(Listing ad, DealInfo deal)
    {
        webRecords.RemoveAll(r => r.Deal.Id == ad.Id); // a price drop replaces the earlier find
        string kind = searchList.Get(ad.MatchedSearch)?.Kind ?? "";
        webRecords.Add(new WebRecord
        {
            Search = ad.MatchedSearch,
            CheckedAt = DateTime.UtcNow,
            Deal = new WebDeal
            {
                Id = ad.Id,
                Title = ad.Title,
                Product = ad.Product,
                Kind = kind != "" ? kind : "laptop",
                Grade = deal.Grade,
                Price = ad.Price,
                OldPrice = ad.OldPrice,
                Bids = ad.PriceType == "MIN_BID",
                HighestBid = ad.HighestBid,
                Typical = Math.Round(deal.Typical),
                Score = ad.DealScore,
                City = ad.City,
                Ships = ad.CanShip,
                Condition = ad.Condition,
                Photo = ad.Photo,
                Url = ad.Url,
                Note = deal.Note,
                Warnings = deal.Warnings.Select(PublicWarning).Distinct().ToList(),
                Found = DateTime.UtcNow
            }
        });
        if (webLiveFile != "") { SaveWeb(webLiveFile, true, false); } // on the page right away, not after the round
        Console.WriteLine($"FOUND [{deal.Grade}] {ad.Product} · {ad.PriceText} (normal €{deal.Typical:0}) · {ad.Title}");
    }

    // The bot's reasons can be about a private person ("bad reviews", "posted from another account").
    // On a public page they become advice instead of a claim about the seller.
    public static string PublicWarning(string reason)
    {
        string r = reason.ToLower();
        if (r.Contains("no photos") || r.Contains("only 1 photo")) { return "Few photos: ask for more"; }
        if (r.Contains("too cheap") || r.Contains("very low price")) { return "Far under the normal price: check why"; }
        if (r.Contains("says \"") || r.Contains("asks")) { return "Read the price and payment details closely"; }
        return "Check the seller's profile and reviews first";
    }

    // Sold or removed finds leave the site; a changed price is updated, or the find leaves when it's no longer a deal.
    private async Task RecheckWebDeals()
    {
        webRecords.RemoveAll(r => r.Deal.Found < DateTime.UtcNow.AddDays(-WebKeepDays));
        DateTime stopAt = DateTime.Now + WebRecheckTime;
        int gone = 0, changed = 0, done = 0;
        foreach (WebRecord record in webRecords.Where(r => r.CheckedAt < DateTime.UtcNow.AddMinutes(-30))
                     .OrderBy(r => r.CheckedAt).Take(webRechecks).ToList())
        {
            if (WebStop || DateTime.Now > stopAt) { break; }
            PageState page = await Marktplaats.CheckPage(record.Deal.Url);
            done++;
            if (page.Gone)
            {
                webRecords.Remove(record);
                gone++;
                continue;
            }

            if (!page.Ok) { continue; } // it didn't open: try again next run
            record.CheckedAt = DateTime.UtcNow;
            record.Reserved = page.Type == "RESERVED";
            if (page.Price <= 0) { continue; }

            record.Deal.HighestBid = page.HighestBid;
            if (Math.Abs(page.Price - record.Deal.Price) >= 1)
            {
                record.Deal.OldPrice = page.Price < record.Deal.Price ? record.Deal.Price : 0;
                record.Deal.Price = page.Price;
                changed++;
            }

            double now = page.Bids ? Math.Max(page.Price, page.HighestBid) : page.Price;
            if (!StillDeal(new DealRecord { Search = record.Search, Typical = record.Deal.Typical, Grade = record.Deal.Grade }, now))
            {
                webRecords.Remove(record);
                gone++;
            }
        }

        if (done > 0) { Console.WriteLine($"Re-checked {done} finds: {gone} gone or no longer a deal, {changed} changed price"); }
    }

    private class WebFile
    {
        public DateTime Updated { get; set; }     // the last run that could read Marktplaats
        public DateTime Tried { get; set; }       // the last run
        public string Status { get; set; } = "";  // ok, blocked or error
        public List<WebDeal> Deals { get; set; } = new List<WebDeal>();
    }

    private void SaveWeb(string outputFile, bool ok, bool blocked)
    {
        const string LastOkFile = "web-last-ok.txt";
        DateTime lastOk = DateTime.MinValue;
        if (ok)
        {
            lastOk = DateTime.UtcNow;
            File.WriteAllText(LastOkFile, lastOk.ToString("o"));
        }
        else if (File.Exists(LastOkFile))
        {
            DateTime.TryParse(File.ReadAllText(LastOkFile), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out lastOk);
        }

        SafeFile.WriteText(WebRecordsFile, JsonSerializer.Serialize(webRecords));
        WebFile file = new WebFile
        {
            Updated = lastOk,
            Tried = DateTime.UtcNow,
            Status = ok ? "ok" : blocked ? "blocked" : "error",
            Deals = webRecords.Where(r => !r.Reserved).Select(r => r.Deal).OrderByDescending(d => d.Found).ToList()
        };
        string folder = Path.GetDirectoryName(Path.GetFullPath(outputFile));
        Directory.CreateDirectory(folder);
        SafeFile.WriteText(outputFile, JsonSerializer.Serialize(file, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
    }
}
