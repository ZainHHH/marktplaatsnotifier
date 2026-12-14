using System.Globalization;

// Remembers every listing the bot sees for 30 days (reposts.txt): who posted it, where, and what the title said.
// Used to spot the same item being posted again:
//   - by the same seller (normal "bumping", but worth knowing: when, and at what price), or
//   - from ANOTHER account in the same city (a classic scam pattern: the item comes back under a fresh account).
// Idea from the original project's ListingHistory.FindRepost.
public class RepostHistory
{
    const string FileName = "reposts.txt";
    const int KeepDays = 30;

    private class Entry
    {
        public string Id = "";
        public string SellerId = "";
        public string City = "";
        public DateTime FirstSeen;
        public double Price;
        public HashSet<string> Words = new HashSet<string>();
    }

    private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>();
    private readonly object locker = new object();
    private DateTime lastSave = DateTime.Now;

    // Words that say nothing about which item it is.
    private static readonly HashSet<string> Filler = new HashSet<string>
    {
        "met", "en", "de", "het", "een", "voor", "van", "in", "op", "te", "koop", "zgan", "nieuw", "nieuwe", "zo", "goed", "als",
        "with", "and", "the", "for", "new", "incl", "inclusief", "plus"
    };

    public static HashSet<string> TitleWords(string title)
    {
        string clean = new string(Filters.Normalize(title).Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray());
        return clean.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2 && !Filler.Contains(w)).ToHashSet();
    }

    // How alike two titles are: shared words / all words (1.0 = the same words).
    private static double Similarity(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0;
        }

        return (double)a.Intersect(b).Count() / a.Union(b).Count();
    }

    public void Load()
    {
        if (!File.Exists(FileName))
        {
            return;
        }

        foreach (string line in File.ReadAllLines(FileName))
        {
            // id;seller id;city;first seen;price;words
            string[] parts = line.Split(';');
            if (parts.Length == 6 &&
                DateTime.TryParse(parts[3], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime firstSeen) &&
                double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double price))
            {
                entries[parts[0]] = new Entry
                {
                    Id = parts[0], SellerId = parts[1], City = parts[2], FirstSeen = firstSeen, Price = price,
                    Words = parts[5].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet()
                };
            }
        }

        Console.WriteLine($"Repost history: remembered {entries.Count} listings.");
    }

    // Remembers a listing the first time it's seen.
    public void Remember(Listing ad)
    {
        lock (locker)
        {
            if (entries.ContainsKey(ad.Id))
            {
                return;
            }

            entries[ad.Id] = new Entry
            {
                Id = ad.Id, SellerId = ad.SellerId, City = ad.City, FirstSeen = DateTime.Now,
                Price = Filters.KnownPrice(ad), Words = TitleWords(ad.Title)
            };
        }
    }

    // The oldest earlier listing of the same item (posted at least 6 hours before), or null.
    // otherAccount = true when it came from a different seller account.
    public (DateTime FirstSeen, double Price, bool OtherAccount)? FindEarlier(Listing ad)
    {
        HashSet<string> words = TitleWords(ad.Title);
        double price = Filters.KnownPrice(ad);
        DateTime cutoff = DateTime.Now.AddHours(-6);

        lock (locker)
        {
            Entry best = null;
            bool bestOther = false;
            foreach (Entry e in entries.Values)
            {
                if (e.Id == ad.Id || e.FirstSeen > cutoff)
                {
                    continue;
                }

                bool sameSeller = ad.SellerId != "" && e.SellerId == ad.SellerId;
                double similar = Similarity(words, e.Words);

                bool relist = sameSeller && similar >= 0.6;
                // Another account: much stricter, so ordinary look-alike listings don't count.
                bool otherAccount = !sameSeller && ad.City != "" && e.City == ad.City && similar >= 0.75 &&
                                    price > 0 && e.Price > 0 && Math.Abs(e.Price - price) <= price * 0.25;

                if ((relist || otherAccount) && (best == null || e.FirstSeen < best.FirstSeen))
                {
                    best = e;
                    bestOther = otherAccount;
                }
            }

            return best == null ? null : (best.FirstSeen, best.Price, bestOther);
        }
    }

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
            foreach (string old in entries.Where(e => e.Value.FirstSeen < cutoff).Select(e => e.Key).ToList())
            {
                entries.Remove(old);
            }

            SafeFile.WriteLines(FileName, entries.Values.Select(e => string.Join(";",
                e.Id, e.SellerId, e.City.Replace(";", ","),
                e.FirstSeen.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                e.Price.ToString(CultureInfo.InvariantCulture), string.Join(" ", e.Words))));
            lastSave = DateTime.Now;
        }
    }
}
