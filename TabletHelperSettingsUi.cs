#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Numerics;
using Hexa.NET.ImGui;

namespace TabletHelper;

internal enum BonusRole { Match, Require, Exclude }

/// <summary>What the plugin does on behalf of the panel, and the live numbers the panel shows.</summary>
internal sealed record TabletUiHost(Func<(int Cached, int Pending)> Tablets, Action RulesChanged, Action ClearDebugFile, Action ClearCache, string DebugFile);

/// <summary>
/// Settings panel: SettingsMenu.cs draws every setting from its [Menu] label and tooltip, tabs come from [MenuTab]
/// (Overlay / Rules / Prices / Advanced). Drawn by hand on top: the status strip, the two enum rows, the price window
/// switch, the rule editor and the health check.
/// </summary>
internal sealed class TabletHelperSettingsUi
{
    private static readonly Vector4 Good = new(0.45f, 0.9f, 0.45f, 1f);
    private static readonly Vector4 Bad = new(1f, 0.5f, 0.45f, 1f);
    private const float FieldColumn = 180; // wide enough for "Minimum uses left" inside an indented group
    private static readonly string[] HighlightNames = { "Border", "Cross", "Star" };
    private static readonly string[] LabelColorNames = { "White", "Group color" };

    private readonly TabletHelperSettings _settings;
    private readonly TabletPriceService _prices;
    private readonly TabletUiHost _host;
    private readonly Dictionary<string, string> _bonusSearch = new();
    private readonly Dictionary<string, int> _roleTab = new();
    private string _openGroup = string.Empty;
    private int _type;

    public SettingsMenu Menu { get; }

    public TabletHelperSettingsUi(TabletHelperSettings settings, TabletPriceService prices, TabletUiHost host)
    {
        (_settings, _prices, _host) = (settings, prices, host);
        Menu = new SettingsMenu { Accent = new Vector4(0.30f, 0.80f, 0.76f, 1f), RootTabName = "Overlay" }
            .Banner(DrawStatus)
            .Custom(nameof(TabletHelperSettings.HighlightMode), DrawHighlightMode)
            .Custom(nameof(TabletHelperSettings.LabelTextMode), DrawLabelTextMode)
            .Custom(nameof(TabletHelperSettings.TabletTypes), DrawRules)
            .Custom(nameof(TabletHelperSettings.PriceWindowOpen), DrawPriceSwitch)
            .Tab("Advanced", DrawHealthCheck, first: true);
    }

    public void Draw() => Menu.Draw(_settings);

    /// <summary>Segmented buttons that continue on the next line when the panel is too narrow for one.</summary>
    public static bool WrappedSegments(SettingsMenu menu, string id, IReadOnlyList<string> values, ref int selected)
    {
        var room = ImGui.GetContentRegionAvail().X;
        var padding = ImGui.GetStyle().FramePadding.X * 2 + 2;
        var changed = false;
        for (var start = 0; start < values.Count;)
        {
            var end = start;
            var width = 0f;
            while (end < values.Count && (end == start || width + ImGui.CalcTextSize(values[end]).X + padding <= room))
                width += ImGui.CalcTextSize(values[end++]).X + padding;
            var local = selected >= start && selected < end ? selected - start : -1;
            if (menu.Segmented(id + start, values.Skip(start).Take(end - start).ToArray(), ref local))
            {
                selected = start + local;
                changed = true;
            }

            start = end;
        }

        return changed;
    }

    // ---- status strip ----

    private void DrawStatus()
    {
        var (cached, pending) = _host.Tablets();
        Menu.Badge(cached == 1 ? "1 tablet visible" : $"{cached} tablets visible", cached > 0 ? Menu.Accent : Dimmed);
        if (pending > 0)
        {
            ImGui.SameLine();
            Menu.Badge($"{pending} to read", Dimmed);
        }

        ImGui.SameLine();
        var blocked = _prices.BlockedUntilUtc - DateTime.UtcNow;
        if (blocked > TimeSpan.Zero)
            Menu.Badge($"Trade limit, {blocked.Minutes}:{blocked.Seconds:00} left", Bad, "The trade site refuses requests from your connection until then. Loading continues by itself afterwards.");
        else if (_prices.ActiveType.Length > 0)
            Menu.Badge($"Loading {_prices.ActiveType} prices", Good, _prices.Status);
        else
            Menu.Badge("No prices loading", Dimmed);
        ImGui.Spacing();
    }

    private static Vector4 Dimmed => ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled];

    // ---- rows for plain properties ----

    private void DrawHighlightMode()
    {
        SettingsMenu.Label("Highlight style", "Border frames the item, Cross draws an X over it, Star puts a marker in its top-left corner.");
        ImGui.SameLine(Menu.ControlColumn);
        var value = (int)_settings.HighlightMode;
        if (Menu.Segmented("highlight", HighlightNames, ref value))
            _settings.HighlightMode = (TabletHighlightMode)value;
    }

    private void DrawLabelTextMode()
    {
        SettingsMenu.Label("Label text color", "Color of the group name drawn on the tablet.");
        ImGui.SameLine(Menu.ControlColumn);
        var value = (int)_settings.LabelTextMode;
        if (Menu.Segmented("labelcolor", LabelColorNames, ref value))
            _settings.LabelTextMode = (TabletLabelTextMode)value;
    }

    private void DrawPriceSwitch()
    {
        SettingsMenu.Label("Show price window", "Separate window with tablet, modifier and combination prices.");
        ImGui.SameLine(Menu.ControlColumn);
        var open = _settings.PriceWindowOpen;
        if (Menu.PillToggle("##price_window", ref open, "PriceWindowOpen"))
            _settings.PriceWindowOpen = open;
        Help("Prices come from poe.ninja and the official trade site. The automatic groups in Rules load what they need by themselves; press Load in the price window for everything.");
    }

    // ---- rules ----

    private void DrawRules()
    {
        var types = _settings.TabletTypes;
        _type = Math.Clamp(_type, 0, types.Count - 1);
        var names = types.Select(t => t.Groups.Count > 0 ? $"{t.Key} ({t.Groups.Count})" : t.Key).ToArray();
        WrappedSegments(Menu, "types", names, ref _type);

        var type = types[_type];
        ImGui.PushID(type.Key);
        Menu.SectionHeader(type.Header);
        var enabled = type.Enabled;
        if (Toggle("Highlight these tablets", ref enabled, "type:" + type.Key))
        {
            type.Enabled = enabled;
            _host.RulesChanged();
        }

        if (type.Key != TabletTypeKeys.Global)
            DrawAutoGroups(type);

        Menu.SectionHeader("Your groups");
        if (Menu.AccentButton("Add group"))
        {
            var group = new TabletRuleGroup { Name = NextGroupName(type), Color = DefaultColor(type.Groups.Count(g => !g.Auto)) };
            type.Groups.Add(group);
            _openGroup = group.Id;
            _host.RulesChanged();
        }

        var first = type.Groups.Count(g => g.Auto);
        Help(type.Groups.Count == first
            ? "No groups yet. A group is a rule: pick the bonuses you want, and tablets that have them are highlighted in the group's color."
            : "All matching groups are named on the tablet. Priority groups decide the highlight color first.");

        for (var i = first; i < type.Groups.Count; i++)
            if (!DrawGroup(type, i))
                break; // the list changed, draw the rest next frame
        ImGui.PopID();
    }

    private void DrawAutoGroups(TabletTypeSettings type)
    {
        Menu.SectionHeader("Automatic groups");
        if (!_settings.AutoGroups.Value)
        {
            Help("Turned off above.");
            return;
        }

        var (priced, oldest, topChecked) = _prices.Read(b =>
        {
            var points = (b.Find(type.Key)?.Mods ?? new List<PricedMod>()).Where(m => m.Any != null).ToList();
            return (points.Count, points.Count == 0 ? default : points.Min(m => m.Any!.Utc), b.Find(type.Key)?.TopRefreshedUtc ?? default);
        });
        if (_prices.IsQueued(type.Key))
            Help(_prices.ActiveType == type.Key ? "Loading prices: " + _prices.Status : "Waiting to load prices.");
        else
        {
            if (Menu.AccentButton(priced == 0 ? "Load prices" : "Refresh prices"))
                _prices.RefreshTop(type.Key);
            if (ImGui.IsItemHovered())
                SettingsMenu.Tooltip("Checks only the most expensive groups again, 3 to 6 per type. Takes about 2 minutes for one type.");
            ImGui.SameLine();
            if (Menu.AccentButton("Refresh all types"))
                foreach (var t in _settings.TabletTypes.Where(t => t.Key != TabletTypeKeys.Global))
                    _prices.RefreshTop(t.Key);
            if (ImGui.IsItemHovered())
                SettingsMenu.Tooltip("Checks only the most expensive groups of every type again. Takes about half an hour.");
            ImGui.SameLine();
            if (Menu.AccentButton("Full scan"))
                _prices.Enqueue(type.Key, quick: true);
            if (ImGui.IsItemHovered())
                SettingsMenu.Tooltip("Prices everything of this type again and finds new expensive modifiers and pairs. Takes 20-25 minutes.");
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            SettingsMenu.Dim(_prices.League.Length == 0 ? "Log into a character first." : priced == 0 ? "20-25 minutes, in the background."
                : (topChecked > oldest ? $"Top prices from {topChecked.ToLocalTime():dd.MM HH:mm}, others" : "Prices") + $" from {oldest.ToLocalTime():dd.MM HH:mm}.");
        }

        var groups = type.Groups.Where(g => g.Auto).ToList();
        if (groups.Count == 0)
            Help(priced == 0 ? _settings.AutoLoadPrices.Value ? "No prices for this type yet. They load by themselves, one type after another."
                    : "No prices for this type yet, so nothing is highlighted automatically."
                : $"No modifier or pair sells for {_settings.AutoMinPrice.Value} chaos or more.");
        foreach (var group in groups)
        {
            var on = group.Enabled;
            var y = ImGui.GetCursorPosY();
            var flipped = Menu.PillToggle("##" + group.Id, ref on, group.Id);
            ImGui.SameLine(56);
            ImGui.SetCursorPosY(y);
            ImGui.AlignTextToFramePadding();
            if (flipped)
            {
                TabletAutoRules.SetEnabled(_settings, type.Key, group, on);
                _host.RulesChanged();
            }

            SettingsMenu.Text(ToVector(group.Color), group.Name);
            ImGui.SameLine(120);
            ImGui.TextUnformatted(string.Join("  +  ", group.SelectedBonusIds.Select(id => TabletBonusCatalog.Find(type.Key, id)?.Label ?? id)));
        }
    }

    private bool DrawGroup(TabletTypeSettings type, int index)
    {
        var group = type.Groups[index];
        ImGui.PushID(group.Id);
        try
        {
            var color = ToVector(group.Color);
            if (ImGui.ColorEdit4("##color", ref color, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar))
            {
                group.Color = ToColor(color);
                _host.RulesChanged();
            }

            if (ImGui.IsItemHovered())
                SettingsMenu.Tooltip("Group color");
            ImGui.SameLine();
            if (_openGroup == group.Id)
            {
                ImGui.SetNextItemOpen(true, ImGuiCond.Always);
                _openGroup = string.Empty;
            }

            if (!ImGui.CollapsingHeader(GroupHeader(group) + "###group"))
                return true;

            ImGui.Indent(14);
            try { return DrawGroupBody(type, index, group); }
            finally { ImGui.Unindent(14); }
        }
        finally { ImGui.PopID(); }
    }

    private bool DrawGroupBody(TabletTypeSettings type, int index, TabletRuleGroup group)
    {
        var enabled = group.Enabled;
        if (Toggle("Enabled", ref enabled, "group:" + group.Id))
        {
            group.Enabled = enabled;
            _host.RulesChanged();
        }

        ImGui.SameLine(0, 24);
        var priority = group.HighlightPriority;
        if (Toggle("Priority", ref priority, "priority:" + group.Id, "When this group matches, its color is used before groups without priority."))
        {
            group.HighlightPriority = priority;
            _host.RulesChanged();
        }

        ImGui.SameLine(0, 24);
        var target = index;
        if (Menu.AccentButton("Up")) target = index - 1;
        ImGui.SameLine();
        if (Menu.AccentButton("Down")) target = index + 1;
        if (target != index && target >= type.Groups.Count(g => g.Auto) && target < type.Groups.Count)
        {
            (type.Groups[target], type.Groups[index]) = (type.Groups[index], type.Groups[target]);
            _host.RulesChanged();
            return false;
        }

        ImGui.SameLine();
        if (Menu.AccentButton("Delete"))
        {
            type.Groups.RemoveAt(index);
            _host.RulesChanged();
            return false;
        }

        SettingsMenu.Label("Name");
        ImGui.SameLine(FieldColumn);
        ImGui.SetNextItemWidth(260);
        var name = group.Name;
        if (ImGui.InputText("##name", ref name, 96))
        {
            group.Name = name;
            _host.RulesChanged();
        }

        Number("Minimum uses left", "Tablets with fewer uses left are not highlighted.", group.MinimumUsesLeft, 0, v => group.MinimumUsesLeft = v);

        var roles = new[]
        {
            $"Match ({group.SelectedBonusIds.Count})", $"Require ({group.RequiredBonusIds.Count})", $"Exclude ({group.ExcludedBonusIds.Count})",
        };
        _roleTab.TryGetValue(group.Id, out var role);
        ImGui.Spacing();
        if (Menu.Segmented("roles", roles, ref role))
            _roleTab[group.Id] = role;
        DrawRole(type.Key, group, (BonusRole)role);
        ImGui.Spacing();
        return true;
    }

    private void DrawRole(string typeKey, TabletRuleGroup group, BonusRole role)
    {
        switch (role)
        {
            case BonusRole.Require:
                Help("The tablet must also have at least this many of these. Leave empty to ignore.");
                Number("Minimum required", null, group.MinimumRequiredBonuses, 1, v => group.MinimumRequiredBonuses = v);
                break;
            case BonusRole.Exclude:
                Help(group.SelectedBonusIds.Count == 0
                    ? "This group has no Match bonuses, so it is a blocklist: a tablet with any of these is never highlighted (on Global: no tablet of any type)."
                    : "The group is skipped when the tablet has any of these. Match and Require selections are kept.");
                break;
            default:
                Help(group.SelectedBonusIds.Count == 0 && group.ExcludedBonusIds.Count > 0
                    ? "Nothing to match, but Exclude is set: this group works as a blocklist."
                    : "Highlight when at least this many of these are present.");
                Number("Minimum to match", null, group.MinimumMatchedBonuses, 1, v => group.MinimumMatchedBonuses = v);
                break;
        }

        var list = RoleList(group, role);
        var key = group.Id + role;
        var search = _bonusSearch.GetValueOrDefault(key, string.Empty);
        ImGui.SetNextItemWidth(300);
        if (ImGui.InputTextWithHint("##search" + role, "Search bonuses...", ref search, 128))
            _bonusSearch[key] = search;
        ImGui.SameLine();
        if (Menu.AccentButton("Clear selection") && list.Count > 0)
        {
            list.Clear();
            _host.RulesChanged();
        }

        var bonuses = TabletBonusCatalog.GetBonusesFor(typeKey).Where(b => b.MatchesSearch(search)).ToList();
        if (ImGui.BeginChild("##bonuses" + role, new Vector2(0, Math.Clamp(bonuses.Count * 24 + 28, 140, 360)), ImGuiChildFlags.Borders))
        {
            ImGui.PushStyleColor(ImGuiCol.CheckMark, role switch
            {
                BonusRole.Require => new Vector4(0.40f, 0.80f, 1.00f, 1f),
                BonusRole.Exclude => Bad,
                _ => Good,
            });
            foreach (var bonus in bonuses)
            {
                var selected = list.Contains(bonus.Id, StringComparer.OrdinalIgnoreCase);
                // Exclude is a soft veto: ticking it never removes the Match or Require entry for the same bonus.
                if (ImGui.Checkbox($"{bonus.Label}##{bonus.Id}", ref selected))
                {
                    if (selected) list.Add(bonus.Id);
                    else list.RemoveAll(x => string.Equals(x, bonus.Id, StringComparison.OrdinalIgnoreCase));
                    _host.RulesChanged();
                }

                if (ImGui.IsItemHovered())
                    SettingsMenu.Tooltip($"{bonus.Category} | {bonus.Id}{OtherRoles(group, role, bonus.Id)}");
            }

            if (bonuses.Count == 0)
                SettingsMenu.Dim("No bonuses match the search.");
            ImGui.PopStyleColor();
        }

        ImGui.EndChild();
    }

    private static string OtherRoles(TabletRuleGroup group, BonusRole role, string bonusId)
    {
        bool In(BonusRole other) => other != role && RoleList(group, other).Contains(bonusId, StringComparer.OrdinalIgnoreCase);
        var text = string.Empty;
        if (In(BonusRole.Match)) text += "\nAlso selected in Match.";
        if (In(BonusRole.Require)) text += "\nAlso selected in Require.";
        if (In(BonusRole.Exclude)) text += "\nExcluded by this group, so it blocks the tablet until you clear Exclude.";
        return text;
    }

    private static List<string> RoleList(TabletRuleGroup group, BonusRole role) => role switch
    {
        BonusRole.Require => group.RequiredBonusIds,
        BonusRole.Exclude => group.ExcludedBonusIds,
        _ => group.SelectedBonusIds,
    };

    private static string GroupHeader(TabletRuleGroup group)
    {
        var (match, require, exclude) = (group.SelectedBonusIds.Count, group.RequiredBonusIds.Count, group.ExcludedBonusIds.Count);
        if (match == 0 && exclude > 0)
            return $"{group.Name}  -  blocklist, {exclude} excluded";
        return $"{group.Name}  -  {match} to match" + (require > 0 ? $", {require} required" : "") + (exclude > 0 ? $", {exclude} excluded" : "");
    }

    private static string NextGroupName(TabletTypeSettings type)
    {
        var next = 1;
        while (type.Groups.Any(g => string.Equals(g.Name?.Trim(), $"Group {next}", StringComparison.OrdinalIgnoreCase)))
            next++;
        return $"Group {next}";
    }

    private static Color DefaultColor(int index)
    {
        var colors = new[] { Color.DeepSkyBlue, Color.LimeGreen, Color.Gold, Color.OrangeRed, Color.MediumOrchid, Color.White, Color.HotPink };
        return colors[index % colors.Length];
    }

    // ---- health check ----

    private void DrawHealthCheck()
    {
        Menu.SectionHeader("Health Check");
        var league = _prices.League;
        var divine = _prices.Read(b => b.ChaosPerDivine);
        var limit = _prices.Read(b => b.LastLimit);
        var blocked = _prices.BlockedUntilUtc > DateTime.UtcNow;
        Row(league.Length > 0, "League", league, "not read yet, open the price window while in game");
        Row(divine > 0, "poe.ninja", FormattableString.Invariant($"1 divine = {divine:0.#} chaos"), "no prices yet, open the price window while in game");
        Row(!blocked, "Trade site", FormattableString.Invariant($"available, one request every {_prices.SecondsPerRequest:0} s"),
            $"refuses requests until {_prices.BlockedUntilUtc.ToLocalTime():HH:mm}, then loading continues");
        if (limit.Length > 0)
            Help("Last trade limit: " + limit);

        Menu.SectionHeader("Maintenance");
        if (Menu.AccentButton("Clear tablet cache"))
            _host.ClearCache();
        if (ImGui.IsItemHovered())
            SettingsMenu.Tooltip("Forgets every tablet read so far and reads the visible ones again.");
        ImGui.SameLine();
        if (Menu.AccentButton("Clear debug file"))
            _host.ClearDebugFile();
        if (ImGui.IsItemHovered())
            SettingsMenu.Tooltip(_host.DebugFile);
        Help("Settings GUI engine by ParogDev");
    }

    private static void Row(bool ok, string name, string status, string fallback)
    {
        SettingsMenu.Text(ok ? Good : Bad, ok ? "OK" : "--");
        ImGui.SameLine(34);
        ImGui.TextUnformatted(name);
        ImGui.SameLine(120);
        SettingsMenu.Dim(ok ? status : fallback);
    }

    // ---- helpers ----

    private bool Toggle(string label, ref bool value, string key, string? tip = null)
    {
        var y = ImGui.GetCursorPosY();
        var changed = Menu.PillToggle("##" + key, ref value, key);
        ImGui.SameLine();
        ImGui.SetCursorPosY(y);
        SettingsMenu.Label(label, tip);
        return changed;
    }

    private void Number(string label, string? tip, int value, int min, Action<int> set)
    {
        SettingsMenu.Label(label, tip);
        ImGui.SameLine(FieldColumn);
        ImGui.SetNextItemWidth(110);
        if (!ImGui.InputInt("##" + label, ref value, 1, 1))
            return;
        set(Math.Clamp(value, min, 20));
        _host.RulesChanged();
    }

    private static void Help(string text)
    {
        ImGui.PushTextWrapPos(0);
        SettingsMenu.Dim(text);
        ImGui.PopTextWrapPos();
    }

    private static Vector4 ToVector(Color c) => new(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);
    private static Color ToColor(Vector4 v)
    {
        static int Byte(float f) => Math.Clamp((int)MathF.Round(f * 255f), 0, 255);
        return Color.FromArgb(Byte(v.W), Byte(v.X), Byte(v.Y), Byte(v.Z));
    }
}
