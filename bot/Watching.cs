using System.Text.Json;
using System.Text.RegularExpressions;

// One listing someone follows with the 👀 Watch button, and how it looked the last time.
public class WatchedAd
{
    public string Url { get; set; } = "";
    public string Name { get; set; } = "";
    public ulong ChannelId { get; set; }
    public ulong MessageId { get; set; }                         // the deal post: news is a reply to it
    public List<ulong> Users { get; set; } = new List<ulong>();  // who gets pinged
    public bool Known { get; set; }                              // false until the page was read once: there's nothing to compare with yet
    public double Price { get; set; }
    public string PriceType { get; set; } = "";
    public long LastBidId { get; set; }
    public double HighestBid { get; set; }
    public int BidCount { get; set; }
    public bool LookedGone { get; set; }                         // the page said "gone" once: checked again before telling anyone
    public DateTime CheckedAt { get; set; } = DateTime.MinValue;

    public string Id => IdOf(Url);
    public static string IdOf(string url) => Regex.Match(url, @"/([ma]\d+)(-|$)").Groups[1].Value;

    public string NowText()
    {
        string price = PriceType == "RESERVED" ? "reserved" : Price > 0 ? $"€{Price:0.##}{(PriceType == "MIN_BID" ? " or bids" : "")}" : "open to bids";
        return price + (BidCount > 0 ? $" · {BidCount} bid{(BidCount == 1 ? "" : "s")}, highest €{HighestBid:0.##}" : "");
    }
}

// The followed listings, saved in watching.json.
public class WatchList
{
    const string FileName = "watching.json";
    public const int MaxPerUser = 25; // fits in one Discord menu
    public const int MaxTotal = 40;   // every followed listing costs a request to Marktplaats every few minutes

    private readonly object locker = new object();
    private readonly List<WatchedAd> ads = new List<WatchedAd>();

    public WatchList()
    {
        try
        {
            if (File.Exists(FileName)) { ads = JsonSerializer.Deserialize<List<WatchedAd>>(File.ReadAllText(FileName)) ?? new List<WatchedAd>(); }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"watching.json couldn't be read, starting fresh: {ex.Message}");
        }
    }

    private void Save() => SafeFile.WriteText(FileName, JsonSerializer.Serialize(ads));

    public int Count { get { lock (locker) { return ads.Count; } } }

    public List<WatchedAd> For(ulong user)
    {
        lock (locker) { return ads.Where(a => a.Users.Contains(user)).ToList(); }
    }

    // "" = added, otherwise why not.
    public string Add(string url, string name, ulong channelId, ulong messageId, ulong user, PageState now)
    {
        lock (locker)
        {
            WatchedAd ad = ads.FirstOrDefault(a => a.Url == url);
            if (ad != null && ad.Users.Contains(user)) { return "already"; }
            if (ads.Count(a => a.Users.Contains(user)) >= MaxPerUser || (ad == null && ads.Count >= MaxTotal)) { return "full"; }
            if (ad == null)
            {
                ad = new WatchedAd { Url = url, Name = name, ChannelId = channelId, MessageId = messageId };
                if (now.Ok) { Remember(ad, now); }
                ads.Add(ad);
            }

            ad.Users.Add(user);
            Save();
            return "";
        }
    }

    // Stops for this person. Returns the listing's name, or "" when they weren't watching it.
    public string Remove(string id, ulong user)
    {
        lock (locker)
        {
            WatchedAd ad = ads.FirstOrDefault(a => a.Id == id && a.Users.Contains(user));
            if (ad == null) { return ""; }
            ad.Users.Remove(user);
            if (ad.Users.Count == 0) { ads.Remove(ad); }
            Save();
            return ad.Name;
        }
    }

    // The ones to check this round: longest ago first, each at most once per 5 minutes ("looked gone" again right away).
    public List<WatchedAd> Due(DateTime now, int max = 6)
    {
        lock (locker)
        {
            return ads.Where(a => a.LookedGone || now - a.CheckedAt >= TimeSpan.FromMinutes(5))
                      .OrderByDescending(a => a.LookedGone).ThenBy(a => a.CheckedAt).Take(max).ToList();
        }
    }

    // What changed since last time, in words. Empty = nothing to tell. Changes nothing itself: the new state is only
    // remembered (Done) after the news was really posted, so no news is lost when Discord is down.
    public static List<string> News(WatchedAd ad, PageState now)
    {
        List<string> news = new List<string>();
        if (now.Gone)
        {
            if (ad.LookedGone) { news.Add("❌ it's gone (sold or removed)"); }
            return news;
        }

        if (!now.Ok || !ad.Known) { return news; }

        if (now.Type == "RESERVED" && ad.PriceType != "RESERVED") { news.Add("🔒 it's reserved now"); }
        if (now.Type != "RESERVED" && ad.PriceType == "RESERVED") { news.Add("🔓 it's available again"); }
        if (now.Price > 0 && ad.Price - now.Price >= 1) { news.Add($"📉 price dropped: €{ad.Price:0.##} → **€{now.Price:0.##}**"); }

        int fresh = now.BidIds.Count(id => id > ad.LastBidId);
        if (fresh > 0)
        {
            news.Add($"💰 {(fresh == 1 ? "new bid" : $"{fresh} new bids")}, highest is **€{now.HighestBid:0.##}**{(ad.HighestBid > 0 ? $" (was €{ad.HighestBid:0.##})" : "")}");
        }

        return news;
    }

    private static void Remember(WatchedAd ad, PageState now)
    {
        // While it's reserved the page shows no price: keep the old one, to compare with when it's available again.
        if (now.Price > 0 || now.Type != "RESERVED") { ad.Price = now.Price; }
        ad.PriceType = now.Type;
        ad.LastBidId = Math.Max(ad.LastBidId, now.BidIds.DefaultIfEmpty(0).Max());
        ad.HighestBid = now.HighestBid;
        ad.BidCount = now.BidIds.Count;
        ad.Known = true;
    }

    public void Done(WatchedAd ad, PageState now)
    {
        lock (locker)
        {
            ad.CheckedAt = DateTime.Now;
            if (now.Gone && ad.LookedGone) { ads.Remove(ad); }
            else if (now.Gone) { ad.LookedGone = true; }
            else if (now.Ok) { ad.LookedGone = false; Remember(ad, now); }
            else { ad.LookedGone = false; } // the page didn't open: nothing known, try again in 5 minutes
            Save();
        }
    }
}
