#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Hexa.NET.ImGui;

namespace TabletHelper;

internal sealed class TabletPriceWindow
{
    private static readonly Vector4 Gold = new(1f, 0.82f, 0.35f, 1f);
    private static readonly Vector4 Good = new(0.45f, 0.9f, 0.45f, 1f);
    private static readonly Vector4 Bad = new(1f, 0.5f, 0.45f, 1f);
    private const ImGuiTableFlags TableFlags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp;

    private sealed record Cell(string Text, string Url, string Tooltip, bool Highlight);
    private sealed record ModRow(string Label, Cell Any, Cell High);
    private sealed record TypeView(string Bases, string Sample, DateTime Completed, bool HasPrices, List<CraftRow> Crafts, List<ModRow> Mods, List<ModRow> Pairs);
    private sealed record OverviewRow(string Type, string Normal, string Magic, string Rare, string Best, string BestPrice, CraftRow? Craft, DateTime Completed);

    private readonly TabletPriceService _service;
    private readonly TabletHelperSettings _settings;
    private readonly Dictionary<string, TypeView> _views = new();
    private List<OverviewRow> _overview = new();
    private List<UniqueTabletPrice> _uniques = new();
    private readonly SettingsMenu _menu;
    private double _divine;
    private int _version = -1;
    private static readonly string[] Tabs = TabletPriceData.Types.Prepend("Overview").ToArray();
    internal int Tab;

    public TabletPriceWindow(TabletPriceService service, TabletHelperSettings settings, SettingsMenu menu)
    {
        _menu = menu;
        _service = service;
        _settings = settings;
    }

    public void Draw()
    {
        if (!_settings.PriceWindowOpen)
            return;

        _service.EnsureBasics();
        if (_version != _service.Version)
            Rebuild();

        ImGui.SetNextWindowSizeConstraints(new Vector2(560, 300), new Vector2(float.MaxValue, float.MaxValue));
        ImGui.SetNextWindowSize(new Vector2(900, 720), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowPos(new Vector2(200, 120), ImGuiCond.FirstUseEver);
        var open = true;
        if (ImGui.Begin("Tablet prices###tablet_helper_prices", ref open, ImGuiWindowFlags.NoCollapse))
        {
            DrawHeader();
            TabletHelperSettingsUi.WrappedSegments(_menu, "tabs", Tabs, ref Tab);
            var type = Tabs[Tab];
            if (ImGui.BeginChild("##" + type))
            {
                if (Tab == 0)
                    DrawOverview();
                else if (_views.TryGetValue(type, out var view))
                    DrawType(type, view);
            }

            ImGui.EndChild();
        }

        ImGui.End();
        if (!open)
            _settings.PriceWindowOpen = false;
    }

    private void DrawHeader()
    {
        var league = _service.League;
        ImGui.TextDisabled(league.Length == 0 ? "Waiting for the league name (log into a character)." : FormattableString.Invariant($"{league}   |   1 divine = {_divine:0.#}c"));

        var blocked = _service.BlockedUntilUtc - DateTime.UtcNow;
        if (blocked > TimeSpan.Zero)
            ImGui.TextColored(Bad, $"Trade site rate limit: waiting {blocked.Minutes}:{blocked.Seconds:00}. Your own searches in the browser are blocked for as long.");

        var active = _service.ActiveType;
        if (active.Length > 0)
        {
            var minutes = Math.Ceiling(_service.MinutesLeft);
            ImGui.TextColored(Gold, $"Loading {active}, about {minutes:0} min left:");
            ImGui.SameLine();
            ImGui.TextDisabled(_service.Status);
            ImGui.SameLine();
            if (ImGui.SmallButton("Stop"))
                _service.Cancel();
        }

        if (_service.Error.Length > 0)
            ImGui.TextColored(Bad, _service.Error);
    }

    private void DrawOverview()
    {
        if (_menu.AccentButton("Refresh all types"))
            foreach (var type in TabletPriceData.Types)
                _service.RefreshTop(type);
        ImGui.SameLine();
        if (_menu.AccentButton("Full scan of all types"))
            foreach (var type in TabletPriceData.Types)
                _service.Enqueue(type);
        ImGui.SameLine();
        ImGui.TextDisabled("Refresh checks only the most expensive ones, 2-5 minutes per type. A full scan takes around 40 minutes per type.");

        if (ImGui.BeginTable("##overview_table", 8, TableFlags))
        {
            Header(("Tablet", 1.2f), ("Normal", .7f), ("Magic", .7f), ("Rare", .7f), ("Most expensive modifier", 3f), ("Price", .8f), ("Best craft avg.", 1.3f), ("Updated", .9f));
            foreach (var row in _overview)
            {
                ImGui.TableNextRow();
                Text(row.Type);
                Text(row.Normal);
                Text(row.Magic);
                Text(row.Rare);
                Text(row.Best);
                Text(row.BestPrice, Gold);
                if (row.Craft == null)
                    Text("-");
                else
                {
                    Text(Signed(row.Craft.Profit), row.Craft.Profit > 0 ? Good : Bad);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip($"{row.Craft.Method}\nChance to beat the cost: {row.Craft.HitChance:P0}");
                }

                Text(_service.IsQueued(row.Type) ? "loading" : Age(row.Completed));
            }

            ImGui.EndTable();
        }

        _menu.SectionHeader("Unique tablets");
        if (ImGui.BeginTable("##unique_table", 4, TableFlags))
        {
            Header(("Name", 2f), ("Base", 1.5f), ("Price", 1f), ("Listed", 1f));
            foreach (var unique in _uniques)
            {
                ImGui.TableNextRow();
                Text(unique.Name);
                Text(unique.Base);
                Text(Money(unique.Chaos), Gold);
                Text(unique.Listed.ToString(CultureInfo.InvariantCulture));
            }

            ImGui.EndTable();
        }
    }

    private void DrawType(string type, TypeView view)
    {
        if (_service.IsQueued(type))
            ImGui.TextDisabled(_service.ActiveType == type ? "Loading, prices appear as they come in." : "Queued.");
        else if (_menu.AccentButton(view.HasPrices ? "Refresh prices" : "Load prices"))
            _service.RefreshTop(type);
        ImGui.SameLine();
        if (!_service.IsQueued(type) && view.HasPrices)
        {
            if (_menu.AccentButton("Full scan"))
                _service.Enqueue(type);
            ImGui.SameLine();
        }

        ImGui.TextDisabled($"Updated: {Age(view.Completed)}");

        _menu.SectionHeader("Best base to buy");
        ImGui.TextUnformatted(view.Bases);
        if (view.Crafts.Count > 0 && ImGui.BeginTable("##crafts", 5, TableFlags))
        {
            Header(("Method", 3f), ("Cost", .8f), ("Avg. result", .9f), ("Avg. profit", .9f), ("Chance to profit", 1f));
            foreach (var craft in view.Crafts)
            {
                ImGui.TableNextRow();
                Text(craft.Method);
                Text(Money(craft.Cost));
                Text("~" + Money(craft.Average));
                Text(Signed(craft.Profit), craft.Profit > 0 ? Good : Bad);
                Text(craft.HitChance.ToString("P0", CultureInfo.InvariantCulture));
            }

            ImGui.EndTable();
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(.55f, .55f, .55f, 1f));
            ImGui.TextWrapped("Averages are optimistic: they assume every result sells at the listed price. " + view.Sample);
            ImGui.PopStyleColor();
        }

        if (!view.HasPrices)
            return;
        DrawMods("Most expensive mods", "##mods", view.Mods);
        DrawMods("Most expensive combinations", "##pairs", view.Pairs);
    }

    private void DrawMods(string title, string id, List<ModRow> rows)
    {
        _menu.SectionHeader(title);
        if (rows.Count == 0)
        {
            ImGui.TextDisabled("Not loaded yet.");
            return;
        }

        if (!ImGui.BeginTable(id, 3, TableFlags))
            return;
        Header(("Mods", 4f), ("Any roll", 1f), ("High roll", 1.6f));
        for (var i = 0; i < rows.Count; i++)
        {
            ImGui.PushID(i);
            ImGui.TableNextRow();
            Text(rows[i].Label);
            Price(rows[i].Any, "any");
            Price(rows[i].High, "high");
            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private static void Price(Cell cell, string id)
    {
        ImGui.TableNextColumn();
        if (cell.Url.Length == 0)
        {
            ImGui.TextDisabled(cell.Text);
            return;
        }

        if (cell.Highlight) ImGui.PushStyleColor(ImGuiCol.Text, Gold);
        var clicked = ImGui.Selectable($"{cell.Text}##{id}");
        if (cell.Highlight) ImGui.PopStyleColor();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(cell.Tooltip);
        if (!clicked)
            return;
        try { Process.Start(new ProcessStartInfo(cell.Url) { UseShellExecute = true }); }
        catch (Exception) { ImGui.SetClipboardText(cell.Url); }
    }

    private static void Header(params (string Name, float Weight)[] columns)
    {
        foreach (var (name, weight) in columns)
            ImGui.TableSetupColumn(name, ImGuiTableColumnFlags.WidthStretch, weight);
        ImGui.TableHeadersRow();
    }

    private static void Text(string text, Vector4? color = null)
    {
        ImGui.TableNextColumn();
        if (color is { } c) ImGui.PushStyleColor(ImGuiCol.Text, c);
        ImGui.TextUnformatted(text);
        if (color != null) ImGui.PopStyleColor();
    }

    private void Rebuild()
    {
        _service.Read(book =>
        {
            _version = _service.Version;
            _divine = book.ChaosPerDivine;
            _uniques = book.Uniques.ToList();
            _overview = new List<OverviewRow>();
            _views.Clear();
            foreach (var name in TabletPriceData.Types)
            {
                if (book.Find(name) is not { } type)
                    continue;
                var crafts = CraftMath.Build(type, book.Currency);
                var mods = type.Mods.OrderByDescending(m => m.Any?.Chaos ?? -1).ThenByDescending(m => m.Score).ToList();
                var labels = type.Mods.ToDictionary(m => m.Stat);
                var best = mods.FirstOrDefault(m => m.Any?.Chaos != null);
                _overview.Add(new OverviewRow(name, Money(type.Normal?.Chaos ?? type.NinjaNormal), Money(type.Magic?.Chaos ?? type.NinjaMagic),
                    Money(type.Rare?.Chaos ?? type.NinjaRare),
                    best?.Label ?? "-", Money(best?.Any?.Chaos), crafts.FirstOrDefault(), type.UpdatedUtc));

                var modRows = mods.Where(m => m.Any != null).Select(m => new ModRow(
                    $"{m.Label} ({(m.Prefix ? "prefix" : "suffix")})", ToCell(m.Any, "", TabletPriceService.TradeUrl(book.League, type, m.Any!.MaxPrice, (m, false))),
                    ToCell(m.High, m.High == null ? "" : $"  ({RollText(m)})", TabletPriceService.TradeUrl(book.League, type, m.High?.MaxPrice ?? 0, (m, true))))).ToList();
                var pairRows = type.Pairs.Where(p => p.Any != null).OrderByDescending(p => p.Any!.Chaos ?? -1).Take(20).Select(p =>
                {
                    var (a, b) = (labels[p.A], labels[p.B]);
                    var rolls = string.Join(" / ", new[] { a, b }.Where(m => m.HasRange).Select(RollText));
                    return new ModRow(a.Label + "\n" + b.Label, ToCell(p.Any, "", TabletPriceService.TradeUrl(book.League, type, p.Any!.MaxPrice, (a, false), (b, false))),
                        ToCell(p.High, $"  ({rolls})", TabletPriceService.TradeUrl(book.League, type, p.High?.MaxPrice ?? 0, (a, a.HasRange), (b, b.HasRange))));
                }).ToList();

                _views[name] = new TypeView(
                    type.Normal == null
                        ? $"Normal: {Money(type.NinjaNormal)}    Magic: {Money(type.NinjaMagic)}    Rare: {Money(type.NinjaRare)}    (poe.ninja, may include partly used tablets)"
                        : $"Normal: {Money(type.Normal.Chaos)}    Magic: {Money(type.Magic?.Chaos)}    Rare: {Money(type.Rare?.Chaos)}    (cheapest unused, any modifiers)",
                    $"Modifier odds are estimated from {type.SampleSize} listed rare tablets, not from the game's real weights.",
                    type.UpdatedUtc, modRows.Count > 0, crafts, modRows, pairRows);
            }

            return true;
        });
    }

    private static string RollText(PricedMod mod) => FormattableString.Invariant(
        mod.LowerIsBetter ? $"{Math.Abs(mod.HighRoll):0.##}%+ less" : (FormattableString)$"{mod.HighRoll:0.##}+");

    private Cell ToCell(PricePoint? point, string suffix, string url)
    {
        if (point == null)
            return new Cell("-", "", "", false);
        if (point.Chaos is not { } chaos)
            return new Cell("none listed" + suffix, url, "Nobody sells this with instant buyout right now.\nClick to open the search on the trade site.", false);
        var listed = point.Listed == 0 ? "" : $"{point.Listed} listed, ";
        var tooltip = $"{listed}price from the {point.Sellers} cheapest sellers, {Age(point.Utc)}.\nClick to open the search on the trade site.";
        return new Cell((point.IsThin ? "~" : "") + Money(chaos) + suffix, url, tooltip, _divine > 0 && chaos >= _divine / 2);
    }

    private string Money(double? chaos)
    {
        if (chaos is not { } c)
            return "-";
        return PriceText.Format(c, _divine);
    }

    private string Signed(double chaos) => (chaos > 0 ? "+" : "") + Money(chaos);

    private static string Age(DateTime utc)
    {
        if (utc == default)
            return "never";
        var age = DateTime.UtcNow - utc;
        return age.TotalMinutes < 1 ? "just now" : age.TotalHours < 1 ? $"{age.TotalMinutes:0} min ago" : age.TotalDays < 1 ? $"{age.TotalHours:0} h ago" : $"{age.TotalDays:0} d ago";
    }
}
