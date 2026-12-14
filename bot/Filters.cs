using System.Text.RegularExpressions;

// Yes/no checks and the deal-sniper signals.
public static class Filters
{
    // ---------- Text matching ----------

    // Different ways sellers write the same thing, so "PlayStation 5", "QHD" and "240 Hz"
    // match searches for "ps5", "1440p" and "240hz".
    private static readonly (Regex Pattern, string Replacement)[] Synonyms =
    {
        (new Regex(@"play\s*station\s*5"), "ps5"),
        (new Regex(@"(\d)\s+hz\b"), "$1hz"),
        (new Regex(@"\b(wqhd|qhd|2560\s*x\s*1440|2k)\b"), "1440p"),
        (new Regex(@"\b(full\s*hd|fhd|1920\s*x\s*1080)\b"), "1080p"),
        (new Regex(@"\b(uhd|3840\s*x\s*2160|4k)\b"), "4k"),
        (new Regex(@"\b2\s*x\s*8\s*gb\b"), "16gb"),
        (new Regex(@"\b2\s*x\s*16\s*gb\b"), "32gb"),
        (new Regex(@"\b2\s*x\s*32\s*gb\b"), "64gb"),
        (new Regex(@"(\d+)\s+gb\b"), "$1gb"),
        (new Regex(@"\bdual\s+sense\b"), "dualsense"),
        (new Regex(@"\b(\d{4})\s*-?\s*ti\b"), "$1ti"),   // "4070 Ti", "4070-Ti" and "4070Ti" all become "4070ti"
    };

    public static string Normalize(string text)
    {
        string result = text.ToLower();
        foreach ((Regex pattern, string replacement) in Synonyms)
        {
            result = pattern.Replace(result, replacement);
        }

        return result;
    }

    private static readonly char[] Separators = { ' ', '.', ',', '!', '?', '\n', '\r', '\t', '(', ')', '/', '-', ':', ';', '"', '\'', '+', '&', '|', '*' };

    // Every search word must be the start of a word in the listing ("monitor" matches "monitoren", "ram" doesn't match "frame").
    // Words with numbers may be anywhere in a word, also with the spaces removed, so "rtx 4070" finds "RTX4070".
    public static bool MatchesSearch(string query, string normalizedText)
    {
        string[] textWords = normalizedText.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        string squashedText = string.Concat(textWords);

        foreach (string searchWord in Normalize(query).Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            bool hasDigit = searchWord.Any(char.IsDigit);
            bool found = textWords.Any(word => word.StartsWith(searchWord) || (hasDigit && word.Any(char.IsDigit) && word.Contains(searchWord)));
            if (!found && hasDigit && squashedText.Contains(searchWord))
            {
                found = true;
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    // The "need" words must be in the listing: "a,b" = a or b, "a+b" = a and b.
    // Example: "240hz,280hz+1440p" = (240hz or 280hz) and 1440p.
    public static bool HasNeededWord(string need, string normalizedText)
    {
        if (need == "")
        {
            return true;
        }

        return need.Split('+', StringSplitOptions.RemoveEmptyEntries).All(group =>
            group.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Any(word => normalizedText.Contains(Normalize(word.Trim()))));
    }

    // ---------- Skips ----------

    // Skipped for every search when it's anywhere in the text: broken items, rentals and box-only ads.
    public static readonly string[] AlwaysSkip =
    {
        "defect", "kapot", "niet werkend", "werkt niet", "voor onderdelen", "for parts",
        "te huur", "verhuur", "lege doos", "alleen doos", "alleen de doos", "only box"
    };

    // Skipped only when the TITLE says it: trade-only ads. ("ruilen mogelijk" or "niet ruilen" in a description is still a sale.)
    public static readonly string[] TitleSkip = { "ruil", "ruilen" };

    // Returns the skip word found in the text, or "" if none. Checked per sentence (split on . , ! ? and new lines).
    // Not a fault: a skip word with "geen / zonder / niet / nooit / niets" in the 3 words right before it
    // ("nooit defect geweest", "geen enkel defect"), or a warranty promise before it ("als er een defect is, vervang ik het").
    // "Defect, geen beeld" or "scherm kapot" still count: there the negation isn't in front of the fault.
    static readonly HashSet<string> Negations = new HashSet<string> { "geen", "zonder", "niet", "nooit", "niets", "no", "not", "never" };
    static readonly string[] WarrantyHints =
    {
        "garantie", "als er een", "als er iets", "als pakket", "als het pakket", "als een pakket", "mocht er", "mocht het", "bij een defect", "bij defect", "in geval van", "indien", "warranty"
    };

    public static string FindBadFault(string text, IEnumerable<string> skipWords)
    {
        string[] pieces = text.ToLower().Split('.', ',', '!', '?', '\n', ';');

        foreach (string piece in pieces)
        {
            foreach (string word in skipWords)
            {
                if (word.Trim() == "")
                {
                    continue;
                }

                for (int at = piece.IndexOf(word); at >= 0; at = piece.IndexOf(word, at + word.Length))
                {
                    string before = piece.Substring(0, at);
                    bool negated = before.Split(new[] { ' ', '-', '(', ':', '/' }, StringSplitOptions.RemoveEmptyEntries)
                        .TakeLast(3).Any(Negations.Contains);
                    bool warranty = WarrantyHints.Any(before.Contains) && !before.Contains("geen garantie") && !before.Contains("zonder garantie");
                    if (!negated && !warranty)
                    {
                        return word.Trim();
                    }
                }
            }
        }

        return "";
    }

    // Faults described without the word "defect": "geeft geen beeld", "gaat niet meer aan", "lichte stickdrift".
    // Not when it's denied earlier in the same part of the sentence ("heeft geen last van stick drift").
    private static readonly Regex Faults = new Regex(
        @"\bgeen (beeld|signaal)\b|\b(gaat|gaan|wil|springt) niet (meer )?aan\b|\bstart(en)? niet( meer)?( op)?\b|\b(doet|doen) het (helaas )?niet( meer)?\b|\bwerken niet\b|\bwerkt soms\b|" +
        @"\bdefekt|\bbroken\b|\bnot working\b|\bdoes(n'?t| not) work\b|\bartefacte?n?\b|\bartifact(s|ing)\b|\b(repaste|reparatie|reballing) (nodig|needed)\b|\bmoet (nog )?(gerepareerd|gemaakt) worden\b|" +
        @"\b(kromme|verbogen|gebogen|bent) pin|\bgebarsten\b|\bbarst in\b|\bvoor (de )?(hobbyist|knutselaar|reparateur)|\bknutselproject\b|\bzonder (gpu )?(core|chip|die)\b|\b(stick|joy-?\s*con)s?\s*-?\s*drift|" +
        @"\balleen (de )?(hdmi|displayport|dp)(-?\s*poort)? werkt\b|\bbeschadig\w*\s+(op|in|aan)\s+(het\s+|de\s+)?(beeld)?scherm|\bscherm\s+(is|heeft)\s+(\w+\s+)?(beschadig|barst)");
    private static readonly Regex ControllerDrift = new Regex(@"\bdrift(s|ing|en|et)?\b");
    private static readonly Regex Denied = new Regex(@"\b(geen|zonder|nooit|niets|niet|nul|no|never|without|anti|weinig)\b");

    public static string FaultIn(string text, bool controller)
    {
        string[] sentences = text.ToLower().Split('.', '!', '?', '\n', ';');
        foreach (string sentence in sentences)
        {
            string[] parts = sentence.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                Match fault = Faults.Match(parts[i]);
                if (!fault.Success && controller) { fault = ControllerDrift.Match(parts[i]); }
                if (!fault.Success) { continue; }

                string before = parts[i].Substring(0, fault.Index);
                // "geen krassen, stickdrift of schade": the list started with "geen".
                bool listed = fault.Value.Contains("drift") && before.Trim() == "" && i > 0 && Denied.IsMatch(parts[i - 1]);
                bool warranty = WarrantyHints.Any(before.Contains) && !before.Contains("geen garantie");
                bool promise = Regex.IsMatch(before, @"\bals (het|hij|ze|er|iets|dit|deze|de|een|pakket)\b|\b(mocht|indien|if)\b"); // not "als nieuw"
                // "geen last van stickdrift" is denied, "zonder doos en heeft stickdrift" isn't.
                Match no = Denied.Matches(before).LastOrDefault();
                bool denied = no != null && !Regex.IsMatch(before.Substring(no.Index + no.Length), @"\b(heeft|hebben|maar|wel|geeft|is|zijn|helaas)\b");
                if (!denied && !listed && !warranty && !promise) { return fault.Value.Trim(); }
            }
        }

        return "";
    }

    // "Vanaf €50": the price is for the cheapest of several items, not for this one.
    public static bool IsFromPrice(string title)
    {
        return Regex.IsMatch(title.ToLower(), @"\b(vanaf|v\.?a\.?)\s*(€|eur)?\s*\d");
    }

    // Wanted, buying and repair-service ads.
    public static bool IsNotForSale(string title)
    {
        string lowerTitle = title.ToLower();
        string[] notForSale =
        {
            "gezocht", "gevraagd", "op zoek naar", "wanted", "looking for", "wtb", // wanted ads
            "reparatie", "repair", "inkoop",                                       // repair services, buyers
            "verkocht", "gereserveerd"                                             // already gone
        };
        return notForSale.Any(lowerTitle.Contains);
    }

    // The first of these whole words found in the title, or "" (e.g. "pro" in "PlayStation 5 Pro", not in "product").
    public static string TitleWord(string title, string[] words)
    {
        if (words.Length == 0)
        {
            return "";
        }

        string[] titleWords = Normalize(title).Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        return words.FirstOrDefault(word => titleWords.Contains(Normalize(word))) ?? "";
    }

    // GPU model numbers like 4060, 4070, 5080 (also inside "RTX4070Ti").
    private static readonly Regex GpuModel = new Regex(@"(?<!\d)([345]0[5-9]0)(?!\d)");

    // True when the title names a GPU model, but not the one this search is for.
    // ("Gaming PC RTX 4070" whose description mentions a 5070 is not an "rtx 5070" find.)
    public static bool TitleNamesOtherGpu(string query, string title)
    {
        HashSet<string> wanted = GpuModel.Matches(query.ToLower()).Select(m => m.Groups[1].Value).ToHashSet();
        if (wanted.Count == 0)
        {
            return false;
        }

        List<string> inTitle = GpuModel.Matches(title.ToLower()).Select(m => m.Groups[1].Value).ToList();
        return inTitle.Count > 0 && !inTitle.Any(wanted.Contains);
    }

    // A recent laptop CPU: Intel i5/i7/i9 12th-14th gen (i5-1235U, i7 13700H, "13th gen"), Core Ultra 5/7/9, Core 5/7 120U-150U,
    // Ryzen 5/7/9 6000 and newer (not the old 7x20 chips) and Ryzen AI. Old chips like "i7 11e gen" or "i5 8th" don't count.
    // Business models that always have one, also when the seller only writes "i5": HP ProBook/EliteBook 450 G9 and newer (Intel models
    // end in 0, the AMD ones in 5) and Dell Latitude 5430, 5530, 7440 and newer.
    private static readonly Regex NewLaptopCpu = new Regex(
        @"\bi[579]\s*-?\s*1[2-4]\d{2,3}[a-z]{0,2}\b|\b1[2-4](th|e)?\s*-?\s*gen|\bultra\s*[579]\b|\bcore\s*[57]\s*-?\s*1[2-5]0[a-z]{0,2}\b" +
        @"|\bryzen\s*[579]\s*(pro\s*)?(?!7\d20)[6-9]\d{3}[a-z]{0,2}\b|\bryzen\s*ai\b" +
        @"|\b(probook|elitebook)\s*(x360\s*)?\d{2,3}0\s*-?\s*g(9|1[01])\b|\blatitude\s*[57][3-6][345]0\b");

    public static bool HasNewCpu(string normalizedText)
    {
        return NewLaptopCpu.IsMatch(normalizedText);
    }

    // Quiet hours, for example from 23 until 7.
    public static bool IsNight(int fromHour, int untilHour)
    {
        int hour = DateTime.Now.Hour;
        if (fromHour == untilHour)
        {
            return false;
        }

        if (fromHour < untilHour)
        {
            return hour >= fromHour && hour < untilHour;
        }

        return hour >= fromHour || hour < untilHour;
    }

    // ---------- Deal signals ----------

    static readonly string[] MotivatedWords =
    {
        "moet weg", "moet snel weg", "snel weg", "z.s.m", "zsm", "spoed", "verhuis", "emigr", "opruim",
        "snelle beslisser", "eerste die", "vandaag ophalen", "weg is weg", "weg = weg", "geen tijd", "prijs verlaagd", "nu voor"
    };

    static readonly string[] NegotiableWords = { "bieden", "n.o.t.k", "notk", "onderhandel", "redelijk bod", "bod mag", "doe een bod" };

    static readonly string[] ScamWords =
    {
        "whatsapp", "tikkie vooraf", "vooruit betal", "vooruitbetal", "eerst betalen", "eerst overmaken", "betaalverzoek vooraf",
        "geen ophalen", "alleen verzenden", "only shipping", "@gmail", "@hotmail", "@outlook", "western union", "friends and family",
        "vrienden en familie", "mail me", "stuur een mail",
        // from the GitHub huge-changes branch
        "tikkie vooruit", "vooraf betalen", "overschrijven vooraf", "alleen overschrijven", "geen kopersbescherming",
        "buiten marktplaats", "stuur een whatsapp", "via whatsapp", "mail mij op", "giftcard", "cadeaukaart"
    };

    // ---------- From the GitHub huge-changes branch (rewritten for this bot) ----------

    private static readonly Regex[] AskingPricePatterns =
    {
        new Regex(@"\b(?:vraagprijs|richtprijs|minimaal|mag weg voor|vaste prijs)\s*:?\s*€?\s*(\d{1,3}(?:\.\d{3})+|\d{2,5})(?!\d)", RegexOptions.IgnoreCase),
        new Regex(@"€\s*(\d{1,3}(?:\.\d{3})+|\d{2,5})(?!\d)"),
        new Regex(@"(?<![\d.,])(\d{1,3}(?:\.\d{3})+|\d{2,5})(?!\d)\s*(?:euro|eur)\b", RegexOptions.IgnoreCase)
    };

    private static readonly string[] RetailPriceWords = { "nieuwprijs", "winkelprijs", "kost nieuw", "nieuw kost", "adviesprijs", "nieuwwaarde", "betaald", "gekocht voor", "gekocht", "aanschaf", "aankoop", "origineel", "toen", "nieuw voor", "los ", "alleen al", "waarde" };

    // An asking price written in the description ("vraagprijs €450", "450 euro"), ignoring the shop price ("nieuwprijs €900").
    // Catches bait listings that show €1 or €50 but want much more. 0 = none found.
    public static double MentionedPrice(string description)
    {
        string lower = (description ?? "").ToLower();
        foreach (Regex pattern in AskingPricePatterns)
        {
            foreach (Match match in pattern.Matches(lower))
            {
                string before = lower.Substring(Math.Max(0, match.Index - 28), Math.Min(28, match.Index));
                int clause = before.LastIndexOfAny(new[] { '.', '!', '?', '\n', ';' });
                if (clause >= 0) { before = before.Substring(clause + 1); }
                if (RetailPriceWords.Any(before.Contains)) { continue; }

                if (int.TryParse(match.Groups[1].Value.Replace(".", ""), out int euros) && euros >= 5 && euros <= 50000)
                {
                    return euros;
                }
            }
        }

        return 0;
    }

    // Shops and refurbishers: prices like €99.95, a website, a business name or business words. 2+ points = probably a business.
    public static int BusinessScore(Listing ad)
    {
        int score = 0;
        if (ad.Price > 0 && Math.Round(ad.Price * 100) % 100 != 0) { score++; }
        string text = (ad.Title + " " + ad.Description).ToLower();
        if (Regex.IsMatch(text, @"www\.|https?://|\.nl/|\.com/")) { score++; }
        string name = ad.SellerName.ToLower();
        if (Regex.IsMatch(name, @"\bb\.?v\.?\b|shop|store|computers|trading|outlet|refurb|\.nl|\.com|\|")) { score++; }
        if (new[] { "factuur", "btw", "kvk", "webshop", "showroom", "op voorraad", "maanden garantie", "jaar garantie", "inruil mogelijk" }.Any(text.Contains)) { score++; }
        if (ad.SellerType != "" && ad.SellerType != "CONSUMER") { score++; }
        return score;
    }

    private static readonly string[] AccessoryWords = { "kabel", "adapter", "oplader", "beugel", "houder", "hoes", "hoesje", "accessoires", "backplate", "riser", "waterblock", "koelblok" };
    private static readonly Regex IncludedBefore = new Regex(@"\b(?:met|incl|inclusief|inc|plus|en|with|and)\b|[+&]");

    // An accessory listing ("RTX 4070 beugel", "PS5 hoes"), but not a bundle ("PS5 met hoes") or "zonder oplader". "" = not an accessory.
    public static string AccessoryWord(string title)
    {
        string lower = (title ?? "").ToLower();
        foreach (string word in AccessoryWords)
        {
            int index = lower.IndexOf(word, StringComparison.Ordinal);
            if (index < 0) { continue; }
            string before = lower.Substring(0, index);
            if (IncludedBefore.IsMatch(before) || before.Contains("geen") || before.Contains("zonder")) { continue; }
            return word;
        }

        return "";
    }

    // Brand new or still sealed? Those cost more, so they don't count for the normal USED price (see MarketHistory.Remember).
    // The seller's own words win over the condition they picked: "Nieuw" with "zo goed als nieuw" in the title is a used one.
    private static readonly Regex SealedWords = new Regex(
        @"(?<!\b(niet|not|geen) )\b(sealed|geseald|ongeopende?|fabrieksnieuwe?|splinternieuwe?|gloednieuwe?|bnib|nieuw in (de )?(doos|verpakking|seal)|brand ?new)\b");
    private static readonly Regex UsedWords = new Regex(
        @"\b(zo ?goed als nieuw|als nieuw|z\.?g\.?a\.?n\b|nieuwstaat|tweedehands|refurbished|gerefurbished)|(?<!\b(niet|nooit|never|not) )\b(gebruikte?|used)\b");
    private static readonly Regex BarelyUsed = new Regex(
        @"\b(\d+|een|één|paar|enkele|kort|weinig|licht|amper|nauwelijks|zelden|maand(en)?|jaar) ?(x|keer|maal|uur)? gebruikt\b");

    public static bool IsBrandNew(Listing ad)
    {
        string title = ad.Title.ToLower(), text = ad.Description.ToLower();
        if (UsedWords.IsMatch(title) || ad.Condition is "Gebruikt" or "Refurbished" or "Niet werkend")
        {
            return false;
        }

        return SealedWords.IsMatch(title) || (ad.Condition == "Nieuw" && !BarelyUsed.IsMatch(text));
    }

    public static bool IsMotivated(string lowerText)
    {
        return MotivatedWords.Any(lowerText.Contains);
    }

    public static bool IsNegotiable(Listing ad, string lowerText)
    {
        return ad.PriceType == "MIN_BID" || ad.PriceType == "FAST_BID" || NegotiableWords.Any(lowerText.Contains);
    }

    // The price we can compare: a fixed price, or the asking price of a bid listing. 0 = unknown.
    public static double KnownPrice(Listing ad)
    {
        if (ad.PriceType == "FIXED" || ad.PriceType == "MIN_BID")
        {
            return ad.Price;
        }

        return 0;
    }

    // Scam warning signs, each with points. 3 or more points = skipped, 1-2 = posted with a warning.
    public static List<(string Reason, int Points)> ScamSigns(Listing ad, string lowerText, double typical)
    {
        List<(string, int)> signs = new List<(string, int)>();
        double price = KnownPrice(ad);

        // (Not for bid listings: the asking price is only a starting point there.)
        if (price > 0 && typical > 0 && price < typical * 0.4 && ad.PriceType == "FIXED")
        {
            signs.Add(("too cheap to be true (under 40% of market)", 2));
        }

        // A young account (under 1 year) without reviews is one sign, not two: most of those are just new sellers.
        // A young account WITH reviews is no sign at all.
        if (ad.SellerYears == 0 && ad.ReviewCount <= 0)
        {
            signs.Add(("account under 1 year, no reviews", 1));
        }

        // Reposts: the same item from another account is a classic scam pattern.
        // The same seller relisting is normal, unless the account is brand new.
        if (ad.RepostFirstSeen != DateTime.MinValue)
        {
            if (ad.RepostOtherAccount)
            {
                signs.Add(($"same item posted on {ad.RepostFirstSeen:d MMM} from another account", 2));
            }
            else if (ad.SellerYears == 0)
            {
                signs.Add(("relisted from an account under 1 year", 1));
            }
        }

        if (ad.ReviewCount >= 3 && ad.ReviewScore > 0 && ad.ReviewScore < 3.5)
        {
            signs.Add(($"bad reviews (⭐ {ad.ReviewScore:0.0})", 2));
        }

        if (ad.PhotoCount <= 1)
        {
            signs.Add((ad.PhotoCount == 0 ? "no photos" : "only 1 photo", 1));
        }

        string scamWord = ScamWords.FirstOrDefault(lowerText.Contains);
        if (scamWord != null)
        {
            signs.Add(($"says \"{scamWord}\"", 2));
        }

        if (ad.Condition == "Nieuw" && price > 0 && typical > 0 && price < typical * 0.6)
        {
            signs.Add(("\"new\" at a very low price", 1));
        }

        // Photo fingerprint: the same photo was used before.
        if (ad.PhotoFirstSeen != DateTime.MinValue)
        {
            if (ad.PhotoOtherAccount) { signs.Add(($"same photo used on {ad.PhotoFirstSeen:d MMM} by another account", 2)); }
            else if (ad.SellerYears == 0) { signs.Add(("photo reused from an account under 1 year", 1)); }
        }

        // The text asks for more than the listed price ("€50" in the price box, "vraagprijs €450" in the text).
        if (ad.MentionedPrice > 0)
        {
            signs.Add(($"the text asks €{ad.MentionedPrice:0}, not €{ad.Price:0}", 1));
        }

        // The listing page didn't open, also not after a few tries: only the short search text was checked.
        if (ad.PageFailed) { signs.Add(("couldn't open the listing page, read it yourself first", 1)); }

        // The AI check (if on) thinks it's broken, only a box or another product.
        if (ad.AiProblem != "") { signs.Add(($"AI: {ad.AiProblem}", 3)); }

        // The AI check (if on) found scam signs.
        if (ad.AiScamRisk == "medium") { signs.Add(("AI: some scam signs" + (ad.AiReason != "" ? $" ({ad.AiReason})" : ""), 1)); }
        if (ad.AiScamRisk == "high") { signs.Add(("AI: strong scam signs" + (ad.AiReason != "" ? $" ({ad.AiReason})" : ""), 3)); }

        return signs;
    }
}
