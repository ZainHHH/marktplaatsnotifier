using System.Globalization;

// The real asking prices the bot has seen per exact product, for 30 days (market.txt: product|listing id|price|date|F or B).
// F = a fixed price, B = a "bids from" starting price. Fixed prices come first: with 5+ of them only those count,
// because a starting bid can be lower than what an item really sells for. The 15% cheapest and most expensive are
// left out before taking the middle price. Only used items count: brand-new and sealed ones cost more. Fed by every search round, so it costs no extra requests.
public class MarketHistory
{
    const string FileName = "market.txt";
    const int MaxPerProduct = 120;
    const int MinForMedian = 3;
    const int FixedOnlyFrom = 5;

    private readonly Dictionary<string, Dictionary<string, (double Price, DateTime Seen, bool Fixed)>> prices =
        new Dictionary<string, Dictionary<string, (double, DateTime, bool)>>(StringComparer.OrdinalIgnoreCase);
    private readonly object locker = new object();
    private bool changed;
    private DateTime lastSave = DateTime.Now;

    public void Load()
    {
        if (!File.Exists(FileName))
        {
            return;
        }

        foreach (string line in File.ReadAllLines(FileName))
        {
            string[] p = line.Split('|');
            if (p.Length < 4 || !double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double price) ||
                !DateTime.TryParse(p[3], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime seen))
            {
                continue;
            }

            Add(p[0], p[1], price, seen, p.Length > 4 && p[4] == "F");
        }

        Console.WriteLine($"Market history: {prices.Sum(p => p.Value.Count)} prices for {prices.Count} products.");
    }

    private void Add(string product, string id, double price, DateTime seen, bool isFixed)
    {
        if (!prices.TryGetValue(product, out var list))
        {
            list = new Dictionary<string, (double, DateTime, bool)>();
            prices[product] = list;
        }

        list[id] = (price, seen, isFixed);
        if (list.Count > MaxPerProduct)
        {
            string oldest = list.OrderBy(e => e.Value.Seen).First().Key;
            list.Remove(oldest);
        }
    }

    // A listing's asking price for its product. Only working, priced listings (the caller checks that).
    public void Remember(string product, Listing ad)
    {
        double price = Filters.KnownPrice(ad);
        if (price <= 0)
        {
            return;
        }

        if (Filters.IsBrandNew(ad))
        {
            lock (locker)
            {
                // Remembered before, when new ones still counted (or the seller changed the condition): take it out.
                if (prices.TryGetValue(product, out var old) && old.Remove(ad.Id)) { changed = true; }
            }

            return;
        }

        bool isFixed = ad.PriceType == "FIXED";
        lock (locker)
        {
            if (prices.TryGetValue(product, out var list) && list.TryGetValue(ad.Id, out var known) && known.Price == price)
            {
                return;
            }

            Add(product, ad.Id, price, DateTime.Now, isFixed);
            changed = true;
        }
    }

    // The measured normal price and how many listings it comes from ((0, n) when there are fewer than 3).
    public (double Median, int Count) Median(string product)
    {
        List<double> list;
        lock (locker)
        {
            if (!prices.TryGetValue(product, out var entries))
            {
                return (0, 0);
            }

            DateTime cutoff = DateTime.Now.AddDays(-30);
            var recent = entries.Values.Where(e => e.Seen >= cutoff).ToList();
            var fixedOnes = recent.Where(e => e.Fixed).ToList();
            list = (fixedOnes.Count >= FixedOnlyFrom ? fixedOnes : recent).Select(e => e.Price).OrderBy(p => p).ToList();
        }

        int n = list.Count;
        if (n < MinForMedian)
        {
            return (0, n);
        }

        if (n >= 8)
        {
            int trim = (int)Math.Floor(n * 0.15);
            list = list.Skip(trim).Take(n - 2 * trim).ToList();
        }

        int m = list.Count;
        double median = m % 2 == 1 ? list[m / 2] : (list[m / 2 - 1] + list[m / 2]) / 2;
        return (median, n);
    }

    // For /price: how many prices were seen (30 days), how many fixed, and the range (fixed prices if 5+).
    public (int Count, int Fixed, double Low, double High) Stats(string product)
    {
        lock (locker)
        {
            if (!prices.TryGetValue(product, out var entries))
            {
                return (0, 0, 0, 0);
            }

            DateTime cutoff = DateTime.Now.AddDays(-30);
            var recent = entries.Values.Where(e => e.Seen >= cutoff).ToList();
            var fixedOnes = recent.Where(e => e.Fixed).ToList();
            var used = (fixedOnes.Count >= FixedOnlyFrom ? fixedOnes : recent).Select(e => e.Price).ToList();
            return used.Count == 0 ? (recent.Count, fixedOnes.Count, 0, 0) : (recent.Count, fixedOnes.Count, used.Min(), used.Max());
        }
    }

    public void SaveIfNeeded()
    {
        if (changed && DateTime.Now - lastSave > TimeSpan.FromMinutes(10))
        {
            Save();
        }
    }

    public void Save()
    {
        List<string> lines = new List<string>();
        lock (locker)
        {
            DateTime cutoff = DateTime.Now.AddDays(-30);
            foreach (var product in prices)
            {
                foreach (var entry in product.Value.Where(e => e.Value.Seen >= cutoff))
                {
                    lines.Add($"{product.Key}|{entry.Key}|{entry.Value.Price.ToString(CultureInfo.InvariantCulture)}|" +
                              $"{entry.Value.Seen:yyyy-MM-dd HH:mm}|{(entry.Value.Fixed ? "F" : "B")}");
                }
            }

            changed = false;
            lastSave = DateTime.Now;
        }

        try
        {
            File.WriteAllLines(FileName + ".tmp", lines);
            File.Move(FileName + ".tmp", FileName, true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't save the market history: {ex.Message}");
        }
    }
}
