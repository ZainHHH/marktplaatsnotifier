using System.Text.Json;
using System.Text.RegularExpressions;

// Talks to Marktplaats: the search endpoint and the listing pages.
// Uses an unofficial endpoint, so it may change or break at any time.
public static class Marktplaats
{
    private static readonly HttpClient client = CreateClient();

    // Every request waits its turn here.
    public static RequestLimiter Limiter { get; } = new RequestLimiter();

    private static async Task<string> Get(string url)
    {
        await Limiter.WaitTurn();
        try
        {
            string text = await client.GetStringAsync(url);
            Limiter.Success();
            return text;
        }
        catch (Exception ex)
        {
            if (RequestLimiter.IsBlock(ex))
            {
                Limiter.Blocked();
            }

            throw;
        }
    }

    private static HttpClient CreateClient()
    {
        HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0");
        return http;
    }

    // Main categories (like 322 = Computers en Software). Any other number is a subcategory (like 328 = Desktop Pc's).
    private static readonly HashSet<string> MainCategories = new HashSet<string>
    {
        "322", "31", "356", "820", "2600", "445", "537", "504"
    };

    private static string[] CategoryIds(Search search)
    {
        return search.Category.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static string[] CategoriesOf(Search search) => CategoryIds(search);

    // A category feed: the newest listings of one subcategory, no search words (e.g. 322/353 = all graphics cards).
    // Tested 11 Dec 2026: with l1CategoryId AND l2CategoryIds, Marktplaats returns only that subcategory
    // ("rtx 4070" without it: 6 graphics cards out of 30; with it: 30 out of 30).
    public static string FeedUrl(string mainCategory, string subCategory, string postcode, int offset = 0)
    {
        string url = $"https://www.marktplaats.nl/lrp/api/search?l1CategoryId={mainCategory}&l2CategoryIds={subCategory}" +
                     $"&limit=30&offset={offset}&sortBy=SORT_INDEX&sortOrder=DECREASING";
        return postcode != "" ? url + $"&postcode={postcode}" : url;
    }

    // query = one of the search's own spellings (default: its main one).
    public static string SearchUrl(Search search, string postcode, int limit = 30, int offset = 0, string query = null)
    {
        string[] ids = CategoryIds(search);
        string url = $"https://www.marktplaats.nl/lrp/api/search?query={Uri.EscapeDataString(query ?? search.SearchText)}" +
                     $"&limit={limit}&offset={offset}&sortBy=SORT_INDEX&sortOrder=DECREASING";
        if (postcode != "")
        {
            url += $"&postcode={postcode}";
        }

        // Only main categories are sent. Marktplaats ignores subcategories (tested: "rtx 4070" gives the same listings
        // for Desktop PCs, Graphics cards or no filter), so the bot filters subcategories itself (InCategory).
        // Bonus: searches with the same words (PCs and graphics cards) share one request.
        if (ids.Length == 1 && MainCategories.Contains(ids[0]))
        {
            url += $"&l1CategoryId={ids[0]}";
        }

        return url;
    }

    // Is the listing in one of the search's subcategories? (Marktplaats lets a few others slip through.)
    public static bool InCategory(Listing ad, Search search)
    {
        string[] ids = CategoryIds(search);
        if (ids.Length == 0 || (ids.Length == 1 && MainCategories.Contains(ids[0])))
        {
            return true;
        }

        return ids.Contains(ad.CategoryId);
    }

    // The newest listings for one search. Skips ads ("a..." IDs) and listings that can't be read.
    public static async Task<List<Listing>> FetchListings(string url)
    {
        string json = await Get(url);

        List<Listing> ads = new List<Listing>();
        using JsonDocument doc = JsonDocument.Parse(json);
        foreach (JsonElement listing in doc.RootElement.GetProperty("listings").EnumerateArray())
        {
            string itemId = listing.GetProperty("itemId").GetString();
            if (itemId.StartsWith("a"))
            {
                continue;
            }

            try { ads.Add(Listing.FromJson(listing)); } catch { }
        }

        return ads;
    }

    // Is this listing gone (sold, expired or removed)? Used to clean up old deal posts. Unsure = not gone.
    public static async Task<bool> IsGone(string url)
    {
        try
        {
            string html = await Get(url);
            return html.Contains("Deze advertentie is helaas verlopen") || html.Contains("Deze advertentie is verwijderd") ||
                   html.Contains("advertentie bestaat niet meer");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound || ex.StatusCode == System.Net.HttpStatusCode.Gone)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    // What a posted listing looks like now: gone, or its current price (0 = unknown) and bids. Unsure = not gone, price 0.
    public static async Task<PageState> CheckPage(string url)
    {
        try
        {
            return ReadPageState(await Get(url));
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound || ex.StatusCode == System.Net.HttpStatusCode.Gone)
        {
            return new PageState { Gone = true };
        }
        catch
        {
            return new PageState();
        }
    }

    public static PageState ReadPageState(string html)
    {
        PageState state = new PageState
        {
            Gone = html.Contains("Deze advertentie is helaas verlopen") || html.Contains("Deze advertentie is verwijderd") ||
                   html.Contains("advertentie bestaat niet meer")
        };

        Match price = Regex.Match(html, """priceInfo":\{"priceCents":(\d+),"priceType":"(FIXED|MIN_BID)""");
        if (price.Success)
        {
            state.Price = long.Parse(price.Groups[1].Value) / 100.0;
            state.Bids = price.Groups[2].Value == "MIN_BID";
        }

        state.Type = FindInText(html, """priceInfo":\{"priceCents":\d+,"priceType":"([A-Z_]+)""");
        state.Ok = state.Type != "";
        foreach (Match bid in Regex.Matches(FindInText(html, """bidsInfo":\{.*?"bids":\[(.*?)\]"""), """id":(\d+),"value":(\d+)"""))
        {
            state.BidIds.Add(long.Parse(bid.Groups[1].Value));
            state.HighestBid = Math.Max(state.HighestBid, double.Parse(bid.Groups[2].Value) / 100.0);
        }

        string minBid = FindInText(html, """bidsInfo":\{[^\[]*?"currentMinimumBid":(\d+)""");
        if (minBid != "") { state.MinBid = long.Parse(minBid) / 100.0; }
        return state;
    }

    private static string FindInText(string text, string pattern)
    {
        Match match = Regex.Match(text, pattern);
        return match.Success ? match.Groups[1].Value : "";
    }

    // Views, saves, bids, seller info and the FULL description from the listing page itself.
    // (Search results only include the start of the description.)
    public static async Task AddPageDetails(Listing ad)
    {
        try
        {
            string html;
            try
            {
                html = await Get(ad.Url);
                ad.PageFailed = false;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound || ex.StatusCode == System.Net.HttpStatusCode.Gone)
            {
                ad.Gone = true;
                return;
            }
            catch
            {
                ad.PageFailed = true;
                throw;
            }

            if (ReadPageState(html).Gone)
            {
                ad.Gone = true;
                return;
            }

            Match description = Regex.Match(html, """data-collapsable="description">(.*?)</div>""", RegexOptions.Singleline);
            if (description.Success)
            {
                string text = Regex.Replace(description.Groups[1].Value, "<[^>]+>", "\n");
                text = System.Net.WebUtility.HtmlDecode(text).Trim();
                if (text.Length > 0)
                {
                    ad.Description = text;
                    ad.HasFullDescription = true;
                }
            }

            string stats = FindInText(html, """stats":\{([^}]*)\}""");
            string views = FindInText(stats, """viewCount":(\d+)""");
            string saves = FindInText(stats, """favoritedCount":(\d+)""");
            string since = FindInText(stats, """since":"([^"]+)""");
            string years = FindInText(html, """activeYears":(\d+)""");
            string bids = FindInText(html, """bidsInfo":\{.*?"bids":\[(.*?)\]""");
            ad.SellerType = FindInText(html, """sellerType":"([A-Z_]+)""");

            // The seller's reviews live on a separate page that the listing page links to.
            string reviewsLink = FindInText(html, "\"reviews\":\"([^\"]+)\"").Replace("\\u002F", "/");
            if (reviewsLink.StartsWith("/"))
            {
                try
                {
                    string reviews = await Get("https://www.marktplaats.nl" + reviewsLink);
                    string count = FindInText(reviews, """numberOfReviews":(\d+)""");
                    string score = FindInText(reviews, """averageScore":([\d.]+)""");
                    if (count != "") { ad.ReviewCount = int.Parse(count); }
                    if (score != "") { ad.ReviewScore = double.Parse(score, System.Globalization.CultureInfo.InvariantCulture); }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Couldn't get seller reviews for '{ad.Title}': {ex.Message}");
                }
            }

            // MIN_BID: priceCents is the seller's ASKING price; bidding starts at currentMinimumBid, often 60% of it
            // (checked on 18 listings, 12 Dec 2026).
            string minBid = FindInText(html, """bidsInfo":\{[^\[]*?"currentMinimumBid":(\d+)""");
            if (ad.PriceType == "MIN_BID" && minBid != "") { ad.MinBid = long.Parse(minBid) / 100.0; }

            // Sellers change the price after placing the ad: judge and show the price that's on the page right now.
            Match now = Regex.Match(html, """priceInfo":\{"priceCents":(\d+),"priceType":"([A-Z_]+)""");
            if (now.Success && now.Groups[2].Value is not ("FIXED" or "MIN_BID"))
            {
                // Reserved, or the price was taken off since the search result: no price to judge any more.
                Console.WriteLine($"Price type is now {now.Groups[2].Value} on the page: {ad.Title}");
                ad.PriceType = now.Groups[2].Value;
                ad.Price = 0;
                ad.PriceText = ad.PriceType == "RESERVED" ? "Gereserveerd" : "Bieden";
            }
            else if (now.Success)
            {
                ad.PriceType = now.Groups[2].Value; // fixed price changed to bidding, or the other way round
                double pagePrice = long.Parse(now.Groups[1].Value) / 100.0;
                if (pagePrice > 0 && pagePrice != ad.Price)
                {
                    Console.WriteLine($"Price changed from €{ad.Price} to €{pagePrice} on the page: {ad.Title}");
                    ad.Price = pagePrice;
                }

                if (ad.Price > 0) { ad.PriceText = ad.PriceType == "MIN_BID" ? $"€{ad.Price} of bieden" : $"€{ad.Price}"; }
            }

            if (views != "") { ad.Views = int.Parse(views); }
            if (saves != "") { ad.Saves = int.Parse(saves); }
            if (since != "") { ad.PostedAt = DateTime.Parse(since); }
            if (years != "") { ad.SellerYears = int.Parse(years); }

            ad.BidCount = 0;
            ad.HighestBid = 0;
            foreach (Match bid in Regex.Matches(bids, """value":(\d+)"""))
            {
                ad.BidCount++;
                double amount = double.Parse(bid.Groups[1].Value) / 100.0; // joke bids of millions don't fit in an int
                if (amount > ad.HighestBid)
                {
                    ad.HighestBid = amount;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't get extra info for '{ad.Title}': {ex.Message}");
        }
    }
}

public class PageState
{
    public bool Gone { get; set; }
    public double Price { get; set; }
    public bool Bids { get; set; }      // open to bids: Price is the asking price
    public double MinBid { get; set; }
    public bool Ok { get; set; }                    // the page was really read (false = it didn't open)
    public string Type { get; set; } = "";          // FIXED, MIN_BID, FAST_BID, RESERVED...
    public List<long> BidIds { get; } = new List<long>(); // every bid has its own rising number, so a new one is easy to spot
    public double HighestBid { get; set; }
}
