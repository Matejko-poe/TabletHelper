#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace TabletHelper;

/// <summary>
/// Highlight groups made from the loaded prices: one per modifier, and one per pair of modifiers, that sells for at
/// least the configured price. They live in the same list as the user's own groups, in front of them and most expensive
/// first, and are rebuilt whenever prices change. Only their on/off switch belongs to the user.
/// </summary>
internal static class TabletAutoRules
{
    private const string IdPrefix = "auto:";

    // A pair is worth a group of its own when it sells for clearly more than its better half.
    private const double PairPremium = TabletPriceData.PairPremium;

    // Trade stat -> id in TabletBonusCatalog. Matched by statistic and roll range against the game's own modifier table.
    private static readonly Dictionary<string, string> BonusOfStat = new()
    {
        ["stat_2306002879"] = "TowerDroppedItemRarityIncrease", ["stat_2065500219"] = "TowerMonsterEffectiveness",
        ["stat_57434274"] = "TowerExperienceGainIncrease", ["stat_3793155082"] = "TowerRarePackIncrease",
        ["stat_3873704640"] = "TowerMagicPackIncrease", ["stat_1276056105"] = "TowerDroppedGoldIncrease",
        ["stat_2017682521"] = "TowerPackSizeIncrease", ["stat_4142653832"] = "TowerMonsterRarityIncrease",
        ["stat_231864447"] = "TowerRareChestCount", ["stat_2839545956"] = "TowerAdditionalStoneCircle",
        ["stat_3550168289"] = "TowerAdditionalExile", ["stat_358129101"] = "TowerAdditionalAzmeriWisp",
        ["stat_395808938"] = "TowerAdditionalEssence", ["stat_588512487"] = "TowerMapAdditionalModifier",
        ["stat_2777224821"] = "TowerMapDroppedMapsIncrease", ["stat_3371085671"] = "TowerMapAdditionalUniqueMonsterModifier",
        ["stat_3815617979"] = "TowerAdditionalSpiritChance", ["stat_1825943485"] = "TowerAdditionalEssenceChance",
        ["stat_1352729973"] = "TowerAdditionalExileChance", ["stat_689816330"] = "TowerAdditionalShrineChance",
        ["stat_4279535856"] = "TowerAdditionalStrongboxChance", ["stat_267210597"] = "TowerStoneCircleChance",
        ["stat_1468737867"] = "TowerAdditionalShrine", ["stat_3240183538"] = "TowerAdditionalStrongbox",
        // Breach
        ["stat_2895378479"] = "TowerBreachRareMonsterPotency", ["stat_1210760818"] = "TowerBreachMonsterQuantity",
        ["stat_2778285247"] = "TowerBreachHivebloodQuantity", ["stat_472809816"] = "TowerBreachWombgiftQuantity",
        ["stat_2433436306"] = "TowerBreachBossChance", ["stat_3762913035"] = "TowerBreachAdditionalRares",
        ["stat_2889272422"] = "TowerBreachWombgiftLevelChance",
        // Delirium
        ["stat_3962960008"] = "TowerDeliriumBossChance", ["stat_551040294"] = "TowerDeliriumDoodadsIncrease",
        ["stat_3836551197"] = "TowerDeliriumMonsterSplinterIncrease", ["stat_3465791711"] = "TowerDeliriumPackSizeIncrease",
        ["stat_900933517"] = "TowerDeliriumAdditionalShardsChance", ["stat_1769611692"] = "TowerDeliriumDifficultyIncrease",
        ["stat_3350944114"] = "TowerDeliriumFogPersistence", ["stat_3226351972"] = "TowerDeliriumFogDissipationDelayNew", ["stat_2323782229"] = "TowerDeliriumRareMonsterPause",
        // Abyss
        ["stat_2722831300"] = "TowerAbyssDepthsChance", ["stat_664606484"] = "TowerAbyssEffectivenessPerChasm",
        ["stat_944630113"] = "TowerAbyssMonsterIncrease", ["stat_1710200734"] = "TowerAbyssExtraTickets",
        ["stat_243380454"] = "TowerAbyssRareMonsterIncrease", ["stat_2890355696"] = "TowerAbyss4AdditionalChance",
        ["stat_1070816711"] = "TowerAbyssAdditionalChance", ["stat_2789248444"] = "TowerAbyssExtraModifiers",
        ["stat_4256531808"] = "TowerAbyssIncreasedRewards",
        // Ritual (the game's names for the magic and rare monster modifiers are swapped)
        ["stat_4219853180"] = "TowerRitualOmenChance", ["stat_2282052746"] = "TowerRitualRerollCostIncrease",
        ["stat_159726667"] = "TowerRitualTributeIncrease", ["stat_3979184174"] = "TowerRitualMagicMonsters",
        ["stat_1345835998"] = "TowerRitualDeferCostIncrease", ["stat_1031644647"] = "TowerRitualRareMonsters",
        ["stat_120737942"] = "TowerRitualAdditionalReroll", ["stat_937291386"] = "TowerRitualChanceForNoCost",
        ["stat_28208665"] = "TowerRitualDeferSpeed",
        // Overseer
        ["stat_3119172063"] = "TowerMapBossQuantity", ["stat_4255069232"] = "TowerMapBossRarity",
        ["stat_3860150265"] = "TowerMapBossExperience", ["stat_1457896329"] = "TowerMapBossWaystoneChance",
        ["stat_3040603554"] = "TowerMapBossAdditionalStrongbox", ["stat_775597083"] = "TowerMapBossAdditionalSpirit",
        ["stat_3042527515"] = "TowerMapBossAdditionalShrine", ["stat_2162684861"] = "TowerMapBossAdditionalEssence",
        // Temple
        ["stat_3294218801"] = "TowerIncursionExtraPacks", ["stat_1359775981"] = "TowerIncursionExtraPacksChance",
        ["stat_3937291366"] = "TowerIncursionBossChance", ["stat_1940774881"] = "TowerIncursionTokenChance",
        ["stat_890040946"] = "TowerIncursionPackSize", ["stat_2514439422"] = "TowerIncursionRareChestChance",
        ["stat_632698321"] = "TowerIncursionSecondaryEncounters",
        // Expedition
        ["stat_3039133122"] = "TowerExpeditionExplosionRadius", ["stat_1083387327"] = "TowerExpeditionLogbookIncrease",
        ["stat_1640965354"] = "TowerExpeditionRunicMonsters", ["stat_3520418269"] = "TowerExpeditionIncreasedVerisium",
        ["stat_3963944561"] = "TowerExpeditionUnearthedRares", ["stat_1109460697"] = "TowerExpeditionAdditionalSentinels",
        ["stat_2905096233"] = "TowerExpeditionIncreasedMonsterRarity", ["stat_1183698646"] = "TowerExpeditionFrozenBosses",
        ["stat_181823691"] = "TowerExpeditionBuriedStrongboxes", ["stat_2852112245"] = "TowerExpeditionVaalRemnants",
        ["stat_3653794255"] = "TowerExpeditionChanceForVerisiumRemnant", ["stat_779964546"] = "TowerExpeditionChanceForTwinnedElites",
        ["stat_3871299443"] = "TowerExpedition2RunicModPassoverChance",
    };

    public static string? BonusId(string typeKey, string stat) =>
        BonusOfStat.TryGetValue(stat, out var id) && TabletBonusCatalog.Find(typeKey, id) != null ? id : null;

    /// <summary>Replaces the automatic groups of every type. True when a rule changed, so cached matches are stale.</summary>
    public static bool Update(TabletHelperSettings settings, PriceBook book)
    {
        var changed = false;
        foreach (var type in settings.TabletTypes)
        {
            var old = type.Groups.Where(g => g.Auto).ToList();
            var fresh = settings.AutoGroups.Value && book.Find(type.Key) is { } prices
                ? Build(type.Key, prices, book.ChaosPerDivine, settings.AutoMinPrice.Value, settings.AutoMinUses.Value)
                : new List<TabletRuleGroup>();
            foreach (var group in fresh)
                group.Enabled = !settings.AutoGroupsOff.Contains(Key(type.Key, group));
            if (old.Select(Signature).SequenceEqual(fresh.Select(Signature)))
                continue;
            type.Groups.RemoveAll(g => g.Auto);
            type.Groups.InsertRange(0, fresh);
            changed = true;
        }

        return changed;
    }

    public static void SetEnabled(TabletHelperSettings settings, string typeKey, TabletRuleGroup group, bool enabled)
    {
        group.Enabled = enabled;
        settings.AutoGroupsOff.Remove(Key(typeKey, group));
        if (!enabled)
            settings.AutoGroupsOff.Add(Key(typeKey, group));
    }

    internal static List<TabletRuleGroup> Build(string typeKey, TypePrices prices, double divine, double minPrice, int minUses)
    {
        var found = new List<(double Price, string[] Ids)>();
        double Price(string stat) => prices.Mods.FirstOrDefault(m => m.Stat == stat)?.Any?.Chaos ?? 0;
        foreach (var mod in prices.Mods)
            if (mod.Any?.Chaos is { } price && price >= minPrice && BonusId(typeKey, mod.Stat) is { } id)
                found.Add((price, new[] { id }));
        foreach (var pair in prices.Pairs)
            if (pair.Any?.Chaos is { } price && price >= minPrice && price >= PairPremium * Math.Max(Price(pair.A), Price(pair.B))
                && BonusId(typeKey, pair.A) is { } a && BonusId(typeKey, pair.B) is { } b)
                found.Add((price, new[] { a, b }));

        return found.OrderByDescending(f => f.Price).Select(f => new TabletRuleGroup
        {
            Id = IdPrefix + typeKey + ":" + string.Join("+", f.Ids),
            Auto = true,
            Name = PriceText.Format(f.Price, divine) + "+", // the cheapest ones cost this much, better tablets sell for more
            SelectedBonusIds = f.Ids.ToList(),
            MinimumMatchedBonuses = f.Ids.Length,
            MinimumUsesLeft = minUses,
            Color = divine > 0 && f.Price >= 5 * divine ? Color.FromArgb(255, 80, 200)
                : divine > 0 && f.Price >= divine ? Color.Gold
                : Color.LimeGreen,
        }).ToList();
    }

    private static string Key(string typeKey, TabletRuleGroup group) => typeKey + ":" + string.Join("+", group.SelectedBonusIds);

    private static string Signature(TabletRuleGroup g) =>
        $"{g.Id}|{g.Name}|{g.Enabled}|{g.ColorArgb}|{g.MinimumUsesLeft}|{g.MinimumMatchedBonuses}";
}
