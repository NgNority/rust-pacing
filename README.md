# Custom Tech Tree

A Carbon plugin for Rust that replaces the workbench tech tree window with one that uses, and shows, your own prices. The items, layout and prerequisites are read from the game, so they match the in-game tree. Players install nothing.

**Stage 1 (this version, 0.1.0) covers Workbench 1 only.** Workbench 2, 3 and Engineering keep the vanilla window and prices for now. On those benches you may see a loot panel with a tech tree button first.

This version has been compiled against Carbon's library and a Rust build from 31 October 2026, and its rules have been tested outside the game. It has not yet run on a real server.

## Install

1. Use a server on Rust's normal branch with Carbon installed. Do not use the `new-engine` branch.
2. Copy `CustomTechTree.cs` into the server's `carbon/plugins` folder. Carbon compiles and loads it.
3. Look in the server console for errors that mention `CustomTechTree`.
4. In the server console, run `ctt.dump`. It lists the trees the plugin found.

To remove the plugin, delete the file. Blueprints that players have unlocked stay unlocked.

While loaded, the plugin turns on the game setting `server.uselegacyworkbenchinteraction`, which lets it step in when a player uses a workbench. It puts the old value back when it unloads.

## Config

The file is `carbon/configs/CustomTechTree.json`. After a change, run `c.reload CustomTechTree`.

```json
{
  "Default price per tree": {
    "workbench1": 2,
    "workbench2": 2,
    "workbench3": 2,
    "engineering": 2
  },
  "Price overrides (item short name: price)": {
    "crossbow": 4,
    "hazmatsuit": 6
  },
  "Hidden items (item short names)": [
    "tunalight"
  ]
}
```

| Setting | What it does |
|---|---|
| Default price per tree | Price of every item in that tree unless it has an override. Only `workbench1` has an effect in Stage 1. |
| Price overrides | Price of one item. `0` makes it free. |
| Hidden items | Items to leave out. Players do not see or pay for them, and items behind them stay reachable. |

Prices count in the tree's own currency: Blueprint Fragments for Workbench 1 and Engineering, Pages for Workbench 2, Books for Workbench 3. The config price replaces the game's price, so the game's `workbenchTaxRate` settings have no effect on these trees.

The names are item short names, as used by the `inventory.give` command. The console warns about names that do not exist. If the file has a typo that makes it unreadable, the plugin uses the default prices and leaves your file as it is.

## How it behaves

- **Total cost.** Selecting a locked item shows the cheapest route to it and unlocks everything on that route together.
- **Salvage upgrade.** Works as in the game: each blueprint has a chance not to be used up.
- **Prototype upgrade.** Works as in the game: it skips the items before the chosen one, and the blueprints are used even if the attempt fails.
- **Upgrade slots.** The Upgrades button opens them.
- **Vanilla tree.** Workbench 1 items cannot be unlocked through it at any bench. The research table is not touched.

## Commands

| Command | Who | What it does |
|---|---|---|
| `/techtree` in chat | Any player at a Workbench 1 | Opens the window. A fallback if using the bench does not. |
| `ctt.dump` in the console | Admins | Lists the trees, game mode and item counts, and saves the full node list to `carbon/data/CustomTechTree_dump.json`. |

## Stage 1 test checklist

Do this on a test server or outside busy hours. To give yourself fragments, run `inventory.give blueprintfragment 50` as an admin.

**Loading**

- [ ] The console shows no errors for `CustomTechTree`.
- [ ] `ctt.dump` shows one `workbench1` line that is allowed in this mode.

**Opening**

- [ ] Pressing E on a Workbench 1 opens the new window, not the vanilla one.
- [ ] Holding E on it: note every option listed, and whether any of them opens the vanilla tree.
- [ ] `/techtree` opens the window next to a Workbench 1 and refuses elsewhere.
- [ ] Workbench 2, 3 and Engineering still open their vanilla trees.

**Looks**

- [ ] The tree has the same items and layout as the vanilla one, with Start at the top.
- [ ] Icons, names and prices are readable, and the tree scrolls both ways.
- [ ] Selecting an item keeps the scroll position.

**Buying**

- [ ] An available item costs 2 fragments, and you can then craft it.
- [ ] A locked item shows the total, and confirming unlocks the whole route for that amount.
- [ ] Clicking confirm many times quickly charges once.
- [ ] With too few fragments, the button says how many you still need and does nothing.
- [ ] An override and a hidden item from the config show up after a reload.
- [ ] If the hold-E menu still offers the vanilla tree, unlocking a Workbench 1 item there is refused and costs nothing.
- [ ] The research table works as before.

**Upgrades**

- [ ] The Upgrades button opens the upgrade slots.
- [ ] With Salvage installed, unlocks sometimes cost less.
- [ ] With Prototype installed, locked items show a second button with its price and chance.

**Closing**

- [ ] The Close button closes the window and gives you control back.
- [ ] It also closes if you walk away, die, or the bench is destroyed.
- [ ] After a disconnect and reconnect, nothing is left on screen.
- [ ] `c.unload CustomTechTree` closes it, and the bench then opens the vanilla tree again.

**Please send back**

1. The output of `ctt.dump`, and the file `CustomTechTree_dump.json`.
2. Any console lines that mention `CustomTechTree`.
3. Screenshots of our window with an item selected, the vanilla Workbench 1 tree, and the hold-E menu.
