using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;
using Newtonsoft.Json;

namespace TabletHelper;

public class TabletHelperSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new ToggleNode(true);

    [Menu("Highlight tablets", "Draws the highlight and labels on tablets that match your rules.")]
    public ToggleNode OverlayEnabled { get; set; } = new ToggleNode(true);
    [IgnoreMenu, Menu("Highlight style")]
    public TabletHighlightMode HighlightMode { get; set; } = TabletHighlightMode.Border;
    [Menu("Highlight thickness"), MenuUnit("px")]
    public RangeNode<int> BorderThickness { get; set; } = new RangeNode<int>(3, 1, 8);
    [Menu("Hide under item tooltip", "Hides the overlay on tablets that the item tooltip covers.")]
    public ToggleNode HideWhenTooltipOverItem { get; set; } = new ToggleNode(true);
    [Menu("Show group name", "Writes the names of the matching groups on the tablet.")]
    public ToggleNode ShowGroupLabel { get; set; } = new ToggleNode(true);
    [Menu("Show uses left", "Adds the number of uses left to the label.")]
    public ToggleNode ShowUsesLeft { get; set; } = new ToggleNode(false);
    [IgnoreMenu, Menu("Label text color")]
    public TabletLabelTextMode LabelTextMode { get; set; } = TabletLabelTextMode.GroupColor;
    [Menu("Label size")]
    public RangeNode<float> LabelScale { get; set; } = new RangeNode<float>(1.0f, 0.5f, 2.0f);
    [Menu("Label outline", "Black outline around the label text.")]
    public ToggleNode LabelOutlineEnabled { get; set; } = new ToggleNode(true);
    [Menu("Label background", "Dark box behind the label.", 1, -1)]
    public ToggleNode LabelBackgroundEnabled { get; set; } = new ToggleNode(true);
    [Menu("Opacity", "0 is invisible, 255 is solid.", 11, 1)]
    public RangeNode<int> LabelBackgroundAlpha { get; set; } = new RangeNode<int>(170, 0, 255);

    [MenuTab("Rules"), Menu("Automatic groups", "Highlights expensive tablets by itself, with their price as the label. The groups follow the loaded prices.", 4, -1)]
    public ToggleNode AutoGroups { get; set; } = new ToggleNode(true);
    [Menu("Load prices by itself", "Only prices that are missing load, in the background. Loaded prices stay as they are until you press Refresh prices.", 40, 4)]
    public ToggleNode AutoLoadPrices { get; set; } = new ToggleNode(true);
    [MenuUnit("chaos"), Menu("From price", "Modifiers and pairs cheaper than this get no automatic group.", 41, 4)]
    public RangeNode<int> AutoMinPrice { get; set; } = new RangeNode<int>(10, 1, 200);
    [Menu("Minimum uses left", "Prices are for unused tablets, which have 10 uses. Lower it to see partly used ones too.", 42, 4)]
    public RangeNode<int> AutoMinUses { get; set; } = new RangeNode<int>(10, 1, 10);
    [IgnoreMenu]
    public List<string> AutoGroupsOff { get; set; } = new List<string>();

    [IgnoreMenu, MenuTab("Rules"), Menu("Highlight rules")]
    public List<TabletTypeSettings> TabletTypes { get; set; } = TabletTypeSettings.CreateDefaults();

    [IgnoreMenu, MenuTab("Prices"), Menu("Show price window")]
    public bool PriceWindowOpen { get; set; }
    [MenuTab("Prices"), Menu("Price window hotkey", "Opens and closes the price window.")]
    public HotkeyNodeV2 PriceWindowHotkey { get; set; } = new HotkeyNodeV2(Keys.None);
    [MenuTab("Prices"), MenuUnit("h"), Menu("Keep prices for", "Prices younger than this are not downloaded again when you press Load or Refresh.")]
    public RangeNode<int> PriceMaxAgeHours { get; set; } = new RangeNode<int>(3, 1, 24);
    [MenuTab("Prices"), Menu("Combinations per type", "How many pairs of modifiers to price for each tablet type. More pairs take longer to load.")]
    public RangeNode<int> PricePairSearches { get; set; } = new RangeNode<int>(10, 0, 40);

    [MenuTab("Advanced"), Menu("Smooth refresh", "Updates the position of known tablets more often than the full scan.", 2, -1)]
    public ToggleNode SmoothUiRefresh { get; set; } = new ToggleNode(true);
    [MenuUnit("ms"), Menu("Position refresh", "How often known tablets are repositioned.", 21, 2)]
    public RangeNode<int> FastRefreshIntervalMs { get; set; } = new RangeNode<int>(60, 16, 250);
    [MenuTab("Advanced"), MenuUnit("ms"), Menu("Full scan", "How often the open panels are searched for new and removed tablets.")]
    public RangeNode<int> ScanIntervalMs { get; set; } = new RangeNode<int>(30, 16, 2000);
    [MenuTab("Advanced"), Menu("Items per tick", "How many new items are read per tick. Lower it if opening a full stash tab stutters.")]
    public RangeNode<int> ItemsPerTick { get; set; } = new RangeNode<int>(20, 1, 200);
    [MenuTab("Advanced"), Menu("Direct tablet stash path", "Reads the special Tablet stash tab from its known place in the game UI.", 3, -1)]
    public ToggleNode UseDirectSpecialStashPath { get; set; } = new ToggleNode(true);
    [Menu("Deep fallback scan", "Slower search. Only needed if the Tablet stash stops highlighting after a patch.", 31, 3)]
    public ToggleNode AllowSpecialStashDeepFallback { get; set; } = new ToggleNode(false);
    [MenuTab("Advanced"), Menu("Log new modifiers", "Writes tablet modifiers it has not seen before to TabletModsDump.txt.")]
    public ToggleNode LogSeenMods { get; set; } = new ToggleNode(false);

    public void EnsureDefaults()
    {
        Enable ??= new ToggleNode(true);
        OverlayEnabled ??= new ToggleNode(true);
        ShowGroupLabel ??= new ToggleNode(true);
        ShowUsesLeft ??= new ToggleNode(false);
        HideWhenTooltipOverItem ??= new ToggleNode(true);
        LabelBackgroundEnabled ??= new ToggleNode(true);
        LabelOutlineEnabled ??= new ToggleNode(true);
        LabelBackgroundAlpha ??= new RangeNode<int>(170, 0, 255);
        SmoothUiRefresh ??= new ToggleNode(true);
        FastRefreshIntervalMs ??= new RangeNode<int>(60, 16, 250);
        ScanIntervalMs ??= new RangeNode<int>(30, 16, 2000);
        ItemsPerTick ??= new RangeNode<int>(20, 1, 200);
        BorderThickness ??= new RangeNode<int>(3, 1, 8);
        LabelScale ??= new RangeNode<float>(1.0f, 0.5f, 2.0f);
        LogSeenMods ??= new ToggleNode(false);
        UseDirectSpecialStashPath ??= new ToggleNode(true);
        AllowSpecialStashDeepFallback ??= new ToggleNode(false);
        PriceWindowHotkey ??= new HotkeyNodeV2(Keys.None);
        AutoGroups ??= new ToggleNode(true);
        AutoLoadPrices ??= new ToggleNode(true);
        AutoMinPrice ??= new RangeNode<int>(10, 1, 200);
        AutoMinUses ??= new RangeNode<int>(10, 1, 10);
        AutoGroupsOff ??= new List<string>();
        PriceMaxAgeHours ??= new RangeNode<int>(3, 1, 24);
        PricePairSearches ??= new RangeNode<int>(10, 0, 40);

        if (!Enum.IsDefined(typeof(TabletHighlightMode), HighlightMode))
            HighlightMode = TabletHighlightMode.Border;
        if (!Enum.IsDefined(typeof(TabletLabelTextMode), LabelTextMode))
            LabelTextMode = TabletLabelTextMode.GroupColor;

        var existingTypes = TabletTypes ?? new List<TabletTypeSettings>();
        var rebuilt = new List<TabletTypeSettings>();

        foreach (var def in TabletTypeSettings.CreateDefaults())
        {
            var matches = existingTypes
                .Where(x => string.Equals(x?.Key, def.Key, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var target = matches.FirstOrDefault() ?? def;
            target.Key = def.Key;
            target.DisplayName = def.DisplayName;

            var mergedGroups = new List<TabletRuleGroup>();
            var seenGroupIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var type in matches)
            {
                if (type?.Groups == null)
                    continue;

                foreach (var group in type.Groups)
                {
                    if (group == null)
                        continue;

                    group.EnsureDefaults();
                    if (!seenGroupIds.Add(group.Id))
                        continue;

                    mergedGroups.Add(group);
                }
            }

            target.Groups = mergedGroups;
            target.EnsureDefaults();
            rebuilt.Add(target);
        }

        TabletTypes = rebuilt;
    }
}

public class TabletTypeSettings
{
    public string Key { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public List<TabletRuleGroup> Groups { get; set; } = new List<TabletRuleGroup>();

    [JsonIgnore]
    public string Header => string.IsNullOrWhiteSpace(DisplayName) ? Key : DisplayName;

    public void EnsureDefaults()
    {
        Groups ??= new List<TabletRuleGroup>();
        foreach (var group in Groups)
            group.EnsureDefaults();
    }

    public static List<TabletTypeSettings> CreateDefaults()
    {
        return new List<TabletTypeSettings>
        {
            new TabletTypeSettings { Key = TabletTypeKeys.Irradiated, DisplayName = "Irradiated Tablet" },
            new TabletTypeSettings { Key = TabletTypeKeys.Breach, DisplayName = "Breach Tablet" },
            new TabletTypeSettings { Key = TabletTypeKeys.Delirium, DisplayName = "Delirium Tablet" },
            new TabletTypeSettings { Key = TabletTypeKeys.Abyss, DisplayName = "Abyss Tablet" },
            new TabletTypeSettings { Key = TabletTypeKeys.Ritual, DisplayName = "Ritual Tablet" },
            new TabletTypeSettings { Key = TabletTypeKeys.Overseer, DisplayName = "Overseer Tablet" },
            new TabletTypeSettings { Key = TabletTypeKeys.Temple, DisplayName = "Temple Tablet" },
            new TabletTypeSettings { Key = TabletTypeKeys.Expedition, DisplayName = "Expedition Tablet" },
            new TabletTypeSettings { Key = TabletTypeKeys.Global, DisplayName = "Global" }
        };
    }
}

public class TabletRuleGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New Group";
    public bool Enabled { get; set; } = true;
    public int MinimumMatchedBonuses { get; set; } = 1;
    public int MinimumUsesLeft { get; set; } = 1;
    public int ColorArgb { get; set; } = Color.DeepSkyBlue.ToArgb();
    public bool HighlightPriority { get; set; } = false;
    public bool Auto { get; set; } // made from prices by TabletAutoRules, replaced when prices change

    // Primary "match" set. The group highlights when at least MinimumMatchedBonuses of these are present.
    public List<string> SelectedBonusIds { get; set; } = new List<string>();

    // Optional "AND" gate. When non-empty, the tablet must also carry at least
    // MinimumRequiredBonuses of these. Empty means the gate is skipped (backward compatible).
    public List<string> RequiredBonusIds { get; set; } = new List<string>();
    public int MinimumRequiredBonuses { get; set; } = 1;

    // Optional "NOT" gate. When non-empty, the tablet is skipped if it carries any of these.
    public List<string> ExcludedBonusIds { get; set; } = new List<string>();

    [JsonIgnore]
    public Color Color
    {
        get => Color.FromArgb(ColorArgb);
        set => ColorArgb = value.ToArgb();
    }

    public void EnsureDefaults()
    {
        if (string.IsNullOrWhiteSpace(Id))
            Id = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(Name))
            Name = "New Group";
        if (MinimumMatchedBonuses < 1)
            MinimumMatchedBonuses = 1;
        if (MinimumRequiredBonuses < 1)
            MinimumRequiredBonuses = 1;
        if (MinimumUsesLeft < 0)
            MinimumUsesLeft = 0;
        SelectedBonusIds ??= new List<string>();
        RequiredBonusIds ??= new List<string>();
        ExcludedBonusIds ??= new List<string>();
    }
}

public enum TabletHighlightMode
{
    Border = 0,
    Cross = 1,
    Star = 2
}

public enum TabletLabelTextMode
{
    White = 0,
    GroupColor = 1
}

internal static class TabletTypeKeys
{
    internal const string Unknown = "Unknown";
    internal const string Irradiated = "Irradiated";
    internal const string Breach = "Breach";
    internal const string Delirium = "Delirium";
    internal const string Abyss = "Abyss";
    internal const string Ritual = "Ritual";
    internal const string Overseer = "Overseer";
    internal const string Temple = "Temple";
    internal const string Expedition = "Expedition";
    internal const string Global = "Global";
}
