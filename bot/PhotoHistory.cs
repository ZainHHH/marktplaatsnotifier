using System.Globalization;

// Photo fingerprints of possible deals, for 30 days (photos.txt: hash|listing id|seller id|date).
// The same photo under another account is a classic scam: stolen photos of someone else's item.
// Only possible deals are checked (one small thumbnail download each), never every listing.
public class PhotoHistory
{
    const string FileName = "photos.txt";

    private static readonly HttpClient http = CreateClient();
    private readonly List<(string Hash, string Id, string Seller, DateTime Seen)> entries = new List<(string, string, string, DateTime)>();
    private readonly object locker = new object();

    private static HttpClient CreateClient()
    {
        HttpClient client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0");
        return client;
    }

    public void Load()
    {
        if (!File.Exists(FileName))
        {
            return;
        }

        DateTime cutoff = DateTime.Now.AddDays(-30);
        foreach (string line in File.ReadAllLines(FileName))
        {
            string[] p = line.Split('|');
            if (p.Length >= 4 && DateTime.TryParse(p[3], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime seen) && seen >= cutoff)
            {
                entries.Add((p[0], p[1], p[2], seen));
            }
        }

        try
        {
            File.WriteAllLines(FileName, entries.Select(e => $"{e.Hash}|{e.Id}|{e.Seller}|{e.Seen:yyyy-MM-dd HH:mm}"));
        }
        catch { }
    }

    // Fingerprints the listing's first photo and looks for the same photo in earlier listings.
    // Returns when it was first seen and whether that was another account, or null if it's new (or no photo).
    public async Task<(DateTime FirstSeen, bool OtherAccount)?> Check(Listing ad)
    {
        if (ad.Photo == "")
        {
            return null;
        }

        string hash;
        try
        {
            byte[] bytes = await http.GetByteArrayAsync(ad.Photo.Replace("$_85", "$_82"));
            hash = ImageHasher.ComputeHash(bytes);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Couldn't check the photo of '{ad.Title}': {ex.Message}");
            return null;
        }

        if (hash == "")
        {
            return null;
        }

        lock (locker)
        {
            var earlier = entries.Where(e => e.Id != ad.Id && ImageHasher.AreSimilar(hash, e.Hash)).OrderBy(e => e.Seen).FirstOrDefault();
            if (!entries.Any(e => e.Id == ad.Id))
            {
                entries.Add((hash, ad.Id, ad.SellerId, DateTime.Now));
                try { File.AppendAllText(FileName, $"{hash}|{ad.Id}|{ad.SellerId}|{DateTime.Now:yyyy-MM-dd HH:mm}\n"); } catch { }
            }

            if (earlier.Hash == null)
            {
                return null;
            }

            bool other = earlier.Seller != "" && ad.SellerId != "" && earlier.Seller != ad.SellerId;
            return (earlier.Seen, other);
        }
    }
}
