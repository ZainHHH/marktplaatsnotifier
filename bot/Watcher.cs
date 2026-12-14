using System.Diagnostics;
using System.Net;
using Discord;
using Discord.WebSocket;

// The deal sniper: checks every search, filters, rates each listing against the market, and posts the good ones.
public partial class Watcher
{
    private readonly DiscordSocketClient discord;
    private readonly Settings settings;
    private readonly SearchList searchList;
    public DealLog Deals { get; } = new DealLog();

    // "search|listing id": a listing is judged once per search (a 4070 Ti PC can fail "rtx 4070" but pass "rtx 4070 ti").
    private readonly HashSet<string> seen = new HashSet<string>();
    // Listings already posted, with the price they were posted at (0 = unknown), so nothing is posted twice.
    // A listing can be posted again only when its price drops below that.
    private readonly Dictionary<string, double> posted = new Dictionary<string, double>();

    // Every listing's fixed price for 30 days, to spot price drops.
    private readonly PriceHistory history = new PriceHistory();
    // Who posted what, for 30 days, to spot the same item being posted again.
    private readonly RepostHistory reposts = new RepostHistory();
    // This round's price drops: listing id -> the price before. Checked once per listing per round.
    private readonly Dictionary<string, double> dropsThisRound = new Dictionary<string, double>();
    private readonly HashSet<string> pricesCheckedThisRound = new HashSet<string>();
    private readonly Dictionary<string, long> newestIdPerSearch = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

    // A search is quiet until it has been checked once: its current listings are remembered, not posted.
    // Emptied after a restart, /resume, or when a search is removed, so you never get flooded with old listings.
    private readonly HashSet<string> checkedSearches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // Typical asking price per search, measured from Marktplaats itself every few hours.
    private readonly Dictionary<string, (double Median, int Count)> market = new Dictionary<string, (double, int)>(StringComparer.OrdinalIgnoreCase);
    private DateTime lastSummaryDate = DateTime.MinValue;

    // Search results of this round, so searches with the same query share one request.
    private readonly Dictionary<string, List<Listing>> roundCache = new Dictionary<string, List<Listing>>();

    // Real asking prices per exact product (feeds each product's normal price), photo fingerprints, and the optional AI check.
    private readonly MarketHistory productPrices = new MarketHistory();
    private readonly PhotoHistory photos = new PhotoHistory();
    public AiChecker Ai { get; }
    private int roundNumber;

    // Test mode (MARKTPLAATS_DRYRUN=1): judges today's real listings as if they were new, prints what it would post,
    // and never touches Discord.
    public bool DryRun { get; set; }
    // Shadow mode (MARKTPLAATS_SHADOW=minutes): runs exactly like the live bot (same timing, only new listings),
    // but prints WOULD POST instead of touching Discord. For testing a change next to the live bot.
    public bool Shadow { get; set; }
    private bool Offline => DryRun || Shadow || Web; // Web: see WebSite.cs

    public int ErrorsInARow { get; private set; }
    public int SentSinceStart { get; private set; }
    public DateTime LastRoundAt { get; private set; } = DateTime.MinValue;
    public double LastRoundSeconds { get; private set; }
    public DateTime PausedUntil => Marktplaats.Limiter.PausedUntil;
    public ulong LastPostedMessageId { get; private set; }
    public DateTime StartedAt { get; } = DateTime.Now;
    public int PriceDropsSent { get; private set; }

    public Watcher(DiscordSocketClient discord, Settings settings, SearchList searchList)
    {
        this.discord = discord;
        this.settings = settings;
        this.searchList = searchList;

        if (File.Exists("seen.txt"))
        {
            // Keep the newest 150,000 (weeks of listings), so the file and memory don't grow forever.
            string[] lines = File.ReadAllLines("seen.txt");
            if (lines.Length > 150000)
            {
                lines = lines.Skip(lines.Length - 150000).ToArray();
                File.WriteAllLines("seen.txt", lines);
            }

            seen.UnionWith(lines);
        }

        // The newest listing per search from the last run: after a restart, listings that came in while the bot
        // was off are still judged (only brand-new searches start quiet).
        if (File.Exists(NewestFile))
        {
            foreach (string line in File.ReadAllLines(NewestFile))
            {
                int bar = line.LastIndexOf('|');
                if (bar > 0 && long.TryParse(line.Substring(bar + 1), out long id))
                {
                    newestIdPerSearch[line.Substring(0, bar)] = id;
                }
            }
        }

        if (File.Exists("posted.txt"))
        {
            // "id;price" (older lines are just "id")
            foreach (string line in File.ReadAllLines("posted.txt"))
            {
                string[] parts = line.Split(';');
                double.TryParse(parts.Length > 1 ? parts[1] : "0", System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double price);
                posted[parts[0]] = price;
            }
        }

        LoadJudged();
        history.Load();
        reposts.Load();
        productPrices.Load();
        photos.Load();
        Ai = new AiChecker(settings);
        // Save the histories when the bot is stopped.
        AppDomain.CurrentDomain.ProcessExit += (sender, e) =>
        {
            history.Save();
            reposts.Save();
            productPrices.Save();
        };
    }

    // ---------- Quiet first checks ----------

    const string NewestFile = "newest.txt";

    // /resume: skip what came in while paused (so forget the newest listing per search too).
    public void QuietNextRound()
    {
        lock (checkedSearches) { checkedSearches.Clear(); }
        lock (newestIdPerSearch) { newestIdPerSearch.Clear(); }
        lists.Clear();
    }

    // A new or removed search starts quiet: its current listings are remembered, not posted.
    public void Forget(string searchText)
    {
        lock (checkedSearches) { checkedSearches.Remove(searchText); }
        lock (newestIdPerSearch) { newestIdPerSearch.Remove(searchText); }
    }

    private void SaveNewest()
    {
        try
        {
            lock (newestIdPerSearch)
            {
                File.WriteAllLines(NewestFile, newestIdPerSearch.Select(e => $"{e.Key}|{e.Value}"));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't save {NewestFile}: {ex.Message}");
        }
    }

    private bool HasBeenChecked(string searchText)
    {
        lock (checkedSearches) { return checkedSearches.Contains(searchText); }
    }

    private void MarkChecked(string searchText)
    {
        lock (checkedSearches) { checkedSearches.Add(searchText); }
    }

    private static string KeyFor(Search search, string itemId)
    {
        return (search.Kind != "" ? "kind:" + search.Kind : search.Text.ToLower()) + "|" + itemId;
    }

    // ---------- Deep scan: listings that were already on Marktplaats ----------
    // The normal rounds look at the newest 30 listings per search. The deep scan also goes through pages 1-4
    // (listings 1-120) of every search, a few requests per round, and judges every listing the bot never judged:
    // listings that were online before the bot started, or that it only skipped quietly after a restart.
    // One full pass takes about 1-2 hours; after that only new pages cost anything.
    const int DeepPages = 4;
    const int DeepRequestsPerRound = 3;
    const string JudgedFile = "judged.txt";
    private readonly HashSet<string> judged = new HashSet<string>();
    // Where the deep scan is, saved in deep.txt: after a restart it carries on instead of starting at the first search again.
    const string DeepFile = "deep.txt";
    private int deepCursor;

    private void LoadJudged()
    {
        try
        {
            if (File.Exists(DeepFile) && int.TryParse(File.ReadAllText(DeepFile).Trim(), out int cursor) && cursor >= 0)
            {
                deepCursor = cursor;
            }
        }
        catch { }

        if (!File.Exists(JudgedFile))
        {
            return;
        }

        string[] lines = File.ReadAllLines(JudgedFile);
        if (lines.Length > 150000)
        {
            lines = lines.Skip(lines.Length - 150000).ToArray();
            File.WriteAllLines(JudgedFile, lines);
        }

        judged.UnionWith(lines);
    }

    private void MarkJudged(Search search, string itemId)
    {
        string key = KeyFor(search, itemId);
        if (judged.Add(key))
        {
            try { File.AppendAllText(JudgedFile, key + "\n"); } catch { }
        }
    }

    private async Task DeepScan(List<Search> searches)
    {
        List<(Search Search, int Offset)> jobs = searches
            .SelectMany(s => Enumerable.Range(0, DeepPages).Select(page => (s, page * 30)))
            .ToList();
        if (jobs.Count == 0)
        {
            return;
        }

        int requestsBefore = roundCache.Count, judgedNow = 0, steps = 0;
        while (roundCache.Count - requestsBefore < DeepRequestsPerRound && steps < jobs.Count && !settings.Paused)
        {
            (Search search, int offset) = jobs[deepCursor % jobs.Count];
            deepCursor++;
            steps++;
            if (searchList.Get(search.Text) == null)
            {
                continue;
            }

            try
            {
                foreach (Listing ad in await Fetch(Marktplaats.SearchUrl(search, settings.Postcode, limit: 30, offset: offset)))
                {
                    if (judged.Contains(KeyFor(search, ad.Id)) || posted.ContainsKey(ad.Id))
                    {
                        continue;
                    }

                    if (search.Kind != "")
                    {
                        ad.Product = Identifier.Identify(search.Kind, ad) ?? "";
                        ad.Brand = Identifier.BrandIn(ad.Title);
                    }

                    Heartbeat();
                    IsNew(search, ad.Id); // also counts as seen for the normal rounds
                    judgedNow++;
                    await TrySend(ad, search);
                }
            }
            catch (Exception ex)
            {
                await HandleError(search.Text + " (deep scan)", ex);
            }
        }

        if (!DryRun)
        {
            try { File.WriteAllText(DeepFile, (deepCursor % jobs.Count).ToString()); } catch { }
        }

        if (judgedNow > 0)
        {
            Console.WriteLine($"Deep scan: judged {judgedNow} older listing{(judgedNow == 1 ? "" : "s")} (page {deepCursor % jobs.Count} of {jobs.Count})");
        }
    }

    // Seen before by this search? If not, remember it right away.
    // kind= searches share one memory per kind: a PC that shows up in five PC searches is judged once, not five times.
    private bool IsNew(Search search, string itemId)
    {
        string key = KeyFor(search, itemId);
        if (!seen.Add(key))
        {
            return false;
        }

        File.AppendAllText("seen.txt", key + "\n");
        return true;
    }

    // ---------- Market prices ----------

    // Measured median if there were enough listings, otherwise the typical= price from searches.txt.
    public (double Typical, int Count) TypicalPrice(Search search)
    {
        lock (market)
        {
            if (market.TryGetValue(search.Text, out var measured) && measured.Count >= 6)
            {
                return (measured.Median, measured.Count);
            }
        }

        return (search.Typical, 0);
    }

    // How much the researched price is trusted, counted in listings: with 10 measured listings the bot's own
    // measurement and the research count equally, with 30 the measurement counts for 75%.
    const int ResearchWeight = 10;

    // A product's normal price, with a confidence system:
    // - with a researched price: the bot's own measurement (3+ listings, kept within 0.6-1.6x the research) is blended in
    //   step by step, so a few odd listings can't move the price much;
    // - without one: the bot needs 6 measured listings, or 10 for products of €500+, before it trusts its own price.
    // (0, n) = not known yet: such listings are never posted.
    // Then two caps, so inflated asking prices can't make an ordinary price look like a deal:
    // - never above 90% of the cheapest NEW price in a Dutch shop (products.txt, 5th column);
    // - a gaming PC never above its graphics card's used price + €1400 (a modern CPU, board, RAM, SSD, PSU and case, used).
    const double RestOfPc = 1400;

    public (double Typical, int Count) ProductPrice(string product)
    {
        (double typical, int count) = MeasuredProductPrice(product);
        Product known = Catalog.Get(product);
        if (typical <= 0 || known == null)
        {
            return (typical, count);
        }

        if (known.UsedCap > 0)
        {
            typical = Math.Min(typical, known.UsedCap);
        }

        if (known.Kind == "pc" && product.StartsWith("PC with "))
        {
            double card = ProductPrice(product.Substring("PC with ".Length)).Typical;
            if (card > 0)
            {
                typical = Math.Min(typical, card + RestOfPc);
            }
        }

        return (typical, count);
    }

    private (double Typical, int Count) MeasuredProductPrice(string product)
    {
        Product known = Catalog.Get(product);
        if (known == null)
        {
            return (0, 0);
        }

        (double median, int count) = productPrices.Median(product);
        if (known.Researched > 0)
        {
            if (median <= 0)
            {
                return (known.Researched, known.ResearchCount);
            }

            double measured = Math.Clamp(median, known.Researched * 0.6, known.Researched * 1.6);
            double weight = count / (double)(count + ResearchWeight);
            return (weight * measured + (1 - weight) * known.Researched, count + known.ResearchCount);
        }

        int needed = median >= 500 ? 10 : 6;
        return median > 0 && count >= needed ? (median, count) : (0, count);
    }

    // For /price.
    public (int Count, int Fixed, double Low, double High) MarketStats(string product)
    {
        return productPrices.Stats(product);
    }

    // The normal price for this listing: its exact product's (kind= searches) or the search's.
    // Gaming PCs: the price of PCs with the same graphics card, adjusted for this PC's CPU, RAM and storage.
    public (double Typical, int Count) TypicalFor(Listing ad, Search search)
    {
        if (search.Kind == "")
        {
            return TypicalPrice(search);
        }

        (double typical, int count) = ProductPrice(ad.Product);
        if (search.Kind == "pc" && typical > 0)
        {
            typical = PcValue.Adjust(ad, typical, name => ProductPrice(name).Typical).Value;
        }

        return (typical, count);
    }

    // Priority 1 every round, 2 every 3rd round, 3 every 5th round. A search's first check always runs.
    private bool IsDue(Search search)
    {
        return DryRun || !HasBeenChecked(search.Text) || search.Priority <= 1 ||
               (search.Priority == 2 && roundNumber % 3 == 0) || (search.Priority == 3 && roundNumber % 5 == 0);
    }

    private async Task<List<Listing>> Fetch(string url)
    {
        if (roundCache.TryGetValue(url, out List<Listing> cached))
        {
            return cached;
        }

        List<Listing> ads = await Marktplaats.FetchListings(url); // paced by Marktplaats.Limiter
        roundCache[url] = ads;
        return ads;
    }

    // ---------- Main loop ----------

    // "I'm still working": the auto-restart (watchdog.ps1) restarts the bot when this file is 20+ minutes old,
    // so a bot that is still running but stuck (e.g. after the PC slept) doesn't stay dead for days.
    private DateTime lastHeartbeat = DateTime.MinValue;
    private void Heartbeat()
    {
        if (Offline || DateTime.Now - lastHeartbeat < TimeSpan.FromSeconds(30)) { return; }
        lastHeartbeat = DateTime.Now;
        try { File.WriteAllText("heartbeat.txt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")); } catch { }
    }

    public async Task RunForever()
    {
        _ = Task.Run(AddWatchButtons);
        while (true)
        {
            Heartbeat();
            DateTime roundStart = DateTime.Now;
            try
            {
                if (!settings.IsReady || settings.Paused)
                {
                    await UpdateLiveStatus(0);
                    await Task.Delay(5000);
                    continue;
                }

                List<Search> searches = searchList.Snapshot();

                Stopwatch timer = Stopwatch.StartNew();
                Console.WriteLine("Checking...");
                roundCache.Clear();
                dropsThisRound.Clear();
                pricesCheckedThisRound.Clear();
                Marktplaats.Limiter.Night = Filters.IsNight(settings.QuietFrom, settings.QuietUntil);
                roundNumber++;
                int checkedNow = 0, feedsNow = 0, backupsNow = 0;

                await TryAgain(); // finds that couldn't be checked or posted last round

                // Category feeds first: they see every new listing in their category.
                if (UseFeeds)
                {
                    PlanFeeds(searches);
                    foreach (Feed feed in feeds.Values.ToList())
                    {
                        if (settings.Paused) { break; }
                        if (!FeedDue(feed) || feed.BlindUntil > DateTime.Now) { continue; }
                        feedsNow++;
                        await CheckFeed(feed);
                        Heartbeat();
                    }
                }

                foreach (Search search in searches)
                {
                    if (settings.Paused)
                    {
                        break;
                    }

                    if (Covered(search))
                    {
                        // Safety net for listings in an odd category: a covered word search runs about once an hour, a few per round.
                        DateTime last = lastBackup.GetValueOrDefault(search.Text, DateTime.MinValue);
                        if (backupsNow >= BackupsPerRound || DateTime.Now - last < BackupEvery)
                        {
                            continue;
                        }

                        lastBackup[search.Text] = DateTime.Now;
                        backupsNow++;
                    }
                    else if (!IsDue(search))
                    {
                        continue;
                    }

                    checkedNow++;
                    await CheckSearch(search);
                    Heartbeat();
                }

                // A few older pages every round, so listings that were already online also get judged.
                if (!settings.Paused)
                {
                    await DeepScan(searches);
                    if (UseFeeds) { await Patrol(); }
                }

                LastRoundAt = DateTime.Now;
                LastRoundSeconds = timer.Elapsed.TotalSeconds;
                Console.WriteLine($"Round {roundNumber} done in {LastRoundSeconds:0} seconds ({(UseFeeds ? $"{feedsNow} feeds, " : "")}{checkedNow} of {searches.Count} searches, {roundCache.Count} requests, " +
                                  $"{Marktplaats.Limiter.DelayMs / 1000.0:0.#} s between requests)");
                PrintSkipSummary();

                history.SaveIfNeeded();
                reposts.SaveIfNeeded();
                productPrices.SaveIfNeeded();
                SaveNewest();
                if (roundNumber <= 2 || roundNumber % 5 == 0) { lists.Save(); }
                await CleanChannelIfDue();
                await MarkSoldIfDue();
                if (Web) { await WebAfterRound(); }
                await CheckWatched();
                await UpdateLiveStatus(searches.Count);
                await PostDailySummaryIfDue();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Unexpected error in the main loop: {ex.Message}");
            }

            // Short rest: the request limiter already spaces the requests out, and steals sell within minutes.
            // With feeds a round is short, so a round starts at most once a minute (same request budget as before).
            TimeSpan rest = UseFeeds ? TimeSpan.FromSeconds(60) - (DateTime.Now - roundStart) : TimeSpan.Zero;
            await Task.Delay(rest > TimeSpan.FromSeconds(5) ? rest : TimeSpan.FromSeconds(5));
        }
    }

    // Test mode: one round over every search, judging today's listings as if they were new. Nothing goes to Discord.
    public async Task TestRound()
    {
        Stopwatch timer = Stopwatch.StartNew();
        roundCache.Clear();
        dropsThisRound.Clear();
        pricesCheckedThisRound.Clear();
        List<Search> searches = searchList.Snapshot();
        int feedsNow = 0;
        if (UseFeeds)
        {
            PlanFeeds(searches);
            foreach (Feed feed in feeds.Values.ToList())
            {
                feedsNow++;
                await CheckFeed(feed);
            }
        }

        foreach (Search search in searches.Where(s => !Covered(s)))
        {
            await CheckSearch(search);
        }

        productPrices.Save();
        Console.WriteLine($"TEST ROUND DONE in {timer.Elapsed.TotalSeconds:0} s: {feedsNow} feeds, {searches.Count(s => !Covered(s))} searches, {roundCache.Count} requests, " +
                          $"{SentSinceStart} listings would be posted.");
        PrintSkipSummary();
    }

    // Research mode (MARKTPLAATS_RESEARCH=file): measures the normal used price of products from a list
    // ("product;what to search;category"), up to 120 listings each, with the bot's own product recognition and filters.
    // Prints one RESEARCH line per product. Never touches Discord and changes no files.
    public async Task ResearchRound(string file)
    {
        List<Search> searches = searchList.Snapshot();
        foreach (string line in File.ReadAllLines(file))
        {
            if (line.Trim() == "" || line.StartsWith("#")) { continue; }
            string[] parts = line.Split(';');
            Product product = Catalog.Get(parts[0].Trim());
            if (product == null || parts.Length < 2) { Console.WriteLine($"RESEARCH|{parts[0]}|unknown product"); continue; }

            Search template = searches.FirstOrDefault(x => x.Kind == product.Kind);
            Search search = new Search
            {
                Text = "research " + product.Name, Query = parts[1].Trim(), Kind = product.Kind,
                Category = parts.Length > 2 && parts[2].Trim() != "" ? parts[2].Trim() : template?.Category ?? ""
            };

            List<double> fixedPrices = new List<double>(), bidPrices = new List<double>();
            HashSet<string> ids = new HashSet<string>();
            try
            {
                for (int offset = 0; offset < 120; offset += 30)
                {
                    List<Listing> ads = await Fetch(Marktplaats.SearchUrl(search, settings.Postcode, limit: 30, offset: offset));
                    foreach (Listing ad in ads)
                    {
                        if (!ids.Add(ad.Id)) { continue; }
                        ad.Product = Identifier.Identify(product.Kind, ad, strict: true) ?? "";
                        if (ad.Product != product.Name || WhyNot(ad, search) != "") { continue; }
                        if (Filters.IsBrandNew(ad)) { continue; }
                        double price = Filters.KnownPrice(ad);
                        if (price <= 0 || (ad.PriceType == "MIN_BID" && price < 20)) { continue; }
                        if (ad.PriceType == "FIXED") { fixedPrices.Add(price); } else if (ad.PriceType == "MIN_BID") { bidPrices.Add(price); }
                    }

                    if (ads.Count < 30) { break; }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"RESEARCH|{product.Name}|error {ex.Message}");
                continue;
            }

            // Fixed prices first (5+), else fixed and "bids from" together. Junk under 30% of the median out, then 15% trimmed each side.
            List<double> use = (fixedPrices.Count >= 5 ? fixedPrices : fixedPrices.Concat(bidPrices).ToList()).OrderBy(x => x).ToList();
            double Median(List<double> list) => list.Count == 0 ? 0 : list.Count % 2 == 1 ? list[list.Count / 2] : (list[list.Count / 2 - 1] + list[list.Count / 2]) / 2;
            double rough = Median(use);
            use = use.Where(x => x >= rough * 0.3).ToList();
            int trim = (int)Math.Floor(use.Count * 0.15);
            List<double> trimmed = use.Skip(trim).Take(use.Count - 2 * trim).ToList();
            Console.WriteLine($"RESEARCH|{product.Name}|{Median(trimmed):0}|{trimmed.Count}|fixed {fixedPrices.Count} bids {bidPrices.Count}|{string.Join(" ", use.Select(x => x.ToString("0")))}");
        }
    }

    // ---------- Live status ----------

    private IUserMessage statusMessage;
    private string lastStatusText = "";

    // Shows that the bot is alive without spamming: the bot's Discord status (member list) and one message in the
    // listings channel that is edited, never reposted. Updated after every round (about once a minute).
    private async Task UpdateLiveStatus(int searchCount)
    {
        if (Offline) { return; }
        int today = Deals.Recent(24).Count(r => r.Time.Date == DateTime.Today);
        bool paused = settings.Paused;

        string presence = paused ? "⏸️ Paused" : $"🔎 Checked {DateTime.Now:HH:mm} · {today} find{(today == 1 ? "" : "s")} today";
        string text = paused
            ? "⏸️ **Sniper is paused.** Use `/resume` to start again."
            : $"🟢 **Sniper is running** · {searchCount} searches · {Catalog.Count} products · last check <t:{DateTimeOffset.Now.ToUnixTimeSeconds()}:R> " +
              $"(took {LastRoundSeconds:0} s)\n" +
              $"🎯 {today} find{(today == 1 ? "" : "s")} today · `/deals` ranks them · `/status` for details";

        if (text == lastStatusText)
        {
            return; // nothing new (while paused)
        }

        lastStatusText = text;

        try
        {
            await discord.SetCustomStatusAsync(presence);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't set the bot's status: {ex.Message}");
        }

        if (discord.GetChannel(settings.ChannelId) is not ITextChannel channel)
        {
            return;
        }

        try
        {
            if (statusMessage == null && settings.StatusMessageId != 0)
            {
                statusMessage = await channel.GetMessageAsync(settings.StatusMessageId) as IUserMessage;
            }

            if (statusMessage != null)
            {
                // Keep it the last message in the channel, so it's always easy to find:
                // if anything was posted after it (a steal, the summary, a chat message), move it to the bottom.
                IMessage latest = (await channel.GetMessagesAsync(1).FlattenAsync()).FirstOrDefault();
                if (latest == null || latest.Id == statusMessage.Id)
                {
                    await statusMessage.ModifyAsync(m => m.Content = text);
                    return;
                }

                try { await statusMessage.DeleteAsync(); } catch { }
                statusMessage = null;
            }

            statusMessage = await channel.SendMessageAsync(text, allowedMentions: AllowedMentions.None, flags: MessageFlags.SuppressNotification);
            settings.StatusMessageId = statusMessage.Id;
            settings.Save();
        }
        catch (Exception ex)
        {
            // The message was deleted, or no permission: make a new one next time.
            Console.WriteLine($"Couldn't update the status message: {ex.Message}");
            statusMessage = null;
            settings.StatusMessageId = 0;
            lastStatusText = "";
        }
    }

    // Right after starting: the status message says the first check is running (it can take ~10 minutes at night),
    // instead of still saying "off" until that first round is done.
    public async Task ShowStarting(int searchCount)
    {
        if (Offline) { return; }
        string text = $"🟡 **Sniper is starting** · first check of all {searchCount} searches is running " +
                      $"(started <t:{DateTimeOffset.Now.ToUnixTimeSeconds()}:R>, takes a few minutes)";
        try { await discord.SetCustomStatusAsync("🟡 Starting..."); } catch { }

        try
        {
            if (statusMessage == null && settings.StatusMessageId != 0 && discord.GetChannel(settings.ChannelId) is ITextChannel channel)
            {
                statusMessage = await channel.GetMessageAsync(settings.StatusMessageId) as IUserMessage;
            }

            if (statusMessage != null)
            {
                await statusMessage.ModifyAsync(m => m.Content = text);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't update the status message: {ex.Message}");
            statusMessage = null;
        }
    }

    // Called just before the bot closes: the status message and the bot's Discord status say it's off.
    public async Task ShowStopped()
    {
        string text = $"🔴 **Sniper is off** since <t:{DateTimeOffset.Now.ToUnixTimeSeconds()}:f>. " +
                      "Turn it on with the **Start Marktplaats Bot** shortcut on the PC.";
        try
        {
            await discord.SetCustomStatusAsync("🔴 Off");
        }
        catch { }

        try
        {
            if (statusMessage == null && settings.StatusMessageId != 0 && discord.GetChannel(settings.ChannelId) is ITextChannel channel)
            {
                statusMessage = await channel.GetMessageAsync(settings.StatusMessageId) as IUserMessage;
            }

            if (statusMessage != null)
            {
                await statusMessage.ModifyAsync(m => m.Content = text);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't update the status message: {ex.Message}");
        }
    }

    private async Task CheckSearch(Search search)
    {
        bool knownSearch;
        lock (newestIdPerSearch) { knownSearch = newestIdPerSearch.ContainsKey(search.Text); }
        // Quiet only for a brand-new search (or after /resume): after a restart, listings newer than last time are judged.
        bool quiet = !DryRun && !Web && !HasBeenChecked(search.Text) && !knownSearch;

        try
        {
            // The main spelling, plus other spellings (also=) that Marktplaats doesn't find with the main one.
            // Word searches have the same block of pushed-up listings on top as the categories (see NewestReader).
            // A search that a category feed covers is only a safety net: a few pages at most.
            List<Listing> ads = new List<Listing>();
            HashSet<string> have = new HashSet<string>();
            foreach (string spelling in search.Also.Prepend(null))
            {
                ReadResult read = await NewestReader.Read(lists.Get($"search:{search.Text}|{spelling}"),
                    page => Fetch(Marktplaats.SearchUrl(search, settings.Postcode, offset: page * 30, query: spelling)),
                    maxToStart: Covered(search) ? 2 : 5, maxPages: Covered(search) ? 3 : 8);
                ads.AddRange(read.All.Where(a => have.Add(a.Id)));
            }

            await BackToNormal();

            long newest;
            lock (newestIdPerSearch) { newest = newestIdPerSearch.GetValueOrDefault(search.Text, 0); }
            long highestThisRound = newest;

            foreach (Listing ad in ads)
            {
                long idNumber = IdNumber(ad);
                if (idNumber > highestThisRound)
                {
                    highestThisRound = idNumber;
                }

                await ProcessSafely(ad, search, quiet);
            }

            lock (newestIdPerSearch) { newestIdPerSearch[search.Text] = highestThisRound; }
            MarkChecked(search.Text);
        }
        catch (Exception ex)
        {
            await HandleError(search.Text, ex);
        }
    }

    private static long IdNumber(Listing ad)
    {
        long.TryParse(ad.Id.Length > 1 ? ad.Id.Substring(1) : "", out long idNumber);
        return idNumber;
    }

    // One listing that goes wrong never stops the rest of the list. It's tried again next time, at most 3 times.
    private readonly Dictionary<string, int> failedTimes = new Dictionary<string, int>();
    private async Task ProcessSafely(Listing ad, Search search, bool quiet, bool unjudged = false)
    {
        try
        {
            await ProcessAd(ad, search, quiet, unjudged);
        }
        catch (Exception ex)
        {
            string key = KeyFor(search, ad.Id);
            failedTimes[key] = failedTimes.GetValueOrDefault(key) + 1;
            if (failedTimes[key] < 3) { seen.Remove(key); judged.Remove(key); }
            Console.WriteLine($"Couldn't judge \"{ad.Title}\" (try {failedTimes[key]}): {ex.Message}");
        }
    }

    // One listing from a word search or a category feed: recognise the product, remember its price, spot price drops,
    // and judge it if it's new.
    // unjudged: also judge one that was seen before but never judged (the patrol).
    private async Task ProcessAd(Listing ad, Search search, bool quiet, bool unjudged = false)
    {
                if (WebStop) { return; } // not marked as seen, so the next run judges it

                // kind= searches: work out the exact product (searches can share a listing, so this is done per search).
                // Every recognised, working listing's price feeds that product's normal price, at no extra requests.
                if (search.Kind != "")
                {
                    ad.Product = Identifier.Identify(search.Kind, ad) ?? "";
                    ad.Brand = Identifier.BrandIn(ad.Title);
                    // The price memory only takes listings whose product is certain (strict), and leaves out junk prices:
                    // under 30% of the researched price, or "bids from" starting prices under €20 (like "bieden vanaf €1").
                    if (ad.Product != "" && WhyNot(ad, search) == "" && Identifier.Identify(search.Kind, ad, strict: true) == ad.Product)
                    {
                        double researched = Catalog.Get(ad.Product)?.Researched ?? 0;
                        double known = Filters.KnownPrice(ad);
                        bool junk = (researched > 0 && known < researched * 0.3) || (ad.PriceType == "MIN_BID" && known < 20);
                        if (!junk)
                        {
                            productPrices.Remember(ad.Product, ad);
                        }
                        if (DryRun && search.Kind == "pc" && ad.Price > 0)
                        {
                            double classPrice = ProductPrice(ad.Product).Typical;
                            var value = PcValue.Adjust(ad, classPrice, name => ProductPrice(name).Typical);
                            Console.WriteLine($"PC VALUE €{ad.Price:0} listed · normal €{value.Value:0} · {value.Note} · {ad.Title}");
                        }
                    }
                }

                // Price drop? (Checked once per listing per round; every search in this round can then use it.)
                if (pricesCheckedThisRound.Add(ad.Id))
                {
                    reposts.Remember(ad);
                    double before = history.Remember(ad);
                    if (before > 0 && ad.PriceType == "FIXED" && ad.Price < before)
                    {
                        dropsThisRound[ad.Id] = before; // only logged if it's posted (most drops are unrelated listings)
                    }
                }

                if (dropsThisRound.TryGetValue(ad.Id, out double oldPrice))
                {
                    IsNew(search, ad.Id);
                    ad.OldPrice = oldPrice;
                    await TrySend(ad, search);
                    return;
                }

                // New = never seen before. (Until 13 Dec 2026 it also had to have a higher number than the newest one so far,
                // but listings don't appear in exact order: late ones were marked as seen and never judged.)
                bool isNew = IsNew(search, ad.Id);
                if (quiet || (!isNew && !(unjudged && !judged.Contains(KeyFor(search, ad.Id)))))
                {
                    return;
                }

                await TrySend(ad, search);
    }

    // ---------- Category feeds ----------
    // Word searches miss most listings: "rtx 4070" returns 30 results, but only ~6 are graphics cards (the rest are
    // PCs and laptops), so real cards get pushed out. A feed reads the newest listings of a whole category
    // (e.g. all graphics cards) every 1-3 minutes, and the bot works out the exact product itself, as always.
    // - Word searches of a covered category still run about every 2 hours, a few per round, as a safety net.
    // - Every list has up to 7 pages of pushed-up listings on top: NewestReader finds where the new ones start.
    //   A feed where they can't be found 3 times in a row is "blind" for 6 hours and its word searches take over again.
    // - MARKTPLAATS_FEEDS=0 switches feeds off (word searches only, the old way).
    static readonly Dictionary<string, string> FeedMainCategory = new Dictionary<string, string>
    {
        ["353"] = "322", // graphics cards
        ["328"] = "322", // desktop PCs
        ["343"] = "322", // CPUs
        ["331"] = "322", // RAM
        ["335"] = "322", // motherboards
        ["333"] = "322", // SSDs
        ["336"] = "322", // monitors
        ["339"] = "322", // laptops
        ["325"] = "322", // MacBooks
        ["2954"] = "356", // PS5
        ["2955"] = "356", // Xbox
        ["2943"] = "356", // Nintendo Switch
        ["3246"] = "356", // Nintendo Switch 2
    };
    static readonly HashSet<string> FeedKinds = new HashSet<string> { "gpu", "pc", "cpu", "ram", "mb", "ssd", "monitor", "console", "" };
    const int BackupsPerRound = 3;
    static readonly TimeSpan BackupEvery = TimeSpan.FromMinutes(120);

    public bool UseFeeds { get; set; } = Environment.GetEnvironmentVariable("MARKTPLAATS_FEEDS") != "0";

    private sealed class Feed
    {
        public string Sub = "";
        public string Main = "";
        public int Priority = 3;
        public List<Search> Searches = new List<Search>();
        public int ThinInARow;
        public int PatrolNew, PatrolMissed; // this patrol round: new listings, and how many the normal check missed
        public DateTime BlindUntil = DateTime.MinValue;
        public string Key => "feed:" + Sub;
    }

    private readonly Dictionary<string, Feed> feeds = new Dictionary<string, Feed>();
    private readonly Dictionary<string, DateTime> lastBackup = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    public int FeedCount => feeds.Count;

    // Which categories get a feed, and which searches each feed covers (re-planned every round: /add and /remove work).
    private void PlanFeeds(List<Search> searches)
    {
        foreach ((string sub, string main) in FeedMainCategory)
        {
            List<Search> covering = searches.Where(s => FeedKinds.Contains(s.Kind) && Marktplaats.CategoriesOf(s).Contains(sub)).ToList();
            if (covering.Count == 0)
            {
                feeds.Remove(sub);
                continue;
            }

            if (!feeds.TryGetValue(sub, out Feed feed))
            {
                feed = new Feed { Sub = sub, Main = main };
                feeds[sub] = feed;
            }

            feed.Searches = covering;
            feed.Priority = covering.Min(s => s.Priority);
        }
    }

    // A word search whose categories are all read by working feeds: it only runs as the hourly safety net.
    private bool Covered(Search search)
    {
        if (!UseFeeds || !FeedKinds.Contains(search.Kind))
        {
            return false;
        }

        string[] categories = Marktplaats.CategoriesOf(search);
        return categories.Length > 0 && categories.All(c => feeds.TryGetValue(c, out Feed f) && f.BlindUntil < DateTime.Now);
    }

    // Graphics cards and PCs every round (~1 min), CPUs/RAM/laptops every 2nd, the rest every 3rd.
    private bool FeedDue(Feed feed)
    {
        return DryRun || !HasBeenChecked(feed.Key) || feed.Priority <= 1 ||
               (feed.Priority == 2 && roundNumber % 2 == 0) || (feed.Priority >= 3 && roundNumber % 3 == 0);
    }

    // The search a feed listing is judged under. kind= searches all use the same product rules, so the closest one
    // is picked ("RTX 4070 Ti Super" → "gpu rtx 4070 ti"); your own searches (no kind=) each judge it on their own words.
    private static IEnumerable<Search> SearchesFor(Feed feed, Listing ad)
    {
        foreach (IGrouping<string, Search> group in feed.Searches.GroupBy(s => s.Kind))
        {
            if (group.Key == "")
            {
                foreach (Search own in group) { yield return own; }
                continue;
            }

            List<Search> list = group.ToList();
            if (list.Count == 1)
            {
                yield return list[0];
                continue;
            }

            string product = Identifier.Identify(group.Key, ad) ?? "";
            string text = Filters.Normalize(product + " " + ad.Title);
            yield return list.Where(s => Filters.MatchesSearch(s.SearchText, text))
                             .OrderByDescending(s => s.SearchText.Length)
                             .FirstOrDefault() ?? list[0];
        }
    }

    static readonly Dictionary<string, string> FeedNames = new Dictionary<string, string>
    {
        ["353"] = "graphics cards", ["328"] = "PCs", ["343"] = "CPUs", ["331"] = "RAM", ["335"] = "motherboards", ["333"] = "SSDs",
        ["336"] = "monitors", ["339"] = "laptops", ["325"] = "MacBooks", ["2954"] = "PS5", ["2955"] = "Xbox", ["2943"] = "Switch", ["3246"] = "Switch 2"
    };
    private static string FeedName(Feed feed) => FeedNames.GetValueOrDefault(feed.Sub, "category " + feed.Sub);

    private readonly ListStates lists = new ListStates();

    // ---------- Patrol: the bot checks its own work ----------
    // 2 pages per round, it walks through the first 12 pages of every category (about once every 2 hours). It doesn't use the
    // rules of NewestReader: whatever isn't judged yet is judged now. It also counts how many new listings the normal check
    // missed. Too many = a message in the log channel, so a problem like the one of 13 Dec 2026 can't stay hidden again.
    const int PatrolPages = 12;
    const int PatrolPerRound = 2;
    private int patrolCursor;
    private readonly Dictionary<string, (int New, int Missed)> patrolResults = new Dictionary<string, (int, int)>();
    private readonly Dictionary<string, DateTime> patrolWarned = new Dictionary<string, DateTime>();

    // For /status.
    public string PatrolText()
    {
        lock (patrolResults)
        {
            if (patrolResults.Count == 0) { return "first check is still running"; }
            return $"missed {patrolResults.Values.Sum(r => r.Missed)} of {patrolResults.Values.Sum(r => r.New)} new listings";
        }
    }

    // Enough missed to warn about: a few late ones are normal.
    public static bool MissedTooMany(int found, int missed) => missed >= 5 && missed * 5 >= found;

    private async Task Patrol()
    {
        for (int n = 0; n < PatrolPerRound; n++)
        {
            List<Feed> all = feeds.Values.Where(f => lists.Get(f.Key).Newest > 0 && f.BlindUntil < DateTime.Now).ToList();
            if (all.Count == 0 || settings.Paused) { return; }
            patrolCursor %= all.Count * PatrolPages;
            Feed feed = all[patrolCursor / PatrolPages];
            int page = patrolCursor % PatrolPages;
            patrolCursor++;
            if (page == 0) { feed.PatrolNew = 0; feed.PatrolMissed = 0; }

            try
            {
                ListState state = lists.Get(feed.Key);
                foreach (Listing ad in await Fetch(Marktplaats.FeedUrl(feed.Main, feed.Sub, settings.Postcode, page * 30)))
                {
                    List<Search> open = SearchesFor(feed, ad).Where(s => !judged.Contains(KeyFor(s, ad.Id))).ToList();
                    // Counts: placed since the bot follows this category, but at least ~half an hour ago (the normal check had its turn).
                    long id = IdNumber(ad);
                    if (!ad.IsBumped && page >= state.StartPage && id > state.Since && id < state.Newest - 4000)
                    {
                        feed.PatrolNew++;
                        if (open.Any(s => !seen.Contains(KeyFor(s, ad.Id)))) { feed.PatrolMissed++; }
                    }

                    foreach (Search search in open) { await ProcessSafely(ad, search, quiet: false, unjudged: true); }
                    Heartbeat();
                }
            }
            catch (Exception ex)
            {
                await HandleError($"patrol {feed.Sub} page {page + 1}", ex);
            }

            if (page == PatrolPages - 1)
            {
                lock (patrolResults) { patrolResults[feed.Sub] = (feed.PatrolNew, feed.PatrolMissed); }
                Console.WriteLine($"Patrol {FeedName(feed)}: {feed.PatrolMissed} of {feed.PatrolNew} new listings were missed");
                if (MissedTooMany(feed.PatrolNew, feed.PatrolMissed) && DateTime.Now - patrolWarned.GetValueOrDefault(feed.Sub) > TimeSpan.FromDays(1))
                {
                    patrolWarned[feed.Sub] = DateTime.Now;
                    await PostNotice($"⚠️ **Self-check:** I missed {feed.PatrolMissed} of the last {feed.PatrolNew} new listings in **{FeedName(feed)}**. I've judged them now, but something is wrong with how I read Marktplaats. Show this message to Claude.");
                }
            }
        }
    }

    private async Task CheckFeed(Feed feed)
    {
        if (feed.BlindUntil > DateTime.Now)
        {
            return;
        }

        long newest;
        lock (newestIdPerSearch) { newest = newestIdPerSearch.GetValueOrDefault(feed.Key, 0); }

        try
        {
            ListState state = lists.Get(feed.Key);
            bool followed = state.Known.Count > 0;
            ReadResult read = await NewestReader.Read(state, page => Fetch(Marktplaats.FeedUrl(feed.Main, feed.Sub, settings.Postcode, page * 30)));
            await BackToNormal();

            if (!read.Found) { Console.WriteLine($"Feed {feed.Sub}: no clear start of the new listings in {read.Pages} pages, so all of them were judged"); }
            if (read.New.Count == 0 && read.All.Count(a => !a.IsBumped) < 30) // almost nothing but paid ads, or an empty answer
            {
                if (++feed.ThinInARow >= 3)
                {
                    feed.BlindUntil = DateTime.Now.AddHours(6);
                    feed.ThinInARow = 0;
                    Console.WriteLine($"Feed {feed.Sub}: its word searches take over for 6 hours");
                    await PostNotice($"⚠️ I can't find the new listings of **{FeedName(feed)}** on Marktplaats anymore. I use the normal searches there for 6 hours, so I may miss some.");
                }
            }
            else
            {
                feed.ThinInARow = 0;
                if (followed && !read.Joined) { Console.WriteLine($"Feed {feed.Sub}: more new listings than {read.Pages} pages, the oldest ones are read by the patrol"); }
            }

            // The very first check of a feed only notes what's there (like a new search), so switching to feeds
            // doesn't flood #marktplaats with hours-old listings. Test mode judges everything.
            foreach (Listing ad in read.All)
            {
                foreach (Search search in SearchesFor(feed, ad))
                {
                    await ProcessSafely(ad, search, quiet: newest == 0 && !DryRun && !Web);
                }
            }

            long highest = Math.Max(newest, state.Newest);
            lock (newestIdPerSearch) { newestIdPerSearch[feed.Key] = highest; }
            MarkChecked(feed.Key);
        }
        catch (Exception ex)
        {
            await HandleError("feed " + feed.Sub, ex);
        }
    }

    // Why a listing doesn't fit a search at all ("" = it fits). Price is checked separately.
    public static string WhyNot(Listing ad, Search search)
    {
        if (!Marktplaats.InCategory(ad, search)) { return "other category"; }
        if (Filters.IsNotForSale(ad.Title)) { return "not for sale"; }
        if (ad.Condition == "Niet werkend") { return "not working"; }

        string text = Filters.Normalize(ad.Title + " " + ad.Description);
        if (search.Kind != "")
        {
            // The exact product decides (Identifier); the search words only fetch the listings.
            if (ad.Product == "") { return "product not recognised"; }
            // The accessory check isn't used for "other" parts: their product rules are already strict, and a
            // Wi-Fi *adapter* or PSU *kabels* would wrongly look like accessories.
            string accessory = search.Kind == "other" ? "" : Filters.AccessoryWord(ad.Title);
            if (accessory != "") { return $"accessory ({accessory})"; }
        }
        else
        {
            if (!search.AnyWords && !Filters.MatchesSearch(search.SearchText, text)) { return "doesn't match"; }
            if (search.NewCpu && !Filters.HasNewCpu(text)) { return "no recent CPU named"; }
            if (Filters.TitleNamesOtherGpu(search.SearchText, ad.Title)) { return "title names another GPU"; }
            if (!Filters.HasNeededWord(search.Need, text)) { return "missing a needed word"; }
        }

        string excluded = Filters.TitleWord(ad.Title, search.Exclude.Concat(Filters.TitleSkip).ToArray());
        if (excluded != "") { return $"title says \"{excluded}\""; }

        if (Filters.IsFromPrice(ad.Title)) { return "price is \"from\""; }

        string badWord = Filters.FindBadFault(ad.Title + ". " + ad.Description, search.SkipWords.Concat(Filters.AlwaysSkip));
        if (badWord == "") { badWord = Filters.FaultIn(ad.Title + ". " + ad.Description, search.Kind == "controller"); }
        return badWord != "" ? $"says \"{badWord}\"" : "";
    }

    // Rates a listing against the market: 💎 STEAL 50%+ under, 🔥 BARGAIN 35%+, ✅ GOOD DEAL 20%+, else FAIR.
    public DealInfo Rate(Listing ad, Search search)
    {
        string lowerText = (ad.Title + " " + ad.Description).ToLower();
        (double typical, int count) = TypicalFor(ad, search);
        DealInfo deal = new DealInfo
        {
            Price = Filters.KnownPrice(ad),
            Typical = typical,
            MarketCount = count,
            Motivated = Filters.IsMotivated(lowerText),
            Negotiable = Filters.IsNegotiable(ad, lowerText)
        };

        // Gaming PCs: show how the normal price was adjusted for this PC's parts.
        if (search.Kind == "pc" && typical > 0)
        {
            double classPrice = ProductPrice(ad.Product).Typical;
            deal.Note = PcValue.Adjust(ad, classPrice, name => ProductPrice(name).Typical).Note;
        }

        // Searches without an exact product (laptops, MacBooks, your own /add searches): one "normal price" can't fit
        // every model, so no Steal/Bargain labels there, just "in your budget".
        if (search.Kind == "" && deal.Price > 0)
        {
            // Open to bids: 💬 bidding, so it never pings (the final price isn't known).
            deal.Grade = ad.PriceType == "MIN_BID" ? "BID" : "IN BUDGET";
            deal.Typical = 0;
            deal.MarketCount = 0;
            return deal;
        }

        // Bid listings: the final price isn't known, so no Steal/Bargain grade and never a ping, just "💬 bidding".
        if (ad.PriceType == "MIN_BID" && deal.Price > 0 && typical > 0)
        {
            deal.Grade = "BID";
            return deal;
        }

        if (deal.Price <= 0) { deal.Grade = "OFFER"; }
        else if (typical <= 0) { deal.Grade = "UNDER MAX"; }
        else if (deal.Price <= typical * 0.50) { deal.Grade = "STEAL"; }
        else if (deal.Price <= typical * (1 - settings.MinDiscount / 100.0)) { deal.Grade = "BARGAIN"; }
        else if (deal.Price <= typical * (1 - settings.PostDiscount / 100.0)) { deal.Grade = "GOOD DEAL"; }
        else { deal.Grade = "FAIR"; }

        return deal;
    }

    // Worth posting: a fixed price (or the asking price of a bid listing, see IsBidDeal), within the search's min/max,
    // and at least the posting discount under the normal price (20% = Good deal; laptops: their own discount=).
    // kind= searches need a known normal price: a product the bot can't price yet is never posted.
    public bool IsCheapEnough(Listing ad, Search search)
    {
        if (IsBidDeal(ad, search))
        {
            return true;
        }

        if (ad.PriceType != "FIXED" || ad.Price <= 0)
        {
            return false;
        }

        double typical = TypicalFor(ad, search).Typical;
        if (search.Kind != "")
        {
            // Under 20% of the normal price is an accessory, an empty box or a scam, never a real deal.
            // ...and it must save real money: €10 off a €50 SSD is 20%, but not worth a post.
            return typical > 0 && ad.Price >= typical * 0.2 && ad.Price <= typical * (1 - DiscountFor(search) / 100.0) &&
                   typical - ad.Price >= settings.MinEurosUnder;
        }

        // Laptops and your own searches: inside the budget (min= to the max price) is enough.
        return ad.Price >= search.MinPrice && ad.Price <= search.MaxPrice;
    }

    // How far under the normal price a find must be to be posted: the search's own discount= (laptops), or 20% (✅ Good deal).
    private int DiscountFor(Search search)
    {
        return search.Discount >= 0 ? search.Discount : settings.PostDiscount;
    }

    // 0-100: how far under the market, plus seller trust, condition and the AI, minus scam risk.
    private static int DealScore(Listing ad, DealInfo deal, int risk)
    {
        double score = 35 + Math.Min(70, Math.Max(0, deal.PercentBelow)) * 0.8;
        if (ad.TrustedSeller) { score += 10; }
        else if (ad.SellerYears >= 3) { score += 5; }
        if (ad.SellerYears == 0 && ad.ReviewCount <= 0) { score -= 5; }
        if (ad.Condition == "Nieuw" || ad.Condition == "Zo goed als nieuw") { score += 5; }
        if (ad.PhotoCount >= 4) { score += 3; }
        if (ad.Business) { score -= 8; }
        if (deal.Motivated) { score += 2; }
        if (ad.AiVerdict == "BUY") { score += 10; }
        else if (ad.AiVerdict == "SKIP") { score -= 20; }
        score -= 12 * risk;
        return (int)Math.Clamp(Math.Round(score), 0, 100);
    }

    // Shipping, or pickup within the pickup distance.
    public bool CanGet(Listing ad)
    {
        return Web || ad.CanShip || (ad.DistanceKm >= 0 && ad.DistanceKm <= settings.PickupKm);
    }

    // Why new listings were skipped this round, counted, so the log shows where deals get lost (see RunForever).
    private readonly Dictionary<string, int> skipCounts = new Dictionary<string, int>();

    // One log line per round: what happened to the new listings the bot judged.
    private void PrintSkipSummary()
    {
        if (skipCounts.Count == 0) { return; }
        int total = skipCounts.Values.Sum();
        Console.WriteLine($"Judged {total} new listing{(total == 1 ? "" : "s")}: " +
                          string.Join(" · ", skipCounts.OrderByDescending(e => e.Value).Select(e => $"{e.Key} {e.Value}")));
        skipCounts.Clear();
    }

    private bool Skip(string reason)
    {
        skipCounts[reason] = skipCounts.GetValueOrDefault(reason) + 1;
        return false;
    }

    // Groups WhyNot's answers into a few readable reasons.
    private static string ReasonGroup(string why)
    {
        if (why.StartsWith("says")) { return "broken / box-only / rental words"; }
        if (why.StartsWith("title says")) { return "trade or excluded word in title"; }
        if (why.StartsWith("accessory")) { return "accessory"; }
        return why;
    }

    // Bid listings (MIN_BID = an asking price, open to bids): the asking price must be a Good deal for that exact product
    // (BidDiscount: 35%+, and €40+ under normal). Not €1 (that says nothing about the price).
    // Laptops (no exact product): the asking price, or the highest bid if that's more, must be inside the budget.
    // Once the listing page is read: skipped when the highest bid is already too high (see TrySend).
    private bool IsBidDeal(Listing ad, Search search)
    {
        if (!settings.PostBids || ad.PriceType != "MIN_BID" || ad.Price <= 0)
        {
            return false;
        }

        double start = Math.Max(ad.Price, ad.HighestBid);
        if (search.Kind == "")
        {
            return ad.Price >= search.MinPrice && start <= search.MaxPrice;
        }

        double typical = TypicalFor(ad, search).Typical;
        return typical > 0 && ad.Price >= typical * 0.3 && start <= typical * (1 - Math.Max(DiscountFor(search), settings.BidDiscount) / 100.0) &&
               typical - start >= settings.MinEurosUnder;
    }

    // Why a listing isn't cheap enough to post (same rules as IsCheapEnough), for the skip counts.
    private string NotCheapReason(Listing ad, Search search)
    {
        if (ad.PriceType == "MIN_BID" && settings.PostBids && ad.Price > 0)
        {
            if (search.Kind == "") { return "bids: outside the search's min/max price"; }
            double normal = TypicalFor(ad, search).Typical;
            if (normal <= 0) { return "no normal price known yet"; }
            if (ad.Price < normal * 0.3) { return "bids: asking price too low to say anything"; }
            return ad.HighestBid > ad.Price ? "bids: highest bid already too high" : "bids: asking price not far enough under normal";
        }

        if (ad.PriceType != "FIXED" || ad.Price <= 0)
        {
            return ad.PriceType == "MIN_BID" || ad.PriceType == "FAST_BID" ? "bids, no asking price" : "no price given";
        }

        double typical = TypicalFor(ad, search).Typical;
        if (search.Kind == "")
        {
            return ad.Price < search.MinPrice || ad.Price > search.MaxPrice ? "outside the search's min/max price" : "price too high";
        }

        if (typical <= 0) { return "no normal price known yet"; }
        if (ad.Price < typical * 0.2) { return "under 20% of normal (accessory, box or scam)"; }
        double under = (1 - ad.Price / typical) * 100;
        if (under >= DiscountFor(search) && typical - ad.Price < settings.MinEurosUnder)
        {
            return $"saves less than €{settings.MinEurosUnder}";
        }

        return under >= 10 ? "near miss: 10-20% under normal" : under >= 0 ? "0-10% under normal" : "above the normal price";
    }

    // Search results only show the first ~200 characters. "16GB" or the exact CPU is often further on, so a laptop with a good
    // price isn't rejected for that: the whole listing is read first. Unless the short text already names something too old or small.
    private static readonly System.Text.RegularExpressions.Regex TooSmallOrOld = new System.Text.RegularExpressions.Regex(
        @"\b(4|6|8|12)\s*gb\b|\bi[3579]\s*-?\s*([2-9]\d{3}|1[01]\d{2,3})[a-z]{0,2}\d?\b|\bryzen\s*[3579]\s*(pro\s*)?([2-5]\d{3}|7\d20)|\bryzen\s*3\b|\bi3\b|" +
        @"celeron|pentium|\bathlon|\bm1\b|\b([4-9]|1[01])(th|e)\s*gen|\b20(0\d|1\d|20)\b|\bintel\s*core\s*2\b|core\s*2\s*duo|chromebook", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    public static bool MaybeInFullText(Listing ad, Search search, string why)
    {
        return search.Kind == "" && !ad.HasFullDescription && (why == "missing a needed word" || why == "no recent CPU named") &&
               ad.Description.Length >= 150 && !TooSmallOrOld.IsMatch(ad.Title + " " + ad.Description);
    }

    private async Task<bool> TrySend(Listing ad, Search search)
    {
        if (searchList.Get(search.Text) == null)
        {
            return false; // removed while this round was running
        }

        MarkJudged(search, ad.Id);

        // Posted before? Only again when the price dropped below what it was posted at.
        if (posted.TryGetValue(ad.Id, out double postedAt) && !(ad.OldPrice > 0 && postedAt > 0 && ad.Price < postedAt))
        {
            return Skip("already posted");
        }

        string why = WhyNot(ad, search);
        if (why != "" && !(MaybeInFullText(ad, search, why) && IsCheapEnough(ad, search) && CanGet(ad)))
        {
            if (why.StartsWith("says")) { Console.WriteLine($"Skipped ({why}): {ad.Title}"); }
            if (DryRun && why == "product not recognised") { Console.WriteLine($"UNRECOGNISED [{search.Kind}] €{ad.Price:0} {ad.PriceType} · {ad.Title}"); }
            return Skip(ReasonGroup(why));
        }

        if (!IsCheapEnough(ad, search))
        {
            return Skip(NotCheapReason(ad, search));
        }

        if (!CanGet(ad))
        {
            return Skip("pickup only, too far or distance unknown");
        }

        ad.MatchedSearch = search.Text;
        double searchPrice = ad.Price;
        string searchPriceType = ad.PriceType;
        if (!ad.HasFullDescription)
        {
            await Marktplaats.AddPageDetails(ad);
        }

        if (ad.Gone)
        {
            return Skip("already sold or removed");
        }

        // The page couldn't be opened (internet drop): a fault or a wrong product may be in the part we can't see,
        // so try again the next rounds instead of posting it unchecked.
        if (ad.PageFailed && TryLater(ad, search, 3))
        {
            return Skip("listing page didn't open, trying again");
        }

        // The seller changed the price since the search result (or it's reserved now): judge what's on the page.
        if ((ad.Price != searchPrice || ad.PriceType != searchPriceType) && !IsCheapEnough(ad, search))
        {
            return Skip(ad.PriceType == "RESERVED" ? "reserved" : "price was changed: " + NotCheapReason(ad, search));
        }

        // Search results only show the start of the description: check the whole text again.
        if (ad.HasFullDescription)
        {
            // The full text can change the exact product (RAM speed, DDR4 or DDR5, SSD generation...): price it again.
            if (search.Kind != "")
            {
                ad.Product = Identifier.Identify(search.Kind, ad) ?? "";
            }

            string lateWhy = WhyNot(ad, search);
            if (lateWhy != "")
            {
                Console.WriteLine($"Skipped ({lateWhy}, in full description): {ad.Title}");
                return Skip("full text: " + ReasonGroup(lateWhy));
            }

            if (!IsCheapEnough(ad, search)) // also: the highest bid is only on the listing page
            {
                return Skip("full text: " + NotCheapReason(ad, search));
            }
        }
        else if (search.Kind == "pc" && Identifier.Identify("pc", ad, strict: true) == null)
        {
            // The full listing couldn't be read, and the short text doesn't show a modern CPU: don't guess.
            return Skip("PC: no modern CPU visible");
        }

        // A bait price: the box says €50, the text says "vraagprijs €450". Too expensive then = skip; otherwise a warning.
        // Only when the listed price is suspiciously low (under half the normal price): a normal deal often mentions
        // other prices ("the 4090 alone cost €1800"), and that's not a hidden asking price.
        double mentioned = Filters.MentionedPrice(ad.Description);
        double typicalNow = TypicalFor(ad, search).Typical;
        bool suspiciouslyLow = typicalNow <= 0 || ad.Price < typicalNow * 0.5;
        if (suspiciouslyLow && mentioned >= 20 && mentioned > ad.Price * 1.5)
        {
            if (settings.BlockRisky && typicalNow > 0 && mentioned > typicalNow * (1 - DiscountFor(search) / 100.0))
            {
                Console.WriteLine($"Skipped (the text asks €{mentioned:0}, not €{ad.Price:0}): {ad.Title}");
                return Skip("text asks a higher price");
            }

            ad.MentionedPrice = mentioned;
        }

        // One seller with several ads for the same product (4x "512GB SSD €40"): post only the first one (3 days).
        if (Deals.SameSellerPosted(ad, search.Text))
        {
            Console.WriteLine($"Skipped (same seller already posted this product): {ad.Title}");
            return Skip("same seller, same product already posted");
        }

        // Posted before? By the same seller (relisted) or the same item from another account.
        var earlier = reposts.FindEarlier(ad);
        if (earlier != null)
        {
            ad.RepostFirstSeen = earlier.Value.FirstSeen;
            ad.RepostPrice = earlier.Value.Price;
            ad.RepostOtherAccount = earlier.Value.OtherAccount;
        }

        // The same photo seen before (stolen photos are a classic scam), and shop/refurbisher sellers.
        var photo = await photos.Check(ad);
        if (photo != null)
        {
            ad.PhotoFirstSeen = photo.Value.FirstSeen;
            ad.PhotoOtherAccount = photo.Value.OtherAccount;
        }

        ad.Business = Filters.BusinessScore(ad) >= 2;

        string lowerText = (ad.Title + " " + ad.Description).ToLower();
        DealInfo deal = Rate(ad, search);
        List<(string Reason, int Points)> signs = Filters.ScamSigns(ad, lowerText, deal.Typical);
        int risk = signs.Sum(s => s.Points);
        if (risk >= 3 && settings.BlockRisky)
        {
            Console.WriteLine($"Skipped (scam risk: {string.Join(", ", signs.Select(s => s.Reason))}): {ad.Title}");
            return Skip("scam risk 3+ points");
        }

        // The AI check (only with a key): every find of an exact product, Steals and Bargains first when the day's checks run low.
        // It can add a warning (or skip a listing, with BlockRisky on), never upgrade one.
        bool worthAi = deal.Grade is "STEAL" or "BARGAIN" || (deal.Grade is "GOOD DEAL" or "BID" && deal.Typical > 0 && Ai.HasRoomFor(false));
        if (worthAi && Ai.HasRoomFor(true))
        {
            AiResult ai = await Ai.Check(ad, ad.Product != "" ? ad.Product : search.Text, deal);
            if (ai != null)
            {
                ad.AiVerdict = ai.Verdict;
                ad.AiReason = ai.Reason;
                ad.AiScamRisk = ai.ScamRisk;
                if (!ai.Match || ai.Broken || ai.BoxOnly)
                {
                    string what = !ai.Match ? $"not the product{(ai.Product != "" ? $", looks like {ai.Product}" : "")}" : ai.Broken ? "broken" : "box only";
                    if (settings.BlockRisky)
                    {
                        Console.WriteLine($"Skipped (AI: {what} – {ai.Reason}): {ad.Title}");
                        return Skip("AI: not the product, broken or box only");
                    }

                    ad.AiProblem = what;
                }

                signs = Filters.ScamSigns(ad, lowerText, deal.Typical);
                risk = signs.Sum(s => s.Points);
                if (risk >= 3 && settings.BlockRisky)
                {
                    Console.WriteLine($"Skipped (scam risk after AI check: {string.Join(", ", signs.Select(s => s.Reason))}): {ad.Title}");
                    return Skip("scam risk 3+ points (after AI)");
                }
            }
        }

        deal.Warnings = signs.Select(s => s.Reason).ToList();

        // A listing with warning signs is never a 💎 Steal or 🔥 Bargain: it's shown as "check first" and doesn't ping.
        if ((risk > 0 || ad.AiVerdict == "SKIP") && (deal.Grade == "STEAL" || deal.Grade == "BARGAIN" || (deal.Grade == "GOOD DEAL" && ad.AiVerdict == "SKIP")))
        {
            deal.Grade = "CHECK";
        }

        // Strong warning signs (these were skipped before): posted as 🚨 High risk, never with a ping.
        if (risk >= 3) { deal.Grade = "HIGH RISK"; }

        ad.DealScore = DealScore(ad, deal, risk);

        // Clean Steals and Bargains ping; Good deals and anything with a warning sign arrive without a ping.
        string alert = "";
        // Motherboards, monitors, SSDs and other parts are priced by type (e.g. "Z890 board"), not by exact model:
        // there only a 💎 Steal pings, a 🔥 Bargain is posted quietly.
        bool broadKind = search.Kind is "mb" or "monitor" or "ssd" or "other";
        if ((deal.Grade == "STEAL" || (deal.Grade == "BARGAIN" && !broadKind)) && risk == 0)
        {
            alert = deal.Grade;
        }
        else if (deal.Grade == "IN BUDGET" && risk == 0 && search.PingUnder > 0 && ad.Price <= search.PingUnder)
        {
            alert = "BUDGET"; // laptops: only the ones at or under ping= (€300) ping
        }
        else if (search.Urgent && deal.Grade != "HIGH RISK") { alert = "URGENT"; }

        bool silent = alert == "" && Filters.IsNight(settings.QuietFrom, settings.QuietUntil);
        bool sent = await PostListing(ad, alert, silent, deal: deal);
        if (sent) { skipCounts["POSTED (" + deal.Grade + ")"] = skipCounts.GetValueOrDefault("POSTED (" + deal.Grade + ")") + 1; }
        if (sent)
        {
            posted[ad.Id] = ad.Price;
            File.AppendAllText("posted.txt", $"{ad.Id};{ad.Price.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n");
            Deals.Add(ad, deal, LastPostedMessageId);
            if (ad.OldPrice > 0) { PriceDropsSent++; }
        }
        else if (TryLater(ad, search, 30))
        {
            Skip("Discord didn't take the post, trying again");
        }

        return sent;
    }

    // Finds that couldn't be finished because the internet or Discord was down: tried again at the start of the next rounds
    // (before, they were lost, because every listing is judged only once).
    private readonly List<(Listing Ad, Search Search)> again = new List<(Listing, Search)>();

    private bool TryLater(Listing ad, Search search, int maxTries)
    {
        if (++ad.Tries > maxTries || again.Any(a => a.Ad.Id == ad.Id))
        {
            return false;
        }

        again.Add((ad, search));
        return true;
    }

    private async Task TryAgain()
    {
        List<(Listing Ad, Search Search)> now = again.ToList();
        again.Clear();
        foreach ((Listing ad, Search search) in now)
        {
            Heartbeat();
            try
            {
                await TrySend(ad, search);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Couldn't try \"{ad.Title}\" again: {ex.Message}"); // never loses the rest of the round
            }
        }
    }

    // ---------- Posting ----------

    // Posts a listing in the listings channel.
    // BARGAIN / URGENT ping the person or role from /setup (or the server owner). Normal listings at night are silent.
    public async Task<bool> PostListing(Listing ad, string alert, bool silent, string text = "", DealInfo deal = null)
    {
        if (Web)
        {
            AddWebDeal(ad, deal);
            SentSinceStart++;
            return true;
        }

        if (Offline)
        {
            Console.WriteLine($"WOULD POST [{deal?.Grade}{(alert != "" ? ", ping" : "")}] score {ad.DealScore} · {ad.Product} · {ad.PriceText} " +
                              $"(normal €{deal?.Typical:0}, {deal?.PercentBelow:0}% under) · {ad.City} {ad.DistanceKm} km · " +
                              $"{string.Join("; ", deal?.Warnings ?? new List<string>())} · {ad.Title} · {ad.Url}");
            SentSinceStart++;
            return true;
        }

        if (discord.GetChannel(settings.ChannelId) is not IMessageChannel channel)
        {
            Console.WriteLine("Can't find the listings channel. Run /setup again.");
            return false;
        }

        AllowedMentions mentions = AllowedMentions.None;
        if (alert == "STEAL" || alert == "BARGAIN" || alert == "URGENT" || alert == "BUDGET")
        {
            ulong pingId = settings.PingId;
            bool pingIsRole = settings.PingIsRole;
            if (pingId == 0 && discord.GetGuild(settings.GuildId) is SocketGuild guild)
            {
                pingId = guild.OwnerId;
                pingIsRole = false;
            }

            string mention = pingId == 0 ? "" : pingIsRole ? $"<@&{pingId}>" : $"<@{pingId}>";
            // One short line: what, for how much, how far under. The card below has the details.
            string icon = alert switch { "STEAL" => "💎", "BARGAIN" => "🔥", "BUDGET" => "💻", _ => "⚡" };
            string label = alert switch { "STEAL" => "Steal", "BARGAIN" => "Bargain", "BUDGET" => "In your budget", _ => "Urgent" };
            string what = ad.Product != "" ? ad.Product : (ad.Title.Length > 60 ? ad.Title.Substring(0, 57) + "..." : ad.Title);
            string drop = ad.OldPrice > 0 ? " · 📉 price drop" : "";
            text = $"{icon} **{label}** · {Format.Sanitize(what)} for **€{ad.Price:0}**{drop} {mention}".Trim();
            if (pingId != 0)
            {
                mentions = new AllowedMentions(AllowedMentionTypes.None);
                if (pingIsRole) { mentions.RoleIds = new List<ulong> { pingId }; }
                else { mentions.UserIds = new List<ulong> { pingId }; }
            }
        }

        try
        {
            IUserMessage message = await channel.SendMessageAsync(
                text: text == "" ? null : text,
                embed: ListingMessage.BuildEmbed(ad, alert, deal),
                components: ListingMessage.BuildButtons(ad.Url),
                allowedMentions: mentions,
                flags: silent ? MessageFlags.SuppressNotification : MessageFlags.None);
            LastPostedMessageId = message.Id;

            // Only when deal cleaning is on: a listing posted again after a price drop replaces its old post.
            if (settings.CleanDeals && ad.OldPrice > 0)
            {
                foreach (ulong oldId in Deals.MessagesFor(ad.Url).Where(id => id != message.Id))
                {
                    try { await channel.DeleteMessageAsync(oldId); } catch { }
                }
            }

            SentSinceStart++;
            Console.WriteLine($"Sent ({ad.MatchedSearch}, {deal?.Grade}{(ad.OldPrice > 0 ? $", price drop from €{ad.OldPrice}" : "")}): {ad.Title} – {ad.PriceText}");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't post '{ad.Title}' to Discord: {ex.Message}");
            return false;
        }
    }

    // ---------- Keeping #marktplaats clean ----------
    // Only the bot's own messages, never anyone else's, and never the status message. Runs at start and every 6 hours,
    // and only when AutoClean is on in settings.json. Deletes: old product lists (keeps the newest), test posts,
    // old evening summaries (keeps the newest), and deal posts whose listing is gone or that are older than CleanAfterDays.
    private DateTime lastClean = DateTime.MinValue;

    public async Task CleanChannelIfDue()
    {
        bool once = settings.CleanOnce;
        if ((!settings.AutoClean && !once) || Offline || (!once && DateTime.Now - lastClean < TimeSpan.FromHours(6)))
        {
            return;
        }

        lastClean = DateTime.Now;
        if (once)
        {
            settings.CleanOnce = false; // a one-time clean: switch it off right away
            settings.Save();
        }
        if (discord.GetChannel(settings.ChannelId) is not ITextChannel channel || discord.CurrentUser == null)
        {
            return;
        }

        try
        {
            List<IMessage> mine = (await channel.GetMessagesAsync(500).FlattenAsync())
                .Where(m => m.Author.Id == discord.CurrentUser.Id && m.Id != settings.StatusMessageId)
                .OrderByDescending(m => m.Timestamp)
                .ToList();

            static bool IsListIntro(IMessage m) => m.Embeds.Any(e => (e.Title ?? "").StartsWith("🎯"));
            static bool IsListPart(IMessage m) => m.Embeds.Any(e => e.Title == null && e.Url == null && e.Fields.Length > 0 && e.Image == null);
            static bool IsSummary(IMessage m) => m.Embeds.Any(e => (e.Title ?? "").StartsWith("📋"));
            static string DealUrl(IMessage m) => m.Embeds.Select(e => e.Url).FirstOrDefault(u => u != null && u.Contains("marktplaats.nl/v/"));

            // The newest product list = its intro plus the parts posted within 2 minutes after it.
            IMessage newestList = mine.FirstOrDefault(IsListIntro);
            bool InNewestList(IMessage m) => newestList != null && m.Timestamp >= newestList.Timestamp &&
                                             m.Timestamp <= newestList.Timestamp.AddMinutes(2);
            IMessage newestSummary = mine.FirstOrDefault(IsSummary);

            List<(IMessage Message, string Why)> delete = new List<(IMessage, string)>();
            int goneChecks = 0;
            foreach (IMessage m in mine)
            {
                string url = DealUrl(m);
                if ((IsListIntro(m) || IsListPart(m)) && url == null && !IsSummary(m))
                {
                    if (!InNewestList(m)) { delete.Add((m, "old product list")); }
                }
                else if (m.Content.StartsWith("🧪"))
                {
                    delete.Add((m, "test post"));
                }
                else if (m.Embeds.Count == 0 && url == null)
                {
                    delete.Add((m, "old notice")); // plain-text bot messages (every deal post has a card)
                }
                else if (IsSummary(m))
                {
                    if (m.Id != newestSummary?.Id) { delete.Add((m, "old evening summary")); }
                    else if (m.Timestamp < DateTimeOffset.Now.AddHours(-30)) { delete.Add((m, "outdated evening summary")); }
                }
                else if (url != null && settings.CleanDeals)
                {
                    if (m.Timestamp < DateTimeOffset.Now.AddDays(-settings.CleanAfterDays))
                    {
                        delete.Add((m, $"deal older than {settings.CleanAfterDays} days"));
                    }
                    else if (goneChecks < 40)
                    {
                        goneChecks++;
                        if (await Marktplaats.IsGone(url)) { delete.Add((m, "listing sold or removed")); }
                    }
                }
            }

            foreach ((IMessage message, _) in delete)
            {
                try { await message.DeleteAsync(); } catch { }
            }

            if (delete.Count > 0)
            {
                Console.WriteLine($"Cleanup: deleted {delete.Count} message(s) in #marktplaats: " +
                                  string.Join(", ", delete.GroupBy(d => d.Why).Select(g => $"{g.Count()} {g.Key}")));
                lastStatusText = ""; // the status message may need to move down again
            }

            // A one-time clean also removes the old "✅ Marktplaats bot started" notices from the warnings channel
            // (#bugs-and-fixes): the bot doesn't post those any more. Only those exact bot notices, nothing else.
            if (once && settings.LogChannelId != 0 && settings.LogChannelId != settings.ChannelId &&
                discord.GetChannel(settings.LogChannelId) is ITextChannel logChannel)
            {
                List<IMessage> notices = (await logChannel.GetMessagesAsync(500).FlattenAsync())
                    .Where(m => m.Author.Id == discord.CurrentUser.Id &&
                                (m.Content.StartsWith("✅ Marktplaats bot started") || m.Content.StartsWith("⏸️ Marktplaats bot started")))
                    .ToList();
                foreach (IMessage notice in notices)
                {
                    try { await notice.DeleteAsync(); } catch { }
                }

                if (notices.Count > 0)
                {
                    Console.WriteLine($"Cleanup: deleted {notices.Count} old \"bot started\" notice(s) in #{logChannel.Name}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Cleanup failed: {ex.Message}");
        }
    }

    // ---------- Marking sold deals ----------
    // Every 30 minutes, up to 20 deal posts of the last 7 days are checked on Marktplaats (14 of the last 24 hours and 6
    // older ones, the ones checked longest ago first). A listing that's gone (sold, removed or expired) gets its post greyed out with "❌ SOLD": deal posts are
    // never deleted, but you can see at a glance which ones are still available.
    private DateTime lastSoldCheck = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> soldCheckedAt = new Dictionary<string, DateTime>();
    const string SoldLabel = "❌ SOLD";

    // The seller raised the price after the bot posted it (or lowered it again afterwards): show the price of now.
    // A price below the posted one isn't handled here: that's a price drop, which gets its own new post.
    private async Task UpdatePostedPrice(IUserMessage message, string url, PageState page)
    {
        DealRecord record = Deals.Find(url);
        if (record == null || record.MessageId != message.Id || !PriceNeedsUpdate(record, page))
        {
            return;
        }

        bool stillDeal = StillDeal(record, page.Price);
        Embed card = ListingMessage.WithNewPrice((Embed)message.Embeds.First(e => e.Url == url), record, page, stillDeal);
        string content = message.Content.Trim();
        bool struck = content.StartsWith("~~") && content.EndsWith("~~") && content.Length > 4;
        bool raised = page.Price > record.Price;
        await message.ModifyAsync(m =>
        {
            m.Embeds = new[] { card };
            if (content != "" && raised && !struck) { m.Content = $"~~{content}~~"; }
            if (struck && !raised) { m.Content = content.Substring(2, content.Length - 4); }
        });
        Deals.SetPrice(record, page.Price, !stillDeal);
        Console.WriteLine($"Updated a post: price is now €{page.Price:0.##} (posted at €{record.Price:0.##}){(stillDeal ? "" : ", not a deal anymore")}: {record.Title}");
    }

    public static bool PriceNeedsUpdate(DealRecord record, PageState page)
    {
        if (page.Gone || page.Price <= 0 || record.Price <= 0) { return false; }
        double shown = record.NowPrice > 0 ? record.NowPrice : record.Price;
        return Math.Abs(page.Price - shown) >= 1 && (page.Price > record.Price || record.NowPrice > 0);
    }

    // Would this find still be posted at the new price? Same rules as IsCheapEnough.
    public bool StillDeal(DealRecord record, double now)
    {
        Search search = searchList.Get(record.Search);
        if (record.Typical <= 0)
        {
            return search == null || search.MaxPrice <= 0 || now <= search.MaxPrice; // laptops: within the budget
        }

        double discount = search != null ? DiscountFor(search) : settings.PostDiscount;
        if (record.Grade == "BID") { discount = Math.Max(discount, settings.BidDiscount); }
        return now <= record.Typical * (1 - discount / 100.0) && record.Typical - now >= settings.MinEurosUnder;
    }

    // ---------- 👀 Watch button ----------

    public WatchList Watching { get; } = new WatchList();

    // Looks at the followed listings and tells who follows them what changed, as a reply under the deal post.
    private async Task CheckWatched()
    {
        if (Offline) { return; }
        foreach (WatchedAd ad in Watching.Due(DateTime.Now))
        {
            Heartbeat();
            try
            {
                PageState now = await Marktplaats.CheckPage(ad.Url);
                List<string> news = WatchList.News(ad, now);
                if (news.Count == 0 || await PostWatchNews(ad, news, now.Gone)) { Watching.Done(ad, now); }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Couldn't check a watched listing ({ad.Name}): {ex.Message}");
            }
        }
    }

    private async Task<bool> PostWatchNews(WatchedAd ad, List<string> news, bool gone)
    {
        List<ulong> users = ad.Users.ToList();
        if (users.Count == 0) { return true; } // stopped a moment ago
        if (discord.GetChannel(ad.ChannelId) is not IMessageChannel channel) { return false; }

        ComponentBuilder buttons = new ComponentBuilder();
        if (!gone)
        {
            buttons.WithButton("Bekijk advertentie", style: ButtonStyle.Link, url: ad.Url, emote: new Emoji("🔗"))
                   .WithButton("Stop watching", "unwatch:" + ad.Id, ButtonStyle.Secondary);
        }

        // At night the message is there, but without a sound.
        bool night = Filters.IsNight(settings.QuietFrom, settings.QuietUntil);
        await channel.SendMessageAsync(
            $"👀 **{Format.Sanitize(ad.Name)}** · {string.Join(" · ", news)} {string.Join(" ", users.Select(u => $"<@{u}>"))}",
            components: gone ? null : buttons.Build(),
            allowedMentions: new AllowedMentions(AllowedMentionTypes.None) { UserIds = users },
            messageReference: new MessageReference(ad.MessageId, failIfNotExists: false),
            flags: night ? MessageFlags.SuppressNotification : MessageFlags.None);
        Console.WriteLine($"Watch news for {ad.Name}: {string.Join(", ", news)}");
        return true;
    }

    // Deal posts of the last 7 days from before the Watch button existed get the button too (once; an edit never pings).
    private async Task AddWatchButtons()
    {
        if (Offline || discord.CurrentUser == null || discord.GetChannel(settings.ChannelId) is not ITextChannel channel) { return; }
        int added = 0;
        try
        {
            foreach (IUserMessage m in (await channel.GetMessagesAsync(300).FlattenAsync()).OfType<IUserMessage>())
            {
                string url = DealUrl(m);
                bool has = m.Components.OfType<ActionRowComponent>().SelectMany(r => r.Components).OfType<ButtonComponent>().Any(b => b.CustomId == ListingMessage.WatchButton);
                if (m.Author.Id != discord.CurrentUser.Id || url == "" || has || m.Timestamp < DateTimeOffset.Now.AddDays(-7) ||
                    m.Embeds.Any(e => (e.Author?.Name ?? "").StartsWith(SoldLabel))) { continue; }
                await m.ModifyAsync(x => x.Components = ListingMessage.BuildButtons(url));
                added++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't add the Watch button to older posts: {ex.Message}");
        }

        if (added > 0) { Console.WriteLine($"Added the Watch button to {added} older posts"); }
    }

    // The Marktplaats link of the card in a message, "" = not a deal post.
    public static string DealUrl(IMessage message)
    {
        return message.Embeds.Select(e => e.Url ?? "").FirstOrDefault(u => u.StartsWith("https://www.marktplaats.nl/v/")) ?? "";
    }

    private async Task MarkSoldIfDue()
    {
        if (Offline || DateTime.Now - lastSoldCheck < TimeSpan.FromMinutes(30) || discord.CurrentUser == null ||
            discord.GetChannel(settings.ChannelId) is not ITextChannel channel)
        {
            return;
        }

        lastSoldCheck = DateTime.Now;
        try
        {
            List<(IUserMessage Message, string Url)> open = (await channel.GetMessagesAsync(300).FlattenAsync())
                .OfType<IUserMessage>()
                .Where(m => m.Author.Id == discord.CurrentUser.Id && m.Timestamp > DateTimeOffset.Now.AddDays(-7) &&
                            m.Timestamp < DateTimeOffset.Now.AddMinutes(-30))
                .Select(m => (Message: m, Url: m.Embeds.Select(e => e.Url).FirstOrDefault(u => u != null && u.Contains("marktplaats.nl/v/"))))
                .Where(x => x.Url != null && !x.Message.Embeds.Any(e => (e.Author?.Name ?? "").StartsWith(SoldLabel)))
                .OrderBy(x => soldCheckedAt.GetValueOrDefault(x.Url, DateTime.MinValue))
                .ToList();

            // Today's posts matter most: up to 14 of those, plus 6 older ones, longest-unchecked first.
            DateTimeOffset dayAgo = DateTimeOffset.Now.AddDays(-1);
            open = open.Where(x => x.Message.Timestamp > dayAgo).Take(14)
                       .Concat(open.Where(x => x.Message.Timestamp <= dayAgo).Take(6)).ToList();

            int marked = 0;
            foreach ((IUserMessage message, string url) in open)
            {
                Heartbeat();
                soldCheckedAt[url] = DateTime.Now;
                PageState page = await Marktplaats.CheckPage(url);
                if (!page.Gone)
                {
                    await UpdatePostedPrice(message, url, page);
                    continue;
                }

                Embed old = (Embed)message.Embeds.First(e => e.Url == url);
                EmbedBuilder grey = old.ToEmbedBuilder()
                    .WithColor(new Color(0x4B5563))
                    .WithImageUrl(null);
                string was = old.Author?.Name ?? "";
                grey.WithAuthor(was == "" ? $"{SoldLabel} · no longer on Marktplaats" : $"{SoldLabel} · {was}");
                string content = message.Content.Trim();
                await message.ModifyAsync(m =>
                {
                    m.Embeds = new[] { grey.Build() };
                    m.Components = new ComponentBuilder().Build();
                    if (content != "" && !content.StartsWith("~~")) { m.Content = $"~~{content}~~"; }
                });
                Deals.MarkSold(url);
                marked++;
            }

            if (marked > 0)
            {
                Console.WriteLine($"Marked {marked} deal post{(marked == 1 ? "" : "s")} as sold (listing gone)");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't check for sold deals: {ex.Message}");
        }
    }

    // Every evening at 21:00: the day's best finds in one short list. It replaces the previous summary (also an old one
    // the bot lost track of), and on a day without finds the old summary is just removed, so no stale "today" is left.
    private async Task PostDailySummaryIfDue()
    {
        if (DateTime.Now.Hour < 21 || lastSummaryDate == DateTime.Today)
        {
            return;
        }

        // Discord not connected right now: try again next round, instead of skipping today's summary.
        if (discord.GetChannel(settings.ChannelId) is not ITextChannel channel || discord.CurrentUser == null)
        {
            return;
        }

        lastSummaryDate = DateTime.Today;

        try
        {
            if (settings.SummaryMessageId != 0)
            {
                try { await channel.DeleteMessageAsync(settings.SummaryMessageId); } catch { }
            }

            foreach (IMessage old in (await channel.GetMessagesAsync(100).FlattenAsync())
                     .Where(m => m.Author.Id == discord.CurrentUser.Id && m.Embeds.Any(e => (e.Title ?? "").StartsWith("📋"))))
            {
                try { await old.DeleteAsync(); } catch { }
            }

            settings.SummaryMessageId = 0;
            if (Deals.Recent(24).Count > 0)
            {
                IUserMessage summary = await channel.SendMessageAsync(embed: Deals.BuildRanking(24, "📋 Today's best finds"), flags: MessageFlags.SuppressNotification);
                settings.SummaryMessageId = summary.Id;
                lastStatusText = ""; // the status message moves back under it
            }

            settings.Save();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't post the daily summary: {ex.Message}");
        }
    }

    // First start after a new snipe list: what the bot hunts for, plus one real listing to show the card.
    public async Task PostStartTest()
    {
        settings.TestOnStart = false;
        settings.Save();

        if (discord.GetChannel(settings.ChannelId) is not IMessageChannel channel)
        {
            Console.WriteLine("Can't find the listings channel for the start message.");
            return;
        }

        List<Search> searches = searchList.Snapshot();

        // One short "how this channel works" message (it replaces the previous one). Prices per product: /price.
        int good = settings.PostDiscount, bargain = settings.MinDiscount;
        int priced = Catalog.All().Count(p => ProductPrice(p.Name).Typical > 0);
        string watching = string.Join(" · ", searches.GroupBy(GroupName).Select(g => g.Key));
        EmbedBuilder intro = new EmbedBuilder()
            .WithTitle("🎯 Deal sniper: modern gaming hardware")
            .WithColor(new Color(0x10B981))
            .WithDescription(
                $"**Watching:** {watching}\n\n" +
                $"💎 **Steal** 50%+ under · 🔥 **Bargain** {bargain}%+ under · these ping you\n" +
                $"✅ **Good deal** {good}%+ under · posted quietly\n" +
                "⚠️ **Check first** · cheap, but with warning signs · never pings\n" +
                (settings.BlockRisky ? "" : "🚨 **High risk** · probably a scam, broken or the wrong product · never pings\n") +
                "💻 **In your budget** · laptops, pings only at €300 or less\n" +
                $"💬 **Bidding** · open to bids, asking price {settings.BidDiscount}%+ under (laptops: in your budget) · never pings\n" +
                "📈 **Price went up** · the seller raised the price after the post\n" +
                "❌ **Sold** · greyed out once the listing is gone\n\n" +
                $"Prices are compared with the normal used price of that exact product ({priced} of {Catalog.Count} products priced, " +
                "never more than 90% of the shop price). " +
                (settings.Postcode != "" ? $"Shipping, or pickup up to {settings.PickupKm} km from {settings.Postcode}. " : "Shipping only. ") +
                (settings.BlockRisky ? "Scams, broken" : "Broken") + ", box-only, accessories, trades and wanted ads are skipped.\n\n" +
                "👀 **Watch** under a post: I ping you when the price drops, someone bids, or it's reserved or gone · `/watching` your list\n" +
                "`/price` normal price of a product · `/deals` best finds · `/status` is it running")
            .WithFooter($"Updated {DateTime.Now:d MMM yyyy}");

        try
        {
            if (settings.IntroMessageId != 0)
            {
                try { await channel.DeleteMessageAsync(settings.IntroMessageId); } catch { }
            }

            IUserMessage introMessage = await channel.SendMessageAsync(embed: intro.Build(), allowedMentions: AllowedMentions.None, flags: MessageFlags.SuppressNotification);
            settings.IntroMessageId = introMessage.Id;
            settings.Save();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Start message failed: {ex.Message}");
            await PostNotice($"⚠️ **Marktplaats bot:** the start message failed: `{ex.Message}`");
        }
    }

    private static string GroupName(Search search)
    {
        switch (search.Kind)
        {
            case "gpu": return "🎴 Graphics cards";
            case "pc": return "🖥️ Gaming PCs (by graphics card)";
            case "cpu": return "🧮 CPUs";
            case "ram": return "🧠 RAM";
            case "mb": return "🧩 Motherboards";
            case "ssd": return "💾 SSDs";
            case "monitor": return "🖥️ Gaming monitors";
            case "console": return "🕹️ Consoles";
            case "controller": return "🎮 Controllers";
            case "other": return "🧰 Other hardware";
        }

        string text = search.Text.ToLower();
        if (text.StartsWith("laptop") || text.StartsWith("macbook")) { return "💻 Laptops for uni (16GB+, recent CPU, fair prices too)"; }
        return "🔍 Your own searches";
    }

    // Warnings and status messages go to the log channel, or the listings channel if there is none.
    public async Task PostNotice(string text)
    {
        if (Offline) { Console.WriteLine("NOTICE: " + text); return; }
        ulong channelId = settings.LogChannelId != 0 ? settings.LogChannelId : settings.ChannelId;
        try
        {
            if (discord.GetChannel(channelId) is IMessageChannel channel)
            {
                await channel.SendMessageAsync(text, allowedMentions: AllowedMentions.None);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't post a notice to Discord: {ex.Message}");
        }
    }

    // ---------- Errors ----------

    private async Task BackToNormal()
    {
        if (ErrorsInARow >= 5)
        {
            await PostNotice("✅ Back to normal, Marktplaats searches work again.");
        }

        ErrorsInARow = 0;
    }

    private async Task HandleError(string what, Exception ex)
    {
        Console.WriteLine($"Error with '{what}': {ex.Message}");
        ErrorsInARow++;
        if (ErrorsInARow == 5)
        {
            await PostNotice($"⚠️ **Marktplaats bot:** 5 errors in a row. Marktplaats might be blocking me, or the internet is down.\n" +
                             $"Last error: `{ex.Message}` · now {Marktplaats.Limiter.DelayMs / 1000.0:0.#} s between requests");
        }

        // A block (429/403) is handled by Marktplaats.Limiter: it pauses 3 minutes and slows down by itself.
    }
}
