// One search: one line in searches.txt.
//   name;max price;category;skip words;urgent;min=..;query=..;need=..;typical=..
// Only the first two parts are required. The key=value parts are optional and can be in any order.
public class Search
{
    public string Text { get; set; } = "";          // the name, unique. Also what's searched for, unless Query is set
    public int MaxPrice { get; set; }               // a "good deal" price: listings above it are skipped
    public string Category { get; set; } = "";      // "" = all, "322" = a main category, "328" or "2801,2954" = subcategories
    public string[] SkipWords { get; set; } = new string[0];
    public bool Urgent { get; set; }
    public int MinPrice { get; set; }               // below this it's an accessory, a box or a scam
    public string Query { get; set; } = "";         // what's typed into Marktplaats ("" = the name)
    public string Need { get; set; } = "";          // must be in the listing: "a,b" = a or b, "a+b" = a and b (e.g. 240hz+1440p)
    public int Typical { get; set; }                // typical asking price, used until the bot has measured the market itself
    public string[] Exclude { get; set; } = new string[0]; // skip listings whose TITLE has one of these words (e.g. "pro" for the normal PS5)
    public string[] Also { get; set; } = new string[0];    // other spellings to fetch too, e.g. "playstation 5" for "ps5" (also=a|b)
    public int Discount { get; set; } = -1;         // own "% under the usual price" for this search (-1 = the normal setting, 35%)
    public bool NewCpu { get; set; }                // cpu=new: the listing must name a recent laptop CPU (Intel 12th gen+, Ultra, Ryzen 6000+)
    public bool AnyWords { get; set; }              // match=category: being in the category is enough, the search words don't have to be in the listing
    public string Kind { get; set; } = "";          // kind=gpu/pc/cpu/ram/mb/ssd/monitor/console/controller/other: exact product + its own normal price
    public int Priority { get; set; } = 1;          // priority=1 every round, 2 every 3rd round, 3 every 5th round
    public int PingUnder { get; set; }              // ping=300: searches without kind= (laptops) ping only at or under this price (0 = never ping)

    public string SearchText => Query != "" ? Query : Text;

    public string ToLine()
    {
        List<string> parts = new List<string> { Text, MaxPrice.ToString(), Category, string.Join(",", SkipWords), Urgent ? "urgent" : "" };
        if (MinPrice > 0) { parts.Add($"min={MinPrice}"); }
        if (Query != "") { parts.Add($"query={Query}"); }
        if (Need != "") { parts.Add($"need={Need}"); }
        if (Typical > 0) { parts.Add($"typical={Typical}"); }
        if (Exclude.Length > 0) { parts.Add($"exclude={string.Join(",", Exclude)}"); }
        if (Also.Length > 0) { parts.Add($"also={string.Join("|", Also)}"); }
        if (Discount >= 0) { parts.Add($"discount={Discount}"); }
        if (NewCpu) { parts.Add("cpu=new"); }
        if (AnyWords) { parts.Add("match=category"); }
        if (Kind != "") { parts.Add($"kind={Kind}"); }
        if (Priority != 1) { parts.Add($"priority={Priority}"); }
        if (PingUnder > 0) { parts.Add($"ping={PingUnder}"); }

        if (parts.Count == 5)
        {
            while (parts.Count > 2 && parts[^1] == "")
            {
                parts.RemoveAt(parts.Count - 1);
            }
        }

        return string.Join(";", parts);
    }
}

// All searches. Reads and writes searches.txt.
// Slash commands and the watcher loop run at the same time, so everything goes through a lock.
public class SearchList
{
    const string FileName = "searches.txt";

    private readonly Dictionary<string, Search> searches = new Dictionary<string, Search>(StringComparer.OrdinalIgnoreCase);
    private readonly object locker = new object();

    public int Count
    {
        get { lock (locker) { return searches.Count; } }
    }

    public List<Search> Snapshot()
    {
        lock (locker) { return searches.Values.ToList(); }
    }

    public Search Get(string text)
    {
        lock (locker) { return searches.GetValueOrDefault(text); }
    }

    // Reads searches.txt. Returns "" if all is fine, otherwise an error text.
    public string Load()
    {
        if (!File.Exists(FileName))
        {
            File.WriteAllText(FileName,
                "# One search per line: name;max price;category;skip words;urgent;min=..;query=..;need=..;typical=..\n# Example: ps5;500;2954;;;min=200\n");
        }

        int lineNumber = 0;
        foreach (string line in File.ReadAllLines(FileName))
        {
            lineNumber++;
            if (line.Trim() == "" || line.Trim().StartsWith("#"))
            {
                continue;
            }

            string error = Parse(line, out Search search);
            if (error != "")
            {
                return $"Line {lineNumber} in searches.txt is wrong: \"{line}\"\n{error}";
            }

            if (searches.ContainsKey(search.Text))
            {
                return $"Line {lineNumber} in searches.txt: \"{search.Text}\" is in the file twice. Remove one of them.";
            }

            searches.Add(search.Text, search);
        }

        return "";
    }

    private static string[] SplitList(string text)
    {
        return text.ToLower().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static string Parse(string line, out Search search)
    {
        search = new Search();
        string[] parts = line.Split(';');
        if (parts.Length < 2 || parts[0].Trim() == "")
        {
            return "Use: name;max price (for example: ps5;500)";
        }

        search.Text = parts[0].Trim();

        if (!int.TryParse(parts[1].Trim(), out int price) || price < 0)
        {
            return $"\"{parts[1].Trim()}\" is not a valid price. Use whole euros, like 60.";
        }

        search.MaxPrice = price;

        search.Category = parts.Length > 2 ? parts[2].Replace(" ", "") : "";
        if (search.Category != "" && !search.Category.Split(',').All(id => int.TryParse(id, out _)))
        {
            return $"\"{search.Category}\" is not a valid category. Use a number like 322, numbers like 2801,2954, or leave it out.";
        }

        if (parts.Length > 3)
        {
            search.SkipWords = SplitList(parts[3]);
        }

        string urgent = parts.Length > 4 ? parts[4].Trim().ToLower() : "";
        if (urgent != "" && urgent != "urgent")
        {
            return $"\"{urgent}\" is not valid. Use urgent, or leave it out.";
        }

        search.Urgent = urgent == "urgent";

        foreach (string extra in parts.Skip(5))
        {
            if (extra.Trim() == "")
            {
                continue;
            }

            string[] pair = extra.Split('=', 2);
            string key = pair[0].Trim().ToLower();
            string value = pair.Length > 1 ? pair[1].Trim() : "";
            switch (key)
            {
                case "min" when int.TryParse(value, out int min):
                    search.MinPrice = min;
                    break;
                case "typical" when int.TryParse(value, out int typical):
                    search.Typical = typical;
                    break;
                case "query":
                    search.Query = value;
                    break;
                case "need":
                    search.Need = value.ToLower().Replace(" ,", ",").Replace(", ", ",");
                    break;
                case "exclude":
                    search.Exclude = SplitList(value);
                    break;
                case "also":
                    search.Also = value.ToLower().Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    break;
                case "discount" when int.TryParse(value, out int discount) && discount >= 0 && discount < 100:
                    search.Discount = discount;
                    break;
                case "cpu" when value.ToLower() == "new":
                    search.NewCpu = true;
                    break;
                case "match" when value.ToLower() == "category":
                    search.AnyWords = true;
                    break;
                case "kind" when new[] { "gpu", "pc", "cpu", "ram", "mb", "ssd", "monitor", "console", "controller", "other" }.Contains(value.ToLower()):
                    search.Kind = value.ToLower();
                    break;
                case "priority" when int.TryParse(value, out int priority) && priority >= 1 && priority <= 3:
                    search.Priority = priority;
                    break;
                case "ping" when int.TryParse(value, out int pingUnder) && pingUnder >= 0:
                    search.PingUnder = pingUnder;
                    break;
                default:
                    return $"\"{extra.Trim()}\" is not valid. Use min=.., query=.., need=.., exclude=.., also=.., typical=.., discount=.., cpu=new, match=category, kind=.., priority=1-3 or ping=..";
            }
        }

        return "";
    }

    public string Add(Search search)
    {
        lock (locker)
        {
            if (searches.ContainsKey(search.Text))
            {
                return $"⚠️ \"{search.Text}\" is already in your list. Use /remove first to change it.";
            }

            searches.Add(search.Text, search);

            string fileText = File.ReadAllText(FileName);
            if (fileText != "" && !fileText.EndsWith("\n"))
            {
                File.AppendAllText(FileName, "\n");
            }

            File.AppendAllText(FileName, search.ToLine() + "\n");
        }

        return $"✅ Added **{search.Text}** (max €{search.MaxPrice}). Its current listings are skipped, you'll only get new ones.";
    }

    public string Remove(string searchText)
    {
        lock (locker)
        {
            if (!searches.Remove(searchText))
            {
                return $"❌ \"{searchText}\" is not in your list. Use /list to see your searches.";
            }

            List<string> keptLines = new List<string>();
            foreach (string fileLine in File.ReadAllLines(FileName))
            {
                bool isComment = fileLine.Trim().StartsWith("#");
                string lineSearch = fileLine.Split(';')[0].Trim();
                if (!isComment && lineSearch.Equals(searchText, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                keptLines.Add(fileLine);
            }

            SafeFile.WriteLines(FileName, keptLines);
        }

        return $"🗑️ Removed **{searchText}**";
    }
}
