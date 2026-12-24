using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using ExileCore2;
using ExileCore2.PoEMemory.Elements;
using ExileCore2.PoEMemory.Elements.InventoryElements;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using Hexa.NET.ImGui;
using RectangleF = ExileCore2.Shared.RectangleF;

namespace TabletHelper;

public unsafe class TabletHelper : BaseSettingsPlugin<TabletHelperSettings>
{
    private readonly Dictionary<long, TabletItem> _tablets = new Dictionary<long, TabletItem>();
    private readonly Dictionary<long, CachedTabletMatches> _matchCache = new Dictionary<long, CachedTabletMatches>();
    private readonly HashSet<long> _discarded = new HashSet<long>();
    private readonly Queue<VisibleItemRef> _pending = new Queue<VisibleItemRef>();
    private readonly HashSet<long> _pendingKeys = new HashSet<long>();
    private readonly HashSet<string> _loggedMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private bool _debugFileWriteFailed;

    // Legacy full path is kept as a fallback. The preferred path is dynamic:
    // StashElement.StashInventoryPanel.Children[IndexVisibleStash] -> 0 -> 0 -> 0 -> 1 -> 0 -> 0 -> 0.
    private static readonly int[] LegacySpecialTabletStashItemsContainerPath = { 2, 0, 0, 0, 1, 1, 6, 0, 0, 0, 1, 0, 0, 0 };
    private static readonly int[] SpecialTabletStashItemsRelativePath = { 0, 0, 0, 1, 0, 0, 0 };
    private const int MaxSpecialStashTargetedScanNodes = 900;
    private const int MaxSpecialStashTargetedScanDepth = 12;

    private InventoryElement? _inventoryPanel;
    private StashElement? _stashPanel;
    private StashElement? _guildStashPanel;
    private VendorStashTabContainer? _merchantPanel;
    private StashElement? _ownMerchantPanel;

    // A tablet is read this long after it appears, so the game has finished writing it.
    private const int SettleMs = 200;
    private const int ChangeCheckMs = 250;

    private long _lastChangeCheckMs;
    private long _lastFastRefreshMs;
    private long _lastFullScanMs;
    private int _lastContextHash;
    private int _settingsVersion = 1;

    private TabletPriceService _prices;
    private TabletPriceWindow _priceWindow;
    private TabletHelperSettingsUi _settingsUi;
    private (int Prices, bool On, int MinPrice, int MinUses) _autoRulesFor = (-1, false, 0, 0);
    private long _lastLeagueCheckMs;

    private IngameState InGameState => GameController.IngameState;

    public override bool Initialise()
    {
        Settings.EnsureDefaults();
        LoadExistingDebugKeys();
        _prices = new TabletPriceService(ConfigDirectory);
        _settingsUi = new TabletHelperSettingsUi(Settings, _prices, new TabletUiHost(
            () => (_tablets.Count, _pending.Count), MarkMatchingSettingsChanged, ClearDebugDumpFile, ClearRuntimeState, GetDebugDumpPath()));
        _priceWindow = new TabletPriceWindow(_prices, Settings, _settingsUi.Menu);
        return base.Initialise();
    }

    public override void OnUnload()
    {
        _prices?.Dispose();
        base.OnUnload();
    }

    private void DrawPriceWindow()
    {
        if (_priceWindow == null)
            return;

        if (Settings.PriceWindowHotkey.PressedOnce())
            Settings.PriceWindowOpen = !Settings.PriceWindowOpen;
        if (Settings.PriceWindowOpen)
            _priceWindow.Draw();
    }

    private void UpdatePrices()
    {
        if (_prices == null)
            return;

        _prices.MaxAgeHours = Settings.PriceMaxAgeHours.Value;
        _prices.PairSearches = Settings.PricePairSearches.Value;
        var now = Environment.TickCount64;
        if (now - _lastLeagueCheckMs >= 1000)
        {
            _lastLeagueCheckMs = now;
            _prices.SetLeague(GetTradeLeague());
            if (Settings.AutoGroups.Value && Settings.AutoLoadPrices.Value)
                _prices.LoadNextMissing(TabletPriceData.Types.Where(t => Settings.TabletTypes.Any(r => r.Key == t && r.Enabled)));
        }

        var state = (_prices.Version, Settings.AutoGroups.Value, Settings.AutoMinPrice.Value, Settings.AutoMinUses.Value);
        if (state == _autoRulesFor)
            return;
        _autoRulesFor = state;
        if (_prices.Read(book => TabletAutoRules.Update(Settings, book)))
            MarkMatchingSettingsChanged();
    }

    // Solo self-found leagues have no market of their own, so use the matching trade league.
    private string GetTradeLeague()
    {
        var league = GameController.IngameState.ServerData?.League ?? string.Empty;
        if (league.StartsWith("HC SSF ", StringComparison.Ordinal))
            return "HC " + league["HC SSF ".Length..];
        return league.StartsWith("SSF ", StringComparison.Ordinal) ? league["SSF ".Length..] : league;
    }

    public override void Tick()
    {
        if (!Settings.Enable.Value)
        {
            ClearRuntimeState();
            return;
        }

        UpdatePanels();

        if (!AnySupportedWindowVisible())
        {
            ClearRuntimeState();
            return;
        }

        var contextHash = GetVisibleContextHash();
        if (contextHash != _lastContextHash)
        {
            _lastContextHash = contextHash;
            _tablets.Clear();
            _matchCache.Clear();
            _discarded.Clear();
            _pending.Clear();
            _pendingKeys.Clear();
            _lastFastRefreshMs = 0;
            _lastFullScanMs = 0;
        }

        var now = Environment.TickCount64;

        if (Settings.SmoothUiRefresh.Value)
        {
            if (now - _lastFastRefreshMs >= Settings.FastRefreshIntervalMs.Value)
            {
                _lastFastRefreshMs = now;
                RefreshKnownTabletRects();
            }

            if (now - _lastFullScanMs >= Settings.ScanIntervalMs.Value)
            {
                _lastFullScanMs = now;
                ScanVisibleItems();
            }
        }
        else if (now - _lastFullScanMs >= Settings.ScanIntervalMs.Value)
        {
            _lastFullScanMs = now;
            ScanVisibleItems();
        }

        if (now - _lastChangeCheckMs >= ChangeCheckMs)
        {
            _lastChangeCheckMs = now;
            _discarded.Clear(); // the game reuses addresses, so a slot that held something else can hold a tablet now
            foreach (var key in _tablets.Where(t => t.Value.ModsChanged()).Select(t => t.Key).ToArray())
            {
                _tablets.Remove(key);
                _matchCache.Remove(key);
            }
        }

        ProcessPendingItems(Settings.ItemsPerTick.Value);

        if (Settings.LogSeenMods.Value && _tablets.Count > 0)
        {
            foreach (var tablet in _tablets.Values.ToArray())
                LogTabletMods(tablet);
        }
    }

    public override void Render()
    {
        if (!Settings.Enable.Value)
            return;

        UpdatePrices();
        DrawPriceWindow();

        if (!Settings.OverlayEnabled.Value)
            return;

        if (!AnySupportedWindowVisible())
            return;

        var hoveredItemTooltip = Settings.HideWhenTooltipOverItem.Value && GameController.IngameState.UIHoverElement.Tooltip is { Address: not 0, IsValid: true } hover
            ? hover
            : null;

        foreach (var tablet in _tablets.Values)
        {
            if (tablet == null || !TabletBonusCatalog.IsKnownTabletType(tablet.TabletTypeKey) || !IsUsableRect(tablet.Rect))
                continue;

            if (hoveredItemTooltip != null)
            {
                var tooltip = hoveredItemTooltip.GetClientRectCache;
                tooltip.Inflate(-10, -10);
                if (tooltip.Intersects(tablet.Rect))
                    continue;
            }

            var matches = FindMatches(tablet);
            if (matches.Count == 0)
                continue;

            // Priority groups are ordered before normal matches, so the first match controls
            // the highlight color while all matching group names remain visible on the label.
            DrawHighlight(tablet, matches);

            if (Settings.ShowGroupLabel.Value && tablet.Location != ItemLocation.QuadStash)
                DrawGroupLabels(tablet, matches);
        }
    }

    public override void DrawSettings()
    {
        Settings.EnsureDefaults();

        _settingsUi?.Draw();
    }

    private void UpdatePanels()
    {
        _inventoryPanel = InGameState.IngameUi.InventoryPanel;
        _stashPanel = InGameState.IngameUi.StashElement;
        _guildStashPanel = InGameState.IngameUi.GuildStashElement;
        _merchantPanel = InGameState.IngameUi.PurchaseWindowHideout.TabContainer;
        _ownMerchantPanel = InGameState.IngameUi.OfflineMerchantPanel;
    }

    private bool AnySupportedWindowVisible()
    {
        return (_inventoryPanel?.IsVisible ?? false)
               || (_stashPanel?.IsVisible ?? false)
               || (_guildStashPanel?.IsVisible ?? false)
               || (_merchantPanel?.IsVisible ?? false)
               || (_ownMerchantPanel?.IsVisible ?? false);
    }

    private int GetVisibleContextHash()
    {
        unchecked
        {
            var hash = 17;
            AddContext(ref hash, _inventoryPanel?.IsVisible ?? false, 1, GetInventoryCount());
            AddContext(ref hash, _stashPanel?.IsVisible ?? false, _stashPanel?.VisibleStash?.GetHashCode() ?? 0, _stashPanel?.VisibleStash?.VisibleInventoryItems?.Count ?? 0);
            AddContext(ref hash, _guildStashPanel?.IsVisible ?? false, _guildStashPanel?.VisibleStash?.GetHashCode() ?? 0, _guildStashPanel?.VisibleStash?.VisibleInventoryItems?.Count ?? 0);
            AddContext(ref hash, _merchantPanel?.IsVisible ?? false, _merchantPanel?.VisibleStash?.GetHashCode() ?? 0, _merchantPanel?.VisibleStash?.VisibleInventoryItems?.Count ?? 0);
            AddContext(ref hash, _ownMerchantPanel?.IsVisible ?? false, _ownMerchantPanel?.VisibleStash?.GetHashCode() ?? 0, _ownMerchantPanel?.VisibleStash?.VisibleInventoryItems?.Count ?? 0);
            return hash;
        }
    }

    private static void AddContext(ref int hash, bool visible, int panelHash, int count)
    {
        hash = hash * 31 + (visible ? 1 : 0);
        if (!visible)
            return;
        hash = hash * 31 + panelHash;
        hash = hash * 31 + count;
    }

    private int GetInventoryCount()
    {
        try
        {
            return GameController.IngameState.ServerData.PlayerInventories[0].Inventory.InventorySlotItems.Count;
        }
        catch
        {
            return 0;
        }
    }

    private void RefreshKnownTabletRects()
    {
        if (_tablets.Count == 0)
            return;

        foreach (var key in _tablets.Keys.ToArray())
        {
            if (!_tablets.TryGetValue(key, out var tablet))
                continue;

            if (!tablet.TryRefreshRect())
            {
                _tablets.Remove(key);
                _matchCache.Remove(key);
            }
        }
    }

    private void ScanVisibleItems()
    {
        var currentKeys = new HashSet<long>();
        var isQuad = IsQuadTab();

        if (_inventoryPanel?.IsVisible == true)
        {
            try
            {
                foreach (var item in GameController.IngameState.ServerData.PlayerInventories[0].Inventory.InventorySlotItems)
                    TrackInventoryItem(item, ItemLocation.Inventory, currentKeys);
            }
            catch (Exception ex)
            {
                DebugLog($"Inventory scan failed: {ex.Message}");
            }
        }

        if (_stashPanel?.IsVisible == true && _stashPanel.VisibleStash?.VisibleInventoryItems != null)
        {
            foreach (var item in _stashPanel.VisibleStash.VisibleInventoryItems)
                TrackStashItem(item, isQuad ? ItemLocation.QuadStash : ItemLocation.Stash, currentKeys);
        }

        // Special stash tabs, for example the Fragment/Tablet tab, do not always expose
        // their slots through VisibleStash.VisibleInventoryItems. Some Tablet stash pages
        // expose a non-empty VisibleInventoryItems collection with stale or incomplete slots,
        // so the targeted special-tab scan runs whenever the stash panel is visible.
        if (_stashPanel?.IsVisible == true)
        {
            var foundViaDirectPath = Settings.UseDirectSpecialStashPath.Value && ScanSpecialStashDirectPath(_stashPanel, currentKeys);
            if (!foundViaDirectPath && Settings.AllowSpecialStashDeepFallback.Value)
                ScanSpecialStashUiItems(_stashPanel, currentKeys);
        }

        if (_guildStashPanel?.IsVisible == true && _guildStashPanel.VisibleStash?.VisibleInventoryItems != null)
        {
            foreach (var item in _guildStashPanel.VisibleStash.VisibleInventoryItems)
                TrackStashItem(item, isQuad ? ItemLocation.QuadStash : ItemLocation.Stash, currentKeys);
        }

        if (_guildStashPanel?.IsVisible == true)
        {
            var foundViaDirectPath = Settings.UseDirectSpecialStashPath.Value && ScanSpecialStashDirectPath(_guildStashPanel, currentKeys);
            if (!foundViaDirectPath && Settings.AllowSpecialStashDeepFallback.Value)
                ScanSpecialStashUiItems(_guildStashPanel, currentKeys);
        }

        if (_merchantPanel?.IsVisible == true && _merchantPanel.VisibleStash?.VisibleInventoryItems != null)
        {
            foreach (var item in _merchantPanel.VisibleStash.VisibleInventoryItems)
                TrackStashItem(item, ItemLocation.Merchant, currentKeys);
        }

        if (_ownMerchantPanel?.IsVisible == true && _ownMerchantPanel.VisibleStash?.VisibleInventoryItems != null)
        {
            foreach (var item in _ownMerchantPanel.VisibleStash.VisibleInventoryItems)
                TrackStashItem(item, ItemLocation.OwnMerchant, currentKeys);
        }

        RemoveMissingItems(currentKeys);
    }

    private bool ScanSpecialStashDirectPath(object root, HashSet<long> currentKeys)
    {
        var foundAnyTablet = false;

        // Fast path for the known Tablet sub-tab item container.
        // This still works for the first special page on the current UI layout.
        var directContainer = TryGetSpecialStashItemsContainer(root);
        if (directContainer != null && IsUiElementVisible(directContainer))
            foundAnyTablet |= ScanSpecialStashUiSubtree(directContainer, currentKeys, MaxSpecialStashTargetedScanNodes, MaxSpecialStashTargetedScanDepth);

        // Page buttons inside the Tablet stash can swap the active item container without
        // changing StashElement.IndexVisibleStash or VisibleStash.VisibleInventoryItems.
        // Scan only the currently visible stash tab root, not the full UI tree, so pages 2/3/4
        // are discovered without enabling the expensive debug fallback.
        var visibleTabRoot = TryGetDynamicVisibleStashRoot(root);
        if (visibleTabRoot != null && !ReferenceEquals(visibleTabRoot, directContainer) && IsUiElementVisible(visibleTabRoot))
            foundAnyTablet |= ScanSpecialStashUiSubtree(visibleTabRoot, currentKeys, MaxSpecialStashTargetedScanNodes, MaxSpecialStashTargetedScanDepth);

        return foundAnyTablet;
    }

    private bool ScanSpecialStashUiSubtree(object root, HashSet<long> currentKeys, int maxNodes, int maxDepth)
    {
        if (root == null || maxNodes <= 0 || maxDepth < 0)
            return false;

        var visited = new HashSet<int>();
        var stack = new Stack<(object Element, int Depth)>();
        stack.Push((root, 0));
        var visitedNodes = 0;
        var foundAnyTablet = false;

        while (stack.Count > 0 && visitedNodes < maxNodes)
        {
            var (element, depth) = stack.Pop();
            if (element == null || depth > maxDepth)
                continue;

            var elementHash = RuntimeHelpers.GetHashCode(element);
            if (!visited.Add(elementHash))
                continue;

            visitedNodes++;

            if (!IsUiElementVisible(element))
                continue;

            var entity = TryGetUiEntity(element);
            if (entity != null && IsTabletEntity(entity))
            {
                var rect = TryGetUiRect(element);
                if (IsUsableRect(rect))
                {
                    TrackUiElementItem(element, entity, ItemLocation.SpecialStash, currentKeys);
                    foundAnyTablet = true;
                }
            }

            foreach (var child in GetUiChildren(element))
                stack.Push((child, depth + 1));
        }

        return foundAnyTablet;
    }

    private static object? TryGetSpecialStashItemsContainer(object stashElement)
    {
        // Preferred route based on StashElement internals from the UI dump.
        // This avoids scanning the full StashElement tree and does not rely on the visible stash being index 6.
        var dynamicContainer = TryGetDynamicSpecialStashItemsContainer(stashElement);
        if (dynamicContainer != null && IsUiElementVisible(dynamicContainer))
            return dynamicContainer;

        // Safety fallback for older builds/dumps where the selected index path is unavailable.
        return TryGetChildByPath(stashElement, LegacySpecialTabletStashItemsContainerPath);
    }

    private static object? TryGetDynamicSpecialStashItemsContainer(object stashElement)
    {
        var visibleTabRoot = TryGetDynamicVisibleStashRoot(stashElement);
        return visibleTabRoot == null ? null : TryGetChildByPath(visibleTabRoot, SpecialTabletStashItemsRelativePath);
    }

    private static object? TryGetDynamicVisibleStashRoot(object stashElement)
    {
        var inventoryPanel = TryGetObjectProperty(stashElement, "StashInventoryPanel");
        if (inventoryPanel == null)
            return null;

        var visibleIndex = TryGetIntProperty(stashElement, "IndexVisibleStash");
        if (visibleIndex < 0)
            return null;

        return TryGetChildAt(inventoryPanel, visibleIndex);
    }

    private static object? TryGetObjectProperty(object element, string propertyName)
    {
        try
        {
            var property = element.GetType().GetProperty(propertyName, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            return property?.GetValue(element);
        }
        catch
        {
            return null;
        }
    }

    private static int TryGetIntProperty(object element, string propertyName)
    {
        try
        {
            var property = element.GetType().GetProperty(propertyName, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var value = property?.GetValue(element);
            if (value is int intValue)
                return intValue;
            if (value is short shortValue)
                return shortValue;
            if (value is long longValue && longValue >= int.MinValue && longValue <= int.MaxValue)
                return (int)longValue;
            if (value != null && int.TryParse(value.ToString(), out var parsed))
                return parsed;
        }
        catch
        {
            return -1;
        }

        return -1;
    }

    private static object? TryGetChildByPath(object root, IReadOnlyList<int> path)
    {
        var current = root;
        foreach (var index in path)
        {
            current = TryGetChildAt(current, index);
            if (current == null)
                return null;
        }

        return current;
    }

    private static object? TryGetChildAt(object element, int index)
    {
        if (index < 0)
            return null;

        object? children;
        try
        {
            var property = element.GetType().GetProperty("Children", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            children = property?.GetValue(element);
        }
        catch
        {
            return null;
        }

        if (children is IList list)
            return index < list.Count ? list[index] : null;

        if (children is not IEnumerable enumerable)
            return null;

        var i = 0;
        foreach (var child in enumerable)
        {
            if (i == index)
                return child;
            i++;
        }

        return null;
    }

    private void ScanSpecialStashUiItems(object root, HashSet<long> currentKeys)
    {
        const int maxNodes = 1200;
        const int maxDepth = 18;
        ScanSpecialStashUiSubtree(root, currentKeys, maxNodes, maxDepth);
    }

    private static bool IsUiElementVisible(object element)
    {
        try
        {
            var property = element.GetType().GetProperty("IsVisible", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            if (property?.PropertyType == typeof(bool))
                return (bool)(property.GetValue(element) ?? false);
        }
        catch
        {
            return false;
        }

        return true;
    }

    private static Entity? TryGetUiEntity(object element)
    {
        try
        {
            var property = element.GetType().GetProperty("Entity", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            return property?.GetValue(element) as Entity;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<object> GetUiChildren(object element)
    {
        object? children;
        try
        {
            var property = element.GetType().GetProperty("Children", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            children = property?.GetValue(element);
        }
        catch
        {
            yield break;
        }

        if (children is not IEnumerable enumerable)
            yield break;

        foreach (var child in enumerable)
        {
            if (child != null)
                yield return child;
        }
    }

    private static RectangleF TryGetUiRect(object element)
    {
        try
        {
            var property = element.GetType().GetProperty("GetClientRectCache", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            if (property?.GetValue(element) is RectangleF rect)
                return rect;
        }
        catch
        {
            // Fall through to method fallback.
        }

        try
        {
            var method = element.GetType().GetMethod("GetClientRect", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance, Type.DefaultBinder, Type.EmptyTypes, null);
            if (method?.Invoke(element, Array.Empty<object>()) is RectangleF rect)
                return rect;
        }
        catch
        {
            // Ignore invalid UI element reads.
        }

        return default;
    }

    private static bool IsUsableRect(RectangleF rect)
    {
        return rect.Width > 4 && rect.Height > 4 && rect.Left >= -10000 && rect.Top >= -10000;
    }

    private void TrackInventoryItem(ServerInventory.InventSlotItem item, ItemLocation location, HashSet<long> currentKeys)
    {
        if (item?.Item == null)
            return;

        var key = GetEntityKey(item.Item, item);
        currentKeys.Add(key);

        if (_tablets.TryGetValue(key, out var existing))
        {
            existing.UpdateRect(new VisibleItemRef { Key = key, InventoryItem = item, Location = location });
            return;
        }

        if (_discarded.Contains(key) || IsAlreadyPending(key))
            return;

        if (!IsTabletEntity(item.Item))
        {
            _discarded.Add(key);
            return;
        }

        EnqueuePending(new VisibleItemRef { Key = key, InventoryItem = item, Location = location });
    }

    private void TrackStashItem(NormalInventoryItem item, ItemLocation location, HashSet<long> currentKeys)
    {
        if (item?.Item == null)
            return;

        var key = GetEntityKey(item.Item, item);
        currentKeys.Add(key);

        if (_tablets.TryGetValue(key, out var existing))
        {
            existing.UpdateRect(new VisibleItemRef { Key = key, StashItem = item, Location = location });
            return;
        }

        if (_discarded.Contains(key) || IsAlreadyPending(key))
            return;

        if (!IsTabletEntity(item.Item))
        {
            _discarded.Add(key);
            return;
        }

        EnqueuePending(new VisibleItemRef { Key = key, StashItem = item, Location = location });
    }

    private void TrackUiElementItem(object element, Entity entity, ItemLocation location, HashSet<long> currentKeys)
    {
        if (entity == null)
            return;

        var key = GetEntityKey(entity, element);
        currentKeys.Add(key);

        if (_tablets.TryGetValue(key, out var existing))
        {
            existing.UpdateRect(new VisibleItemRef { Key = key, UiElementItem = element, Location = location });
            return;
        }

        if (_discarded.Contains(key) || IsAlreadyPending(key))
            return;

        if (!IsTabletEntity(entity))
        {
            _discarded.Add(key);
            return;
        }

        EnqueuePending(new VisibleItemRef { Key = key, UiElementItem = element, Location = location });
    }

    private bool IsAlreadyPending(long key)
    {
        return _pendingKeys.Contains(key);
    }

    private void EnqueuePending(VisibleItemRef itemRef)
    {
        _pending.Enqueue(itemRef);
        _pendingKeys.Add(itemRef.Key);
    }

    private bool IsTabletEntity(Entity? entity)
    {
        return entity != null && !string.IsNullOrEmpty(entity.Metadata) && entity.Metadata.Contains("TowerAugment", StringComparison.OrdinalIgnoreCase);
    }

    private void ProcessPendingItems(int maxItems)
    {
        maxItems = Math.Max(1, maxItems);
        var processed = 0;

        while (_pending.Count > 0 && processed < maxItems && Environment.TickCount64 - _pending.Peek().SeenMs >= SettleMs)
        {
            processed++;
            var itemRef = _pending.Dequeue();
            _pendingKeys.Remove(itemRef.Key);

            if (_tablets.ContainsKey(itemRef.Key) || _discarded.Contains(itemRef.Key))
                continue;

            var entity = itemRef.Entity;
            if (entity == null || string.IsNullOrEmpty(entity.Metadata) || !entity.Metadata.Contains("TowerAugment", StringComparison.OrdinalIgnoreCase))
            {
                _discarded.Add(itemRef.Key);
                continue;
            }

            // Still being written, or gone already: the next scan queues it again.
            if (ModListState.Read(entity) is not { Sane: true })
                continue;

            try
            {
                var tablet = new TabletItem(itemRef, Settings.LogSeenMods.Value);
                if (!TabletBonusCatalog.IsKnownTabletType(tablet.TabletTypeKey))
                    DebugLog($"Unknown tablet type for metadata: {tablet.Metadata}");

                _tablets[itemRef.Key] = tablet;
                LogTabletMods(tablet);
            }
            catch (Exception ex)
            {
                _discarded.Add(itemRef.Key);
                DebugLog($"Tablet parse failed: {ex.Message}");
            }
        }
    }

    private List<TabletMatchResult> FindMatches(TabletItem tablet)
    {
        if (_matchCache.TryGetValue(tablet.Key, out var cached) && cached.SettingsVersion == _settingsVersion)
            return cached.Matches;

        var results = new List<TabletMatchResult>();

        if (!TabletBonusCatalog.IsKnownTabletType(tablet.TabletTypeKey))
        {
            _matchCache[tablet.Key] = new CachedTabletMatches(_settingsVersion, results);
            return results;
        }

        // A blocklist (exclude-only) group suppresses the tablet entirely, before any group can match.
        if (!IsTabletBlocked(tablet))
        {
            foreach (var typeSettings in GetMatchingRuleScopes(tablet.TabletTypeKey))
                AddMatchesForRuleScope(tablet, typeSettings, results);

            PrioritizeHighlightMatches(results);
        }

        _matchCache[tablet.Key] = new CachedTabletMatches(_settingsVersion, results);
        return results;
    }

    // An "exclude-only" group (no Match bonuses, but with Exclude bonuses) acts as a blocklist:
    // if the tablet carries any of its excluded bonuses it is never highlighted, overriding every
    // other group. A blocklist in the Global tab blocks all tablets; in a tablet tab it blocks that type.
    private bool IsTabletBlocked(TabletItem tablet)
    {
        foreach (var typeSettings in GetMatchingRuleScopes(tablet.TabletTypeKey))
        {
            if (typeSettings == null || !typeSettings.Enabled || typeSettings.Groups == null)
                continue;

            foreach (var group in typeSettings.Groups)
            {
                group.EnsureDefaults();

                if (!group.Enabled || group.SelectedBonusIds.Count > 0 || group.ExcludedBonusIds.Count == 0)
                    continue;

                if (CountMatchingBonuses(tablet, typeSettings.Key, group.ExcludedBonusIds) > 0)
                    return true;
            }
        }

        return false;
    }

    private IEnumerable<TabletTypeSettings> GetMatchingRuleScopes(string tabletTypeKey)
    {
        foreach (var typeSettings in Settings.TabletTypes)
        {
            if (string.Equals(typeSettings.Key, tabletTypeKey, StringComparison.OrdinalIgnoreCase))
                yield return typeSettings;
        }

        foreach (var typeSettings in Settings.TabletTypes)
        {
            if (string.Equals(typeSettings.Key, TabletTypeKeys.Global, StringComparison.OrdinalIgnoreCase))
                yield return typeSettings;
        }
    }

    private static void AddMatchesForRuleScope(TabletItem tablet, TabletTypeSettings typeSettings, List<TabletMatchResult> results)
    {
        if (typeSettings == null || !typeSettings.Enabled || typeSettings.Groups == null)
            return;

        foreach (var group in typeSettings.Groups)
        {
            group.EnsureDefaults();

            if (!group.Enabled || group.SelectedBonusIds.Count == 0)
                continue;

            // Automatic groups come most expensive first, and only the best price belongs on the tablet.
            if (group.Auto && results.Any(r => r.Group.Auto))
                continue;

            if (tablet.UsesLeft < group.MinimumUsesLeft)
                continue;

            var matchedBonuses = CountMatchingBonuses(tablet, typeSettings.Key, group.SelectedBonusIds);
            if (matchedBonuses < group.MinimumMatchedBonuses)
                continue;

            // Optional "AND" gate: the tablet must also carry the required bonuses.
            if (group.RequiredBonusIds.Count > 0 &&
                CountMatchingBonuses(tablet, typeSettings.Key, group.RequiredBonusIds) < group.MinimumRequiredBonuses)
                continue;

            // Optional "NOT" gate: skip if the tablet carries any excluded bonus.
            if (group.ExcludedBonusIds.Count > 0 &&
                CountMatchingBonuses(tablet, typeSettings.Key, group.ExcludedBonusIds) > 0)
                continue;

            results.Add(new TabletMatchResult(group, matchedBonuses));
        }
    }

    private static int CountMatchingBonuses(TabletItem tablet, string tabletTypeKey, IReadOnlyList<string> bonusIds)
    {
        if (bonusIds == null || bonusIds.Count == 0)
            return 0;

        var count = 0;
        for (var i = 0; i < bonusIds.Count; i++)
        {
            var bonusId = bonusIds[i];
            if (string.IsNullOrWhiteSpace(bonusId) || HasEarlierBonusId(bonusIds, bonusId, i))
                continue;

            var bonus = TabletBonusCatalog.Find(tabletTypeKey, bonusId);
            if (bonus != null && bonus.Matches(tablet))
                count++;
        }

        return count;
    }

    private static bool HasEarlierBonusId(IReadOnlyList<string> bonusIds, string bonusId, int currentIndex)
    {
        for (var i = 0; i < currentIndex; i++)
        {
            if (string.Equals(bonusIds[i], bonusId, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void PrioritizeHighlightMatches(List<TabletMatchResult> results)
    {
        if (results.Count <= 1)
            return;

        var hasPriority = false;
        var hasNormal = false;

        foreach (var match in results)
        {
            if (match.Group.HighlightPriority)
                hasPriority = true;
            else
                hasNormal = true;

            if (hasPriority && hasNormal)
                break;
        }

        if (!hasPriority || !hasNormal)
            return;

        var ordered = new List<TabletMatchResult>(results.Count);

        foreach (var match in results)
        {
            if (match.Group.HighlightPriority)
                ordered.Add(match);
        }

        foreach (var match in results)
        {
            if (!match.Group.HighlightPriority)
                ordered.Add(match);
        }

        results.Clear();
        results.AddRange(ordered);
    }

    private void RemoveMissingItems(HashSet<long> currentKeys)
    {
        foreach (var key in _tablets.Keys.Where(key => !currentKeys.Contains(key)).ToArray())
        {
            _tablets.Remove(key);
            _matchCache.Remove(key);
        }

        if (_discarded.Count > 2000)
            _discarded.Clear();
    }

    private bool IsQuadTab()
    {
        try
        {
            if (_stashPanel?.IsVisible == true && _stashPanel.VisibleStash != null)
                return _stashPanel.VisibleStash.TotalBoxesInInventoryRow == 24;
            if (_guildStashPanel?.IsVisible == true && _guildStashPanel.VisibleStash != null)
                return _guildStashPanel.VisibleStash.TotalBoxesInInventoryRow == 24;
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static long GetEntityKey(Entity entity, object fallback)
    {
        try
        {
            if (entity.Address != 0)
                return entity.Address;
        }
        catch
        {
            // Fall back to UI item hash when Address is not available.
        }

        return fallback.GetHashCode();
    }

    private void ClearRuntimeState()
    {
        _tablets.Clear();
        _matchCache.Clear();
        _discarded.Clear();
        _pending.Clear();
        _pendingKeys.Clear();
        _lastContextHash = 0;
        _lastFastRefreshMs = 0;
        _lastFullScanMs = 0;
    }

    private void DrawGroupLabels(TabletItem tablet, IReadOnlyList<TabletMatchResult> matches)
    {
        if (matches.Count == 0)
            return;

        var drawList = ImGui.GetForegroundDrawList();
        var font = ImGui.GetFont();
        var fontSize = GetLabelFontSize();
        var lineHeight = GetLabelLineHeight();
        var x = tablet.Rect.Left + 3;
        var y = tablet.Rect.Top + 2;

        for (var i = 0; i < matches.Count; i++)
        {
            var group = matches[i].Group;
            var label = group.Name;
            if (Settings.ShowUsesLeft.Value)
                label += $" ({tablet.UsesLeft})";

            var position = new Vector2(x, y + i * lineHeight);
            var textSize = GetScaledTextSize(label, fontSize);

            if (Settings.LabelBackgroundEnabled.Value)
            {
                const float paddingX = 3f;
                const float paddingY = 1f;
                var alpha = Math.Clamp(Settings.LabelBackgroundAlpha.Value, 0, 255);
                var backgroundColor = ToImGuiColor(Color.FromArgb(alpha, 0, 0, 0));
                drawList.AddRectFilled(
                    new Vector2(position.X - paddingX, position.Y - paddingY),
                    new Vector2(position.X + textSize.X + paddingX, position.Y + textSize.Y + paddingY),
                    backgroundColor,
                    2f);
            }

            var textColor = GetLabelTextColor(group.Color);
            if (Settings.LabelOutlineEnabled.Value)
                DrawOutlinedText(drawList, font, fontSize, position, textColor, label);
            else
                drawList.AddText(font, fontSize, position, textColor, label);
        }
    }

    private void DrawHighlight(TabletItem tablet, IReadOnlyList<TabletMatchResult> matches)
    {
        if (matches.Count == 0)
            return;

        var color = matches[0].Group.Color;
        var thickness = Math.Clamp(Settings.BorderThickness.Value, Settings.BorderThickness.Min, Settings.BorderThickness.Max);

        switch (Settings.HighlightMode)
        {
            case TabletHighlightMode.Cross:
                DrawCrossHighlight(tablet.Rect, color, thickness);
                break;
            case TabletHighlightMode.Star:
                DrawStarHighlight(tablet, matches, color, thickness);
                break;
            default:
                DrawBorderHighlight(tablet.Rect, color, thickness);
                break;
        }
    }

    private void DrawBorderHighlight(RectangleF rect, Color color, int thickness)
    {
        var scale = thickness - 1;
        var innerX = (int)rect.X + 1 + (int)(0.5 * scale);
        var innerY = (int)rect.Y + 1 + (int)(0.5 * scale);
        var innerWidth = (int)rect.Width - 1 - scale;
        var innerHeight = (int)rect.Height - 1 - scale;
        var scaledFrame = new RectangleF(innerX, innerY, innerWidth, innerHeight);
        Graphics.DrawFrame(scaledFrame, color, thickness);
    }

    private static void DrawCrossHighlight(RectangleF rect, Color color, int thickness)
    {
        var drawList = ImGui.GetForegroundDrawList();
        var lineColor = ToImGuiColor(color);
        var shadowColor = ToImGuiColor(Color.FromArgb(180, 0, 0, 0));
        var inset = Math.Max(2f, thickness);

        var topLeft = new Vector2(rect.Left + inset, rect.Top + inset);
        var topRight = new Vector2(rect.Left + rect.Width - inset, rect.Top + inset);
        var bottomLeft = new Vector2(rect.Left + inset, rect.Top + rect.Height - inset);
        var bottomRight = new Vector2(rect.Left + rect.Width - inset, rect.Top + rect.Height - inset);
        var shadowOffset = new Vector2(1f, 1f);

        drawList.AddLine(topLeft + shadowOffset, bottomRight + shadowOffset, shadowColor, thickness + 2f);
        drawList.AddLine(topRight + shadowOffset, bottomLeft + shadowOffset, shadowColor, thickness + 2f);
        drawList.AddLine(topLeft, bottomRight, lineColor, thickness);
        drawList.AddLine(topRight, bottomLeft, lineColor, thickness);
    }

    private void DrawStarHighlight(TabletItem tablet, IReadOnlyList<TabletMatchResult> matches, Color color, int thickness)
    {
        var rect = tablet.Rect;
        var labelLines = Settings.ShowGroupLabel.Value && tablet.Location != ItemLocation.QuadStash ? matches.Count : 0;
        var labelOffset = labelLines > 0 ? labelLines * GetLabelLineHeight() + 4f : 0f;
        var outerRadius = Math.Clamp(Math.Min(rect.Width, rect.Height) * 0.18f, 7f, 13f);
        var innerRadius = outerRadius * 0.45f;
        var centerX = rect.Left + outerRadius + 5f;
        var preferredCenterY = rect.Top + outerRadius + 5f + labelOffset;
        var maxCenterY = rect.Top + rect.Height - outerRadius - 4f;
        var centerY = Math.Min(preferredCenterY, maxCenterY);
        var center = new Vector2(centerX, centerY);

        var drawList = ImGui.GetForegroundDrawList();
        var starColor = ToImGuiColor(color);
        var shadowColor = ToImGuiColor(Color.FromArgb(190, 0, 0, 0));
        var shadowOffset = new Vector2(1f, 1f);
        var starThickness = Math.Max(2f, thickness);

        DrawStarLines(drawList, center + shadowOffset, outerRadius, innerRadius, shadowColor, starThickness + 2f);
        DrawStarLines(drawList, center, outerRadius, innerRadius, starColor, starThickness);
    }

    private static void DrawStarLines(ImDrawListPtr drawList, Vector2 center, float outerRadius, float innerRadius, uint color, float thickness)
    {
        var previous = GetStarPoint(center, outerRadius, innerRadius, 9);
        for (var i = 0; i < 10; i++)
        {
            var next = GetStarPoint(center, outerRadius, innerRadius, i);
            drawList.AddLine(previous, next, color, thickness);
            previous = next;
        }
    }

    private static Vector2 GetStarPoint(Vector2 center, float outerRadius, float innerRadius, int index)
    {
        var angle = -MathF.PI / 2f + index * MathF.PI / 5f;
        var radius = index % 2 == 0 ? outerRadius : innerRadius;
        return new Vector2(
            center.X + MathF.Cos(angle) * radius,
            center.Y + MathF.Sin(angle) * radius);
    }

    private float GetLabelFontSize()
    {
        var scale = Math.Clamp(Settings.LabelScale.Value, 0.5f, 2.0f);
        return Math.Max(8f, ImGui.GetFontSize() * scale);
    }

    private float GetLabelLineHeight()
    {
        return Math.Max(10f, GetLabelFontSize() + 2f);
    }

    private uint GetLabelTextColor(Color groupColor)
    {
        if (Settings.LabelTextMode == TabletLabelTextMode.GroupColor)
            return ToImGuiColor(Color.FromArgb(255, groupColor.R, groupColor.G, groupColor.B));

        return ToImGuiColor(Color.White);
    }

    private static Vector2 GetScaledTextSize(string text, float fontSize)
    {
        var baseSize = ImGui.CalcTextSize(text ?? string.Empty);
        var baseFontSize = Math.Max(1f, ImGui.GetFontSize());
        var scale = fontSize / baseFontSize;
        return new Vector2(baseSize.X * scale, baseSize.Y * scale);
    }

    private static void DrawOutlinedText(ImDrawListPtr drawList, ImFontPtr font, float fontSize, Vector2 position, uint color, string text)
    {
        var outlineColor = ToImGuiColor(Color.FromArgb(230, 0, 0, 0));
        var offset = Math.Max(1f, fontSize / 16f);

        drawList.AddText(font, fontSize, new Vector2(position.X - offset, position.Y), outlineColor, text);
        drawList.AddText(font, fontSize, new Vector2(position.X + offset, position.Y), outlineColor, text);
        drawList.AddText(font, fontSize, new Vector2(position.X, position.Y - offset), outlineColor, text);
        drawList.AddText(font, fontSize, new Vector2(position.X, position.Y + offset), outlineColor, text);
        drawList.AddText(font, fontSize, new Vector2(position.X - offset, position.Y - offset), outlineColor, text);
        drawList.AddText(font, fontSize, new Vector2(position.X + offset, position.Y + offset), outlineColor, text);
        drawList.AddText(font, fontSize, position, color, text);
    }

    private static uint ToImGuiColor(Color color)
    {
        return ImGui.ColorConvertFloat4ToU32(new Vector4(
            color.R / 255f,
            color.G / 255f,
            color.B / 255f,
            color.A / 255f));
    }

    private void LoadExistingDebugKeys()
    {
        try
        {
            var path = GetDebugDumpPath();
            if (!File.Exists(path))
                return;

            foreach (var line in File.ReadLines(path, Encoding.UTF8))
            {
                var key = BuildDebugUniqueKeyFromDumpLine(line);
                if (!string.IsNullOrWhiteSpace(key))
                    _loggedMods.Add(key);
            }
        }
        catch (Exception ex)
        {
            DebugWindow.LogMsg("[TabletHelper] Failed to load existing debug txt keys: " + ex.Message, 10);
        }
    }

    private static string BuildDebugUniqueKey(TabletItem tablet, TabletModInfo mod)
    {
        return string.Join("|", new[]
        {
            NormalizeDebugKey(tablet.TabletTypeKey),
            NormalizeDebugKey(tablet.Metadata),
            NormalizeDebugKey(mod.Source),
            NormalizeDebugKey(mod.AffixType),
            NormalizeDebugKey(mod.Name),
            NormalizeDebugKey(mod.RawName),
            NormalizeDebugKey(mod.Group)
        });
    }

    private static string BuildDebugUniqueKeyFromDumpLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#"))
            return string.Empty;

        var tabletKey = ExtractDumpField(line, "TabletKey");
        var metadata = ExtractDumpField(line, "Metadata");
        var source = ExtractDumpField(line, "Source");
        var affix = ExtractDumpField(line, "Affix");
        var name = ExtractDumpField(line, "BonusName");
        var rawName = ExtractDumpField(line, "RawName");
        var group = ExtractDumpField(line, "Group");

        if (string.IsNullOrWhiteSpace(tabletKey) || string.IsNullOrWhiteSpace(name + rawName))
            return string.Empty;

        return string.Join("|", new[]
        {
            NormalizeDebugKey(tabletKey),
            NormalizeDebugKey(metadata),
            NormalizeDebugKey(source),
            NormalizeDebugKey(affix),
            NormalizeDebugKey(name),
            NormalizeDebugKey(rawName),
            NormalizeDebugKey(group)
        });
    }

    private static string ExtractDumpField(string line, string fieldName)
    {
        var prefix = " | " + fieldName + "=";
        var start = line.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return string.Empty;

        start += prefix.Length;
        var end = line.IndexOf(" | ", start, StringComparison.Ordinal);
        return end < 0 ? line[start..].Trim() : line[start..end].Trim();
    }

    private static string NormalizeDebugKey(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var sb = new StringBuilder(value.Length);
        foreach (var c in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(c);
        }

        return sb.ToString();
    }

    private void LogTabletMods(TabletItem tablet)
    {
        if (!Settings.LogSeenMods.Value || tablet == null)
            return;

        var lines = new List<string>();

        foreach (var mod in tablet.Mods)
        {
            var key = BuildDebugUniqueKey(tablet, mod);
            if (!_loggedMods.Add(key))
                continue;

            lines.Add(BuildDebugDumpLine(tablet, mod));
            DebugWindow.LogMsg($"[TabletHelper] dumped {tablet.TabletTypeName}: {mod.AffixType}/{mod.Source} {mod.Name}", 5);
        }

        if (lines.Count == 0)
            return;

        AppendDebugDumpLines(lines);
    }

    private static string BuildDebugDumpLine(TabletItem tablet, TabletModInfo mod)
    {
        var sb = new StringBuilder();
        sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        AppendField(sb, "Tablet", tablet.TabletTypeName);
        AppendField(sb, "TabletKey", tablet.TabletTypeKey);
        AppendField(sb, "Metadata", tablet.Metadata);
        AppendField(sb, "Source", mod.Source);
        AppendField(sb, "Affix", mod.AffixType);
        AppendField(sb, "BonusName", mod.Name);
        AppendField(sb, "RawName", mod.RawName);
        AppendField(sb, "DisplayName", mod.DisplayName);
        AppendField(sb, "Group", mod.Group);
        AppendField(sb, "Translation", mod.Translation);
        AppendField(sb, "Values", string.Join(",", mod.Values));
        AppendField(sb, "UniqueKey", BuildDebugUniqueKey(tablet, mod));
        AppendField(sb, "ModRecord", mod.ModRecordDebug);
        return sb.ToString();
    }

    private static void AppendField(StringBuilder sb, string name, string value)
    {
        sb.Append(" | ");
        sb.Append(name);
        sb.Append('=');
        sb.Append(SanitizeDebugField(value));
    }

    private static string SanitizeDebugField(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        return value.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
    }

    private void AppendDebugDumpLines(IReadOnlyCollection<string> lines)
    {
        if (_debugFileWriteFailed)
            return;

        try
        {
            var directory = GetDebugDumpDirectory();
            Directory.CreateDirectory(directory);
            var path = GetDebugDumpPath();

            if (!File.Exists(path))
            {
                File.AppendAllText(path, "# Tablet Helper tablet mod dump\r\n", Encoding.UTF8);
                File.AppendAllText(path, "# Format: Tablet -> Source/Affix -> internal bonus fields. Send this file back for exact catalog building.\r\n", Encoding.UTF8);
            }

            File.AppendAllLines(path, lines, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            _debugFileWriteFailed = true;
            DebugWindow.LogMsg("[TabletHelper] Failed to write debug txt: " + ex.Message, 10);
        }
    }

    private void ClearDebugDumpFile()
    {
        try
        {
            var path = GetDebugDumpPath();
            if (File.Exists(path))
                File.Delete(path);

            _loggedMods.Clear();
            _debugFileWriteFailed = false;
            DebugWindow.LogMsg("[TabletHelper] Debug txt cleared: " + path, 5);
        }
        catch (Exception ex)
        {
            DebugWindow.LogMsg("[TabletHelper] Failed to clear debug txt: " + ex.Message, 10);
        }
    }

    private static string GetDebugDumpPath()
    {
        return Path.Combine(GetDebugDumpDirectory(), "TabletModsDump.txt");
    }

    private static string GetDebugDumpDirectory()
    {
        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Plugins", "Temp", "TabletHelper");
    }

    private void DebugLog(string message)
    {
        if (Settings.LogSeenMods.Value)
            DebugWindow.LogMsg("[TabletHelper] " + message, 10);
    }

    private void MarkMatchingSettingsChanged()
    {
        unchecked
        {
            _settingsVersion++;
            if (_settingsVersion == 0)
                _settingsVersion = 1;
        }

        _matchCache.Clear();
    }
}

internal sealed class CachedTabletMatches
{
    public int SettingsVersion { get; }
    public List<TabletMatchResult> Matches { get; }

    public CachedTabletMatches(int settingsVersion, List<TabletMatchResult> matches)
    {
        SettingsVersion = settingsVersion;
        Matches = matches;
    }
}

internal sealed class TabletMatchResult
{
    public TabletRuleGroup Group { get; }
    public int MatchedBonuses { get; }

    public TabletMatchResult(TabletRuleGroup group, int matchedBonuses)
    {
        Group = group;
        MatchedBonuses = matchedBonuses;
    }
}
