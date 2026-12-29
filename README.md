# Custom Tech Tree

A Carbon plugin for Rust that sets the prices of tech tree unlocks. Players use the game's own tech tree window, so zoom, Esc, sounds and looks work as standard. Players install nothing.

**Version 0.4.1.** Version 0.4.0 was tested on a real server: bench prices, item prices, zoom, scrolling and Esc worked. Version 0.4.1 changes only which items the price box lists and which config warnings appear. That change has been tested outside the game, but not yet on a server.

It covers Workbench 1, 2, 3 and the Engineering Workbench. Versions up to 0.2.0 drew their own window instead.

## Install

1. Copy `CustomTechTree.cs` into the server's `carbon/plugins` folder, replacing any earlier version.
2. Look in the server console for errors that mention `CustomTechTree`.
3. Run `ctt.status` in the server console. It lists the placed benches and their prices.

To remove the plugin, delete the file. Prices go back to normal, and unlocked blueprints stay unlocked.

## How prices work

- **Price per bench.** The game's window shows this price for every item, and unlocking works as standard.
- **Raising every price.** The game's own price is 1 for every item, so a bench price is also a multiplier. For ×3 everywhere, set all four bench prices to 3. Items with a price of their own keep it.
- **Price per item.** The game's window can't show these. They are listed in a small box on the left of the tree. When a player presses Unlock and the real total differs from the one in the window, nothing is charged yet. A panel shows the real price and asks for confirmation.

## Config

The file is `carbon/configs/CustomTechTree.json`. After a change, run `c.reload CustomTechTree`. A config from version 0.2.0 works as it is.

```json
{
  "Default price per tree": {
    "workbench1": 2,
    "workbench2": 2,
    "workbench3": 2,
    "engineering": 2
  },
  "Price overrides (item short name: price)": {
    "pistol.semiauto": 4,
    "hazmatsuit": 6
  },
  "Hidden items (item short names)": [
    "tunalight"
  ]
}
```

| Setting | What it does |
|---|---|
| Default price per tree | Price of every item that has no price of its own. The lowest is 1. |
| Price overrides | Price of one item. `0` makes it free. The item must be in a tech tree. The crossbow, for example, is not. If an item isn't, the console says so when the plugin loads. |
| Hidden items | Items that cannot be unlocked. They stay visible in the window. Players don't pay for them on the way to other items. |

## Good to know

- **Cheap items.** The game's window only lets a player press Unlock if they can afford the price it shows. An item that costs less than its bench's price therefore needs the bench's price in hand, although only the lower price is taken.
- **Level tabs.** The window shows the bench's own price on all its tabs. If Workbench 1 and 2 have different prices, unlocking a Level 1 item at a Workbench 2 asks for confirmation at the Workbench 1 price.
- **Tax.** The game's `workbenchTaxRate` settings are not charged, because the config price replaces them. The window still shows them, so every unlock then asks for confirmation. Leave them at 0.
- **Upgrades.** Salvage, Prototype and other workbench upgrades work as in the game. If a price needs confirming, the panel offers both the normal unlock and Prototype.

## Test checklist

- [ ] The console shows no errors for `CustomTechTree`, and `ctt.status` lists your benches.
- [ ] Pressing E on each kind of bench opens the normal tech tree. Zoom, dragging and Esc work as standard.
- [ ] An item without its own price shows a cost of 2, and unlocking it takes 2 without asking.
- [ ] With a price override set, the box on the left shows that item and its price.
- [ ] With the mouse over that box, the wheel still zooms.
- [ ] Unlocking that item opens the panel with the real price. Confirming takes exactly that, and the item turns unlocked.
- [ ] Unlocking an item behind it asks too, with the right total.
- [ ] Cancel closes the panel and takes nothing.
- [ ] Press Esc while the panel is open, step away and open the tree again. The panel is gone.
- [ ] Prototype and Salvage still work, also from the panel.
- [ ] Note whether the unlock sound plays after confirming in the panel.
