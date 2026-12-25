# Tablet Helper v1.0

Fork of [beanZ9/TabletHelper](https://github.com/beanZ9/TabletHelper) (originally by TheFryX) with trade prices, automatic
groups for expensive tablets, Expedition tablets and support for the current PoE2 HUD (.NET 10, Hexa.NET.ImGui).

Tablet Helper highlights Precursor Tablets in inventory, stash, special Tablet stash, guild stash and merchant windows.

The plugin lets you create custom highlight groups per tablet type. Each group can use its own color, minimum uses-left requirement and selected tablet bonuses. If a tablet matches more than one group, all matching group names are shown on the item label.

Supported tablet types:

- Irradiated Tablet
- Breach Tablet
- Delirium Tablet
- Abyss Tablet
- Ritual Tablet
- Overseer Tablet
- Temple Tablet
- Expedition Tablet

Debug options are included for collecting missing tablet bonus data, but they are disabled by default.

## Price data

**The prices included in this repository were downloaded on 24-25 December 2026**, for the trade league
**Conquerors of Wraeclast**: single modifiers and pairs for all eight tablet types, and poe.ninja prices of bases and
uniques. They are in `TabletPriceSnapshot.cs`, so a new installation highlights expensive tablets right away and downloads
nothing.

Prices change, and the plugin does not update them by itself. The Rules tab shows the date of the prices of each type.
Press Refresh prices there to check the most expensive ones again, or Full scan for all. In any other league the included
prices are not used and the plugin loads its own.

## Prices

The price window (Prices tab, or its hotkey) shows for every tablet type:

- the price of a normal, magic and rare base, and the estimated profit of four ways to craft it,
- modifiers and pairs of modifiers sorted by price, for any roll and for a high roll. Click a price to open the search on the trade site.

Prices come from poe.ninja and the official trade site. The plugin already contains prices, see "Price data" above, so
nothing has to be loaded to start. A full scan in the Rules tab takes 20-25 minutes per type, and in the price window,
with bases and high rolls, around 40 minutes. It is this slow because the site blocks faster loading. The limit is shared with your browser and other price checkers.

## Settings

The settings panel is drawn by `SettingsMenu.cs` (by ParogDev) from the `[Menu]` attributes in `TabletHelperSettings.cs`.
Rows and tabs drawn by hand are in `TabletHelperSettingsUi.cs`.

## Automatic groups

The Rules tab makes highlight groups from the loaded prices: one per modifier and one per pair of modifiers that sells for
at least "From price" (10 chaos). Not every pair is priced: only those of the most valuable modifiers of a type, with every
other modifier. The label on the tablet is the price of its best group, for example "7.3div+": tablets with
more good modifiers or better rolls sell for more. Green is from 10 chaos, gold
from 1 divine, pink from 5 divine. Your own groups are never changed. Prices that are missing load by themselves ("Load prices by itself"). Loaded prices are kept, across
restarts too, until you press one of the buttons:

- **Refresh prices** checks only the most expensive groups of the type again (3 to 6 of them), about 2 minutes.
- **Refresh all types** does the same for every type, about half an hour.
- **Full scan** prices everything of the type again and finds new expensive modifiers and pairs, 20-25 minutes.

A tablet is read 200 ms after it appears or changes, and only when its modifier lists have a believable size.
