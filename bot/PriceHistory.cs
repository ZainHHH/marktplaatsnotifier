using System.Globalization;

// Remembers the fixed price of every listing the bot sees, for 30 days (prices.txt).
// When a listing comes back cheaper, that's a price drop: it may have just become a steal.
// Idea from the original project's ListingHistory.
public class PriceHistory
{
    const string FileName = "prices.txt";
    const int KeepDays = 30;

    private readonly Dictionary<string, (double Price, DateTime LastSeen)> prices = new Dictionary<string, (double, DateTime)>();
    private readonly object locker = new object();
    private DateTime lastSave = DateTime.Now;

    public int Count
    {
        get { lock (locker) { return prices.Count; } }
    }

    public void Load()
    {
        if (!File.Exists(FileName))
        {
            return;
        }

        foreach (string line in File.ReadAllLines(FileName))
        {
            // id;price;last seen
            string[] parts = line.Split(';');
            if (parts.Length == 3 &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double price) &&
                DateTime.TryParse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime lastSeen))
            {
                prices[parts[0]] = (price, lastSeen);
            }
        }

        Console.WriteLine($"Price history: remembered {prices.Count} listings.");
    }

    // Remembers a listing's fixed price. Gives back the price from before, or 0 if unknown.
    public double Remember(Listing ad)
    {
        if (ad.PriceType != "FIXED" || ad.Price <= 0)
        {
            return 0;
        }

        lock (locker)
        {
            double before = prices.TryGetValue(ad.Id, out var known) ? known.Price : 0;
            prices[ad.Id] = (ad.Price, DateTime.Now);
            return before;
        }
    }

    // Saves at most every 10 minutes, so the disk isn't written all the time.
    public void SaveIfNeeded()
    {
        if (DateTime.Now - lastSave >= TimeSpan.FromMinutes(10))
        {
            Save();
        }
    }

    public void Save()
    {
        lock (locker)
        {
            DateTime cutoff = DateTime.Now.AddDays(-KeepDays);
            foreach (string old in prices.Where(p => p.Value.LastSeen < cutoff).Select(p => p.Key).ToList())
            {
                prices.Remove(old);
            }

            SafeFile.WriteLines(FileName, prices.Select(p =>
                $"{p.Key};{p.Value.Price.ToString(CultureInfo.InvariantCulture)};{p.Value.LastSeen.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}"));
            lastSave = DateTime.Now;
        }
    }
}
