using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using Oxide.Game.Rust.Cui;
using Oxide.Plugins;
using UnityEngine;
using EraRestriction = Rust.EraRestriction;

namespace Carbon.Plugins
{
    // The game already lets workbench upgrades change tech tree prices: each bench has a cost multiplier that the server uses
    // to charge players and also sends to their game, which shows the result in the normal tech tree window. Every item costs 1
    // before that, so multiplying by the configured price sets the price, both on screen and at checkout.
    // That gives one price per bench. When an unlock really costs something else, because an item on the way has a price of its
    // own, the plugin stops it and asks the player to confirm the real price first.
    [Info("Custom Tech Tree", "Nority", "0.4.1")]
    [Description("Sets the prices of tech tree unlocks and shows them in the game's own tech tree window.")]
    public class CustomTechTree : CarbonPlugin
    {
        private static readonly List<string> BenchKeys = new List<string> { "workbench1", "workbench2", "workbench3", "engineering" };
        private const int DefaultPrice = 2;
        private const string LegacyInteractionConVar = "server.uselegacyworkbenchinteraction";

        // The patch below has to find the plugin. Null while the plugin is not running, which leaves prices as they were.
        private static CustomTechTree _active;

        private const float ConfirmSeconds = 30f;

        private readonly Dictionary<ulong, Offer> _offers = new Dictionary<ulong, Offer>();
        private readonly List<Workbench> _benchPrefabs = new List<Workbench>();
        private int _lastOfferId;
        private Timer _offerTimer;

        private Configuration _config;
        private bool _configUnreadable;

        #region Configuration

        private class Configuration
        {
            [JsonProperty("Default price per tree")]
            public Dictionary<string, int> Prices = new Dictionary<string, int>();

            [JsonProperty("Price overrides (item short name: price)")]
            public Dictionary<string, int> PriceOverrides = new Dictionary<string, int>();

            [JsonProperty("Hidden items (item short names)")]
            public List<string> HiddenItems = new List<string>();

            // Keeps the settings of version 0.2.0, in case the owner goes back to it.
            [JsonExtensionData]
            public Dictionary<string, JToken> Other = new Dictionary<string, JToken>();
        }

        protected override void LoadDefaultConfig()
        {
            _config = new Configuration();
            AddMissingDefaults();
        }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                _config = Config.ReadObject<Configuration>();
                if (_config == null) throw new JsonException("the file is empty");
            }
            catch (Exception ex)
            {
                // Leave the file alone so that a typo does not wipe the owner's prices.
                _configUnreadable = true;
                LoadDefaultConfig();
                PrintError($"The config file could not be read, so every price is {DefaultPrice} until it is fixed: {ex.Message}");
                return;
            }

            if (AddMissingDefaults()) SaveConfig();
        }

        protected override void SaveConfig()
        {
            if (!_configUnreadable) Config.WriteObject(_config, true);
        }

        private bool AddMissingDefaults()
        {
            var changed = false;
            if (_config.Prices == null) _config.Prices = new Dictionary<string, int>();
            if (_config.PriceOverrides == null) _config.PriceOverrides = new Dictionary<string, int>();
            if (_config.HiddenItems == null) _config.HiddenItems = new List<string>();
            foreach (var key in BenchKeys)
            {
                if (_config.Prices.ContainsKey(key)) continue;
                _config.Prices[key] = DefaultPrice;
                changed = true;
            }
            return changed;
        }

        private void WarnAboutConfig()
        {
            var treeItems = GetTreeItems();
            foreach (var pair in _config.Prices)
            {
                if (!BenchKeys.Contains(pair.Key)) PrintWarning($"Config: there is no bench called \"{pair.Key}\".");
                else if (pair.Value < 1) PrintWarning($"Config: the game's lowest price is 1, so \"{pair.Key}\" costs 1.");
            }
            foreach (var name in _config.PriceOverrides.Keys.Concat(_config.HiddenItems))
            {
                var item = ItemManager.FindItemDefinition(name);
                if (item == null) PrintWarning($"Config: there is no item with the short name \"{name}\".");
                else if (!treeItems.Contains(item)) PrintWarning($"Config: \"{name}\" is not in any tech tree, so its setting does nothing.");
            }
            foreach (var pair in _config.PriceOverrides)
            {
                if (pair.Value < 0) PrintWarning($"Config: the price for \"{pair.Key}\" is below 0, so it is treated as 0.");
            }
        }

        #endregion

        #region Prices

        private int GetPrice(Workbench bench)
        {
            return GetPrice(bench.isIOBench ? "engineering" : "workbench" + bench.Workbenchlevel);
        }

        private int GetPrice(string key)
        {
            int price;
            return _config.Prices.TryGetValue(key, out price) ? Mathf.Max(1, price) : 1;
        }

        // What an item really costs at this bench. The number in the vanilla window is always the bench's own price.
        private int GetPrice(Workbench bench, TechTreeData tree, ItemDefinition item)
        {
            int price;
            if (!_config.PriceOverrides.TryGetValue(item.shortname, out price))
                price = GetPrice(bench.isIOBench ? "engineering" : "workbench" + (Mathf.Clamp(tree.techTreeLevel, 0, 2) + 1));

            // Leaves only the effect of the upgrades in the bench, without the price that the patch below adds.
            var upgrades = bench.GetTechTreeCostMultiplier() / GetPrice(bench);
            return Mathf.Max(0, Mathf.RoundToInt(price * upgrades));
        }

        [AutoPatch(IsRequired = true)]
        [HarmonyPatch(typeof(Workbench), nameof(Workbench.CalculateTechTreeCostMultiplier))]
        private static class CostMultiplierPatch
        {
            private static void Postfix(Workbench __instance, ref float __result)
            {
                if (_active != null) __result *= _active.GetPrice(__instance);
            }
        }

        private void FindBenchPrefabs()
        {
            foreach (var definition in ItemManager.itemList)
            {
                var deployable = definition.GetComponent<ItemModDeployable>();
                if (deployable == null || deployable.entityPrefab == null || !deployable.entityPrefab.isValid) continue;
                var prefab = deployable.entityPrefab.Get();
                var bench = prefab == null ? null : prefab.GetComponent<Workbench>();
                if (bench != null && bench.techTrees != null) _benchPrefabs.Add(bench);
            }
        }

        // Everything the tech trees offer in the current game mode.
        private HashSet<ItemDefinition> GetTreeItems()
        {
            return new HashSet<ItemDefinition>(_benchPrefabs.SelectMany(b => b.GetTechTrees()).SelectMany(t => t.nodes)
                .Where(n => n.itemDef != null).Select(n => n.itemDef));
        }

        // A player's game asks for the price when it needs it. This also updates windows that are open right now.
        private static void SendPricesToPlayers()
        {
            foreach (var bench in BaseNetworkable.serverEntities.OfType<Workbench>().ToList())
            {
                if (!bench.IsDestroyed) bench.SendTechTreeMultiplierToGroup();
            }
        }

        #endregion

        #region Messages

        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["RealPrice"] = "This item has its own price.",
                ["RealPathPrice"] = "Unlocks {0} items. Some of them have their own price.",
                ["YouHave"] = "You have {0}",
                ["Unlock"] = "UNLOCK FOR {0}",
                ["NotEnough"] = "YOU NEED {0} MORE",
                ["Prototype"] = "PROTOTYPE FOR {0} ({1}%)",
                ["Cancel"] = "CANCEL",
                ["Ok"] = "OK",
                ["PriceChanged"] = "The price has changed. Check it and confirm again.",
                ["UnlockFailed"] = "Something went wrong and your blueprints were returned.",
                ["NotForSale"] = "This item cannot be unlocked on this server.",
                ["NeedsDlc"] = "This item needs a DLC or skin that you do not own.",
                ["SpecialPrices"] = "SPECIAL PRICES",
                ["AndMore"] = "and {0} more"
            }, this);
        }

        private string Msg(BasePlayer player, string key, params object[] args)
        {
            var text = lang.GetMessage(key, this, player.UserIDString);
            return args.Length == 0 ? text : string.Format(text, args);
        }

        #endregion

        #region Unlocks at another price than the one on screen

        // What pressing an unlock button would do.
        private class Quote
        {
            public readonly List<ItemDefinition> Items = new List<ItemDefinition>();
            public readonly List<int> Prices = new List<int>();
            public int Total;
            public int PrototypePrice;
            public bool CanPrototype;

            // True when the vanilla window shows these same prices, so the game can handle the unlock by itself.
            public bool MatchesWindow;
        }

        private class Offer
        {
            public int Id;
            public BasePlayer Player;
            public Workbench Bench;
            public TechTreeData Tree;
            public TechTreeData.NodeInstance Node;
            public int Total;
            public int PrototypePrice;
            public DateTime Expires;
        }

        // The game calls this for both the normal unlock and the Prototype gamble, before it charges anything.
        private object OnTechTreeNodeUnlock(Workbench bench, TechTreeData.NodeInstance node, BasePlayer player)
        {
            if (_active == null || bench == null || player == null || node == null || node.itemDef == null) return null;
            var tree = bench.GetTechTrees().FirstOrDefault(t => t.nodes.Contains(node));
            if (tree == null || player.blueprints.HasUnlocked(node.itemDef)) return null;

            if (IsHidden(node.itemDef))
            {
                ShowNotice(player, node.itemDef, "NotForSale");
                return true;
            }
            if (NeedsOwnership(node.itemDef))
            {
                ShowNotice(player, node.itemDef, "NeedsDlc");
                return true;
            }

            var quote = GetQuote(player, bench, tree, node);
            if (quote.MatchesWindow) return null;
            ShowOffer(player, bench, tree, node, quote, null);
            return true;
        }

        // Follows the same route as the game, because that is the one the window highlights.
        private Quote GetQuote(BasePlayer player, Workbench bench, TechTreeData tree, TechTreeData.NodeInstance node)
        {
            var quote = new Quote();
            var route = new List<TechTreeData.NodeInstance>();
            tree.GetNodesRequiredToUnlock(player, node, route);

            var shownTotal = 0;
            var skipped = false;
            foreach (var step in route)
            {
                if (step.itemDef == null || player.blueprints.HasUnlocked(step.itemDef)) continue;
                shownTotal += GetShownPrice(bench, tree, step.itemDef);

                // Nobody pays for an item that the unlock would not give them. It does not block what is behind it.
                if (IsHidden(step.itemDef) || NeedsOwnership(step.itemDef))
                {
                    skipped = true;
                    continue;
                }
                var price = GetPrice(bench, tree, step.itemDef);
                quote.Items.Add(step.itemDef);
                quote.Prices.Add(price);
                quote.Total += price;
            }

            quote.CanPrototype = quote.Items.Count > 1 && bench.HasTechTreeBypassUpgrade();
            var single = GetPrice(bench, tree, node.itemDef);
            if (quote.CanPrototype) quote.PrototypePrice = Mathf.RoundToInt(single * bench.GetBypassCostMultiplier());
            quote.MatchesWindow = !skipped && quote.Total == shownTotal && (!quote.CanPrototype || single == GetShownPrice(bench, tree, node.itemDef));
            return quote;
        }

        private static int GetShownPrice(Workbench bench, TechTreeData tree, ItemDefinition item)
        {
            int tax;
            return Workbench.FragmentsForResearch(item, tree.techTreeLevel, out tax, bench) + tax;
        }

        private bool IsHidden(ItemDefinition item) => _config.HiddenItems.Contains(item.shortname);

        // These unlock through Steam ownership only. Paying for one would give the player nothing.
        private static bool NeedsOwnership(ItemDefinition item)
        {
            var blueprint = item.Blueprint;
            return blueprint != null && (blueprint.NeedsSteamItem || blueprint.NeedsSteamDLC);
        }

        // The player must be in the bench's own work area, not just near any bench.
        private static bool IsUsable(BasePlayer player, Workbench bench)
        {
            if (player == null || bench == null || bench.IsDestroyed) return false;
            if (!player.IsConnected || player.IsInTutorial || !player.CanInteract()) return false;
            if (player.triggers == null) return false;

            foreach (var trigger in player.triggers)
            {
                var area = trigger as TriggerWorkbench;
                if (area != null && area.parentBench == bench) return bench.IsVisible(player.eyes.position);
            }
            return false;
        }

        // Same rule as the vanilla unlock: the bench must offer the tree, and its level must be high enough.
        private static bool CanUseTree(BasePlayer player, Workbench bench, TechTreeData tree)
        {
            return IsUsable(player, bench) && player.currentCraftLevel > tree.techTreeLevel && bench.GetTechTrees().Contains(tree);
        }

        [ConsoleCommand("ctt.confirm")]
        private void CommandConfirm(ConsoleSystem.Arg arg) => HandleAnswer(arg, false);

        [ConsoleCommand("ctt.prototype")]
        private void CommandPrototype(ConsoleSystem.Arg arg) => HandleAnswer(arg, true);

        [ConsoleCommand("ctt.cancel")]
        private void CommandCancel(ConsoleSystem.Arg arg) => CloseOffer(arg.Player());

        private void HandleAnswer(ConsoleSystem.Arg arg, bool prototype)
        {
            var player = arg.Player();
            Offer offer;
            if (player == null || !_offers.TryGetValue(player.userID, out offer) || offer.Id != arg.GetInt(0, -1)) return;

            // The offer is spent before anything else happens, so a second click on the same button cannot buy twice.
            CloseOffer(player);
            if (DateTime.UtcNow > offer.Expires || !CanUseTree(player, offer.Bench, offer.Tree)) return;
            if (player.blueprints.HasUnlocked(offer.Node.itemDef)) return;

            var quote = GetQuote(player, offer.Bench, offer.Tree, offer.Node);
            if (prototype && !quote.CanPrototype) return;
            var price = prototype ? quote.PrototypePrice : quote.Total;
            var currency = Workbench.GetTechTreeResearchItem(offer.Tree.techTreeLevel);
            if (price != (prototype ? offer.PrototypePrice : offer.Total) || player.inventory.GetAmount(currency.itemid) < price)
            {
                ShowOffer(player, offer.Bench, offer.Tree, offer.Node, quote, "PriceChanged");
                return;
            }

            var bench = offer.Bench;
            var item = offer.Node.itemDef;
            var saved = bench.RollSavedResearchItems(price);
            var failed = prototype && UnityEngine.Random.value < bench.GetTechTreeFailChance();
            int charged;
            if (!TryCharge(player, currency, price - saved, out charged)) return;
            if (failed)
            {
                // As in the game: the blueprints are used, and the window shows that the attempt failed.
                bench.ClientRPC(RpcTarget.Player("RPC_PrototypeFailed", player));
                return;
            }

            var items = prototype ? new List<ItemDefinition> { item } : quote.Items;
            var prices = prototype ? new List<int> { price } : quote.Prices;
            if (!GrantOrRefund(player, items, prices, currency, charged))
            {
                ShowNotice(player, item, "UnlockFailed");
                return;
            }
            if (!prototype) Interface.CallHook("OnTechTreeNodeUnlocked", bench, offer.Node, player, items);
        }

        // Takes exactly the amount, or nothing.
        private bool TryCharge(BasePlayer player, ItemDefinition currency, int amount, out int charged)
        {
            charged = 0;
            if (amount <= 0) return true;

            var taken = player.inventory.Take(null, currency.itemid, amount);
            if (taken < amount)
            {
                Refund(player, currency, taken);
                return false;
            }
            charged = taken;
            return true;
        }

        // Unlocks the items, then checks the result. Anything that did not unlock is paid back.
        private bool GrantOrRefund(BasePlayer player, List<ItemDefinition> items, List<int> prices, ItemDefinition currency, int charged)
        {
            try
            {
                player.blueprints.UnlockList(items);
            }
            catch (Exception ex)
            {
                PrintError($"Unlocking failed for {player.displayName}: {ex}");
            }

            var owed = 0;
            var allUnlocked = true;
            for (var i = 0; i < items.Count; i++)
            {
                if (player.blueprints.IsUnlocked(items[i])) continue;
                allUnlocked = false;
                owed += prices[i];
            }

            if (allUnlocked) return true;
            Refund(player, currency, Mathf.Min(owed, charged));
            return false;
        }

        private static void Refund(BasePlayer player, ItemDefinition currency, int amount)
        {
            if (amount <= 0) return;
            var item = ItemManager.Create(currency, amount);
            // Goes to the inventory, or drops at the player's feet if that is full.
            if (item != null) player.GiveItem(item);
        }

        #endregion

        #region Panels on top of the vanilla window

        // The client shows what is inside this panel only while its own tech tree window is open.
        private const string TechTreePanel = "TechTree";
        private const string OfferUi = "CustomTechTree.offer";
        private const string ListUi = "CustomTechTree.list";
        private const string Bold = "robotocondensed-bold.ttf";
        private const string White = "0.95 0.93 0.90 1";
        private const string Muted = "0.95 0.93 0.90 0.6";
        private const string Dark = "0.16 0.16 0.13 1";
        private const string Green = "0.36 0.45 0.22 1";
        private const string Blue = "0.16 0.40 0.58 1";
        private const string Grey = "0.30 0.28 0.26 1";
        private const string Red = "0.70 0.20 0.05 1";
        private const int ListColumns = 4;
        private const int MaxListed = 40;

        private void ShowOffer(BasePlayer player, Workbench bench, TechTreeData tree, TechTreeData.NodeInstance node, Quote quote, string warning)
        {
            var currency = Workbench.GetTechTreeResearchItem(tree.techTreeLevel);
            var have = player.inventory.GetAmount(currency.itemid);
            var offer = new Offer
            {
                Id = ++_lastOfferId,
                Player = player,
                Bench = bench,
                Tree = tree,
                Node = node,
                Total = quote.Total,
                PrototypePrice = quote.PrototypePrice,
                Expires = DateTime.UtcNow.AddSeconds(ConfirmSeconds)
            };
            AddOffer(offer);

            var text = warning != null ? Msg(player, warning)
                : quote.Items.Count > 1 ? Msg(player, "RealPathPrice", quote.Items.Count) : Msg(player, "RealPrice");
            var ui = StartPanel(node.itemDef, text, warning != null);
            AddIcon(ui, OfferUi, currency.itemid, "0 0", "0 0", "20 116", "44 140");
            AddText(ui, OfferUi, Msg(player, "YouHave", have), 14, Muted, TextAnchor.MiddleLeft, "0 0", "1 0", "52 116", "-20 140");

            if (have >= quote.Total) AddButton(ui, Msg(player, "Unlock", quote.Total), Green, "ctt.confirm " + offer.Id, "0 0", "0.62 0", "20 64", "-5 104");
            else AddButton(ui, Msg(player, "NotEnough", quote.Total - have), Red, null, "0 0", "0.62 0", "20 64", "-5 104");
            AddButton(ui, Msg(player, "Cancel"), Grey, "ctt.cancel", "0.62 0", "1 0", "5 64", "-20 104");

            if (quote.CanPrototype)
            {
                var chance = Mathf.RoundToInt((1f - bench.GetTechTreeFailChance()) * 100f);
                AddButton(ui, Msg(player, "Prototype", quote.PrototypePrice, chance), have >= quote.PrototypePrice ? Blue : Grey,
                    have >= quote.PrototypePrice ? "ctt.prototype " + offer.Id : null, "0 0", "1 0", "20 16", "-20 54");
            }
            CuiHelper.AddUi(player, ui);
        }

        private void ShowNotice(BasePlayer player, ItemDefinition item, string key)
        {
            AddOffer(new Offer { Id = ++_lastOfferId, Player = player, Expires = DateTime.UtcNow.AddSeconds(ConfirmSeconds) });
            var ui = StartPanel(item, Msg(player, key), true);
            AddButton(ui, Msg(player, "Ok"), Grey, "ctt.cancel", "0 0", "1 0", "20 64", "-20 104");
            CuiHelper.AddUi(player, ui);
        }

        private static CuiElementContainer StartPanel(ItemDefinition item, string text, bool isWarning)
        {
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel
            {
                Image = { Color = Dark },
                RectTransform = { AnchorMin = "0.5 0.5", AnchorMax = "0.5 0.5", OffsetMin = "-190 -130", OffsetMax = "190 130" }
            }, TechTreePanel, OfferUi, OfferUi);
            AddIcon(ui, OfferUi, item.itemid, "0 1", "0 1", "20 -84", "84 -20");
            AddText(ui, OfferUi, item.displayName.english, 20, White, TextAnchor.MiddleLeft, "0 1", "1 1", "100 -52", "-20 -16");
            AddText(ui, OfferUi, text, 14, isWarning ? "1 0.45 0.2 1" : Muted, TextAnchor.UpperLeft, "0 1", "1 1", "100 -100", "-20 -54");
            return ui;
        }

        // The window has no room for a price per item, so the items with their own price are listed beside the tree.
        // The list lets the mouse through, so the tree behind it still zooms, drags and takes clicks.
        private void SendPriceList(BasePlayer player)
        {
            if (player == null || !player.IsConnected) return;
            var entries = GetPriceList();
            if (entries.Count == 0) return;

            var shown = entries.Take(MaxListed).ToList();
            var rows = (shown.Count + ListColumns - 1) / ListColumns;
            var height = 34 + rows * 62 + (entries.Count > shown.Count ? 22 : 0);
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel
            {
                Image = { Color = "0.09 0.09 0.08 0.85", BlocksRaycast = false },
                RectTransform = { AnchorMin = "0 1", AnchorMax = "0 1", OffsetMin = $"12 -{56 + height}", OffsetMax = $"{12 + 12 + ListColumns * 52} -56" }
            }, TechTreePanel, ListUi, ListUi);
            AddText(ui, ListUi, Msg(player, "SpecialPrices"), 14, White, TextAnchor.MiddleLeft, "0 1", "1 1", "10 -30", "0 -4");

            for (var i = 0; i < shown.Count; i++)
            {
                var x = 6 + i % ListColumns * 52;
                var y = 34 + i / ListColumns * 62;
                AddIcon(ui, ListUi, shown[i].Key.itemid, "0 1", "0 1", $"{x + 6} -{y + 40}", $"{x + 46} -{y}");
                AddText(ui, ListUi, shown[i].Value.ToString(), 14, White, TextAnchor.MiddleCenter, "0 1", "0 1", $"{x} -{y + 60}", $"{x + 52} -{y + 40}");
            }
            if (entries.Count > shown.Count)
                AddText(ui, ListUi, Msg(player, "AndMore", entries.Count - shown.Count), 12, Muted, TextAnchor.MiddleLeft, "0 0", "1 0", "10 2", "0 22");
            CuiHelper.AddUi(player, ui);
        }

        private List<KeyValuePair<ItemDefinition, int>> GetPriceList()
        {
            var treeItems = GetTreeItems();
            return _config.PriceOverrides
                .Select(pair => new KeyValuePair<ItemDefinition, int>(ItemManager.FindItemDefinition(pair.Key), Mathf.Max(0, pair.Value)))
                .Where(pair => pair.Key != null && treeItems.Contains(pair.Key) && !IsHidden(pair.Key) && pair.Key.IsAllowed(EraRestriction.Craft))
                .OrderBy(pair => pair.Key.displayName.english)
                .ToList();
        }

        private static void AddIcon(CuiElementContainer ui, string parent, int itemId, string anchorMin, string anchorMax, string offsetMin, string offsetMax)
        {
            ui.Add(new CuiPanel
            {
                Image = { ItemId = itemId, Color = "1 1 1 1", BlocksRaycast = false },
                RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
            }, parent);
        }

        private static void AddText(CuiElementContainer ui, string parent, string text, int size, string color, TextAnchor align,
            string anchorMin, string anchorMax, string offsetMin, string offsetMax)
        {
            ui.Add(new CuiLabel
            {
                Text = { Text = text, FontSize = size, Font = Bold, Color = color, Align = align, BlocksRaycast = false },
                RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
            }, parent);
        }

        private static void AddButton(CuiElementContainer ui, string text, string color, string command,
            string anchorMin, string anchorMax, string offsetMin, string offsetMax)
        {
            ui.Add(new CuiButton
            {
                Button = { Color = color, Command = command },
                Text = { Text = text, FontSize = 15, Font = Bold, Color = White, Align = TextAnchor.MiddleCenter },
                RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
            }, OfferUi);
        }

        private void AddOffer(Offer offer)
        {
            _offers[offer.Player.userID] = offer;
            if (_offerTimer != null) return;
            _offerTimer = timer.Every(1f, CheckOffers);
            Subscribe(nameof(OnPlayerInput));
        }

        private void CheckOffers()
        {
            foreach (var offer in _offers.Values.ToList())
            {
                if (DateTime.UtcNow > offer.Expires || (offer.Bench != null && !IsUsable(offer.Player, offer.Bench))) CloseOffer(offer.Player);
            }
        }

        // Escape closes the vanilla window without telling the server. That only hides our panel, and it would be back the next
        // time the window opens. The window blocks these keys, so a player who presses one has closed it.
        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (player == null || input == null || !_offers.ContainsKey(player.userID)) return;
            if (input.WasJustPressed(BUTTON.USE) || input.WasJustPressed(BUTTON.FORWARD) || input.WasJustPressed(BUTTON.BACKWARD) ||
                input.WasJustPressed(BUTTON.LEFT) || input.WasJustPressed(BUTTON.RIGHT)) CloseOffer(player);
        }

        private void CloseOffer(BasePlayer player)
        {
            if (player == null || !_offers.Remove(player.userID)) return;
            if (player.IsConnected) CuiHelper.DestroyUi(player, OfferUi);
            if (_offers.Count > 0 || _offerTimer == null) return;
            _offerTimer.Destroy();
            _offerTimer = null;
            Unsubscribe(nameof(OnPlayerInput));
        }

        private void OnPlayerDeath(BasePlayer player, HitInfo info) => CloseOffer(player);

        private void OnPlayerSleepEnded(BasePlayer player) => SendPriceList(player);

        private void OnPlayerDisconnected(BasePlayer player, string reason) => CloseOffer(player);

        #endregion

        private void OnServerInitialized()
        {
            Unsubscribe(nameof(OnPlayerInput));
            FindBenchPrefabs();
            WarnAboutConfig();
            _active = this;
            SendPricesToPlayers();
            foreach (var player in BasePlayer.activePlayerList) SendPriceList(player);
        }

        private void Unload()
        {
            _active = null;
            foreach (var offer in _offers.Values.ToList()) CloseOffer(offer.Player);
            foreach (var player in BasePlayer.activePlayerList) CuiHelper.DestroyUi(player, ListUi);
            SendPricesToPlayers();
        }

        [ConsoleCommand("ctt.status")]
        private void CommandStatus(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player != null && !player.IsAdmin) return;

            var lines = new List<string> { $"{Name} {Version}" };
            foreach (var group in BaseNetworkable.serverEntities.OfType<Workbench>().GroupBy(b => b.isIOBench ? "engineering" : "workbench" + b.Workbenchlevel))
            {
                var prices = group.Select(b => b.GetTechTreeCostMultiplier()).Distinct().OrderBy(p => p);
                lines.Add($"{group.Key}: {group.Count()} placed, price per item {string.Join(" or ", prices)}");
            }

            lines.Add($"items with their own price: {GetPriceList().Count}");

            // Version 0.2.0 turned this on. With it on, a bench opens a loot panel first instead of the tech tree.
            var legacy = ConsoleSystem.Index.Server.Find(LegacyInteractionConVar);
            if (legacy != null) lines.Add($"{LegacyInteractionConVar}: {legacy.String} (should be False)");
            arg.ReplyWith(string.Join("\n", lines));
        }
    }
}
