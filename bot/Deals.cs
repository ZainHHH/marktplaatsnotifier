using System.Text.Json;

// How good one listing is, compared with the market. Shown on every posted listing.
public class DealInfo
{
    public string Grade { get; set; } = "";         // BARGAIN, GOOD DEAL, FAIR, UNDER MAX or OFFER (no price, motivated seller)
    public double Price { get; set; }               // fixed price or minimum bid, 0 = unknown
    public double Typical { get; set; }             // typical asking price for this search, 0 = unknown
    public int MarketCount { get; set; }            // how many listings the typical price comes from (0 = configured estimate)
    public bool Motivated { get; set; }
    public bool Negotiable { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
    public string Note { get; set; } = "";          // how the normal price was worked out (PCs: CPU/RAM/storage adjustment)

    public double EurosBelow => Price > 0 && Typical > 0 ? Typical - Price : 0;
    public double PercentBelow => Price > 0 && Typical > 0 ? (1 - Price / Typical) * 100 : 0;
}

// One posted find, kept for a week for /deals and the daily summary.
public class DealRecord
{
    public DateTime Time { get; set; }
    public string Title { get; set; } = "";
    public string Search { get; set; } = "";
    public double Price { get; set; }
    public string PriceText { get; set; } = "";
    public double Typical { get; set; }
    public string City { get; set; } = "";
    public int DistanceKm { get; set; } = -1;
    public string Condition { get; set; } = "";
    public string Url { get; set; } = "";
    public string Grade { get; set; } = "";
    public ulong MessageId { get; set; }          // the Discord post, so it can be cleaned up later
    public string Product { get; set; } = "";     // the exact product ("RTX 4070 Super"), "" for laptops
    public int Score { get; set; } = -1;          // deal score 0-100
    public bool Sold { get; set; }                // the listing is gone: its post was marked sold
    public double NowPrice { get; set; }          // the seller changed the price after the post: the price now (0 = unchanged)
    public bool TooExpensive { get; set; }        // ...and at that price it's no longer a deal (left out of the lists)
    public string SellerId { get; set; } = "";    // who listed it, so one seller's 4 identical ads are posted once
}

public class DealLog
{
    const string FileName = "deals.json";

    private readonly List<DealRecord> records = new List<DealRecord>();
    private readonly object locker = new object();

    public DealLog()
    {
        try
        {
            if (File.Exists(FileName))
            {
                records = JsonSerializer.Deserialize<List<DealRecord>>(File.ReadAllText(FileName)) ?? new List<DealRecord>();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"deals.json couldn't be read, starting fresh: {ex.Message}");
        }
    }

    public void Add(Listing ad, DealInfo deal, ulong messageId = 0)
    {
        lock (locker)
        {
            records.Add(new DealRecord
            {
                Time = DateTime.Now,
                Title = ad.Title,
                Search = ad.MatchedSearch,
                Price = deal.Price,
                PriceText = ad.PriceText,
                Typical = deal.Typical,
                City = ad.City,
                DistanceKm = ad.DistanceKm,
                Condition = ad.Condition,
                Url = ad.Url,
                Grade = deal.Grade,
                MessageId = messageId,
                Product = ad.Product,
                Score = ad.DealScore,
                SellerId = ad.SellerId
            });

            records.RemoveAll(r => r.Time < DateTime.Now.AddDays(-7));
            SafeFile.WriteText(FileName, JsonSerializer.Serialize(records));
        }
    }

    // The Discord posts of earlier finds of this listing (for replacing them after a price drop).
    public List<ulong> MessagesFor(string url)
    {
        lock (locker)
        {
            return records.Where(r => r.Url == url && r.MessageId != 0).Select(r => r.MessageId).ToList();
        }
    }

    // True when this seller already got a post for the same product (or the same laptop search) in the last 3 days,
    // from another ad. A price drop of the same ad is not blocked here (that's the same listing, handled elsewhere).
    public bool SameSellerPosted(Listing ad, string search)
    {
        if (ad.SellerId == "") { return false; }
        lock (locker)
        {
            return records.Any(r => r.SellerId == ad.SellerId && r.Url != ad.Url && !r.TooExpensive && r.Time >= DateTime.Now.AddDays(-3) &&
                                    !(ad.Price > 0 && r.Price > 0 && ad.Price < r.Price * 0.9) && // 10%+ cheaper than the one that was posted: worth a post
                                    (ad.Product != "" ? r.Product == ad.Product : r.Search == search));
        }
    }

    public List<DealRecord> Recent(int hours)
    {
        lock (locker)
        {
            return records.Where(r => r.Time >= DateTime.Now.AddHours(-hours)).ToList();
        }
    }

    private static double Now(DealRecord r) => r.NowPrice > 0 ? r.NowPrice : r.Price;

    // One short ranked list instead of the same finds three times: the best deals first (deal score, then % under).
    public Discord.Embed BuildRanking(int hours, string title, int max = 8)
    {
        List<DealRecord> recent = Recent(hours).Where(r => r.Price > 0 && !r.TooExpensive).ToList();
        Discord.EmbedBuilder embed = new Discord.EmbedBuilder()
            .WithTitle(title)
            .WithColor(new Discord.Color(0x10B981));

        if (recent.Count == 0)
        {
            embed.WithDescription("No finds yet. New deals are posted in this channel as soon as they show up.");
            return embed.Build();
        }

        // The same listing can be posted twice (a price drop): keep its newest post.
        List<DealRecord> best = recent.GroupBy(r => r.Url).Select(g => g.OrderByDescending(r => r.Time).First())
            .OrderBy(r => r.Sold)
            .ThenBy(r => r.Grade == "HIGH RISK") // never above a normal find
            .ThenByDescending(r => r.Score)
            .ThenByDescending(r => r.Typical > 0 ? 1 - Now(r) / r.Typical : 0)
            .Take(max).ToList();

        List<string> lines = new List<string>();
        for (int i = 0; i < best.Count; i++)
        {
            DealRecord r = best[i];
            string icon = r.Grade switch { "STEAL" => "💎", "BARGAIN" => "🔥", "GOOD DEAL" => "✅", "CHECK" => "⚠️", "HIGH RISK" => "🚨", "IN BUDGET" => "💻", "BID" => "💬", _ => "•" };
            string name = r.Product != "" ? r.Product : (r.Title.Length > 45 ? r.Title.Substring(0, 42) + "..." : r.Title);
            name = name.Replace("[", "(").Replace("]", ")");
            string under = r.Typical > Now(r) ? $" · −{(1 - Now(r) / r.Typical) * 100:0}% (normal ~€{r.Typical:0})" : "";
            string place = r.City != "" ? $" · {r.City}{(r.DistanceKm >= 0 ? $" {r.DistanceKm} km" : "")}" : "";
            string line = r.Sold
                ? $"{i + 1}. ~~{name}~~ · €{Now(r):0} · sold"
                : $"{i + 1}. {icon} [{name}]({r.Url}) · **€{Now(r):0}**{under}{place}";
            lines.Add(line);
        }

        embed.WithDescription(string.Join("\n", lines));
        int sold = recent.Count(r => r.Sold);
        embed.WithFooter($"{recent.Count} find{(recent.Count == 1 ? "" : "s")} in the last {hours} h{(sold > 0 ? $" · {sold} already sold" : "")} · /deals any time");
        return embed.Build();
    }

    // The newest post of a listing, and the price change found on its page (see Watcher.MarkSoldIfDue).
    public DealRecord Find(string url)
    {
        lock (locker) { return records.Where(r => r.Url == url).OrderByDescending(r => r.Time).FirstOrDefault(); }
    }

    public void SetPrice(DealRecord record, double now, bool tooExpensive)
    {
        lock (locker)
        {
            record.NowPrice = now;
            record.TooExpensive = tooExpensive;
            SafeFile.WriteText(FileName, JsonSerializer.Serialize(records));
        }
    }

    // Marks a find as sold (its listing is gone), so the summary and /deals show it crossed out.
    public void MarkSold(string url)
    {
        lock (locker)
        {
            bool changed = false;
            foreach (DealRecord r in records.Where(r => r.Url == url && !r.Sold))
            {
                r.Sold = true;
                changed = true;
            }

            if (changed)
            {
                SafeFile.WriteText(FileName, JsonSerializer.Serialize(records));
            }
        }
    }
}
