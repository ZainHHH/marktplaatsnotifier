using System.Text.RegularExpressions;

// One exact product the bot knows, like "RTX 4070 Ti Super" or "DDR5 32GB 6000+".
public class Product
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";      // gpu, pc, cpu, ram, mb, ssd, monitor, console, controller, other
    public double Researched { get; set; }      // normal used price from the Marktplaats research (0 = not enough listings)
    public int ResearchCount { get; set; }      // how many listings that research price comes from
    public double ShopPrice { get; set; }       // cheapest price NEW in a Dutch shop (0 = unknown or not sold new anymore)

    // A used one is never worth more than 90% of a new one: Marktplaats asking prices (bundles, dreamers) can be higher.
    public double UsedCap => ShopPrice > 0 ? Math.Round(ShopPrice * 0.9) : 0;
}

// The product list (products.txt): every product with its researched normal used price.
// Line format: kind;name;normal price;listings;shop price   (0 = unknown, the bot then waits for its own measurements;
// the shop price is optional: the cheapest new price, used to cap the normal used price at 90% of it)
public static class Catalog
{
    const string FileName = "products.txt";
    private static readonly Dictionary<string, Product> products = new Dictionary<string, Product>(StringComparer.OrdinalIgnoreCase);

    public static int Count => products.Count;

    public static string Load()
    {
        products.Clear();
        if (!File.Exists(FileName))
        {
            return "products.txt is missing.";
        }

        int lineNumber = 0;
        foreach (string line in File.ReadAllLines(FileName))
        {
            lineNumber++;
            if (line.Trim() == "" || line.TrimStart().StartsWith("#"))
            {
                continue;
            }

            string[] parts = line.Split(';');
            if (parts.Length < 3 || !double.TryParse(parts[2].Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double price))
            {
                return $"Line {lineNumber} in products.txt is wrong: \"{line}\" (use kind;name;price;listings)";
            }

            int.TryParse(parts.Length > 3 ? parts[3].Trim() : "0", out int count);
            double.TryParse(parts.Length > 4 ? parts[4].Trim() : "0", System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double shop);
            Product product = new Product
            {
                Kind = parts[0].Trim().ToLower(), Name = parts[1].Trim(), Researched = price, ResearchCount = count, ShopPrice = shop
            };
            products[product.Name] = product;
        }

        return "";
    }

    public static Product Get(string name)
    {
        return name != null && products.TryGetValue(name, out Product product) ? product : null;
    }

    public static IEnumerable<Product> All()
    {
        return products.Values;
    }

    public static IEnumerable<Product> OfKind(string kind)
    {
        return products.Values.Where(p => p.Kind == kind);
    }
}

// Works out the exact product from a listing's title (and description where needed).
// Returns null when it can't be sure: then the listing is skipped instead of guessed.
public static class Identifier
{
    // Same spellings, written one way: "4070Ti" -> "4070 ti", "RX6800XT" -> "rx 6800 xt", "PlayStation 5" -> "ps5", "2 TB" -> "2tb".
    public static string Norm(string text)
    {
        string t = (text ?? "").ToLower();
        t = Regex.Replace(t, @"\brx\s*-?\s*(\d)", "rx $1");
        t = Regex.Replace(t, @"(\d{4})\s*-?\s*ti\b", "$1 ti");
        t = Regex.Replace(t, @"(\d{4})\s*-?\s*(xtx|xt|gre)\b", "$1 $2");
        t = Regex.Replace(t, @"(\d{4})\s*-?\s*super\b", "$1 super");
        t = Regex.Replace(t, @"play\s*station\s*®?\s*5", "ps5");
        t = Regex.Replace(t, @"(\d)\s+gb\b", "$1gb");
        t = Regex.Replace(t, @"(\d)\s+tb\b", "$1tb");
        t = Regex.Replace(t, @"(\d)\s+hz\b", "$1hz");
        t = Regex.Replace(t, @"\b(wqhd|qhd|2560\s*x\s*1440|2k)\b", "1440p");
        t = Regex.Replace(t, @"\b(full\s*hd|fhd|1920\s*x\s*1080)\b", "1080p");
        t = Regex.Replace(t, @"\b(uhd|3840\s*x\s*2160|4k)\b", "4k");
        return t;
    }

    private static readonly Regex Nvidia = new Regex(@"(?<!\d)(30[789]0|40[6-9]0|50[6-9]0)(\s*(ti\s*super|super|ti))?(?!\d)");
    private static readonly Regex Amd = new Regex(@"(?<!\d)(6[6-9][05]0|7[6-9]00|90[67]0)(\s*(xtx|xt|gre))?(?!\d)");
    private static readonly Regex AmdBrand = new Regex(@"\b(rx|radeon)\b");

    // Intel 12th-14th gen, Core Ultra 200, Ryzen 7000/8000/9000 or the AM4 gaming X3Ds (5800X3D / 5700X3D): a modern gaming PC.
    private static readonly Regex ModernCpu = new Regex(
        @"\bi[579]\s*-?\s*1[2-4]\d{3}|\b1[2-4](th|e)\s*gen|ultra\s*[579]\s*-?\s*2\d{2}|ryzen\s*[579]\s*[789]\d{3}|\b[789][5-9]00x3d\b|\b9[89]50x3d\b|\b5[78]00\s*x3d\b");

    // The one graphics card named in a title, like "RTX 4070 Ti Super" or "RX 7900 XTX". Two different cards = unsure = "".
    // Workstation cards (Quadro, RTX A4000, RTX 6000 Ada...) and bundles of several cards ("8x ...") are never a gaming card,
    // even when the title compares them to one ("Quadro RTX 6000 (rtx 3090*)").
    private static readonly Regex ProOrBundle = new Regex(
        @"\bquadro\b|\btesla\b|\brtx\s*a\d{4}|\ba[2456]000\b|\brtx\s*pro\b|\brtx\s*[4-6]000\b(?!\s*serie)|\bada\b|^\s*\d+\s*x\s|\b\d+\s*(stuks|x)\s*(nvidia|rtx|gtx|rx|radeon)");
    // Any NVIDIA gaming card number, old ones too (to spot a second card, like "RTX 3060 Ti / 3080"). Not "1080p".
    private static readonly Regex AnyNvidia = new Regex(@"(?<!\d)(1[0-6][5-8]0|20[5-8]0|30[5-9]0|40[5-9]0|50[5-9]0)(\s*(ti\s*super|super|ti))?(?![\dp])");
    // AMD with "rx" or "radeon" right in front, so a Ryzen 7 7700 CPU in a PC title isn't read as an RX 7700.
    private static readonly Regex AmdNamed = new Regex(@"\b(?:rx|radeon)\s*(?:rx\s*)?(6[6-9][05]0|7[6-9]00|90[67]0)(\s*(xtx|xt|gre))?(?!\d)");

    public static string GpuIn(string normTitle)
    {
        if (ProOrBundle.IsMatch(normTitle))
        {
            return "";
        }

        if (AnyNvidia.Matches(normTitle).Select(m => m.Groups[1].Value + Regex.Replace(m.Groups[3].Value, @"\s+", "")).Distinct().Count() > 1)
        {
            return ""; // two different cards named: unsure
        }

        List<string> nv = Nvidia.Matches(normTitle).Select(m =>
        {
            string suffix = Regex.Replace(m.Groups[3].Value, @"\s+", " ");
            suffix = suffix switch { "ti super" => " Ti Super", "super" => " Super", "ti" => " Ti", _ => "" };
            return "RTX " + m.Groups[1].Value + suffix;
        }).Distinct().ToList();
        if (nv.Count == 1)
        {
            return nv[0];
        }

        if (nv.Count == 0 && AmdBrand.IsMatch(normTitle))
        {
            List<string> amd = AmdNamed.Matches(normTitle).Select(m => ("RX " + m.Groups[1].Value + " " + m.Groups[3].Value.ToUpper()).Trim()).Distinct().ToList();
            if (amd.Count == 0 && !normTitle.Contains("ryzen"))
            {
                // "Sapphire Radeon Pulse 7800 XT": the brand isn't right in front of the number
                amd = Amd.Matches(normTitle).Select(m => ("RX " + m.Groups[1].Value + " " + m.Groups[3].Value.ToUpper()).Trim()).Distinct().ToList();
            }

            if (amd.Count == 1)
            {
                return amd[0];
            }
        }

        return "";
    }

    private static string Known(string name)
    {
        return Catalog.Get(name) != null ? name : null;
    }

    // The CPU named in a (normalised) text, as a product name like "Ryzen 7800X3D" or "i5-12400 /F". "" if none known.
    public static string CpuIn(string normText)
    {
        return Known(Cpu(normText)) ?? "";
    }

    // Any CPU named (old or new), to tell "no CPU mentioned yet" apart from "an old CPU".
    private static readonly Regex AnyCpu = new Regex(
        @"\bi[3579]\s*-?\s*\d{4,5}|ryzen\s*[3579]\s*\d{4}|\br[3579]\s*-?\s*\d{4}|\b\d{4}x3d\b|core\s*ultra|\b([4-9]|1[0-4])(th|e)\s*gen|\bxeon\b|threadripper");

    // kind = the search's kind=, category = the listing's subcategory.
    // strict = false (judging): a PC whose short search-result text doesn't name a CPU yet still gets its full listing read;
    // the full text must then name a modern CPU. strict = true (price memory): only PCs with a modern CPU in view.
    public static string Identify(string kind, Listing ad, bool strict = false)
    {
        string t = Norm(ad.Title);
        string full = Norm(ad.Title + " " + ad.Description);
        int.TryParse(ad.CategoryId, out int cat);

        switch (kind)
        {
            case "gpu":
            {
                if (cat != 353) { return null; }
                if (NotTheCardItself.IsMatch(t)) { return null; }
                string gpu = GpuIn(t);
                return gpu == "" ? null : CardVersion(gpu, t, full, ad.HasFullDescription, strict);
            }
            case "pc":
            {
                // Not a laptop, and not a shop listing several PCs ("Game PC's €450-€1150").
                if (cat != 328 || Regex.IsMatch(t, @"laptop|notebook|\bpc'?s\b|€\s*\d+\s*-\s*€?\s*\d+")) { return null; }
                if (Regex.IsMatch(full, @"\b(zonder|geen|excl\w*|without|no)\s+(een\s+)?(gpu|videokaart|grafische kaart|graphics card)\b(?!\s*nodig)|\bbarebone\b")) { return null; }
                // "Dell OptiPlex 3080" is an office PC's model number, not an RTX 3080.
                string gpu = GpuIn(Regex.Replace(t, @"\b(optiplex|precision|latitude|vostro|inspiron)\s*(tower|sff|micro|mt|xe)?\s*\d{4}", " "));
                if (gpu == "") { return null; }
                bool modern = ModernCpu.IsMatch(full);
                bool mustShowCpu = strict || ad.HasFullDescription || AnyCpu.IsMatch(full); // an old CPU named = not modern
                if (!modern && mustShowCpu) { return null; }
                return Known("PC with " + gpu);
            }
            case "cpu":
                // Not a bundle with a motherboard, a cooler or a mounting tool.
                return cat == 343 && !Regex.IsMatch(t, @"moederbord|motherboard|bundel|bundle|combo|\b([zb][678][69]0m?|[abx][68][257]0[em]?|b840|x870e?)\b|laptop|contact\s*frame") &&
                       !Regex.IsMatch(Head(t), @"koeler|cooler|koeling|heatsink") ? Known(Cpu(t)) : null;
            case "ram":
                return cat == 331 ? Ram(t, full, ad.HasFullDescription) : null;
            case "mb":
                return cat == 335 ? Known(Motherboard(t, full)) : null;
            case "ssd":
                return cat == 333 ? Ssd(t, full) : null;
            case "monitor":
                return cat == 336 ? Known(Monitor(t, full)) : null;
            case "console":
                return Known(ConsoleName(cat, t, full));
            case "controller":
                return Known(Controller(cat, t, full));
            case "other":
                return Known(Other(cat, t));
        }

        return null;
    }

    // The part of a title that says what's for sale: "Switch 2 met dock en 3 games" -> "switch 2 ".
    private static readonly Regex Extras = new Regex(@"\b(met|incl\w*|inc|plus|en|with|and|zonder|excl\w*|w/)(?![a-z])|[+&]");
    private static string Head(string t)
    {
        Match extra = Extras.Match(t);
        return extra.Success && extra.Index > 0 ? t.Substring(0, extra.Index) : t;
    }

    // A box, a loose cooler, or a card without its chip (a known scam with the RTX 4090): never the card itself.
    private static readonly Regex NotTheCardItself = new Regex(
        @"^\W*(losse |originele |lege )*(doos|box|verpakking|koeler|cooler|heatsink|fans?|ventilator(en)?|shroud)\b|\b(doos|box|koeler|cooler|heatsink|shroud|fans?|ventilator(en)?)\s+(van|voor|for|of)\b|" +
        @"\b(cooler|box|doos|koeler)\s+only\b|\b(zonder|geen|without|no)\s+(gpu|core|chip|die|geheugen|vram|memory)\b");

    // These cards exist with 8GB and 16GB, and the 8GB one sells for far less (12 Dec 2026: RX 9060 XT ~€350 / ~€610).
    // The 8GB version is its own product ("RX 9060 XT 8GB"). Memory not named anywhere in the full text = counted as 8GB.
    private static readonly HashSet<string> TwoMemorySizes = new HashSet<string> { "RTX 4060 Ti", "RTX 5060 Ti", "RX 9060 XT" };

    private static string CardVersion(string gpu, string t, string full, bool complete, bool strict)
    {
        if (!TwoMemorySizes.Contains(gpu)) { return Known(gpu); }
        foreach (string text in new[] { t, full })
        {
            List<string> sizes = Regex.Matches(text, @"(?<!\d)(8|16)\s*-?\s*g(b|ddr\d?)?\b").Select(m => m.Groups[1].Value).Distinct().ToList();
            if (sizes.Count == 2) { return null; } // both named: unsure
            if (sizes.Count == 1) { return Known(sizes[0] == "8" ? gpu + " 8GB" : gpu); }
        }

        if (complete) { return Known(gpu + " 8GB"); }
        return strict ? null : Known(gpu); // the full listing is read first, then decided
    }

    private static string Cpu(string t)
    {
        // Other 4-digit numbers aren't a Ryzen: "RX 7900 XTX" (card), "8000MHz" (memory), "7000MB/s" (SSD).
        t = Regex.Replace(t, @"\b(rx|radeon)\s*(rx\s*)?\d{4}(\s*(xtx|xt|gre))?\b|\b\d{4}\s*(mhz|mt/?s?|mb/?s?)\b|\bddr5\s*-?\s*\d{4}\b", " ");
        Match intel = Regex.Match(t, @"\bi([579])\s*-?\s*(1[234])(\d{3})(kf|k|f)?\b");
        if (intel.Success)
        {
            string suffix = intel.Groups[4].Value.StartsWith("k") ? "K/KF" : "/F";
            return $"i{intel.Groups[1].Value}-{intel.Groups[2].Value}{intel.Groups[3].Value} {suffix}";
        }

        Match ultra = Regex.Match(t, @"ultra\s*([579])\s*-?\s*(2\d{2})(kf|k|f)?\b");
        if (ultra.Success)
        {
            string suffix = ultra.Groups[3].Value.StartsWith("k") ? "K" : ultra.Groups[3].Value.ToUpper();
            return $"Core Ultra {ultra.Groups[1].Value} {ultra.Groups[2].Value}{suffix}";
        }

        if (Regex.IsMatch(t, @"\b(ryzen|r[579])\b") || t.Contains("x3d"))
        {
            // Ryzen 7000/8000/9000, plus the 5800X3D / 5700X3D (other Ryzen 5000 chips aren't in products.txt, so they're skipped).
            Match ryzen = Regex.Match(t, @"(?<!\d)([5789]\d{3})\s*(x3d|x|f|g)?\b");
            if (ryzen.Success)
            {
                return "Ryzen " + ryzen.Groups[1].Value + ryzen.Groups[2].Value.ToUpper();
            }
        }

        return "";
    }

    private static readonly Regex NotDesktopRam = new Regex(@"sodimm|so-dimm|laptop|notebook|\bservers?\b|servergeheugen|server\s*(ram|memory)|\becc\b|rdimm|registered|macbook|(fury|hyperx)\s*impact");
    // 2133/2400/2666 sells for much less than 3200. Also as a module code: HX424..., PC4-21300.
    private static readonly Regex SlowDdr4 = new Regex(@"(?<!\d)(2133|2400|2666|2667|2800)(?!\d)|\b(hx4|kf4|kvr)2[1-6]|pc4\s*-?\s*(17000|19200|21300|21333)");

    private static string Ram(string t, string full, bool complete)
    {
        // "4x 16GB, €40 per stuk": the price is for one module, not for the set.
        // "Not for laptops" in the description of a desktop kit doesn't make it laptop memory.
        bool desktop = Regex.IsMatch(full, @"desktop|\budimm|\brgb\b|vengeance|trident|ripjaws|dominator|fury\s*(beast|renegade)") && !Regex.IsMatch(full, @"so-?dimm");
        if (NotDesktopRam.IsMatch(desktop ? Regex.Replace(full.Substring(Math.Min(t.Length, full.Length)), "laptops?|notebooks?|macbooks?", " ") + " " + t : full) || Regex.IsMatch(full, @"per\s*(stuk|module|reep|reepje|latje)\b|/\s*stuk|\bp/?st\b|stuksprijs"))
        {
            return null;
        }

        bool ddr5 = full.Contains("ddr5"), ddr4 = full.Contains("ddr4");
        if (ddr5 == ddr4)
        {
            return null; // neither, or both named: unsure
        }

        int size = 0;
        Match kit = Regex.Match(t, @"(\d)\s*x\s*(8|16|24|32|48|64)\s*gb");
        Match total = Regex.Match(t, @"\b(16|32|48|64|96|128)gb\b");
        if (kit.Success) { size = int.Parse(kit.Groups[1].Value) * int.Parse(kit.Groups[2].Value); }
        else if (total.Success) { size = int.Parse(total.Groups[1].Value); }
        if (size < 16)
        {
            return null;
        }

        int speed = 0;
        Match mhz = Regex.Match(full, @"(?<!\d)(2[46]\d\d|3[0-9]\d\d|4[0-9]\d\d|5[0-9]\d\d|6[0-9]\d\d|7[0-9]\d\d|8[0-9]\d\d)\s*(mhz|mt|cl|\s|$)");
        if (mhz.Success) { speed = int.Parse(mhz.Groups[1].Value); }

        // DDR4 slower than 3000, or no speed anywhere in the full text (mostly 2400/2666 from office PCs): not priced as 3200.
        if (ddr4 && ((speed < 3000 && SlowDdr4.IsMatch(full)) || (complete && speed == 0)))
        {
            return null;
        }

        string name;
        if (ddr4)
        {
            name = $"DDR4 {size}GB {(speed >= 3600 ? "3600+" : "3200")}";   // unknown speed = the cheaper group, never a fake steal
        }
        else
        {
            name = $"DDR5 {size}GB {(speed >= 6000 ? "6000+" : "4800-5600")}";
            if (speed >= 6000 && Regex.IsMatch(full, @"\bcl\s*-?\s*30\b") && Catalog.Get(name + " CL30") != null)
            {
                name += " CL30";
            }
        }

        return Known(name);
    }

    private static string Motherboard(string t, string full)
    {
        // Bundles (board + CPU / RAM) are priced differently: skip them.
        if (Regex.IsMatch(t, @"\b(pc|computer|bundel|bundle|combo|set|kit|cpu|processor)\b|\+|\bi[579]\s*-?\s*1\d{3}|ryzen\s*[579]\s*\d{4}|\b[579]\d00x"))
        {
            return "";
        }

        Match chip = Regex.Match(t, @"\b(b660|b760|z690|z790|b860|z890|a620|b650e?|x670e?|b850|x870e?)\b");
        if (!chip.Success)
        {
            return "";
        }

        string name = chip.Groups[1].Value.ToUpper();
        if (Regex.IsMatch(name, "^(B660|B760|Z690|Z790)$"))
        {
            name += full.Contains("ddr4") ? " DDR4" : " DDR5";
        }

        return name;
    }

    private static string Ssd(string t, string full)
    {
        t = Regex.Replace(t, @"\bpc\s+(?=sn\d)", ""); // "WD PC SN730" is a model name, not a PC
        // The title says what it is. The description may say "ideal for laptop or PC", "not SATA" or "incl. USB enclosure".
        if (!Regex.IsMatch(full, @"nvme|m\.2|m2 |\b(sn[578]\d0x?|sn7100|sn8100|9[789]0 pro|970 evo|kc3000|nm790|t[57]00|t705|p[35] plus|nv[123])\b") ||
            Regex.IsMatch(t, @"sata|extern|portable|behuizing|enclosure|\bt[579]\b|usb|laptop|notebook|\bpc\b|computer|steam deck|macbook") ||
            (Regex.IsMatch(full, @"\bsata\b") && !full.Contains("nvme")) || Regex.IsMatch(full, @"externe (ssd|harde|schijf)|portable ssd"))
        {
            return null;
        }

        // Two sizes in the title ("1TB / 2TB", "3TB: 1TB + 2TB"): not clear what the price is for.
        if (Regex.Matches(t, @"\b(\d{1,2}tb|250gb|256gb|500gb|512gb)\b").Select(m => m.Value).Distinct().Count() > 1)
        {
            return null;
        }

        Match tb = Regex.Match(t, @"\b(8|4|2|1)\s*tb\b");
        string cap = tb.Success ? tb.Groups[1].Value + "TB" : Regex.IsMatch(t, @"\b(500|512)gb\b") ? "500GB" : "";
        if (cap == "")
        {
            return null;
        }

        string gen = "";
        if (Regex.IsMatch(full, @"gen\s*5|pcie\s*5|t700|t705|9100 pro|sn8100|fury renegade g5")) { gen = "Gen5"; }
        else if (Regex.IsMatch(full, @"gen\s*4|pcie\s*4|990 pro|980 pro|sn850|sn770|sn7100|p5 plus|t500|p3 plus|kc3000|renegade|nm790|sn740|sn810|p41|p44|mp600|firecuda 530|990 evo|sn580|nv3|a440|xpg s70")) { gen = "Gen4"; }
        else if (Regex.IsMatch(full, @"gen\s*3|pcie\s*3|970 evo|970 pro|sn570|sn550|sn5[23]0|sn7[23]0|\bp3\b|nv2|nv1|a2000|mp510|sn750|\b980\b")) { gen = "Gen3"; }

        return Known($"NVMe {cap} {gen}".Trim()) ?? Known($"NVMe {cap} (all)");
    }

    private static List<string> Resolutions(string text)
    {
        List<string> found = new List<string>();
        if (Regex.IsMatch(text, @"\b4k\b|\b2160p\b")) { found.Add("4K"); }
        if (text.Contains("1440p")) { found.Add("1440p"); }
        if (text.Contains("1080p")) { found.Add("1080p"); }
        return found;
    }

    private static string Monitor(string t, string full)
    {
        // Several monitors in one ad ("5 gaming monitors", "2x AOC 27 inch"): not clear what the price is for.
        if (Regex.IsMatch(t, @"\b[2-9]\s*(x|stuks|gaming|pc|\s)*\s*(monitors|monitoren|schermen|beeldschermen)\b|^\W*[2-9]\s*x\s"))
        {
            return "";
        }

        // The title decides. The description only when it names one resolution: "also takes a 4K signal" or
        // "great for 1080p" doesn't make it a 4K or 1080p monitor.
        List<string> inTitle = Resolutions(t), inText = Resolutions(full);
        string res = inTitle.Count > 0 ? inTitle[0] : inText.Count == 1 ? inText[0] : "";
        List<int> titleHz = Regex.Matches(t, @"(?<!\d)(\d{2,3})hz").Select(m => int.Parse(m.Groups[1].Value)).ToList();
        int hz = (titleHz.Count > 0 ? titleHz : Regex.Matches(full, @"(?<!\d)(1[4-9]\d|[2-5]\d\d)hz").Select(m => int.Parse(m.Groups[1].Value))).DefaultIfEmpty(0).Max();
        if (res == "4K" && hz >= 320 && Regex.IsMatch(full, @"dual|1080p"))
        {
            // Dual-mode: 480Hz only at 1080p, 240Hz at 4K.
            hz = titleHz.Where(h => h >= 144).DefaultIfEmpty(240).Min();
            if (hz >= 320) { hz = 240; }
        }

        if (res == "" || hz < 144)
        {
            return "";
        }

        string band = hz >= 360 ? "360Hz+" : hz >= 240 ? "240-280Hz" : hz >= 165 ? "165-180Hz" : "144Hz";
        string panel = Regex.IsMatch(full, @"(?<!(geen|niet|not|than|dan|vs)\s)(?<![a-z])(qd-?|w)?oled") ? " OLED" : Regex.IsMatch(full, @"mini\s*-?\s*led") ? " Mini-LED" : "";
        return $"{res} {band}{panel}";
    }

    // Accessories, games and parts in the console categories: the first part of the title (before "met", "+", "incl") decides.
    // "Switch OLED dock wit", "PS5 controller met doos" and "PS5 disc drive" aren't consoles; "Switch 2 met dock en 3 games" is.
    private static readonly Regex ConsoleExtra = new Regex(
        @"controller|joy-?\s*con|dualsense|\bdock|hoes|\bcase\b|\bskins?\b|cover|plates?\b|\bstand\b|standaard(?!\s*(edit|model|versie))|portal|\bvr\s*2?\b|psvr|headset|" +
        @"oplaad|\blader|charg|kabel|adapter|voeding|remote|afstandsbediening|camera|nvme|m\.2|sn850|heatsink|expansion|uitbreiding|seagate|geheugenkaart|" +
        @"\b(disc|disk|diskette|cd|dvd|schijf)\s*-?\s*(drive|station|speler|lezer)|diskdrive|\bgames?\b|\bspel(len|letje)?\b|voor\s+(de\s+|je\s+|op\s+)?(sony|nintendo|microsoft|ps5|xbox|playstation|switch)|^\W*(lege |originele )*(doos|verpakking)\b|\bdoos (van|voor)\b");

    private static bool IsWholeConsole(string t)
    {
        // "Xbox Series S 1TB – als nieuw – controller + kabel": a console with its storage size in front is the console itself.
        if (Regex.IsMatch(t, @"^\W*(microsoft\s+)?xbox\s+series\s*[xs]\s*-?\s*(512gb|1tb|2tb)\b(?!.{0,25}(ssd|expansion|uitbreiding|seagate|geheugen|opslag|kaart))")) { return true; }

        // "PS5 2 controllers", "extra controller": counted extras, not what's for sale.
        string head = Regex.Replace(Head(t), @"\b([1-4]\s*x?|twee|drie|extra)\s+((extra|originele|draadloze|dualsense)\s+)*(controllers?|games|spellen)\b", " ");
        if (Regex.IsMatch(head, @"\bssd\b") && !Regex.IsMatch(head, @"disc|disk|digital|console|slim|\bpro\b|series")) { return false; }
        return !ConsoleExtra.IsMatch(head);
    }

    private static string ConsoleName(int cat, string t, string full)
    {
        if (!IsWholeConsole(t))
        {
            return "";
        }

        if (cat == 2954 && t.Contains("ps5") && !Regex.IsMatch(t, @"\bps4\b|play\s*station\s*4"))
        {
            if (Regex.IsMatch(Head(t), @"\bpro\b")) { return "PS5 Pro"; }

            // Digital (no disc drive) sells for less: the title decides, otherwise the description.
            const string digitalWords = @"digital\s*(edition|editie|versie|version|console|model)|digitale\s*(edition|editie|versie|ps5|console)|(zonder|geen|without|no)\s+(een\s+)?(disc|disk|cd|dvd|schijf|blu-?ray)";
            bool digital = t.Contains("digital") || Regex.IsMatch(t, digitalWords) ||
                           (!Regex.IsMatch(t, @"\bdis[ck]") && Regex.IsMatch(full, digitalWords));
            if (t.Contains("slim")) { return digital ? "PS5 Slim Digital" : "PS5 Slim Disc"; }
            return digital ? "PS5 Digital (original)" : "PS5 Disc (original/unknown)";
        }

        if (cat == 2955 && t.Contains("xbox"))
        {
            bool x = Regex.IsMatch(t, @"series\s*x\b"), s = Regex.IsMatch(t, @"series\s*s\b") || t.Contains("x/s");
            if (x && !s) { return "Xbox Series X"; }
            if (s && !x) { return "Xbox Series S"; }
        }

        // 2943 = Switch consoles, 3246 = Switch 2 consoles (2942 and 3247 are games).
        if ((cat == 2943 || cat == 3246) && t.Contains("switch") && !Regex.IsMatch(t, @"\blite\b"))
        {
            if (Regex.IsMatch(t, @"switch\s*2(?![\d.,])")) { return "Nintendo Switch 2"; }   // not "Switch 2019"
            if (t.Contains("oled")) { return "Nintendo Switch OLED"; }
        }

        // "Nintendo Oled (256GB)" in the Switch category.
        if (cat == 2943 && Regex.IsMatch(t, @"^\W*nintendo\s+oled\b")) { return "Nintendo Switch OLED"; }

        return "";
    }

    private static string Controller(int cat, string t, string full)
    {
        if (!(cat == 2801 || cat == 2803 || cat == 1629 || cat == 1743) ||
            Regex.IsMatch(full, @"(?<!(geen|niet|not|no)\s+)\b(nep|namaak|replica|kopie)\b") || t.Contains("compatible") ||
            // a console, a whole setup or a game PC with a controller
            Regex.IsMatch(t, @"setup|game\s*-?pc|gaming\s*-?pc|series\s*[xs]\s*(\+|met|1tb|512gb|console)|xbox\s*(one\s*)?[sx]\s*\+|\bps[45]\s*(\+|met|pro|slim|console)") ||
            // parts, not controllers: stick modules, thumbsticks, paddles, faceplates ("Elite 2 met paddles en case" is fine)
            Regex.IsMatch(Head(t), @"module|\bsticks?\b|thumbstick|joystick|paddles?\b|faceplate|onderdeel|onderdelen|back\s*button|battery|batterij|\baccu\b|grips?\b|skin|hoes|\bcase\b|\betui\b|oplaad|laadstation|\bdock\b|\bstand\b|kabel") ||
            Regex.IsMatch(t, @"limited|edition|\bgta\b|grand theft"))
        {
            return "";
        }

        if (Regex.IsMatch(t, @"dualsense|dual sense"))
        {
            if (t.Contains("edge")) { return "DualSense Edge"; }
            return Regex.IsMatch(t, @"razer|nacon|hori|8bitdo|scuf|victrix|powera|gamesir") ? "" : "DualSense";
        }

        // The old Elite (Series 1 / V1) sells for about half of a Series 2: the listing must say it's a 2 (or "Core").
        // The title decides; only when it doesn't say, the description does. Not clear = not recognised.
        if (t.Contains("elite") && t.Contains("xbox"))
        {
            foreach (string text in new[] { t, full })
            {
                if (Regex.IsMatch(text, @"\b(series?|gen|generatie|v|versie|version|model|elite)\s*-?\s*(1|one)\b|\b(1e|1ste|eerste)\s*(gen|serie|versie|model)")) { return ""; }
                if (Regex.IsMatch(text, @"\b(series?|gen|generatie|v|versie|version|model|elite|controller)\s*-?\s*(2|ii)\b|\belite\b.*\bcore\b")) { return "Xbox Elite Series 2"; }
            }

            return "";
        }

        // Not the PS4-only (Impact, Infinity, Vantage) and wired (Valor) models: those sell for far less than a Reflex, Instinct or Envision.
        if (t.Contains("scuf"))
        {
            // "Scuf controller" without a model is usually an old one (Xbox One / PS4): not priced.
            if (!Regex.IsMatch(full, @"reflex|instinct|envision|omega|nomad") || Regex.IsMatch(t, "wolverine")) { return t.Contains("wolverine") ? "Razer Wolverine V2/V3" : ""; }
            bool old = Regex.IsMatch(t, @"impact|infinity|vantage|valor|\bwired\b|bedraad|\bxbox\s*(one|360)\b") ||
                       (Regex.IsMatch(t, @"\bps4\b|4ps|play\s*station\s*4") && !t.Contains("ps5"));
            return old ? "" : "Scuf (any)";
        }
        if (t.Contains("wolverine")) { return "Razer Wolverine V2/V3"; }
        if (t.Contains("victrix") && t.Contains("bfg")) { // not the cheaper, wired Gambit
             return "Victrix Pro BFG"; }
        return "";
    }

    private static string Other(int cat, string t)
    {
        bool cooling = cat == 3018, psu = cat == 3019, keyboard = cat == 352, headset = cat == 37 || cat == 3037;
        bool wholePc = Regex.IsMatch(t, @"\b(pc|computer|systeem|setup)\b");
        string head = Head(t);

        // A whole PC, a setup or a bundle with a CPU/graphics card, and loose parts (ear pads, cables, mounts, switches):
        // the first part of the title decides ("Stream Deck XL met standaard" is fine).
        if (Regex.IsMatch(t, @"\brtx\s*\d|\brx\s*\d{4}|\bryzen\b|\bi[579]\s*-?\s*\d{4,5}|gam(e|ing)\s*-?\s*(pc|setup|set)\b|moederbord") ||
            Regex.IsMatch(head, @"battery|batterij|\baccu\b|kussen|ear\s*-?(pads?|cushions?)|\bkabels?\b|\bcables?\b|sleeved|extension|mount\b|\bkit\b|bracket|beugel|\bmodule\b|faceplate|" +
                                @"base\s*station|dongle|receiver|ontvanger|keycaps?\b|^(?!.*[68]0\s*he).*\bswitches\b|\bskates?\b|grip\s*tape|front\s*pan|paneel|\bpcb\b|powerplay|^\W*(lege |originele )*(doos|box|verpakking)\b|\bdoos (van|voor)\b"))
        {
            return "";
        }

        // Added 1 Dec 2026 (broader parts and peripherals). Checked before the general rules below.
        // Only the 280/360/420 and Elite: a Kraken 120/240 and the old X and M series sell for about half.
        if (cooling && t.Contains("kraken") && !wholePc)
        {
            return Regex.IsMatch(t, @"(?<!\d)(280|360|420)(?!\d)|elite") && !Regex.IsMatch(t, @"\b[xm]\s?\d2\b|\bx\s?\d3\b|(?<!\d)(120|140|240)(?!\d)") ? "NZXT Kraken AIO" : "";
        }
        if (cooling && Regex.IsMatch(t, @"dark\s*rock") && !wholePc) { return "be quiet! Dark Rock (Pro)"; }
        if (cooling && Regex.IsMatch(t, @"uni\s*fan") && Regex.IsMatch(t, @"\b3\s*(x|pack|stuks)\b|\b3-pack|triple") && !wholePc) { return "Lian Li UNI FAN 3-pack"; }
        if (psu && Regex.IsMatch(t, @"\b1000\s*w|rm1000|hx1000") && Regex.IsMatch(t, @"gold|platinum|titanium|rm1000|hx1000") && !wholePc) { return "1000W Gold/Platinum PSU"; }
        if (keyboard && Regex.IsMatch(t, @"apex\s*pro") && !wholePc) { return "SteelSeries Apex Pro"; }
        if (keyboard && t.Contains("huntsman") && !wholePc) { return "Razer Huntsman"; }
        if (headset && Regex.IsMatch(t, @"cloud\s*(iii|3)\b") && !Regex.IsMatch(t, @"xbox|ps5|playstation")) { return "HyperX Cloud III"; }
        if (headset && t.Contains("blackshark") && Regex.IsMatch(t, @"v2\s*pro")) { return "Razer BlackShark V2 Pro"; }
        if ((cat == 341 || cat == 352 || cat == 3086) && Regex.IsMatch(t, @"stream\s*deck") && !Regex.IsMatch(t, @"pedal|neo|\+|plus"))
        {
            if (Regex.IsMatch(t, @"\bxl\b")) { return "Elgato Stream Deck XL"; }
            if (Regex.IsMatch(t, @"mk\.?\s*2|\b15\b")) { return "Elgato Stream Deck MK.2"; }
        }
        if ((cat == 3023 || cat == 3024) && Regex.IsMatch(t, @"wi-?fi\s*(6e|7)|ax21[01]|be200") && !Regex.IsMatch(t, @"router|mesh|laptop|\bpc\b|powerline|\bdeco\b|\borbi\b|satelli|tri-?band|access\s*point")) { return "Wi-Fi 6E/7 adapter"; }

        if (t.Contains("liquid freezer")) { return "Arctic Liquid Freezer (II/III)"; }
        if (cooling && Regex.IsMatch(t, @"\baio\b") && Regex.IsMatch(t, @"(?<!\d)360(mm)?(?!\d)")) { return "AIO 360mm (any brand)"; }
        if (Regex.IsMatch(t, @"rm850x|rm850e|rm850\b")) { return "Corsair RM850x/e PSU"; }
        // Never the Gigabyte P750GM/P850GM: recalled because it can fail with a bang and damage the PC.
        if (Regex.IsMatch(t, @"\bp[78]50gm\b")) { return ""; }
        if (Regex.IsMatch(t, @"\b850\s*w") && Regex.IsMatch(t, "gold|platinum") && cat == 3019) { return "850W Gold PSU (any brand)"; }
        // Full-size O11 cases only: the O11 Mini / Air Mini cost far less and would look like fake deals.
        if (t.Contains("o11") && cat == 326 && !t.Contains("mini")) { return "Lian Li O11 case"; }
        // Not the older HD60 S / S+ / Pro: those sell for about half of an HD60 X.
        if (t.Contains("elgato") && Regex.IsMatch(t, @"4k\s*x\b|4k60|hd\s*60\s*x\b")) { return "Elgato capture card (HD60 X / 4K X)"; }
        if (t.Contains("superlight") && Regex.IsMatch(t, @"logitech|g\s*-?pro")) { return "Logitech G Pro X Superlight (1/2)"; }
        // Not the older Wooting One/Two or loose switches.
        if (Regex.IsMatch(t, @"wooting") && Regex.IsMatch(t, @"[68]0\s*he") && !Regex.IsMatch(head, @"behuizing|\bcase\b")) { return "Wooting 60HE/80HE"; }
        // Only the wireless version: the wired one costs much less and would look like a fake bargain.
        if (Regex.IsMatch(t, @"arctis\s*nova\s*pro") && t.Contains("wireless") && !t.Contains("wired")) { return "SteelSeries Arctis Nova Pro"; }
        if (Regex.IsMatch(t, @"viper\s*v3") && !Regex.IsMatch(t, @"hyper\s*speed")) { return "Razer Viper V3 (Pro)"; } // not the cheap HyperSpeed
        return "";
    }

    // The brand in the title, for the Discord card ("MSI", "Sapphire"...). "" if none.
    private static readonly (string Pattern, string Name)[] Brands =
    {
        (@"\b(asus|rog|tuf)\b", "ASUS"), (@"\bmsi\b", "MSI"), (@"\b(gigabyte|aorus)\b", "Gigabyte"), (@"\bzotac\b", "Zotac"),
        (@"\bpalit\b", "Palit"), (@"\bgainward\b", "Gainward"), (@"\bpny\b", "PNY"), (@"\bsapphire\b", "Sapphire"), (@"\bxfx\b", "XFX"),
        (@"\bpowercolor\b", "PowerColor"), (@"\basrock\b", "ASRock"), (@"\binno\s*3d\b", "Inno3D"), (@"\bevga\b", "EVGA"),
        (@"founders\s*edition|\bfe\b", "Founders Edition"), (@"\bcorsair\b", "Corsair"), (@"\bkingston\b", "Kingston"),
        (@"g\.?\s*skill", "G.Skill"), (@"\bcrucial\b", "Crucial"), (@"\bsamsung\b", "Samsung"), (@"\b(wd|western digital)\b", "WD"),
        (@"\bsk\s*hynix\b", "SK hynix"), (@"\bsolidigm\b", "Solidigm"), (@"\blexar\b", "Lexar"), (@"\bseagate\b", "Seagate"),
        (@"\bteam\s*group\b|\bt-?force\b", "TeamGroup"), (@"\blian\s*li\b", "Lian Li"), (@"\barctic\b", "Arctic"), (@"\bnoctua\b", "Noctua"),
        (@"\bnzxt\b", "NZXT"), (@"\blogitech\b", "Logitech"), (@"\brazer\b", "Razer"), (@"\bsteelseries\b", "SteelSeries"),
        (@"\blg\b", "LG"), (@"\b(dell|alienware)\b", "Dell / Alienware"), (@"\baoc\b", "AOC"), (@"\b(benq|zowie)\b", "BenQ"),
        (@"\biiyama\b", "iiyama"), (@"\bphilips\b", "Philips")
    };

    public static string BrandIn(string title)
    {
        string t = (title ?? "").ToLower();
        foreach ((string pattern, string name) in Brands)
        {
            if (Regex.IsMatch(t, pattern))
            {
                return name;
            }
        }

        return "";
    }
}

// Gaming PC value: the normal price of PCs with the same graphics card, adjusted for this PC's own parts.
// pc-reference.txt has the typical build per card class (CPU value, RAM, storage), measured from Marktplaats listings.
// A PC with a better CPU, more RAM or more storage than that typical build is worth more, and the other way round:
// 75% of the parts' used value difference counts (buyers don't pay full price for every upgrade), at most ±35%.
public static class PcValue
{
    const string FileName = "pc-reference.txt";
    const double PassThrough = 0.75;
    const double MaxChange = 0.35;
    const double Ddr5PerGb = 14;    // DDR5 6000 32GB ≈ €475 used
    const double Ddr4PerGb = 6;     // DDR4 3200 32GB ≈ €210 used
    const double PerTb = 110;       // NVMe 2TB ≈ €250-300 used

    private static readonly Dictionary<string, (double Cpu, int Ram, double Storage)> builds =
        new Dictionary<string, (double, int, double)>(StringComparer.OrdinalIgnoreCase);

    public static void Load()
    {
        builds.Clear();
        if (!File.Exists(FileName))
        {
            return;
        }

        foreach (string line in File.ReadAllLines(FileName))
        {
            string[] p = line.Split(';');
            if (line.StartsWith("#") || p.Length < 4) { continue; }
            double.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double cpu);
            int.TryParse(p[2], out int ram);
            double.TryParse(p[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double storage);
            builds[p[0].Trim()] = (cpu, ram, storage);
        }
    }

    // priceOf = the normal price of a part by product name (for the CPU's value).
    public static (double Value, string Note) Adjust(Listing ad, double classPrice, Func<string, double> priceOf)
    {
        if (classPrice <= 0 || (!builds.TryGetValue(ad.Product, out var typical) && !builds.TryGetValue("*", out typical)))
        {
            return (classPrice, "");
        }

        string full = Identifier.Norm(ad.Title + " " + ad.Description);
        double difference = 0;
        List<string> parts = new List<string>();

        string cpu = Identifier.CpuIn(full);
        double cpuValue = cpu != "" ? priceOf(cpu) : 0;
        if (cpuValue > 0 && typical.Cpu > 0)
        {
            difference += cpuValue - typical.Cpu;
            parts.Add($"{cpu} ({Euro(cpuValue - typical.Cpu)})");
        }

        // The 8GB version of these cards is worth about €150 less than the 16GB one most PCs have.
        if (Regex.IsMatch(full, @"(4060 ti|5060 ti|9060 xt)\W*(oc\W*)?8\s*gb(?!\s*(ram|ddr[45]))|(?<!\d)8\s*gb\s*(gddr|vram)") && Regex.IsMatch(ad.Product, "4060 Ti|5060 Ti|9060 XT"))
        {
            difference -= 150;
            parts.Add("8GB card (−€150)");
        }

        // RAM and platform: the typical PC with an RTX 30 / RX 6000 card has DDR4, newer ones DDR5.
        // 32GB DDR4 in a class where DDR5 is normal is worth less than 32GB DDR5.
        // "2x16GB DDR5" is 32GB, not 16GB.
        Match ram = Regex.Match(full, @"(?<![\dx])(8|16|32|48|64|96|128)\s*gb\W{0,2}\s*((corsair|kingston|fury|g\.?skill|rgb|vengeance)\s+)*(ram|ddr[45]|geheugen|werkgeheugen)");
        Match kit = Regex.Match(full, @"(?<!\d)([124])\s*x\s*(8|16|24|32|48)\s*(gb)?\W{0,2}\s*(ram|ddr[45]|geheugen|werkgeheugen)");
        if ((ram.Success || kit.Success) && typical.Ram > 0)
        {
            int gb = kit.Success ? int.Parse(kit.Groups[1].Value) * int.Parse(kit.Groups[2].Value) : int.Parse(ram.Groups[1].Value);
            double typicalPerGb = Regex.IsMatch(ad.Product, @"RTX 30|RX 6") ? Ddr4PerGb : Ddr5PerGb;
            double perGb = full.Contains("ddr4") ? Ddr4PerGb : full.Contains("ddr5") ? Ddr5PerGb : typicalPerGb;
            double change = gb * perGb - typical.Ram * typicalPerGb;
            difference += change;
            parts.Add($"{gb}GB {(perGb == Ddr4PerGb ? "DDR4" : "DDR5")} ({Euro(change)})");
        }

        Match tb = Regex.Match(full, @"(?<!\d)([1-8])\s*tb\b");
        double storage = tb.Success ? double.Parse(tb.Groups[1].Value) : Regex.IsMatch(full, @"(?<!\d)(500|512)gb\s*(ssd|nvme|m\.?2)") ? 0.5 : 0;
        if (storage > 0 && typical.Storage > 0)
        {
            // At most ±€220: big numbers like "6TB" are usually cheap hard drives, not NVMe.
            double change = Math.Clamp((storage - typical.Storage) * PerTb, -220, 220);
            difference += change;
            parts.Add($"{storage:0.#}TB storage ({Euro(change)})");
        }

        if (parts.Count == 0)
        {
            return (classPrice, $"PCs with this card: ~€{classPrice:0} (parts not named, no adjustment)");
        }

        double adjust = Math.Clamp(difference * PassThrough, -classPrice * MaxChange, classPrice * MaxChange);
        return (classPrice + adjust, $"PCs with this card: ~€{classPrice:0} · adjusted {Euro(adjust)} for {string.Join(", ", parts)}");
    }

    private static string Euro(double amount)
    {
        return (amount >= 0 ? "+€" : "−€") + Math.Abs(amount).ToString("0");
    }
}
