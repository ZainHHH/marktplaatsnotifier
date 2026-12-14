using System.Text.Json;

// Where the new listings of one list (a category, or a word search) start, and which ones were read last time.
public class ListState
{
    public int StartPage { get; set; }                           // the page the new listings started on last time
    public List<string> Known { get; set; } = new List<string>(); // listings read here before, latest first: meeting them again = nothing in between was missed
    public DateTime NoBlockUntil { get; set; } = DateTime.MinValue; // no (real) block was found just now: no need to look for it every time
    public DateTime ReadAt { get; set; } = DateTime.MinValue;
    public long Newest { get; set; }
    public long Since { get; set; }                              // the newest listing when the bot started following this list
}

public class ReadResult
{
    public List<Listing> All { get; } = new List<Listing>();   // everything on the pages that were read
    public List<Listing> New { get; set; } = new List<Listing>(); // the real "newest first" part, without the pushed-up block
    public bool Found { get; set; }      // the new listings were found
    public bool Joined { get; set; }     // read on until the listings of last time: nothing in between was missed
    public int Pages { get; set; }
}

// Reads a Marktplaats list ("newest first") until the really new listings, and on until where the last check stopped.
//
// A list is NOT simply newest first (found 13 Dec 2026: the bot missed more than half of the new listings):
//   1. a block of pushed-up listings from the last 7 days. Some are marked as paid ads, but many look like normal ones.
//      It's itself sorted from new to 7 days old, and can be 7 pages long (PS5) or only a few listings (motherboards);
//   2. then the real newest listings, again from new to old, with now and then one that's exactly a week or more older.
// So the new ones start where the listing numbers jump UP by days. Numbers are given out site-wide, about 150,000 a day.
public static class NewestReader
{
    const long JumpUp = 150_000;        // about a day: smaller steps up also happen inside the block
    const long Recent = 400_000;        // the first new one is at most 2-3 days older than the newest listing on the page
    const long BigJump = 700_000;       // from the end of a block to the new ones
    const long SmallStep = 450_000;
    const long OldFrom = 600_000;       // the block ends with listings of about 4 to 8 days old...
    const long OldTo = 1_700_000;       // ...not with one of months ago (those pop up everywhere)
    const int MaxKnown = 250;
    public const int MaxPagesToStart = 14;
    public const int MaxPages = 22;

    public static long Number(Listing ad) => ad.Id.Length > 1 && long.TryParse(ad.Id.Substring(1), out long n) ? n : 0;

    public static async Task<ReadResult> Read(ListState state, Func<int, Task<List<Listing>>> page, int maxToStart = MaxPagesToStart, int maxPages = MaxPages)
    {
        // A long block isn't read every time: start one page before where the new listings were last time.
        // Not after a break (PC off): the block can be pages shorter or longer by then.
        bool recently = DateTime.Now - state.ReadAt < TimeSpan.FromMinutes(30);
        if (state.StartPage >= 2 && recently)
        {
            int from = state.StartPage - 1;
            ReadResult quick = await ReadFrom(state, page, from, 4, maxPages);
            if (quick.Found)
            {
                // Some listings go straight into the pushed-up block, minutes after they're placed, and never show up among
                // the new ones (4% on 13 Dec 2026). The block is sorted from new to old too, so reading its top is enough.
                HashSet<string> have = quick.All.Select(a => a.Id).ToHashSet();
                int normal = 0;
                for (int p = 0; p < from && normal < 5; p++)
                {
                    foreach (Listing ad in await page(p))
                    {
                        if (!ad.IsBumped) { normal++; }
                        if (have.Add(ad.Id)) { quick.All.Add(ad); }
                    }

                    quick.Pages++;
                }

                return quick;
            }
        }

        return await ReadFrom(state, page, 0, maxToStart, maxPages);
    }

    // Where the new listings start: the first jump up to a recent number, right after the old end of the block.
    // One old listing in between isn't enough (they pop up between new ones too). The block goes down in small steps, so:
    // the last 3 before the jump go down in small steps to one that old. Read from the top of the list, 3 of the last 6 that old
    // is enough too. A block of 1 or 2 listings isn't recognised: then more pages are read than needed, so nothing is missed.
    public static int FindStart(List<long> numbers, bool fromTop)
    {
        long highest = numbers.DefaultIfEmpty(0).Max();
        bool Old(long n) => highest - n is >= OldFrom and <= OldTo;
        for (int i = 1; i < numbers.Count; i++)
        {
            if (numbers[i] - numbers[i - 1] < JumpUp || highest - numbers[i] > Recent) { continue; }
            if (fromTop && numbers.Skip(Math.Max(0, i - 6)).Take(Math.Min(6, i)).Count(Old) >= 3) { return i; }
            int steps = 1;
            for (int j = i - 1; j > 0 && numbers[j - 1] - numbers[j] is > -JumpUp and < SmallStep; j--) { steps++; }
            if (Old(numbers[i - 1]) && steps >= 3) { return i; }
        }

        return -1;
    }

    private static async Task<ReadResult> ReadFrom(ListState state, Func<int, Task<List<Listing>>> page, int from, int maxToStart, int maxPages)
    {
        ReadResult result = new ReadResult();
        HashSet<string> have = new HashSet<string>(), known = new HashSet<string>(state.Known);
        List<(Listing Ad, int Page)> normal = new List<(Listing, int)>(); // without the marked ads
        int start = -1;
        bool end = false;

        for (int p = from; p < from + maxPages && !end; p++)
        {
            List<Listing> ads = await page(p);
            result.Pages++;
            end = ads.Count < 15; // the last page of a short list
            foreach (Listing ad in ads)
            {
                if (!have.Add(ad.Id)) { continue; }
                result.All.Add(ad);
                if (!ad.IsBumped) { normal.Add((ad, p)); }
            }

            if (start < 0)
            {
                start = FindStart(normal.Select(n => Number(n.Ad)).ToList(), from == 0);
                // Read from the top and there's no jump anywhere: a list without a block, it's all newest first.
                if (start < 0 && from == 0 && DateTime.Now < state.NoBlockUntil) { start = 0; }
                if (start < 0 && from == 0 && (end || p + 1 >= maxToStart) && normal.Count > 0 && maxToStart < MaxPagesToStart)
                {
                    // A word search: look for a block again in an hour, until then one page is mostly enough.
                    start = 0;
                    state.NoBlockUntil = DateTime.Now.AddMinutes(60);
                }
            }

            if (start < 0)
            {
                if (p - from + 1 >= maxToStart) { break; }
                continue;
            }

            // Back at known listings? The last ones on the page decide: known ones further up can be pushed-up listings,
            // with a whole page of new ones still below them.
            List<bool> isKnown = normal.Skip(start).Select(n => known.Contains(n.Ad.Id)).ToList();
            result.Joined = isKnown.Count(k => k) >= 5 && isKnown.TakeLast(6).Count(k => k) >= 4;
            if (result.Joined || (known.Count == 0 && isKnown.Count >= 20)) { break; }
        }

        void Remember() => state.Known = normal.Select(n => n.Ad.Id).Concat(state.Known).Distinct().Take(MaxKnown).ToList();
        if (start < 0)
        {
            if (from == 0)
            {
                Remember();
                // A jump up within the first 8 listings: a tiny block, the new ones start right below it.
                List<long> top = normal.Take(8).Select(n => Number(n.Ad)).ToList();
                bool tiny = Enumerable.Range(1, Math.Max(0, top.Count - 1)).Any(i => top[i] - top[i - 1] >= BigJump && top.Max() - top[i] <= Recent);
                if (tiny) { state.NoBlockUntil = DateTime.Now.AddMinutes(30); }
            }

            return result;
        }

        result.Found = true;
        result.New = normal.Skip(start).Select(n => n.Ad).ToList();
        if (result.New.Count > 0)
        {
            state.StartPage = normal[start].Page;
            state.ReadAt = DateTime.Now;
            Remember();
            state.Newest = Math.Max(state.Newest, result.New.Max(Number));
            if (state.Since == 0) { state.Since = state.Newest; }
        }

        return result;
    }
}

// The list states, kept in lists.json so a restart carries on where the bot stopped.
public class ListStates
{
    const string FileName = "lists.json";
    private readonly Dictionary<string, ListState> states = new Dictionary<string, ListState>();

    public ListStates()
    {
        try
        {
            if (File.Exists(FileName)) { states = JsonSerializer.Deserialize<Dictionary<string, ListState>>(File.ReadAllText(FileName)) ?? states; }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{FileName} couldn't be read, starting fresh: {ex.Message}");
        }
    }

    public ListState Get(string key)
    {
        lock (states)
        {
            if (!states.TryGetValue(key, out ListState state)) { states[key] = state = new ListState(); }
            return state;
        }
    }

    public void Clear() { lock (states) { states.Clear(); } }

    public void Save()
    {
        try { lock (states) { SafeFile.WriteText(FileName, JsonSerializer.Serialize(states)); } }
        catch (Exception ex) { Console.WriteLine($"Couldn't save {FileName}: {ex.Message}"); }
    }
}
