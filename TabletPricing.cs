#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TabletHelper;

// Market prices for tablets. Deliberately has no ExileCore dependency, so it can be tested outside the HUD.
// Sources: poe.ninja (currency rates, base and unique tablet prices) and the official trade site (modifier prices).

internal sealed class PricePoint
{
    public double? Chaos { get; set; }   // null = nothing listed
    public int Sellers { get; set; }     // distinct sellers the price is based on
    public int Listed { get; set; }      // total listings, 0 = not counted
    public double MaxPrice { get; set; } // price limit the search needed (in exalted orbs), 0 = none
    public DateTime Utc { get; set; }

    [JsonIgnore] public bool IsThin => Sellers < 3;
}

internal sealed class PricedMod
{
    public string Stat { get; set; } = string.Empty; // e.g. "stat_588512487"
    public string Label { get; set; } = string.Empty;
    public bool Prefix { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public int Seen { get; set; } // occurrences in the frequency sample
    public PricePoint? Any { get; set; }
    public PricePoint? High { get; set; }

    [JsonIgnore] public bool HasRange => Math.Abs(Max - Min) > 0.0001;
    [JsonIgnore] public bool LowerIsBetter => Max <= 0 && Min < 0;
    [JsonIgnore] public double Score => Math.Max(Any?.Chaos ?? 0, High?.Chaos ?? 0);

    // Top tenth of the roll range.
    [JsonIgnore]
    public double HighRoll => LowerIsBetter
        ? Math.Floor(Max - 0.9 * (Max - Min) + 0.0001)
        : Math.Ceiling(Min + 0.9 * (Max - Min) - 0.0001);
}

internal sealed class PricedPair
{
    public string A { get; set; } = string.Empty;
    public string B { get; set; } = string.Empty;
    public PricePoint? Any { get; set; }
    public PricePoint? High { get; set; }

    public bool Is(string a, string b) => (A == a && B == b) || (A == b && B == a);
}

internal sealed class TypePrices
{
    public string Type { get; set; } = string.Empty;
    public string UsesStat { get; set; } = string.Empty;
    [JsonIgnore] public DateTime UpdatedUtc => new[] { CompletedUtc, QuickCompletedUtc, TopRefreshedUtc }.Max();
    [JsonIgnore] public int FullUses => 10; // every tablet type drops with 10 uses
    public int SampleSize { get; set; }
    public DateTime SampleUtc { get; set; }
    public DateTime CompletedUtc { get; set; }
    public DateTime QuickCompletedUtc { get; set; }
    public DateTime TopRefreshedUtc { get; set; } // last time only the most expensive prices were checked again

    // poe.ninja, available without a trade search. Includes partly used tablets, so never used for crafting costs.
    public double? NinjaNormal { get; set; }
    public double? NinjaMagic { get; set; }
    public double? NinjaRare { get; set; }

    // Cheapest unused tablets with any modifiers.
    public PricePoint? Normal { get; set; }
    public PricePoint? Magic { get; set; }
    public PricePoint? Rare { get; set; }
    public List<PricedMod> Mods { get; set; } = new();
    public List<PricedPair> Pairs { get; set; } = new();
}

internal sealed class UniqueTabletPrice
{
    public string Name { get; set; } = string.Empty;
    public string Base { get; set; } = string.Empty;
    public double Chaos { get; set; }
    public int Listed { get; set; }
}

internal sealed class PriceBook
{
    public int Format { get; set; } = 1;
    public string League { get; set; } = string.Empty;
    public DateTime BasicsUtc { get; set; }
    public DateTime BlockedUntilUtc { get; set; }
    public string LastLimit { get; set; } = string.Empty; // what the trade site said the last time it refused
    public double RequestSpacing { get; set; } // seconds, grows when the trade site complains
    public DateTime LastRequestUtc { get; set; }
    public Dictionary<string, double> Currency { get; set; } = new(); // trade id -> chaos
    public List<TypePrices> Types { get; set; } = new();
    public List<UniqueTabletPrice> Uniques { get; set; } = new();

    [JsonIgnore] public double ChaosPerDivine => Currency.TryGetValue("divine", out var d) ? d : 0;
    public TypePrices? Find(string type) => Types.FirstOrDefault(t => t.Type == type);
}

internal static class PriceText
{
    public static string Format(double chaos, double chaosPerDivine)
    {
        var abs = Math.Abs(chaos);
        return chaosPerDivine > 0 && abs >= chaosPerDivine
            ? (chaos / chaosPerDivine).ToString("0.#", CultureInfo.InvariantCulture) + "div"
            : chaos.ToString(abs < 10 ? "0.#" : "0", CultureInfo.InvariantCulture) + "c";
    }
}

internal static class TabletPriceData
{
    public const double PairPremium = 1.2; // a pair counts when it sells for this much more than its better half

    public static readonly string[] Types =
        { "Irradiated", "Breach", "Delirium", "Abyss", "Ritual", "Overseer", "Temple", "Expedition" };

    private static readonly Dictionary<string, string> UsesStats = new()
    {
        ["Irradiated"] = "stat_4041853756", ["Breach"] = "stat_2219129443", ["Delirium"] = "stat_3879011313",
        ["Abyss"] = "stat_2369421690", ["Ritual"] = "stat_3166002380", ["Overseer"] = "stat_3376302538",
        ["Temple"] = "stat_3035440454", ["Expedition"] = "stat_1714888636",
    };

    // stat, label, min, max. Prefixes and these suffixes roll on every tablet type. Type-specific suffixes, and any
    // modifier added by a later patch, are picked up from the listings themselves.
    private static readonly (string, string, double, double)[] Prefixes =
    {
        ("stat_2306002879", "8-12% increased rarity of items found", 8, 12),
        ("stat_2065500219", "10-15% increased effectiveness of monsters", 10, 15),
        ("stat_57434274", "12-18% increased experience gain", 12, 18),
        ("stat_3793155082", "25-35% increased rare monsters", 25, 35),
        ("stat_3873704640", "30-40% increased magic monsters", 30, 40),
        ("stat_1276056105", "25-35% increased gold found", 25, 35),
        ("stat_2017682521", "5-7% increased pack size", 5, 7),
        ("stat_4142653832", "15-20% increased monster rarity", 15, 20),
        ("stat_231864447", "2-3 additional rare chests", 2, 3),
        ("stat_2839545956", "Additional summoning circle", 1, 1),
        ("stat_3550168289", "Additional rogue exile", 1, 1),
        ("stat_358129101", "Additional azmeri spirit", 1, 1),
        ("stat_395808938", "Additional essence", 1, 1),
    };

    private static readonly (string, string, double, double)[] CommonSuffixes =
    {
        ("stat_588512487", "1 additional random modifier", 1, 1),
        ("stat_2777224821", "30-40% increased quantity of waystones", 30, 40),
        ("stat_3371085671", "Unique monsters have 1 additional rare modifier", 1, 1),
        ("stat_3815617979", "70-100% increased chance of azmeri spirits", 70, 100),
        ("stat_1825943485", "70-100% increased chance of essences", 70, 100),
        ("stat_1352729973", "70-100% increased chance of rogue exiles", 70, 100),
        ("stat_689816330", "70-100% increased chance of shrines", 70, 100),
        ("stat_4279535856", "70-100% increased chance of strongboxes", 70, 100),
        ("stat_267210597", "70-100% increased chance of summoning circles", 70, 100),
        ("stat_1468737867", "Additional shrine", 1, 1),
        ("stat_3240183538", "Additional strongbox", 1, 1),
    };

    private static readonly Dictionary<string, (string, string, double, double)[]> TypeSuffixes = new()
    {
        ["Breach"] = new[]
        {
            ("stat_2895378479", "5-20% increased effectiveness of rare breach monsters", 5d, 20d),
            ("stat_1210760818", "5-15% increased pack size in breaches", 5, 15),
            ("stat_2778285247", "30-60% increased quantity of hiveblood", 30, 60),
            ("stat_472809816", "30-60% increased quantity of wombgifts", 30, 60),
            ("stat_2433436306", "20-50% increased chance of Vruun", 20, 50),
            ("stat_3762913035", "1-2 additional rares when breaches stabilise", 1, 2),
            ("stat_2889272422", "10-30% chance of wombgifts one level higher", 10, 30),
        },
        ["Delirium"] = new[]
        {
            ("stat_3962960008", "15-30% more likely to spawn unique bosses", 15d, 30d),
            ("stat_551040294", "15-30% increased fracturing mirrors", 15, 30),
            ("stat_3836551197", "15-30% increased simulacrum splinter stacks", 15, 30),
            ("stat_3465791711", "15-30% increased delirium pack size", 15, 30),
            ("stat_900933517", "12-26% increased mirror shards", 12, 26),
            ("stat_1769611692", "15-30% increased deliriousness", 15, 30),
            ("stat_3226351972", "Fog lasts 6-12 additional seconds", 6, 12),
            ("stat_2323782229", "Rare kills pause the mirror timer for 3-5s", 3, 5),
        },
        ["Abyss"] = new[]
        {
            ("stat_2722831300", "10-20% increased chance of Abyssal Depths", 10d, 20d),
            ("stat_664606484", "8-12% increased effectiveness per closed pit", 8, 12),
            ("stat_944630113", "20-30% increased abyss monsters", 20, 30),
            ("stat_1710200734", "20-30% increased chance of desecrated currency", 20, 30),
            ("stat_243380454", "2-3 additional rare monsters from abysses", 2, 3),
            ("stat_2890355696", "20-40% chance of four additional abysses", 20, 40),
            ("stat_1070816711", "Additional abyss", 1, 1),
            ("stat_2789248444", "20-30% increased chance of abyssal modifiers", 20, 30),
            ("stat_4256531808", "Abyss pits twice as likely to have rewards", -50, -50),
        },
        ["Ritual"] = new[]
        {
            ("stat_4219853180", "35-70% increased chance of omens", 35d, 70d),
            ("stat_2282052746", "20-30% reduced reroll tribute cost", -30, -20),
            ("stat_159726667", "18-30% increased tribute", 18, 30),
            ("stat_3979184174", "25-40% increased chance of revived rares", 25, 40),
            ("stat_1345835998", "20-30% reduced defer tribute cost", -30, -20),
            ("stat_1031644647", "35-70% increased chance of revived magic monsters", 35, 70),
            ("stat_120737942", "1-3 additional favour rerolls", 1, 3),
            ("stat_937291386", "3-6% chance of free favour rerolls", 3, 6),
            ("stat_28208665", "Deferred favours reappear 25-40% sooner", 25, 40),
        },
        ["Overseer"] = new[]
        {
            ("stat_3119172063", "13-20% increased quantity from map bosses", 13d, 20d),
            ("stat_4255069232", "35-60% increased rarity from map bosses", 35, 60),
            ("stat_3860150265", "40-80% increased experience from map bosses", 40, 80),
            ("stat_1457896329", "18-30% increased waystones from map bosses", 18, 30),
            ("stat_3040603554", "1-2 additional strongboxes (powerful boss maps)", 1, 2),
            ("stat_775597083", "1-2 additional azmeri spirits (powerful boss maps)", 1, 2),
            ("stat_3042527515", "1-2 additional shrines (powerful boss maps)", 1, 2),
            ("stat_2162684861", "1-2 additional essences (powerful boss maps)", 1, 2),
        },
        ["Temple"] = new[]
        {
            ("stat_890040946", "10-30% increased pack size around Vaal Beacons", 10d, 30d),
            ("stat_3294218801", "Extra pack of monsters around Vaal Beacons", 1, 1),
            ("stat_1359775981", "30-60% chance of extra packs around Vaal Beacons", 30, 60),
            ("stat_2514439422", "30-60% increased chance of rare Vaal Beacon chests", 30, 60),
            ("stat_632698321", "25-50% increased chance of additional Vaal Beacon monsters", 25, 50),
            ("stat_3937291366", "10-25% chance of a Vaal Beacon unique monster", 10, 25),
            ("stat_1940774881", "5-10% chance of an additional crystal from Vaal Beacons", 5, 10),
        },
        ["Expedition"] = new[]
        {
            ("stat_3039133122", "5-10% increased explosive area", 5d, 10d),
            ("stat_1083387327", "15-25% increased quantity of logbooks", 15, 25),
            ("stat_1640965354", "15-25% increased runic monster markers", 15, 25),
            ("stat_3520418269", "15-25% increased verisium from remnants", 15, 25),
            ("stat_3963944561", "First 1-2 unearthed runic monsters are rare", 1, 2),
            ("stat_1109460697", "1-2 additional verisium sentries", 1, 2),
            ("stat_2905096233", "15-25% increased expedition monster rarity", 15, 25),
            ("stat_1183698646", "1 additional boss encased in ice", 1, 1),
            ("stat_181823691", "1-2 buried strongboxes", 1, 2),
            ("stat_2852112245", "1-2 vaal relics", 1, 2),
            ("stat_3653794255", "30-40% surpassing chance of a verisium remnant", 30, 40),
            ("stat_779964546", "30-40% surpassing chance to duplicate runic monsters", 30, 40),
            ("stat_3871299443", "25-35% chance of an additional runic modifier", 25, 35),
        },
    };

    public static bool HasOwnSuffixes(string type) => type == "Irradiated" || TypeSuffixes.ContainsKey(type);

    // Adds missing definitions and refreshes labels, keeping prices already loaded from disk.
    public static TypePrices Seed(TypePrices type)
    {
        void Add((string Stat, string Label, double Min, double Max) d, bool prefix)
        {
            var mod = type.Mods.FirstOrDefault(m => m.Stat == d.Stat);
            if (mod == null)
                type.Mods.Add(mod = new PricedMod { Stat = d.Stat });
            (mod.Label, mod.Prefix, mod.Min, mod.Max) = (d.Label, prefix, d.Min, d.Max);
        }

        foreach (var d in Prefixes) Add(d, true);
        foreach (var d in CommonSuffixes) Add(d, false);
        if (TypeSuffixes.TryGetValue(type.Type, out var own))
            foreach (var d in own) Add(d, false);
        if (type.UsesStat.Length == 0 && UsesStats.TryGetValue(type.Type, out var uses))
            type.UsesStat = uses;
        return type;
    }
}

internal sealed class CraftRow
{
    public string Method { get; init; } = string.Empty;
    public double Cost { get; init; }
    public double Average { get; init; }
    public double Profit => Average - Cost;
    public double HitChance { get; init; } // chance that the result is worth more than Cost
}

internal static class CraftMath
{
    // A tablet is valued by its best single modifier or best priced pair: buyers search for those and ignore the rest.
    public static List<CraftRow> Build(TypePrices type, IReadOnlyDictionary<string, double> currency)
    {
        var rows = new List<CraftRow>();
        var prefixes = type.Mods.Where(m => m.Prefix && m.Any != null).ToArray();
        var suffixes = type.Mods.Where(m => !m.Prefix && m.Any != null).ToArray();
        if (prefixes.Length < 2 || suffixes.Length < 2)
            return rows;

        double Cost(params string[] ids) => ids.Sum(i => currency.TryGetValue(i, out var c) ? c : 0);
        var pairs = new Dictionary<(string, string), double>();
        foreach (var p in type.Pairs)
            pairs[(p.A, p.B)] = pairs[(p.B, p.A)] = p.Any?.Chaos ?? 0;
        double Pair(PricedMod a, PricedMod b) => pairs.TryGetValue((a.Stat, b.Stat), out var v) ? v : 0;
        static double One(PricedMod m) => m.Any?.Chaos ?? 0;
        static double Weight(PricedMod m) => m.Seen + 1; // +1 so that a modifier missing from the sample stays possible

        void Row(string method, double cost, IEnumerable<(double Weight, double Value)> outcomes)
        {
            double weight = 0, sum = 0, hit = 0;
            foreach (var (w, v) in outcomes)
            {
                weight += w;
                sum += w * v;
                if (v > cost) hit += w;
            }

            if (weight > 0)
                rows.Add(new CraftRow { Method = method, Cost = cost, Average = sum / weight, HitChance = hit / weight });
        }

        IEnumerable<(double, double)> Two()
        {
            foreach (var p in prefixes)
            foreach (var s in suffixes)
                yield return (Weight(p) * Weight(s), Math.Max(Pair(p, s), Math.Max(One(p), One(s))));
        }

        IEnumerable<(double, double)> Four()
        {
            for (var a = 0; a < prefixes.Length; a++)
            for (var b = a + 1; b < prefixes.Length; b++)
            {
                var (p, q) = (prefixes[a], prefixes[b]);
                var pw = Weight(p) * Weight(q);
                var pv = Math.Max(Pair(p, q), Math.Max(One(p), One(q)));
                for (var c = 0; c < suffixes.Length; c++)
                for (var d = c + 1; d < suffixes.Length; d++)
                {
                    var (s, t) = (suffixes[c], suffixes[d]);
                    var v = Math.Max(pv, Math.Max(One(s), Math.Max(One(t), Pair(s, t))));
                    v = Math.Max(v, Math.Max(Math.Max(Pair(p, s), Pair(p, t)), Math.Max(Pair(q, s), Pair(q, t))));
                    yield return (pw * Weight(s) * Weight(t), v);
                }
            }
        }

        IEnumerable<(double, double)> Single()
        {
            double pw = prefixes.Sum(Weight), sw = suffixes.Sum(Weight);
            foreach (var p in prefixes) yield return (Weight(p) / pw, One(p));
            foreach (var s in suffixes) yield return (Weight(s) / sw, One(s));
        }

        if (type.Normal?.Chaos is { } normal)
        {
            Row("Normal + Alchemy (rare, 4 mods)", normal + Cost("alch"), Four());
            Row("Normal + Transmutation + Augmentation (magic)", normal + Cost("transmute", "aug"), Two());
        }

        if (type.Magic?.Chaos is { } magic)
            Row("Cheap magic + Regal + Exalted (2 new mods)", magic + Cost("regal", "exalted"), Two());
        if (type.Rare?.Chaos is { } rare)
            Row("Cheap rare + 1 Chaos Orb (1 new mod)", rare + Cost("chaos"), Single());

        return rows.OrderByDescending(r => r.Profit).ToList();
    }
}

internal sealed class TabletPriceService : IDisposable
{
    private const string Trade = "https://www.pathofexile.com/api/trade2/";
    private const string Ninja = "https://poe.ninja/poe2/api/economy/";

    // The published limits (30 searches, 50 fetches per 5 minutes) are not the whole story: in testing the site answered
    // 429 with a 10 minute ban after roughly 25 requests of any kind within a few minutes. So all requests share one pace.
    private const double MinSpacing = 25, MaxSpacing = 60;
    private const int QuickPairs = 6;

    // After a quiet time a few requests may go faster: 12 in two minutes stay well below what the site tolerates.
    private const int BurstRequests = 12;
    private const double BurstSpacing = 10;
    private static readonly TimeSpan QuietBeforeBurst = TimeSpan.FromMinutes(10);

    // Above this many matches the site sorts only a part of them and the cheapest listings go missing.
    private const int MaxExact = 10000;

    private readonly HttpClient _http;
    private readonly string _directory;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationTokenSource? _job;
    private readonly List<string> _queue = new();
    private readonly Dictionary<string, DateTime> _autoTried = new();
    private readonly HashSet<string> _quick = new(); // types to load only as far as the automatic groups need
    private readonly HashSet<string> _onlyMissing = new(); // types loading without being asked: whatever has a price keeps it
    private readonly HashSet<string> _top = new(); // types where only the most expensive prices are checked again
    private int _burstLeft;
    private PriceBook _book = new();
    private DateTime _nextSearchUtc, _nextFetchUtc, _nextRequestUtc, _basicsRetryUtc;
    private bool _basicsRunning;

    private readonly double _minSpacing;

    public TabletPriceService(string directory, HttpMessageHandler? handler = null, double minSpacing = MinSpacing)
    {
        _directory = directory;
        _minSpacing = minSpacing;
        _http = new HttpClient(handler ?? new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (compatible; tablet-price-check/1.0)");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
    }

    public int Version { get; private set; }
    public string Status { get; private set; } = string.Empty;
    public string Error { get; private set; } = string.Empty;
    public string ActiveType { get; private set; } = string.Empty;
    public int RequestsLeft { get; private set; }
    public double SecondsPerRequest { get { lock (_sync) return Math.Clamp(_book.RequestSpacing, _minSpacing, MaxSpacing); } }
    public double MinutesLeft
    {
        get
        {
            var fast = Math.Min(_burstLeft, RequestsLeft);
            return (fast * BurstSpacing + (RequestsLeft - fast) * SecondsPerRequest) / 60;
        }
    }
    public int PairSearches { get; set; } = 10;
    public int Anchors { get; set; } = 2; // most valuable modifiers of a type that are priced together with every other modifier
    public double MaxAgeHours { get; set; } = 3;
    public string League { get { lock (_sync) return _book.League; } }
    public DateTime BlockedUntilUtc { get { lock (_sync) return _book.BlockedUntilUtc; } }

    public T Read<T>(Func<PriceBook, T> read)
    {
        lock (_sync) return read(_book);
    }

    public bool IsQueued(string type)
    {
        lock (_sync) return ActiveType == type || _queue.Contains(type);
    }

    /// <summary>
    /// Starts a quick load of the first type whose prices were never loaded to the end, unless something is loading already.
    /// Loaded prices are never replaced here, however old they are: that takes a click on Refresh.
    /// </summary>
    public void LoadNextMissing(IEnumerable<string> types)
    {
        string? next = null;
        lock (_sync)
        {
            var now = DateTime.UtcNow;
            if (_job != null || _book.League.Length == 0 || now < _book.BlockedUntilUtc)
                return;
            bool Missing(TypePrices? t) => t != null && (t.Mods.Any(m => m.Any == null)
                || (t.QuickCompletedUtc == default && t.CompletedUtc == default));
            bool Tried(string t) => _autoTried.TryGetValue(t, out var at) && now - at < TimeSpan.FromMinutes(20);
            next = types.FirstOrDefault(t => !Tried(t) && Missing(_book.Find(t)));
            if (next == null)
                return;
            _autoTried[next] = now;
            Enqueue(next, quick: true);
            _onlyMissing.Add(next);
        }
    }

    public void SetLeague(string league)
    {
        if (string.IsNullOrWhiteSpace(league) || League == league)
            return;

        Cancel();
        PriceBook? loaded = null;
        try
        {
            var path = BookPath(league);
            if (File.Exists(path))
                loaded = JsonConvert.DeserializeObject<PriceBook>(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            Error = "Could not read saved prices: " + ex.Message;
        }

        if (loaded == null || loaded.Format != 1)
            loaded = new PriceBook();
        loaded.League = league;
        foreach (var name in TabletPriceData.Types)
        {
            var type = loaded.Find(name);
            if (type == null)
                loaded.Types.Add(type = new TypePrices { Type = name });
            TabletPriceSnapshot.Fill(loaded, type);
            TabletPriceData.Seed(type);
        }

        lock (_sync)
        {
            if (_book.BlockedUntilUtc > loaded.BlockedUntilUtc)
                loaded.BlockedUntilUtc = _book.BlockedUntilUtc; // the limit is per IP, not per league
            if (loaded.LastLimit.Length == 0) loaded.LastLimit = _book.LastLimit;
            loaded.RequestSpacing = Math.Max(loaded.RequestSpacing, _book.RequestSpacing);
            _book = loaded;
            _autoTried.Clear();
            _basicsRetryUtc = default;
            Version++;
        }
    }

    // Three poe.ninja requests, only while the league has none of these prices yet. Later they are renewed together with a refresh.
    public void EnsureBasics()
    {
        PriceBook book;
        lock (_sync)
        {
            var now = DateTime.UtcNow;
            if (_basicsRunning || _book.League.Length == 0 || now < _basicsRetryUtc || _book.BasicsUtc != default)
                return;
            _basicsRunning = true;
            _basicsRetryUtc = now.AddMinutes(2);
            book = _book;
        }

        Task.Run(async () =>
        {
            try { await LoadBasics(book, _shutdown.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Error = "poe.ninja: " + ex.Message; }
            finally { lock (_sync) _basicsRunning = false; }
        });
    }

    /// <summary>Loads a type in the background. Quick skips bases, crafting odds and high rolls, which takes about a third of the time.</summary>
    public void Enqueue(string type, bool quick = false)
    {
        lock (_sync)
        {
            _onlyMissing.Remove(type);
            if (ActiveType != type) _top.Remove(type);
            if (!quick) _quick.Remove(type);
            else if (!IsQueued(type)) _quick.Add(type);
            if (_book.League.Length == 0 || ActiveType == type || _queue.Contains(type))
                return;
            _queue.Add(type);
            if (_job != null)
                return;
            _job = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var (job, book) = (_job, _book);
            Task.Run(() => RunQueue(book, job));
        }
    }

    /// <summary>Checks only the most expensive modifiers and pairs again. A type that was never loaded is loaded instead.</summary>
    public void RefreshTop(string type)
    {
        lock (_sync)
        {
            if (IsQueued(type))
                return;
            Enqueue(type, quick: true);
            if (_book.Find(type) is { } prices && (prices.QuickCompletedUtc != default || prices.CompletedUtc != default))
                _top.Add(type);
        }
    }

    // What the automatic groups show, most expensive first: everything worth a divine, but at least 3 and at most 6.
    internal static List<(PricedMod A, PricedMod? B, double Chaos)> MostExpensive(TypePrices type, double divine)
    {
        var mods = type.Mods.Where(m => m.Any?.Chaos != null).ToDictionary(m => m.Stat);
        var all = mods.Values.Select(m => (A: m, B: (PricedMod?)null, Chaos: m.Any!.Chaos!.Value)).ToList();
        foreach (var pair in type.Pairs)
            if (pair.Any?.Chaos is { } chaos && mods.TryGetValue(pair.A, out var a) && mods.TryGetValue(pair.B, out var b)
                && chaos >= TabletPriceData.PairPremium * Math.Max(a.Any!.Chaos!.Value, b.Any!.Chaos!.Value))
                all.Add((a, b, chaos));
        return all.OrderByDescending(x => x.Chaos).Take(6).Where((x, i) => i < 3 || (divine > 0 && x.Chaos >= divine)).ToList();
    }

    private async Task RefreshMostExpensive(PriceBook book, TypePrices type, CancellationToken ct)
    {
        List<(PricedMod A, PricedMod? B, double Chaos)> top;
        lock (_sync)
        {
            top = MostExpensive(type, book.ChaosPerDivine);
            _burstLeft = book.RequestSpacing <= _minSpacing && DateTime.UtcNow - book.LastRequestUtc > QuietBeforeBurst ? BurstRequests : 0;
        }

        for (var i = 0; i < top.Count; i++)
        {
            var (a, b, _) = top[i];
            lock (_sync) (Status, RequestsLeft) = ($"checking {i + 1} of {top.Count}: {a.Label}{(b == null ? "" : " + " + b.Label)}", (top.Count - i) * 2);
            var wanted = b == null ? new[] { (a, false) } : new[] { (a, false), (b, false) };
            var point = await Price(book, type, wanted, ct).ConfigureAwait(false);
            if (point.Chaos == null)
                continue; // nobody sells one right now: the last known price says more than none
            Commit(book, () =>
            {
                if (b == null) a.Any = point;
                else type.Pairs.First(p => p.Is(a.Stat, b.Stat)).Any = point;
            });
        }

        Commit(book, () => type.TopRefreshedUtc = DateTime.UtcNow);
    }

    public void Cancel()
    {
        lock (_sync)
        {
            _queue.Clear();
            _job?.Cancel();
            _job = null;
            ActiveType = string.Empty;
            RequestsLeft = 0;
            Status = string.Empty;
        }
    }

    public void Dispose()
    {
        Cancel();
        _shutdown.Cancel();
        _http.Dispose();
    }

    private async Task RunQueue(PriceBook book, CancellationTokenSource job)
    {
        var failure = string.Empty;
        try
        {
            while (true)
            {
                TypePrices type;
                lock (_sync)
                {
                    if (_job != job)
                        return;
                    if (_queue.Count == 0)
                        break;
                    ActiveType = _queue[0];
                    _queue.RemoveAt(0);
                    type = book.Find(ActiveType)!;
                    Error = string.Empty;
                }

                await RefreshType(book, type, job.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex.Message; }
        finally
        {
            lock (_sync)
            {
                if (_job == job)
                {
                    _job = null;
                    _queue.Clear();
                    ActiveType = string.Empty;
                    RequestsLeft = 0;
                    Status = string.Empty;
                    if (failure.Length > 0)
                        Error = failure;
                }
            }
        }
    }

    private async Task RefreshType(PriceBook book, TypePrices type, CancellationToken ct)
    {
        if (DateTime.UtcNow - book.BasicsUtc > TimeSpan.FromHours(1))
            await LoadBasics(book, ct).ConfigureAwait(false);

        bool top;
        lock (_sync) top = _top.Remove(type.Type);
        if (top)
        {
            try { await RefreshMostExpensive(book, type, ct).ConfigureAwait(false); }
            finally { _burstLeft = 0; }
            return;
        }

        bool Quick() { lock (_sync) return _quick.Contains(type.Type); }

        // Everything newer than the maximum age is kept, so an interrupted refresh continues where it stopped.
        bool onlyMissing;
        lock (_sync) onlyMissing = _onlyMissing.Contains(type.Type);
        var cutoff = onlyMissing ? DateTime.MinValue.AddTicks(1) : DateTime.UtcNow.AddHours(-MaxAgeHours);
        bool Stale(PricePoint? p) => p == null || p.Utc < cutoff;
        void Progress(string what, int requestsLeft) { lock (_sync) { if (ActiveType == type.Type) (Status, RequestsLeft) = (what, requestsLeft); } }

        var pairCount = Quick() ? Math.Min(QuickPairs, PairSearches) : PairSearches;
        var pairRequests = pairCount * 2 + (Quick() ? 0 : 8);
        if (type.SampleUtc < cutoff && (!Quick() || !TabletPriceData.HasOwnSuffixes(type.Type)))
        {
            Progress("sampling listings", 42 + pairRequests);
            await Sample(book, type, ct).ConfigureAwait(false);
        }

        if (!Quick() && (Stale(type.Normal) || Stale(type.Magic) || Stale(type.Rare)))
        {
            Progress("base prices", 38 + pairRequests);
            var none = Array.Empty<(PricedMod, bool)>();
            var normal = await Price(book, type, none, ct, "normal").ConfigureAwait(false);
            var magic = await Price(book, type, none, ct, "magic").ConfigureAwait(false);
            var rare = await Price(book, type, none, ct, "rare").ConfigureAwait(false);
            Commit(book, () => (type.Normal, type.Magic, type.Rare) = (normal, magic, rare));
        }

        PricedMod[] mods;
        lock (_sync) mods = type.Mods.ToArray();
        var observedPairs = new Dictionary<(string, string), Dictionary<string, double>>();
        await Harvest(book, type, mods.Where(m => Stale(m.Any)).ToList(), false, observedPairs,
            left => Progress($"single modifiers, {left} left", Math.Min(30, 10 + left) + pairRequests), ct).ConfigureAwait(false);
        await Harvest(book, type, mods.Where(m => !Quick() && m.HasRange && Stale(m.High)).ToList(), true, null,
            left => Progress($"high rolls, {left} left", Math.Min(12, 2 + left) + pairRequests), ct).ConfigureAwait(false);

        // Pairs of the most valuable modifiers first: 1+2, 1+3, 2+3, 1+4, ... A pair that was already seen for about
        // the price of its better half is worth nothing extra and does not need a search of its own.
        var ranked = mods.OrderByDescending(m => m.Score).ToArray();
        bool Ordinary(PricedMod a, PricedMod b) =>
            observedPairs.TryGetValue(PairKey(a.Stat, b.Stat), out var sellers) && sellers.Count >= 2
            && sellers.Values.OrderBy(v => v).ElementAt(1) <= 1.25 * Math.Max(a.Any?.Chaos ?? 0, b.Any?.Chaos ?? 0);
        bool Fresh(PricedMod a, PricedMod b) => type.Pairs.Any(p => p.Is(a.Stat, b.Stat) && !Stale(p.Any));

        // The best modifiers with everything else: a modifier that is worth nothing alone can double the price next to them.
        PricedMod[] anchors;
        lock (_sync)
            anchors = mods.OrderByDescending(m => m.Score)
                .ThenByDescending(m => type.Pairs.Where(p => p.A == m.Stat || p.B == m.Stat).Max(p => p.Any?.Chaos) ?? 0).Take(Anchors).ToArray();
        for (var n = 0; n < anchors.Length; n++)
        {
            var anchor = anchors[n];
            var partners = mods.Where(m => m != anchor && !Fresh(anchor, m) && !Ordinary(anchor, m)).ToList();
            var later = (anchors.Length - 1 - n) * 20 + pairRequests;
            await Harvest(book, type, partners, false, null,
                left => Progress($"{anchor.Label} + others, {left} left", Math.Min(25, 5 + left) + later), ct, anchor).ConfigureAwait(false);
        }

        var wanted = (from i in Enumerable.Range(0, ranked.Length)
                      from j in Enumerable.Range(0, ranked.Length)
                      where i < j && (Fresh(ranked[i], ranked[j]) || !Ordinary(ranked[i], ranked[j]))
                      orderby i + j, i
                      select (A: ranked[i], B: ranked[j])).Take(pairCount).ToArray();
        Commit(book, () => type.Pairs.RemoveAll(p => Stale(p.Any) && !wanted.Any(w => p.Is(w.A.Stat, w.B.Stat))));
        var pairsLeft = wanted.Length;
        foreach (var (a, b) in wanted)
        {
            var pair = type.Pairs.FirstOrDefault(p => p.Is(a.Stat, b.Stat));
            Progress(a.Label + " + " + b.Label, pairsLeft-- * 2 + 6);
            if (pair != null && !Stale(pair.Any))
                continue;
            var point = await Price(book, type, new[] { (a, false), (b, false) }, ct).ConfigureAwait(false);
            Commit(book, () =>
            {
                if (pair == null)
                    type.Pairs.Add(pair = new PricedPair { A = a.Stat, B = b.Stat });
                pair.Any = point;
            });
        }

        Commit(book, () => type.QuickCompletedUtc = DateTime.UtcNow);
        if (Quick())
            return;
        pairsLeft = 3;
        foreach (var pair in type.Pairs.OrderByDescending(p => p.Any?.Chaos ?? 0).Take(3).ToArray())
        {
            var a = mods.First(m => m.Stat == pair.A);
            var b = mods.First(m => m.Stat == pair.B);
            Progress(a.Label + " + " + b.Label + " (high rolls)", pairsLeft-- * 2);
            if (!Stale(pair.High) || (!a.HasRange && !b.HasRange))
                continue;
            var point = await Price(book, type, new[] { (a, a.HasRange), (b, b.HasRange) }, ct).ConfigureAwait(false);
            Commit(book, () => pair.High = point);
        }

        Commit(book, () => type.CompletedUtc = DateTime.UtcNow);
    }

    private static (string, string) PairKey(string a, string b) => string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);

    // The trade site refuses a search with too many filters: 24 modifiers were accepted, 31 were not.
    private const int MaxFilters = 20;

    private async Task Harvest(PriceBook book, TypePrices type, List<PricedMod> open, bool high,
        Dictionary<(string, string), Dictionary<string, double>>? observedPairs, Action<int> progress, CancellationToken ct, PricedMod? anchor = null)
    {
        var parts = (open.Count + MaxFilters - 1) / MaxFilters;
        var waiting = new Queue<PricedMod[]>(open.Select((m, i) => (m, i)).GroupBy(x => x.i % Math.Max(1, parts), x => x.m).Select(g => g.ToArray()));
        while (waiting.Count > 0)
        {
            var part = waiting.Dequeue().ToList();
            var later = waiting.Sum(p => p.Length);
            try
            {
                await HarvestPart(book, type, part, high, observedPairs, left => progress(left + later), ct, anchor).ConfigureAwait(false);
            }
            catch (Exception ex) when (part.Count > 2 && ex.Message.Contains("too complex", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var half in part.Chunk((part.Count + 1) / 2)) // part holds only what is still unpriced
                    waiting.Enqueue(half);
            }
        }
    }

    // Prices many modifiers with few requests. One search asks for tablets with at least one of the unpriced modifiers,
    // cheapest first, so the first listings that carry a modifier are also the cheapest ones that exist for it.
    // Common modifiers are settled on the first pages, then the search is repeated with whatever is left.
    // With an anchor only tablets that have it too are searched, and the prices are those of the pairs.
    private async Task HarvestPart(PriceBook book, TypePrices type, List<PricedMod> open, bool high,
        Dictionary<(string, string), Dictionary<string, double>>? observedPairs, Action<int> progress, CancellationToken ct, PricedMod? anchor)
    {
        var seen = open.ToDictionary(m => m.Stat, _ => (Sellers: new Dictionary<string, double>(), Ids: new HashSet<string>()));
        var fetched = new HashSet<string>();
        double? limit = StartLimit;
        if (anchor?.Any?.Chaos is { } floor && book.Currency.TryGetValue("exalted", out var exalted) && exalted > 0)
            limit = Math.Max(StartLimit, Math.Ceiling(1.5 * floor / exalted)); // nothing with the anchor sells for less than the anchor
        while (open.Count > 0)
        {
            progress(open.Count);
            if (open.Count == 1)
            {
                var last = await Price(book, type, anchor == null ? new[] { (open[0], high) } : new[] { (anchor, false), (open[0], high) }, ct).ConfigureAwait(false);
                Commit(book, () => Set(open[0], last));
                return;
            }

            (var found, limit) = await SearchCheapest(book, max => Query(type.Type, new JArray(open.Select(m => Filter(m, high))), "nonunique",
                new JObject { ["price"] = "asc" }, UsesFilter(type), true, max, anchor == null ? null : Filter(anchor, false)), limit, 1, ct).ConfigureAwait(false);
            var everything = limit == null && found.Total <= found.Ids.Length;
            found = found with { Ids = found.Ids.Where(id => !fetched.Contains(id)).ToArray() };
            var settledHere = 0;
            for (var skip = 0; open.Count > 0; skip += 10)
            {
                if (skip >= found.Ids.Length)
                {
                    if (settledHere > 0)
                        break; // search again without the modifiers that are done
                    if (everything)
                        Settle(open.ToArray());
                    else if (limit != null)
                        limit = Raise(limit.Value);
                    else
                        Settle(new[] { open.MaxBy(m => seen[m.Stat].Ids.Count)! });
                    break;
                }

                var items = await Fetch(book, found, skip, ct).ConfigureAwait(false);
                fetched.UnionWith(found.Ids.Skip(skip).Take(10));
                lock (_sync)
                    foreach (var item in items)
                        Observe(item);
                var done = open.Where(m => seen[m.Stat].Sellers.Count >= 3 || seen[m.Stat].Ids.Count >= 8).ToArray();
                Settle(done);
                settledHere += done.Length;
                progress(open.Count);
                if (done.Length == 0 && settledHere > 0)
                    break; // only settled modifiers left on these pages: narrow the search instead of paging on
            }
        }

        void Set(PricedMod mod, PricePoint point)
        {
            if (anchor != null)
            {
                var pair = type.Pairs.FirstOrDefault(p => p.Is(anchor.Stat, mod.Stat));
                if (pair == null)
                    type.Pairs.Add(pair = new PricedPair { A = anchor.Stat, B = mod.Stat });
                pair.Any = point;
                return;
            }

            if (high) mod.High = point; else mod.Any = point;
        }

        void Settle(PricedMod[] done)
        {
            if (done.Length == 0)
                return;
            Commit(book, () =>
            {
                foreach (var mod in done)
                {
                    var prices = seen[mod.Stat].Sellers.Values;
                    Set(mod, new PricePoint { Chaos = Typical(prices), Sellers = Math.Min(5, prices.Count), Utc = DateTime.UtcNow });
                }
            });
            open.RemoveAll(done.Contains);
        }

        void Observe(JToken item)
        {
            Learn(type, item, false);
            if (PriceOf(item, book.Currency) is not { } price)
                return;
            var id = item.Value<string>("id") ?? string.Empty;
            var stats = new List<string>();
            foreach (var mod in item.SelectToken("item.explicitMods") as JArray ?? new JArray())
            {
                var stat = StatOf(mod);
                stats.Add(stat);
                if (open.FirstOrDefault(m => m.Stat == stat) is not { } wanted || (high && !IsHighRoll(wanted, mod.Value<string>("description") ?? "")))
                    continue;
                seen[stat].Ids.Add(id);
                Lower(seen[stat].Sellers, price);
            }

            if (observedPairs == null)
                return;
            for (var i = 0; i < stats.Count; i++)
            for (var j = i + 1; j < stats.Count; j++)
            {
                var key = PairKey(stats[i], stats[j]);
                if (!observedPairs.TryGetValue(key, out var sellers))
                    observedPairs[key] = sellers = new Dictionary<string, double>();
                Lower(sellers, price);
            }
        }
    }

    private static void Lower(Dictionary<string, double> bySeller, (string Seller, double Chaos) price)
    {
        if (!bySeller.TryGetValue(price.Seller, out var best) || price.Chaos < best)
            bySeller[price.Seller] = price.Chaos;
    }

    internal static bool IsHighRoll(PricedMod mod, string description)
    {
        var number = Regex.Match(CleanLabel(description, 0, 0), @"\d+(\.\d+)?");
        var roll = number.Success ? double.Parse(number.Value, CultureInfo.InvariantCulture) : 1;
        return roll >= Math.Abs(mod.HighRoll) - 0.0001;
    }

    // Frequency sample: how often each modifier shows up on recently listed rare tablets, regardless of price.
    private async Task Sample(PriceBook book, TypePrices type, CancellationToken ct)
    {
        var query = Query(type.Type, new JArray(), "rare", new JObject { ["indexed"] = "desc" });
        var found = await Search(book, query, ct).ConfigureAwait(false);
        var items = new List<JToken>();
        for (var i = 0; i < 30 && i < found.Ids.Length; i += 10)
            items.AddRange(await Fetch(book, found, i, ct).ConfigureAwait(false));

        Commit(book, () =>
        {
            if (type.SampleSize >= 150)
            {
                type.SampleSize /= 2;
                foreach (var mod in type.Mods) mod.Seen /= 2;
            }

            foreach (var item in items)
            {
                Learn(type, item, true);
                type.SampleSize++;
            }

            type.SampleUtc = DateTime.UtcNow;
        });
    }

    private async Task<PricePoint> Price(PriceBook book, TypePrices type, (PricedMod Mod, bool High)[] wanted, CancellationToken ct,
        string rarity = "nonunique")
    {
        var filters = new JArray(wanted.Select(w => Filter(w.Mod, w.High)));
        // Most combinations have few enough listings to search without a limit; bases never do.
        var (found, limit) = await SearchCheapest(book, max => Query(type.Type, filters, rarity, new JObject { ["price"] = "asc" }, UsesFilter(type), false, max),
            wanted.Length == 0 ? StartLimit : null, 10, ct).ConfigureAwait(false);
        var point = new PricePoint { Listed = limit == null && found.Total < MaxExact ? found.Total : 0, MaxPrice = limit ?? 0 };
        if (found.Ids.Length > 0)
        {
            var items = await Fetch(book, found, 0, ct).ConfigureAwait(false);
            lock (_sync)
            {
                foreach (var item in items) Learn(type, item, false);
                (point.Chaos, point.Sellers) = Estimate(items, book.Currency);
            }
        }

        point.Utc = DateTime.UtcNow;
        return point;
    }

    private const double StartLimit = 40; // exalted orbs, 2-4 chaos

    private static double? Raise(double limit) => limit * 5 > 50000 ? null : limit * 5;

    // Narrows the search with a price limit until the site can sort all matches, and widens it again when that leaves
    // fewer than the wanted number of listings. Returns the limit that worked, null for none.
    private async Task<(Found Found, double? Limit)> SearchCheapest(PriceBook book, Func<double?, JObject> query, double? limit, int want, CancellationToken ct)
    {
        double low = 0, high = double.PositiveInfinity;
        for (var attempt = 0; ; attempt++)
        {
            var found = await Search(book, query(limit), ct).ConfigureAwait(false);
            if (found.Total >= MaxExact)
            {
                if (attempt >= 8 || limit < 1.5 || limit < low * 1.2)
                    return (found, limit);
                high = limit ?? double.PositiveInfinity;
                limit = low > 0 ? (limit == null ? low * 3 : Math.Round(Math.Sqrt(low * high), 1)) : limit == null ? StartLimit : Math.Round(limit.Value / 4, 1);
            }
            else if (limit != null && found.Ids.Length < want && attempt < 8 && limit * 1.2 < high)
            {
                low = limit.Value;
                limit = double.IsPositiveInfinity(high) ? Raise(low) : Math.Round(Math.Sqrt(low * high), 1);
            }
            else
                return (found, limit);
        }
    }

    private static JObject Filter(PricedMod mod, bool high)
    {
        var filter = new JObject { ["id"] = "explicit." + mod.Stat };
        if (high)
            filter["value"] = new JObject { [mod.LowerIsBetter ? "max" : "min"] = mod.HighRoll };
        return filter;
    }

    // Used-up tablets are the cheapest listings by far and would drag every price down.
    private static JObject? UsesFilter(TypePrices type) => type.UsesStat.Length == 0 ? null : new JObject
    {
        ["id"] = "implicit." + type.UsesStat, ["value"] = new JObject { ["min"] = type.FullUses },
    };

    public static string TradeUrl(string league, TypePrices type, double maxPrice, params (PricedMod Mod, bool High)[] wanted)
    {
        var query = Query(type.Type, new JArray(wanted.Select(w => Filter(w.Mod, w.High))), "nonunique", new JObject { ["price"] = "asc" }, UsesFilter(type), false, maxPrice > 0 ? maxPrice : null);
        return "https://www.pathofexile.com/trade2/search/poe2/" + Uri.EscapeDataString(league) + "?q=" + Uri.EscapeDataString(query.ToString(Formatting.None));
    }

    internal static (double? Chaos, int Sellers) Estimate(IEnumerable<JToken> items, IReadOnlyDictionary<string, double> currency)
    {
        var bySeller = new Dictionary<string, double>();
        foreach (var item in items)
            if (PriceOf(item, currency) is { } price)
                Lower(bySeller, price);
        return (Typical(bySeller.Values), Math.Min(5, bySeller.Count));
    }

    // Median of the five cheapest distinct sellers: one bait or mispriced listing does not move it.
    private static double? Typical(IReadOnlyCollection<double> prices)
    {
        if (prices.Count == 0)
            return null;
        var cheapest = prices.OrderBy(v => v).Take(5).ToArray();
        return cheapest[cheapest.Length / 2];
    }

    private static (string Seller, double Chaos)? PriceOf(JToken item, IReadOnlyDictionary<string, double> currency)
    {
        var price = item["listing"]?["price"] as JObject;
        var amount = price?.Value<double?>("amount") ?? 0;
        if (amount <= 0 || !currency.TryGetValue(price!.Value<string>("currency") ?? string.Empty, out var rate))
            return null;
        return (item.SelectToken("listing.account.name")?.ToString() ?? string.Empty, amount * rate);
    }

    internal static void Learn(TypePrices type, JToken item, bool count)
    {
        foreach (var mod in item.SelectToken("item.implicitMods") as JArray ?? new JArray())
        {
            if (type.UsesStat.Length > 0 || !(mod.Value<string>("description") ?? "").Contains("remaining"))
                continue;
            type.UsesStat = StatOf(mod);
        }

        foreach (var mod in item.SelectToken("item.explicitMods") as JArray ?? new JArray())
        {
            var stat = StatOf(mod);
            var tier = mod.SelectToken("mods[0].tier")?.ToString() ?? string.Empty;
            if (stat.Length == 0 || (!tier.StartsWith('P') && !tier.StartsWith('S')))
                continue;

            var known = type.Mods.FirstOrDefault(m => m.Stat == stat);
            if (known == null)
            {
                var min = Number(mod.SelectToken("mods[0].magnitudes[0].min")) ?? 1;
                var max = Number(mod.SelectToken("mods[0].magnitudes[0].max")) ?? min;
                known = new PricedMod
                {
                    Stat = stat, Prefix = tier[0] == 'P', Min = Math.Min(min, max), Max = Math.Max(min, max),
                    Label = CleanLabel(mod.Value<string>("description") ?? stat, min, max),
                };
                type.Mods.Add(known);
            }

            if (count)
                known.Seen++;
        }
    }

    private static string StatOf(JToken mod)
    {
        var hash = mod.Value<string>("hash") ?? string.Empty;
        return hash[(hash.LastIndexOf('.') + 1)..];
    }

    private static double? Number(JToken? token) =>
        double.TryParse(token?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    // "[Rarity|Rare] Monsters" -> "Rare Monsters", and the rolled number becomes the modifier's range.
    internal static string CleanLabel(string text, double min, double max)
    {
        text = Regex.Replace(text, @"\[(?:[^\]|]*\|)?([^\]]*)\]", "$1").Replace("\n", " ").Trim();
        if (Math.Abs(max - min) > 0.0001)
        {
            var (a, b) = (Math.Min(Math.Abs(min), Math.Abs(max)), Math.Max(Math.Abs(min), Math.Abs(max)));
            text = new Regex(@"\d+(\.\d+)?").Replace(text, FormattableString.Invariant($"{a}-{b}"), 1);
        }

        return text;
    }

    private static JObject Query(string type, JArray filters, string rarity, JObject sort, JObject? uses = null, bool anyOf = false,
        double? maxPrice = null, JObject? also = null) => new()
    {
        ["query"] = new JObject
        {
            ["status"] = new JObject { ["option"] = "securable" }, // instant buyout only
            ["type"] = type + " Tablet",
            ["stats"] = new JArray(
                anyOf
                    ? new JObject { ["type"] = "count", ["value"] = new JObject { ["min"] = 1 }, ["filters"] = filters }
                    : new JObject { ["type"] = "and", ["filters"] = filters },
                new JObject { ["type"] = "and", ["filters"] = new JArray(new[] { uses, also }.Where(f => f != null)) }),
            ["filters"] = new JObject
            {
                ["type_filters"] = new JObject
                {
                    ["filters"] = new JObject { ["rarity"] = new JObject { ["option"] = rarity } },
                },
                ["trade_filters"] = new JObject
                {
                    ["filters"] = maxPrice == null ? new JObject() : new JObject { ["price"] = new JObject { ["max"] = maxPrice } },
                },
            },
        },
        ["sort"] = sort,
    };

    private sealed record Found(string Id, int Total, string[] Ids);

    private async Task<Found> Search(PriceBook book, JObject query, CancellationToken ct)
    {
        var url = Trade + "search/poe2/" + Uri.EscapeDataString(book.League);
        var json = await Send(book, true, () => new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(query.ToString(Formatting.None), Encoding.UTF8, "application/json"),
        }, ct).ConfigureAwait(false);
        return new Found(json.Value<string>("id") ?? string.Empty, json.Value<int?>("total") ?? 0,
            (json["result"] as JArray)?.Select(x => x.ToString()).ToArray() ?? Array.Empty<string>());
    }

    private async Task<List<JToken>> Fetch(PriceBook book, Found found, int skip, CancellationToken ct)
    {
        var url = Trade + "fetch/" + string.Join(",", found.Ids.Skip(skip).Take(10)) + "?query=" + found.Id;
        var json = await Send(book, false, () => new HttpRequestMessage(HttpMethod.Get, url), ct).ConfigureAwait(false);
        return (json["result"] as JArray)?.Where(x => x.Type == JTokenType.Object).ToList() ?? new List<JToken>();
    }

    private async Task<JObject> Send(PriceBook book, bool search, Func<HttpRequestMessage> request, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            while (true)
            {
                var until = search ? _nextSearchUtc : _nextFetchUtc;
                if (_nextRequestUtc > until) until = _nextRequestUtc;
                if (book.BlockedUntilUtc > until) until = book.BlockedUntilUtc;
                var wait = until - DateTime.UtcNow;
                if (wait <= TimeSpan.Zero) break;
                await Task.Delay(wait < TimeSpan.FromSeconds(5) ? wait : TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }

            _nextRequestUtc = DateTime.UtcNow.AddSeconds(_burstLeft > 0 ? Math.Min(BurstSpacing, SecondsPerRequest) : SecondsPerRequest);
            if (_burstLeft > 0) _burstLeft--;
            lock (_sync) book.LastRequestUtc = DateTime.UtcNow;

            string body;
            HttpResponseMessage response;
            try
            {
                using var message = request();
                response = await _http.SendAsync(message, ct).ConfigureAwait(false);
                body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                if (attempt >= 2)
                    throw new Exception("Trade site unreachable: " + ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                ObeyLimits(response, search);
                if ((int)response.StatusCode == 429)
                {
                    _burstLeft = 0;
                    var retry = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(10);
                    var slower = Math.Min(MaxSpacing, SecondsPerRequest * 1.4);
                    var said = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}, {(search ? "search" : "fetch")}, wait {retry.TotalSeconds:0} s, " + string.Join("; ", response.Headers
                        .Where(h => h.Key.StartsWith("X-Rate-Limit", StringComparison.OrdinalIgnoreCase) || h.Key is "Server" or "Retry-After")
                        .Select(h => h.Key + "=" + string.Join(",", h.Value)));
                    Commit(book, () => (book.BlockedUntilUtc, book.RequestSpacing, book.LastLimit) = (DateTime.UtcNow + retry + TimeSpan.FromSeconds(5), slower, said));
                    if (attempt >= 2)
                        throw new Exception("Trade site keeps rate limiting. Try again later.");
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    string? reason = null;
                    try { reason = JObject.Parse(body).SelectToken("error.message")?.ToString(); } catch (JsonException) { }
                    throw new Exception($"Trade site returned {(int)response.StatusCode}: {reason ?? response.ReasonPhrase}");
                }

                return JObject.Parse(body);
            }
        }
    }

    // Headers look like "5:10:60,30:300:1800" (max:window:ban) with matching "1:10:0,4:300:0" (used:window:active ban).
    // A fifth of every window is left free for the user's own searches in the browser.
    private void ObeyLimits(HttpResponseMessage response, bool search)
    {
        static string? Header(HttpResponseMessage r, string name) => r.Headers.TryGetValues(name, out var v) ? string.Join(",", v) : null;
        foreach (var rule in (Header(response, "X-Rate-Limit-Rules") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var limits = Header(response, $"X-Rate-Limit-{rule.Trim()}")?.Split(',') ?? Array.Empty<string>();
            var states = Header(response, $"X-Rate-Limit-{rule.Trim()}-State")?.Split(',') ?? Array.Empty<string>();
            for (var i = 0; i < Math.Min(limits.Length, states.Length); i++)
            {
                var l = limits[i].Split(':');
                var s = states[i].Split(':');
                if (l.Length < 2 || s.Length < 3 || !int.TryParse(l[0], out var max) || !int.TryParse(l[1], out var window)
                    || !int.TryParse(s[0], out var used) || !int.TryParse(s[2], out var ban))
                    continue;
                var seconds = ban > 0 ? ban : used >= Math.Max(1, max - Math.Max(1, max / 5)) ? Math.Max(1, window / 5) : 0;
                var until = DateTime.UtcNow.AddSeconds(seconds);
                if (search && until > _nextSearchUtc) _nextSearchUtc = until;
                if (!search && until > _nextFetchUtc) _nextFetchUtc = until;
            }
        }
    }

    private async Task LoadBasics(PriceBook book, CancellationToken ct)
    {
        async Task<JObject> Get(string path, string type) => JObject.Parse(await _http.GetStringAsync(
            $"{Ninja}{path}/overview?league={Uri.EscapeDataString(book.League)}&type={type}", ct).ConfigureAwait(false));

        var currency = await Get("exchange/current", "Currency").ConfigureAwait(false);
        var tablets = await Get("stash/current/item", "PrecursorTablets").ConfigureAwait(false);
        var uniques = await Get("stash/current/item", "UniqueTablets").ConfigureAwait(false);

        // Prices are quoted in the "primary" currency (divine); "rates" says how many chaos one of those is worth.
        static double ChaosRate(JObject d) => d.SelectToken("core.rates.chaos")?.Value<double>()
            ?? (d.SelectToken("core.primary")?.ToString() == "chaos" ? 1 : throw new Exception("no chaos rate"));

        var rate = ChaosRate(currency);
        var values = new Dictionary<string, double>();
        foreach (var line in currency["lines"] ?? new JArray())
            if (line.Value<string>("id") is { } id && line.Value<double?>("primaryValue") is { } value)
                values[id] = value * rate;
        values["chaos"] = 1;

        Commit(book, () =>
        {
            book.Currency = values;
            rate = ChaosRate(tablets);
            foreach (var type in book.Types)
            {
                double? Variant(string v) => (tablets["lines"] ?? new JArray())
                    .Where(l => l.Value<string>("name") == type.Type + " Tablet" && l.Value<string>("variant") == v)
                    .Select(l => l.Value<double?>("primaryValue") * rate).FirstOrDefault();
                (type.NinjaNormal, type.NinjaMagic, type.NinjaRare) = (Variant("Normal"), Variant("Magic"), Variant("Rare"));
            }

            rate = ChaosRate(uniques);
            book.Uniques = (uniques["lines"] ?? new JArray()).Select(l => new UniqueTabletPrice
            {
                Name = l.Value<string>("name") ?? string.Empty,
                Base = l.Value<string>("baseType") ?? string.Empty,
                Chaos = (l.Value<double?>("primaryValue") ?? 0) * rate,
                Listed = l.Value<int?>("listingCount") ?? 0,
            }).OrderByDescending(u => u.Chaos).ToList();
            book.BasicsUtc = DateTime.UtcNow;
        });
    }

    private void Commit(PriceBook book, Action change)
    {
        string json;
        lock (_sync)
        {
            change();
            Version++;
            json = JsonConvert.SerializeObject(book);
        }

        try
        {
            Directory.CreateDirectory(_directory);
            var path = BookPath(book.League);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = "Could not save prices: " + ex.Message;
        }
    }

    private string BookPath(string league) =>
        Path.Combine(_directory, "prices_" + string.Concat(league.Select(c => char.IsLetterOrDigit(c) ? c : '_')) + ".json");
}
