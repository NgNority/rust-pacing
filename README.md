# Custom Tech Tree

A Carbon plugin for Rust that replaces the workbench tech tree window with one that uses, and shows, your own prices. The items, layout and prerequisites are read from the game, so they match the in-game tree. Players install nothing.

**Stage 1 (this version, 0.2.0) covers Workbench 1 only.** Workbench 2, 3 and Engineering keep the vanilla window and prices for now. On those benches you may see a loot panel with a tech tree button first.

Version 0.1.0 worked on a real server. Version 0.2.0 changes the look, zoom, sounds and keyboard handling. It has been compiled against Carbon's library and a Rust build from 31 October 2026, and tested outside the game, but has not yet run on a real server.

## Install

1. Use a server on Rust's normal branch with Carbon installed. Do not use the `new-engine` branch.
2. Copy `CustomTechTree.cs` into the server's `carbon/plugins` folder. Carbon compiles and loads it.
3. Look in the server console for errors that mention `CustomTechTree`.
4. In the server console, run `ctt.dump`. It lists the trees the plugin found.

To update from 0.1.0, replace the file. Carbon reloads it, keeps your prices, and adds the new settings to your config.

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
  ],
  "Sounds (effect prefab path, empty for none)": {
    "open": "assets/bundled/prefabs/fx/notice/loot.start.fx.prefab",
    "close": "assets/bundled/prefabs/fx/notice/loot.drag.dropsuccess.fx.prefab",
    "unlock": "assets/bundled/prefabs/fx/item_unlock.prefab",
    "prototype failed": "assets/bundled/prefabs/fx/build/repair_failed.prefab"
  }
}
```

| Setting | What it does |
|---|---|
| Default price per tree | Price of every item in that tree unless it has an override. Only `workbench1` has an effect in Stage 1. |
| Price overrides | Price of one item. `0` makes it free. |
| Hidden items | Items to leave out. Players do not see or pay for them, and items behind them stay reachable. |
| Sounds | The game effect each moment plays, heard only by that player. Set one to `""` to silence it. |

Prices count in the tree's own currency: Blueprint Fragments for Workbench 1 and Engineering, Pages for Workbench 2, Books for Workbench 3. The config price replaces the game's price, so the game's `workbenchTaxRate` settings have no effect on these trees.

The names are item short names, as used by the `inventory.give` command. The console warns about names that do not exist. If the file has a typo that makes it unreadable, the plugin uses the default prices and leaves your file as it is.

## How it behaves

- **Look.** Colours, sizes and spacing were measured from screenshots of the vanilla window. Unlike vanilla, each box also shows the name and price. At the three smallest zoom levels only the price fits.
- **Zoom.** Use the - and + buttons at the top. The view then centres on the selected item, and your zoom level is remembered until the plugin reloads. The mouse wheel scrolls, because the game gives plugins no way to zoom with it.
- **Sounds.** The vanilla open and close sounds exist only inside the player's game, so the plugin plays similar effects.
- **Keyboard.** While the window is open, the game ignores the walking, inventory, map and other game keys, including push-to-talk.
- **Esc.** Closes the window. The game has no official way for a plugin to react to Esc, so this uses an invisible text field that has the focus. It needs about half a second after the window opens and after each click. If you click something that is not one of the window's active buttons, such as a scrollbar, Esc works again after the next click on an item. Whether the game also opens its pause menu is not known yet.
- **Total cost.** Selecting a locked item shows the cheapest route to it and unlocks everything on that route together.
- **Salvage upgrade.** Works as in the game: each blueprint has a chance not to be used up.
- **Prototype upgrade.** Works as in the game: it skips the items before the chosen one, and the blueprints are used even if the attempt fails.
- **Upgrade slots.** The Upgrades button opens them.
- **Vanilla tree.** Workbench 1 items cannot be unlocked through it at any bench. The research table is not touched.

## Commands

| Command | Who | What it does |
|---|---|---|
| `/techtree` in chat | Any player at a Workbench 1 | Opens the window. A fallback if using the bench does not. |
| `ctt.probe` in the F1 console | Admins | Turns a small test panel inside the vanilla tech tree window on or off. See the checklist. |
| `ctt.dump` in the console | Admins | Lists the trees, game mode, item counts and sounds, and saves the full node list to `carbon/data/CustomTechTree_dump.json`. |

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

- [ ] The background is the blurred world, as in vanilla, and the top bar and right column are solid.
- [ ] The text and buttons at the top are sharp.
- [ ] The tree opens centred on the hatchet and pickaxe, with the same items and layout as vanilla.
- [ ] Locked items show a lock, available items a black box, unlocked items a green box, and the selected item a blue box with a blue route to it.
- [ ] An item looks the same right after unlocking and when selected again later.
- [ ] - and + zoom, and the view centres on the selected item. Dragging still pans.
- [ ] Selecting an item keeps the scroll position.

**Sounds and keyboard**

- [ ] Opening, closing and unlocking each make a sound.
- [ ] While the window is open, the walking, inventory and map keys do nothing. They work again after closing.
- [ ] Open the window, wait a second and press Esc. Note whether the window closes and whether the pause menu opens.
- [ ] Do the same after selecting an item, after dragging the tree, and after zooming.
- [ ] Clicking items, dragging and zooming never close the window by themselves.
- [ ] As an admin, run `ctt.probe` in the F1 console and open the vanilla Workbench 2 tree. Note whether a green box appears on top of it, whether its button writes a line in chat, and whether Esc closes the tree. Run `ctt.probe` again to remove it.

**Buying**

- [ ] An available item costs 2 fragments, and you can then craft it.
- [ ] A locked item shows the total, and confirming unlocks the whole route for that amount.
- [ ] Clicking confirm many times quickly charges once.
- [ ] With too few fragments, the button says you can't afford it, a line says how many you still need, and nothing is charged.
- [ ] An override and a hidden item from the config show up after a reload.
- [ ] If the hold-E menu still offers the vanilla tree, unlocking a Workbench 1 item there is refused and costs nothing.
- [ ] The research table works as before.

**Upgrades**

- [ ] The Upgrades button opens the upgrade slots.
- [ ] With Salvage installed, unlocks sometimes cost less.
- [ ] With Prototype installed, locked items show a Prototype row with its price and chance.

**Closing**

- [ ] The Close button closes the window and gives you control back.
- [ ] It also closes if you walk away, die, or the bench is destroyed.
- [ ] After a disconnect and reconnect, nothing is left on screen.
- [ ] `c.unload CustomTechTree` closes it, and the bench then opens the vanilla tree again.

**Please send back**

1. The output of `ctt.dump`, and the file `CustomTechTree_dump.json`.
2. Any console lines that mention `CustomTechTree`.
3. Screenshots of our window when it opens, zoomed out, and with an item selected.
4. A screenshot of the vanilla tree with an unlocked item selected. The look of unlocked items is a guess until then.
5. A screenshot of the hold-E menu.
