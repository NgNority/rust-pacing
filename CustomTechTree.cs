using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Plugins;
using Oxide.Game.Rust.Cui;
using UnityEngine;
using UnityEngine.UI;
using EraRestriction = Rust.EraRestriction;

namespace Carbon.Plugins
{
    [Info("Custom Tech Tree", "Nority", "0.1.0")]
    [Description("Replaces the workbench tech tree window with one that uses, and shows, configurable prices.")]
    public class CustomTechTree : CarbonPlugin
    {
        #region Constants

        private const string TreeWorkbench1 = "workbench1";
        private const string TreeWorkbench2 = "workbench2";
        private const string TreeWorkbench3 = "workbench3";
        private const string TreeEngineering = "engineering";

        // Stage 1 covers Workbench 1 only. A bench keeps the vanilla window until every tree it offers is listed here.
        private static readonly HashSet<string> EnabledTrees = new HashSet<string> { TreeWorkbench1 };

        // With this game setting on, using a workbench asks the server to open a loot panel, which we can intercept.
        // With it off, the vanilla tech tree opens on the client without telling the server.
        private const string LegacyInteractionConVar = "server.uselegacyworkbenchinteraction";

        private const string UpgradeLootPanel = "workbench_upgrades";
        private const float SessionCheckSeconds = 0.5f;

        #endregion

        #region State

        private class Session
        {
            public BasePlayer Player;
            public Workbench Bench;
            public TechTreeData Tree;
            public int SelectedNode = -1;
            public string Message;
            public bool MessageIsError;

            // Identifies the offer currently on screen. A confirm click must carry it, and it is spent on first use,
            // so repeated clicks on the same button cannot buy twice.
            public int Offer;

            // What each node looked like when last drawn, so that only nodes that changed are sent again.
            public readonly Dictionary<int, string> Drawn = new Dictionary<int, string>();
        }

        private readonly Dictionary<ulong, Session> _sessions = new Dictionary<ulong, Session>();
        private readonly Dictionary<TechTreeData, string> _treeKeys = new Dictionary<TechTreeData, string>();
        private readonly Dictionary<TechTreeData, TreeLayout> _layouts = new Dictionary<TechTreeData, TreeLayout>();
        private readonly HashSet<ulong> _allowVanillaLoot = new HashSet<ulong>();

        private Configuration _config;
        private bool _configUnreadable;
        private Timer _sessionTimer;
        private string _legacyInteractionBefore;
        private bool _ready;

        #endregion

        #region Configuration

        private class Configuration
        {
            [JsonProperty("Default price per tree")]
            public Dictionary<string, int> DefaultPrices = new Dictionary<string, int>();

            [JsonProperty("Price overrides (item short name: price)")]
            public Dictionary<string, int> PriceOverrides = new Dictionary<string, int>();

            [JsonProperty("Hidden items (item short names)")]
            public List<string> HiddenItems = new List<string>();
        }

        protected override void LoadDefaultConfig()
        {
            _config = new Configuration();
            AddMissingDefaults(_config);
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
                PrintError($"The config file could not be read, so default prices are in use until it is fixed: {ex.Message}");
                return;
            }

            if (AddMissingDefaults(_config)) SaveConfig();
        }

        protected override void SaveConfig()
        {
            if (!_configUnreadable) Config.WriteObject(_config, true);
        }

        private static bool AddMissingDefaults(Configuration config)
        {
            var changed = false;
            if (config.DefaultPrices == null) config.DefaultPrices = new Dictionary<string, int>();
            if (config.PriceOverrides == null) config.PriceOverrides = new Dictionary<string, int>();
            if (config.HiddenItems == null) config.HiddenItems = new List<string>();

            foreach (var key in new[] { TreeWorkbench1, TreeWorkbench2, TreeWorkbench3, TreeEngineering })
            {
                if (config.DefaultPrices.ContainsKey(key)) continue;
                config.DefaultPrices[key] = 2;
                changed = true;
            }
            return changed;
        }

        private void WarnAboutConfigMistakes()
        {
            foreach (var name in _config.PriceOverrides.Keys.Concat(_config.HiddenItems))
            {
                if (ItemManager.FindItemDefinition(name) == null)
                    PrintWarning($"Config: there is no item with the short name \"{name}\".");
            }
            foreach (var pair in _config.PriceOverrides.Concat(_config.DefaultPrices))
            {
                if (pair.Value < 0)
                    PrintWarning($"Config: the price for \"{pair.Key}\" is below 0, so it is treated as 0.");
            }
        }

        #endregion

        #region Messages

        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["Title.workbench1"] = "WORKBENCH LEVEL 1",
                ["Title.workbench2"] = "WORKBENCH LEVEL 2",
                ["Title.workbench3"] = "WORKBENCH LEVEL 3",
                ["Title.engineering"] = "ENGINEERING WORKBENCH",
                ["Start"] = "START",
                ["Close"] = "CLOSE",
                ["Upgrades"] = "UPGRADES",
                ["YouHave"] = "You have {0}",
                ["Unlocked"] = "UNLOCKED",
                ["NeedsDlc"] = "NOT OWNED",
                ["PriceWithTotal"] = "{0}  ({1} total)",
                ["SelectHint"] = "Select an item to see what it costs.",
                ["StateUnlocked"] = "Unlocked",
                ["StateAvailable"] = "Available",
                ["StateLocked"] = "Locked: needs {0} other item(s) first",
                ["StateNeedsDlc"] = "Needs a DLC or skin that you do not own",
                ["ItemPrice"] = "This item: {0}",
                ["Total"] = "Total: {0}",
                ["AlsoUnlocks"] = "Also unlocks:",
                ["AndMore"] = "and {0} more",
                ["Unlock"] = "UNLOCK FOR {0}",
                ["UnlockPath"] = "UNLOCK ALL {0} FOR {1}",
                ["NotEnough"] = "YOU NEED {0} MORE",
                ["Salvage"] = "Salvage: {0}% chance to keep each blueprint",
                ["Prototype"] = "PROTOTYPE FOR {0} ({1}% CHANCE)",
                ["PrototypeHint"] = "Skips the items before it. If it fails, the blueprints are lost.",
                ["Done"] = "Unlocked for {0}.",
                ["DoneSaved"] = "Unlocked for {0}. Salvage kept {1}.",
                ["PrototypeFailed"] = "The prototype failed. {0} used.",
                ["PriceChanged"] = "The price has changed. Check it and confirm again.",
                ["NotEnoughMessage"] = "You do not have enough blueprints.",
                ["UnlockFailed"] = "Something went wrong and your blueprints were returned.",
                ["VanillaBlocked"] = "This server uses its own prices. Unlock this item at a Level 1 workbench.",
                ["NoBench"] = "Stand next to a Level 1 workbench first."
            }, this);
        }

        private string Msg(BasePlayer player, string key, params object[] args)
        {
            var text = lang.GetMessage(key, this, player.UserIDString);
            return args.Length == 0 ? text : string.Format(text, args);
        }

        #endregion

        #region Startup and shutdown

        private void OnServerInitialized()
        {
            WarnAboutConfigMistakes();
            IdentifyTrees();
            EnableLegacyInteraction();
            _ready = true;
        }

        private void Unload()
        {
            foreach (var session in _sessions.Values.ToList()) CloseSession(session);
            _sessionTimer?.Destroy();
            RestoreLegacyInteraction();
        }

        // The game does not label trees "Workbench 1" or "Engineering", so work it out from the benches that offer them.
        private void IdentifyTrees()
        {
            var benches = new List<Workbench>();
            foreach (var definition in ItemManager.itemList)
            {
                var deployable = definition.GetComponent<ItemModDeployable>();
                if (deployable == null || deployable.entityPrefab == null || !deployable.entityPrefab.isValid) continue;
                var prefab = deployable.entityPrefab.Get();
                var bench = prefab == null ? null : prefab.GetComponent<Workbench>();
                if (bench != null && bench.techTrees != null) benches.Add(bench);
            }

            // Normal benches first: a tree also offered by one of them is not the Engineering tree.
            foreach (var bench in benches.OrderBy(b => b.isIOBench ? 1 : 0))
            {
                foreach (var tree in bench.techTrees) RegisterTree(tree, bench.isIOBench);
            }

            if (!_treeKeys.ContainsValue(TreeWorkbench1))
                PrintWarning("No Workbench 1 tech tree was found. Run ctt.dump and send the output to the plugin's author.");
        }

        private string RegisterTree(TechTreeData tree, bool engineeringBench)
        {
            if (tree == null) return null;
            string key;
            if (_treeKeys.TryGetValue(tree, out key)) return key;

            if (engineeringBench) key = TreeEngineering;
            else if (tree.techTreeLevel <= 0) key = TreeWorkbench1;
            else if (tree.techTreeLevel == 1) key = TreeWorkbench2;
            else key = TreeWorkbench3;

            _treeKeys[tree] = key;
            return key;
        }

        private string GetTreeKey(Workbench bench, TechTreeData tree) => RegisterTree(tree, bench.isIOBench);

        private void EnableLegacyInteraction()
        {
            var command = ConsoleSystem.Index.Server.Find(LegacyInteractionConVar);
            if (command == null)
            {
                PrintWarning($"This version of the game has no {LegacyInteractionConVar} setting, so using a workbench " +
                             "will still open the vanilla window. The /techtree chat command still opens the custom one.");
                return;
            }

            _legacyInteractionBefore = command.String;
            ConsoleSystem.Run(ConsoleSystem.Option.Server.Quiet(), LegacyInteractionConVar, "true");
        }

        private void RestoreLegacyInteraction()
        {
            if (_legacyInteractionBefore == null) return;
            ConsoleSystem.Run(ConsoleSystem.Option.Server.Quiet(), LegacyInteractionConVar, _legacyInteractionBefore);
            _legacyInteractionBefore = null;
        }

        #endregion

        #region Game hooks

        // Using a workbench asks to open its loot panel. Show our window instead.
        private object CanLootEntity(BasePlayer player, StorageContainer container)
        {
            var bench = container as Workbench;
            if (bench == null || !_ready || player == null) return null;
            if (_allowVanillaLoot.Contains(player.userID) || !IsHandledBench(bench) || player.IsInTutorial) return null;

            OpenSession(player, bench);
            return false;
        }

        // Every vanilla unlock, including the Prototype gamble, passes through here before anything is charged.
        private object OnTechTreeNodeUnlock(Workbench bench, TechTreeData.NodeInstance node, BasePlayer player)
        {
            if (bench == null || node == null || player == null || bench.techTrees == null) return null;

            foreach (var tree in bench.techTrees)
            {
                if (tree == null || !tree.nodes.Contains(node)) continue;
                if (!EnabledTrees.Contains(GetTreeKey(bench, tree))) return null;
                player.ChatMessage(Msg(player, "VanillaBlocked"));
                return true;
            }
            return null;
        }

        private void OnLootEntity(BasePlayer player, BaseEntity entity) => CloseSession(player);

        private void OnPlayerDeath(BasePlayer player, HitInfo info) => CloseSession(player);

        private void OnPlayerWound(BasePlayer player, HitInfo info) => CloseSession(player);

        private void OnPlayerSleep(BasePlayer player) => CloseSession(player);

        private void OnPlayerDisconnected(BasePlayer player, string reason) => CloseSession(player);

        #endregion

        #region Commands

        [ChatCommand("techtree")]
        private void ChatOpen(BasePlayer player, string command, string[] args)
        {
            if (!_ready || player == null) return;

            // Reading the craft level refreshes which bench the game thinks the player is using.
            var bench = player.currentCraftLevel > 0f ? player.GetCachedCraftLevelWorkbench() : null;
            if (bench == null || !IsHandledBench(bench) || !IsUsable(player, bench))
            {
                player.ChatMessage(Msg(player, "NoBench"));
                return;
            }
            OpenSession(player, bench);
        }

        [ConsoleCommand("ctt.close")]
        private void CommandClose(ConsoleSystem.Arg arg) => CloseSession(arg.Player());

        [ConsoleCommand("ctt.select")]
        private void CommandSelect(ConsoleSystem.Arg arg)
        {
            var session = GetLiveSession(arg.Player());
            if (session == null) return;

            var node = session.Tree.GetByID(arg.GetInt(0, -1));
            if (node == null || node.itemDef == null || !IsShown(node)) return;

            session.SelectedNode = node.id;
            session.Message = null;
            Refresh(session);
        }

        [ConsoleCommand("ctt.unlock")]
        private void CommandUnlock(ConsoleSystem.Arg arg) => HandleConfirm(arg, false);

        [ConsoleCommand("ctt.prototype")]
        private void CommandPrototype(ConsoleSystem.Arg arg) => HandleConfirm(arg, true);

        [ConsoleCommand("ctt.upgrades")]
        private void CommandUpgrades(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            var session = GetLiveSession(player);
            if (session == null) return;

            var bench = session.Bench;
            if (!HasUpgradeSlots(bench) || !player.CanInteract() || !player.CanBuild()) return;

            CloseSession(session);
            _allowVanillaLoot.Add(player.userID);
            try
            {
                bench.PlayerOpenLoot(player, UpgradeLootPanel);
            }
            finally
            {
                _allowVanillaLoot.Remove(player.userID);
            }
        }

        [ConsoleCommand("ctt.dump")]
        private void CommandDump(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player != null && !player.IsAdmin) return;
            arg.ReplyWith(DumpTrees());
        }

        #endregion

        #region Rules

        private bool IsHandledBench(Workbench bench)
        {
            if (bench.techTrees == null) return false;
            var any = false;
            foreach (var tree in bench.GetTechTrees())
            {
                if (!EnabledTrees.Contains(GetTreeKey(bench, tree))) return false;
                any = true;
            }
            return any;
        }

        private static bool HasUpgradeSlots(Workbench bench) => bench.isLootable && !bench.Static && bench.UpgradeSlotCount > 0;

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

        private bool IsHidden(ItemDefinition item) => _config.HiddenItems.Contains(item.shortname);

        private bool IsShown(TechTreeData.NodeInstance node)
        {
            return node.itemDef == null || (node.itemDef.IsAllowed(EraRestriction.Craft) && !IsHidden(node.itemDef));
        }

        // These unlock through Steam ownership only. Paying for one would give the player nothing.
        private static bool NeedsOwnership(ItemDefinition item)
        {
            var blueprint = item.Blueprint;
            return blueprint != null && (blueprint.NeedsSteamItem || blueprint.NeedsSteamDLC);
        }

        private int GetPrice(Workbench bench, TechTreeData tree, ItemDefinition item)
        {
            int price;
            if (!_config.PriceOverrides.TryGetValue(item.shortname, out price) &&
                !_config.DefaultPrices.TryGetValue(GetTreeKey(bench, tree), out price))
            {
                price = 2;
            }
            return Mathf.Max(0, Mathf.RoundToInt(Mathf.Max(0, price) * bench.GetTechTreeCostMultiplier()));
        }

        private int GetPrototypePrice(Workbench bench, int price) => Mathf.RoundToInt(price * bench.GetBypassCostMultiplier());

        private RoutePlan PlanRoutes(BasePlayer player, Workbench bench, TechTreeData tree)
        {
            var steps = new List<RouteStep>(tree.nodes.Count);
            foreach (var node in tree.nodes)
            {
                var step = new RouteStep { Id = node.id, Inputs = node.inputs };
                if (node.itemDef != null && IsShown(node))
                {
                    // HasUnlocked can stay false for an item that was already paid for but depends on another one.
                    step.IsUnlocked = player.blueprints.HasUnlocked(node.itemDef) || player.blueprints.IsUnlocked(node.itemDef);
                    step.IsBuyable = !step.IsUnlocked && !NeedsOwnership(node.itemDef);
                    step.Price = GetPrice(bench, tree, node.itemDef);
                }
                steps.Add(step);
            }
            return new RoutePlan(steps);
        }

        #endregion

        #region Unlocking

        private void HandleConfirm(ConsoleSystem.Arg arg, bool prototype)
        {
            var session = GetLiveSession(arg.Player());
            if (session == null) return;

            var node = session.Tree.GetByID(arg.GetInt(0, -1));
            var offer = arg.GetInt(1, -1);
            var shownPrice = arg.GetInt(2, -1);
            if (node == null || node.itemDef == null || node.id != session.SelectedNode || !IsShown(node)) return;

            // Spend the offer before doing anything else. A second click on the same button stops here.
            if (offer != session.Offer) return;
            session.Offer++;

            if (prototype) TryPrototype(session, node, shownPrice);
            else TryUnlock(session, node, shownPrice);

            // Another plugin may have closed the window while reacting to the unlock.
            if (IsOpen(session)) Refresh(session);
        }

        private void TryUnlock(Session session, TechTreeData.NodeInstance node, int shownPrice)
        {
            var player = session.Player;
            var plan = PlanRoutes(player, session.Bench, session.Tree);
            var step = plan.Get(node.id);
            if (step == null || !step.IsBuyable) return;

            var missing = plan.GetMissing(node.id);
            var total = missing.Sum(s => s.Price);
            if (total != shownPrice)
            {
                SetMessage(session, true, "PriceChanged");
                return;
            }

            var currency = Workbench.GetTechTreeResearchItem(session.Tree.techTreeLevel);
            if (player.inventory.GetAmount(currency.itemid) < total)
            {
                SetMessage(session, true, "NotEnoughMessage");
                return;
            }

            var items = missing.Select(s => session.Tree.GetByID(s.Id).itemDef).ToList();
            var saved = session.Bench.RollSavedResearchItems(total);
            int charged;
            if (!TryCharge(player, currency, total - saved, out charged))
            {
                SetMessage(session, true, "NotEnoughMessage");
                return;
            }

            if (!GrantOrRefund(player, items, missing, currency, charged))
            {
                SetMessage(session, true, "UnlockFailed");
                return;
            }

            if (saved > 0) SetMessage(session, false, "DoneSaved", charged, saved);
            else SetMessage(session, false, "Done", charged);

            Interface.CallHook("OnTechTreeNodeUnlocked", session.Bench, node, player, items);
        }

        // Works as in the vanilla game: the blueprints are used whether or not the attempt succeeds.
        private void TryPrototype(Session session, TechTreeData.NodeInstance node, int shownPrice)
        {
            var player = session.Player;
            var bench = session.Bench;
            if (!bench.HasTechTreeBypassUpgrade()) return;

            var plan = PlanRoutes(player, bench, session.Tree);
            var step = plan.Get(node.id);
            if (step == null || !step.IsBuyable || plan.GetMissing(node.id).Count < 2) return;

            var price = GetPrototypePrice(bench, step.Price);
            if (price != shownPrice)
            {
                SetMessage(session, true, "PriceChanged");
                return;
            }

            var currency = Workbench.GetTechTreeResearchItem(session.Tree.techTreeLevel);
            if (player.inventory.GetAmount(currency.itemid) < price)
            {
                SetMessage(session, true, "NotEnoughMessage");
                return;
            }

            var saved = bench.RollSavedResearchItems(price);
            var failed = UnityEngine.Random.value < bench.GetTechTreeFailChance();
            int charged;
            if (!TryCharge(player, currency, price - saved, out charged))
            {
                SetMessage(session, true, "NotEnoughMessage");
                return;
            }

            if (failed)
            {
                SetMessage(session, true, "PrototypeFailed", charged);
                return;
            }

            if (!GrantOrRefund(player, new List<ItemDefinition> { node.itemDef }, new List<RouteStep> { step }, currency, charged))
            {
                SetMessage(session, true, "UnlockFailed");
                return;
            }

            if (saved > 0) SetMessage(session, false, "DoneSaved", charged, saved);
            else SetMessage(session, false, "Done", charged);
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
        private bool GrantOrRefund(BasePlayer player, List<ItemDefinition> items, List<RouteStep> steps, ItemDefinition currency, int charged)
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
                owed += steps[i].Price;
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

        private void SetMessage(Session session, bool isError, string key, params object[] args)
        {
            session.Message = Msg(session.Player, key, args);
            session.MessageIsError = isError;
        }

        #endregion

        #region Sessions

        private void OpenSession(BasePlayer player, Workbench bench)
        {
            CloseSession(player);

            var tree = bench.GetTechTrees().FirstOrDefault(t => EnabledTrees.Contains(GetTreeKey(bench, t)));
            if (tree == null || !IsUsable(player, bench)) return;

            var session = new Session { Player = player, Bench = bench, Tree = tree };
            _sessions[player.userID] = session;
            if (_sessionTimer == null) _sessionTimer = timer.Every(SessionCheckSeconds, CheckSessions);

            Draw(session);
        }

        private bool IsOpen(Session session)
        {
            Session current;
            return _sessions.TryGetValue(session.Player.userID, out current) && current == session;
        }

        // Returns the player's session only if they may still use the bench. Otherwise it closes the window.
        private Session GetLiveSession(BasePlayer player)
        {
            Session session;
            if (player == null || !_sessions.TryGetValue(player.userID, out session)) return null;
            if (CanUseTree(player, session.Bench, session.Tree)) return session;
            CloseSession(session);
            return null;
        }

        private void CheckSessions()
        {
            foreach (var session in _sessions.Values.ToList())
            {
                if (!IsUsable(session.Player, session.Bench)) CloseSession(session);
            }
        }

        private void CloseSession(BasePlayer player)
        {
            Session session;
            if (player != null && _sessions.TryGetValue(player.userID, out session)) CloseSession(session);
        }

        private void CloseSession(Session session)
        {
            _sessions.Remove(session.Player.userID);
            if (session.Player.IsConnected) CuiHelper.DestroyUi(session.Player, TreeUi.Root);
            if (_sessions.Count > 0 || _sessionTimer == null) return;
            _sessionTimer.Destroy();
            _sessionTimer = null;
        }

        #endregion

        #region Drawing

        private void Draw(Session session)
        {
            var layout = GetLayout(session.Tree);
            var plan = PlanRoutes(session.Player, session.Bench, session.Tree);
            var player = session.Player;

            var ui = new CuiElementContainer();
            TreeUi.AddFrame(ui, layout, Msg(player, "Title." + GetTreeKey(session.Bench, session.Tree)), Msg(player, "Close"),
                HasUpgradeSlots(session.Bench) ? Msg(player, "Upgrades") : null);
            TreeUi.AddLines(ui, layout);

            session.Drawn.Clear();
            foreach (var view in BuildNodeViews(session, layout, plan))
            {
                session.Drawn[view.Id] = view.Fingerprint;
                TreeUi.AddNode(ui, layout, view);
            }

            TreeUi.AddDetails(ui, BuildDetails(session, plan));
            CuiHelper.AddUi(player, ui);
        }

        // Sends only what changed, which also keeps the player's scroll position.
        private void Refresh(Session session)
        {
            var layout = GetLayout(session.Tree);
            var plan = PlanRoutes(session.Player, session.Bench, session.Tree);

            var ui = new CuiElementContainer();
            foreach (var view in BuildNodeViews(session, layout, plan))
            {
                string drawn;
                if (session.Drawn.TryGetValue(view.Id, out drawn) && drawn == view.Fingerprint) continue;
                session.Drawn[view.Id] = view.Fingerprint;
                TreeUi.AddNode(ui, layout, view);
            }

            TreeUi.AddDetails(ui, BuildDetails(session, plan));
            CuiHelper.AddUi(session.Player, ui);
        }

        private TreeLayout GetLayout(TechTreeData tree)
        {
            TreeLayout layout;
            if (_layouts.TryGetValue(tree, out layout)) return layout;

            var nodes = tree.nodes.Select(node => new LayoutNode
            {
                Id = node.id,
                X = node.graphPosition.x,
                Y = node.graphPosition.y,
                Inputs = node.inputs,
                IsEntry = node.groupName == "Entry",
                IsShown = IsShown(node)
            }).ToList();

            layout = new TreeLayout(nodes);
            _layouts[tree] = layout;
            return layout;
        }

        private IEnumerable<NodeView> BuildNodeViews(Session session, TreeLayout layout, RoutePlan plan)
        {
            var player = session.Player;
            foreach (var node in session.Tree.nodes)
            {
                if (!layout.Has(node.id)) continue;

                var view = new NodeView { Id = node.id, IsSelected = node.id == session.SelectedNode };
                if (node.itemDef == null)
                {
                    view.State = NodeState.Label;
                    view.Name = node.IsGroup() ? node.groupName : Msg(player, "Start");
                    yield return view;
                    continue;
                }

                var step = plan.Get(node.id);
                view.ItemId = node.itemDef.itemid;
                view.Name = node.itemDef.displayName.english;
                view.State = GetState(plan, step);
                switch (view.State)
                {
                    case NodeState.Unlocked:
                        view.Footer = Msg(player, "Unlocked");
                        break;
                    case NodeState.NeedsOwnership:
                        view.Footer = Msg(player, "NeedsDlc");
                        break;
                    case NodeState.Available:
                        view.Footer = step.Price.ToString();
                        break;
                    default:
                        view.Footer = Msg(player, "PriceWithTotal", step.Price, plan.GetMissing(node.id).Sum(s => s.Price));
                        break;
                }
                yield return view;
            }
        }

        private static NodeState GetState(RoutePlan plan, RouteStep step)
        {
            if (step.IsUnlocked) return NodeState.Unlocked;
            if (!step.IsBuyable) return NodeState.NeedsOwnership;
            return plan.GetMissing(step.Id).Count > 1 ? NodeState.Locked : NodeState.Available;
        }

        private DetailsView BuildDetails(Session session, RoutePlan plan)
        {
            var player = session.Player;
            var bench = session.Bench;
            var currency = Workbench.GetTechTreeResearchItem(session.Tree.techTreeLevel);
            var have = player.inventory.GetAmount(currency.itemid);

            var view = new DetailsView
            {
                CurrencyItemId = currency.itemid,
                Balance = Msg(player, "YouHave", have),
                Message = session.Message,
                MessageIsError = session.MessageIsError
            };

            var node = session.SelectedNode < 0 ? null : session.Tree.GetByID(session.SelectedNode);
            if (node == null || node.itemDef == null)
            {
                view.Hint = Msg(player, "SelectHint");
                return view;
            }

            var step = plan.Get(node.id);
            view.ItemId = node.itemDef.itemid;
            view.Name = node.itemDef.displayName.english;

            var state = GetState(plan, step);
            if (state == NodeState.Unlocked)
            {
                view.State = Msg(player, "StateUnlocked");
                return view;
            }
            if (state == NodeState.NeedsOwnership)
            {
                view.State = Msg(player, "StateNeedsDlc");
                return view;
            }

            var missing = plan.GetMissing(node.id);
            var total = missing.Sum(s => s.Price);
            view.State = state == NodeState.Available ? Msg(player, "StateAvailable") : Msg(player, "StateLocked", missing.Count - 1);
            view.ItemPrice = Msg(player, "ItemPrice", step.Price);
            view.Total = Msg(player, "Total", total);

            if (missing.Count > 1)
            {
                var names = missing.Where(s => s.Id != node.id).Select(s => session.Tree.GetByID(s.Id).itemDef.displayName.english).ToList();
                view.AlsoUnlocksTitle = Msg(player, "AlsoUnlocks");
                view.AlsoUnlocks = names.Take(TreeUi.MaxListedItems).ToList();
                if (names.Count > TreeUi.MaxListedItems)
                    view.AlsoUnlocks.Add(Msg(player, "AndMore", names.Count - TreeUi.MaxListedItems));
            }

            if (have >= total)
            {
                view.ConfirmText = missing.Count > 1 ? Msg(player, "UnlockPath", missing.Count, total) : Msg(player, "Unlock", total);
                view.ConfirmCommand = $"ctt.unlock {node.id} {session.Offer} {total}";
            }
            else
            {
                view.ConfirmText = Msg(player, "NotEnough", total - have);
            }

            var saveChance = bench.GetTechTreeSaveChance();
            if (saveChance > 0f) view.SalvageNote = Msg(player, "Salvage", Mathf.RoundToInt(saveChance * 100f));

            if (state == NodeState.Locked && bench.HasTechTreeBypassUpgrade())
            {
                var price = GetPrototypePrice(bench, step.Price);
                var chance = Mathf.RoundToInt((1f - bench.GetTechTreeFailChance()) * 100f);
                view.PrototypeText = Msg(player, "Prototype", price, chance);
                view.PrototypeNote = Msg(player, "PrototypeHint");
                if (have >= price) view.PrototypeCommand = $"ctt.prototype {node.id} {session.Offer} {price}";
            }
            return view;
        }

        #endregion

        #region Diagnostics

        private string DumpTrees()
        {
            var mode = BaseGameMode.GetActiveGameMode(true);
            var lines = new List<string>
            {
                $"{Name} {Version} | game mode: {(mode == null ? "none" : mode.shortname)} | era: {ConVar.Server.Era}",
                $"{LegacyInteractionConVar}: {ConsoleSystem.Index.Server.Find(LegacyInteractionConVar)?.String ?? "missing"}"
            };

            foreach (var pair in _treeKeys)
            {
                var tree = pair.Key;
                var currency = Workbench.GetTechTreeResearchItem(tree.techTreeLevel);
                var items = tree.nodes.Where(n => n.itemDef != null).ToList();
                var allowed = tree.IsAllowedInEra(ConVar.Server.Era) && tree.IsAllowedInGameMode(true);
                lines.Add($"{pair.Value}: asset {tree.name}, short name \"{tree.shortname}\", level {tree.techTreeLevel}, " +
                          $"currency {(currency == null ? "missing" : currency.shortname)}, {(allowed ? "allowed" : "not allowed")} in this mode, " +
                          $"{items.Count} items, {items.Count(IsShown)} shown, {tree.nodes.Count(n => n.IsGroup())} groups, " +
                          $"{items.Count(n => NeedsOwnership(n.itemDef))} needing ownership");
            }

            var details = _treeKeys.Select(pair => new
            {
                tree = pair.Value,
                asset = pair.Key.name,
                nodes = pair.Key.nodes.Select(n => new Dictionary<string, object>
                {
                    ["id"] = n.id,
                    ["item"] = n.itemDef == null ? null : n.itemDef.shortname,
                    ["group"] = n.groupName,
                    ["x"] = n.graphPosition.x,
                    ["y"] = n.graphPosition.y,
                    ["inputs"] = n.inputs,
                    ["shown"] = IsShown(n)
                }).ToList()
            }).ToList();
            Interface.Oxide.DataFileSystem.WriteObject($"{Name}_dump", details);
            lines.Add($"The full node list was saved to {Name}_dump.json in the data folder.");
            return string.Join("\n", lines);
        }

        #endregion

        #region Route planning (no game types)

        public class RouteStep
        {
            public int Id;
            public List<int> Inputs;
            public int Price;
            public bool IsUnlocked;
            public bool IsBuyable;
        }

        // Finds the cheapest way from the start of the tree to every node, counting only what the player still has to buy.
        // A node with several inputs needs just one of them. Nodes that are unlocked, hidden, not allowed in this mode or
        // not for sale cost nothing and do not block what is behind them.
        public class RoutePlan
        {
            private readonly Dictionary<int, RouteStep> _steps = new Dictionary<int, RouteStep>();
            private readonly Dictionary<int, int> _previous = new Dictionary<int, int>();

            public RoutePlan(List<RouteStep> steps)
            {
                foreach (var step in steps) _steps[step.Id] = step;

                var next = new Dictionary<int, List<int>>();
                var cost = new Dictionary<int, long>();
                foreach (var step in steps)
                {
                    var hasInput = false;
                    foreach (var input in step.Inputs ?? new List<int>())
                    {
                        if (!_steps.ContainsKey(input)) continue;
                        hasInput = true;
                        List<int> outputs;
                        if (!next.TryGetValue(input, out outputs)) next[input] = outputs = new List<int>();
                        outputs.Add(step.Id);
                    }
                    if (!hasInput) cost[step.Id] = CostOf(step);
                }

                var done = new HashSet<int>();
                while (true)
                {
                    var current = -1;
                    var best = long.MaxValue;
                    foreach (var pair in cost)
                    {
                        if (pair.Value >= best || done.Contains(pair.Key)) continue;
                        best = pair.Value;
                        current = pair.Key;
                    }
                    if (best == long.MaxValue) break;
                    done.Add(current);

                    List<int> outputs;
                    if (!next.TryGetValue(current, out outputs)) continue;
                    foreach (var output in outputs)
                    {
                        if (done.Contains(output)) continue;
                        var candidate = best + CostOf(_steps[output]);
                        long known;
                        if (cost.TryGetValue(output, out known) && known <= candidate) continue;
                        cost[output] = candidate;
                        _previous[output] = current;
                    }
                }
            }

            // Price decides. Between routes of equal price, the one with fewer items wins.
            private static long CostOf(RouteStep step) => step.IsBuyable ? step.Price * 100000L + 1 : 0;

            public RouteStep Get(int id)
            {
                RouteStep step;
                return _steps.TryGetValue(id, out step) ? step : null;
            }

            // Everything to buy to own this node, in order, ending with the node itself.
            public List<RouteStep> GetMissing(int id)
            {
                var missing = new List<RouteStep>();
                if (!_steps.ContainsKey(id)) return missing;
                while (true)
                {
                    if (_steps[id].IsBuyable) missing.Add(_steps[id]);
                    int previous;
                    if (!_previous.TryGetValue(id, out previous)) break;
                    id = previous;
                }
                missing.Reverse();
                return missing;
            }
        }

        #endregion

        #region Layout (no game types)

        public class LayoutNode
        {
            public int Id;
            public float X;
            public float Y;
            public List<int> Inputs;
            public bool IsEntry;
            public bool IsShown;
        }

        // Turns the game's own node positions into window positions, whatever units and direction they use.
        public class TreeLayout
        {
            public const float NodeWidth = 92f;
            public const float NodeHeight = 92f;
            private const float CellWidth = 104f;
            private const float CellHeight = 116f;
            private const float Margin = 24f;

            private readonly Dictionary<int, Vector2> _topLeft = new Dictionary<int, Vector2>();
            public readonly List<KeyValuePair<int, int>> Links = new List<KeyValuePair<int, int>>();
            public float Width { get; private set; }
            public float Height { get; private set; }
            public float StartX { get; private set; } = 0.5f;

            public TreeLayout(List<LayoutNode> all)
            {
                var byId = all.ToDictionary(n => n.Id, n => n);
                var shown = all.Where(n => n.IsShown).ToList();
                Width = Margin * 2f;
                Height = Margin * 2f;
                if (shown.Count == 0) return;

                var entry = shown.FirstOrDefault(n => n.IsEntry);
                // The start of the tree goes at the top, so flip the tree if the game counts upwards.
                var flip = entry == null || entry.Y > shown.Average(n => n.Y);
                var scale = FindScale(shown);
                var minX = shown.Min(n => n.X);
                var top = flip ? shown.Max(n => n.Y) : shown.Min(n => n.Y);

                foreach (var node in shown)
                {
                    var x = Margin + (node.X - minX) * scale;
                    var y = Margin + (flip ? top - node.Y : node.Y - top) * scale;
                    _topLeft[node.Id] = new Vector2(x, y);
                    Width = Math.Max(Width, x + NodeWidth + Margin);
                    Height = Math.Max(Height, y + NodeHeight + Margin);
                }
                if (entry != null) StartX = _topLeft[entry.Id].x + NodeWidth / 2f;
                else StartX = Width / 2f;

                foreach (var node in shown)
                {
                    foreach (var parent in FindShownParents(node, byId)) Links.Add(new KeyValuePair<int, int>(parent, node.Id));
                }
            }

            public bool Has(int id) => _topLeft.ContainsKey(id);

            public Vector2 TopLeft(int id) => _topLeft[id];

            // The smallest scale at which no two boxes overlap. The limit stops one badly placed pair from stretching the tree.
            private static float FindScale(List<LayoutNode> nodes)
            {
                var needs = new List<float>();
                foreach (var a in nodes)
                {
                    var need = 0f;
                    foreach (var b in nodes)
                    {
                        if (a == b) continue;
                        var dx = Math.Abs(a.X - b.X);
                        var dy = Math.Abs(a.Y - b.Y);
                        if (dx < 0.001f && dy < 0.001f) continue;
                        var forX = dx < 0.001f ? float.MaxValue : CellWidth / dx;
                        var forY = dy < 0.001f ? float.MaxValue : CellHeight / dy;
                        need = Math.Max(need, Math.Min(forX, forY));
                    }
                    if (need > 0f) needs.Add(need);
                }
                if (needs.Count == 0) return 1f;
                needs.Sort();
                return Math.Min(needs[needs.Count - 1], needs[needs.Count / 2] * 2f);
            }

            // Looks through hidden nodes, so that the lines still connect what is on screen.
            private static HashSet<int> FindShownParents(LayoutNode node, Dictionary<int, LayoutNode> byId)
            {
                var parents = new HashSet<int>();
                var seen = new HashSet<int> { node.Id };
                var queue = new Queue<int>(node.Inputs ?? new List<int>());
                while (queue.Count > 0)
                {
                    var id = queue.Dequeue();
                    LayoutNode parent;
                    if (!seen.Add(id) || !byId.TryGetValue(id, out parent)) continue;
                    if (parent.IsShown)
                    {
                        parents.Add(id);
                        continue;
                    }
                    foreach (var input in parent.Inputs ?? new List<int>()) queue.Enqueue(input);
                }
                return parents;
            }
        }

        #endregion

        #region Window (no game types)

        public enum NodeState
        {
            Label,
            Unlocked,
            Available,
            Locked,
            NeedsOwnership
        }

        public class NodeView
        {
            public int Id;
            public int ItemId;
            public string Name;
            public string Footer;
            public NodeState State;
            public bool IsSelected;

            public string Fingerprint => $"{State}|{Footer}|{IsSelected}";
        }

        public class DetailsView
        {
            public int CurrencyItemId;
            public string Balance;
            public string Hint;
            public int ItemId;
            public string Name;
            public string State;
            public string ItemPrice;
            public string Total;
            public string AlsoUnlocksTitle;
            public List<string> AlsoUnlocks;
            public string SalvageNote;
            public string ConfirmText;
            public string ConfirmCommand;
            public string PrototypeText;
            public string PrototypeCommand;
            public string PrototypeNote;
            public string Message;
            public bool MessageIsError;
        }

        public static class TreeUi
        {
            public const string Root = "CustomTechTree";
            public const int MaxListedItems = 8;

            private const string Scroll = Root + ".scroll";
            private const string Details = Root + ".details";
            private const string Bold = "robotocondensed-bold.ttf";
            private const string Regular = "robotocondensed-regular.ttf";
            private const float DetailsWidth = 270f;
            private const float HeaderHeight = 44f;
            private const float ViewWidth = 980f;
            private const float ViewHeight = 665f;
            private const float LineWidth = 2f;

            private const string White = "0.95 0.93 0.90 1";
            private const string Muted = "0.95 0.93 0.90 0.60";
            private const string Green = "0.36 0.45 0.22 1";
            private const string Blue = "0.16 0.40 0.58 1";
            private const string Grey = "0.24 0.23 0.22 1";
            private const string Red = "0.62 0.22 0.17 1";
            private const string LineColor = "0.55 0.53 0.50 0.7";

            public static void AddFrame(CuiElementContainer ui, TreeLayout layout, string title, string close, string upgrades)
            {
                ui.Add(new CuiPanel
                {
                    Image = { Color = "0.09 0.09 0.08 0.97" },
                    RectTransform = { AnchorMin = "0 0", AnchorMax = "1 1" },
                    CursorEnabled = true
                }, "Overlay", Root, Root);

                AddText(ui, Root, title, 20, White, TextAnchor.MiddleLeft, Bold, "0 1", "1 1", $"20 -{N(HeaderHeight)}", $"-{N(DetailsWidth + 20f)} 0");
                AddButton(ui, Root, close, 14, Red, "ctt.close", "1 1", "1 1", "-110 -38", "-12 -8");
                if (upgrades != null) AddButton(ui, Root, upgrades, 14, Grey, "ctt.upgrades", "1 1", "1 1", "-220 -38", "-120 -8");

                // A small tree still fills the view, and one side never scrolls past the edge.
                var width = Math.Max(layout.Width, ViewWidth);
                var height = Math.Max(layout.Height, ViewHeight);
                var spare = width - ViewWidth;
                var startAt = spare <= 0f ? 0f : Mathf.Clamp01((layout.StartX - ViewWidth / 2f) / spare);

                ui.Add(new CuiElement
                {
                    Name = Scroll,
                    Parent = Root,
                    Components =
                    {
                        new CuiImageComponent { Color = "0.13 0.13 0.12 1" },
                        new CuiScrollViewComponent
                        {
                            Horizontal = true,
                            Vertical = true,
                            MovementType = ScrollRect.MovementType.Clamped,
                            Inertia = true,
                            DecelerationRate = 0.1f,
                            ScrollSensitivity = 30f,
                            ContentTransform = new CuiRectTransform
                            {
                                AnchorMin = "0 1",
                                AnchorMax = "0 1",
                                OffsetMin = $"0 -{N(height)}",
                                OffsetMax = $"{N(width)} 0"
                            },
                            HorizontalNormalizedPosition = startAt,
                            VerticalNormalizedPosition = 1f,
                            HorizontalScrollbar = new CuiScrollbar { Size = 8f, AutoHide = true, HandleColor = "0.5 0.48 0.45 1", TrackColor = "0.1 0.1 0.1 1" },
                            VerticalScrollbar = new CuiScrollbar { Size = 8f, AutoHide = true, HandleColor = "0.5 0.48 0.45 1", TrackColor = "0.1 0.1 0.1 1" }
                        },
                        new CuiRectTransformComponent
                        {
                            AnchorMin = "0 0",
                            AnchorMax = "1 1",
                            OffsetMin = "12 12",
                            OffsetMax = $"-{N(DetailsWidth + 20f)} -{N(HeaderHeight)}"
                        }
                    }
                });
            }

            public static void AddLines(CuiElementContainer ui, TreeLayout layout)
            {
                foreach (var link in layout.Links)
                {
                    var from = layout.TopLeft(link.Key);
                    var to = layout.TopLeft(link.Value);
                    var fromX = from.x + TreeLayout.NodeWidth / 2f;
                    var toX = to.x + TreeLayout.NodeWidth / 2f;
                    var fromY = from.y + TreeLayout.NodeHeight / 2f;
                    var toY = to.y + TreeLayout.NodeHeight / 2f;

                    // Runs from centre to centre, behind the boxes, and turns in the gap just above the lower box.
                    var turnY = Math.Abs(fromY - toY) < TreeLayout.NodeHeight ? fromY : Math.Max(from.y, to.y) - 10f;
                    AddLine(ui, fromX, fromY, fromX, turnY);
                    AddLine(ui, fromX, turnY, toX, turnY);
                    AddLine(ui, toX, turnY, toX, toY);
                }
            }

            private static void AddLine(CuiElementContainer ui, float x1, float y1, float x2, float y2)
            {
                if (Math.Abs(x1 - x2) < 0.5f && Math.Abs(y1 - y2) < 0.5f) return;
                const float half = LineWidth / 2f;
                ui.Add(new CuiPanel
                {
                    Image = { Color = LineColor },
                    RectTransform =
                    {
                        AnchorMin = "0 1",
                        AnchorMax = "0 1",
                        OffsetMin = $"{N(Math.Min(x1, x2) - half)} {N(-Math.Max(y1, y2) - half)}",
                        OffsetMax = $"{N(Math.Max(x1, x2) + half)} {N(-Math.Min(y1, y2) + half)}"
                    }
                }, Scroll);
            }

            // Sending a node again replaces the one on screen.
            public static void AddNode(CuiElementContainer ui, TreeLayout layout, NodeView view)
            {
                var name = $"{Root}.node.{view.Id}";
                var at = layout.TopLeft(view.Id);
                var isLabel = view.State == NodeState.Label;
                var border = view.IsSelected ? White : "0 0 0 0.6";

                ui.Add(new CuiPanel
                {
                    Image = { Color = border },
                    RectTransform =
                    {
                        AnchorMin = "0 1",
                        AnchorMax = "0 1",
                        OffsetMin = $"{N(at.x)} {N(-at.y - TreeLayout.NodeHeight)}",
                        OffsetMax = $"{N(at.x + TreeLayout.NodeWidth)} {N(-at.y)}"
                    }
                }, Scroll, name, name);

                if (isLabel)
                {
                    AddPanel(ui, name, Grey, "0 0", "1 1", "2 2", "-2 -2");
                    AddText(ui, name, view.Name, 13, White, TextAnchor.MiddleCenter, Bold, "0 0", "1 1", "4 4", "-4 -4");
                    return;
                }

                var body = name + ".body";
                ui.Add(new CuiButton
                {
                    Button = { Color = ColorOf(view.State), Command = $"ctt.select {view.Id}" },
                    RectTransform = { AnchorMin = "0 0", AnchorMax = "1 1", OffsetMin = "2 2", OffsetMax = "-2 -2" },
                    Text = { Text = "" }
                }, name, body);

                var dim = view.State == NodeState.Locked || view.State == NodeState.NeedsOwnership;
                AddIcon(ui, body, view.ItemId, dim ? "1 1 1 0.45" : "1 1 1 1", "0.5 1", "0.5 1", "-21 -45", "21 -3");
                AddText(ui, body, view.Name, 10, dim ? Muted : White, TextAnchor.MiddleCenter, Regular, "0 0", "1 0", "2 17", "-2 43");
                AddText(ui, body, view.Footer, 12, White, TextAnchor.MiddleCenter, Bold, "0 0", "1 0", "2 1", "-2 17");
            }

            public static void AddDetails(CuiElementContainer ui, DetailsView view)
            {
                ui.Add(new CuiPanel
                {
                    Image = { Color = "0.15 0.15 0.14 1" },
                    RectTransform = { AnchorMin = "1 0", AnchorMax = "1 1", OffsetMin = $"-{N(DetailsWidth + 12f)} 12", OffsetMax = $"-12 -{N(HeaderHeight)}" }
                }, Root, Details, Details);

                AddIcon(ui, Details, view.CurrencyItemId, "1 1 1 1", "0 1", "0 1", "10 -38", "40 -8");
                AddText(ui, Details, view.Balance, 16, White, TextAnchor.MiddleLeft, Bold, "0 1", "1 1", "48 -38", "-10 -8");

                if (view.Message != null)
                {
                    AddPanel(ui, Details, view.MessageIsError ? Red : Green, "0 0", "1 0", "10 8", "-10 44");
                    AddText(ui, Details, view.Message, 12, White, TextAnchor.MiddleCenter, Regular, "0 0", "1 0", "14 8", "-14 44");
                }

                if (view.Hint != null)
                {
                    AddText(ui, Details, view.Hint, 14, Muted, TextAnchor.MiddleCenter, Regular, "0 0", "1 1", "16 50", "-16 -50");
                    return;
                }

                AddIcon(ui, Details, view.ItemId, "1 1 1 1", "0.5 1", "0.5 1", "-45 -140", "45 -50");
                AddText(ui, Details, view.Name, 17, White, TextAnchor.MiddleCenter, Bold, "0 1", "1 1", "10 -184", "-10 -142");
                AddText(ui, Details, view.State, 13, Muted, TextAnchor.MiddleCenter, Regular, "0 1", "1 1", "10 -204", "-10 -184");
                if (view.Total == null) return;

                AddText(ui, Details, view.ItemPrice, 14, White, TextAnchor.MiddleCenter, Regular, "0 1", "1 1", "10 -230", "-10 -210");
                AddText(ui, Details, view.Total, 19, White, TextAnchor.MiddleCenter, Bold, "0 1", "1 1", "10 -258", "-10 -230");

                if (view.AlsoUnlocks != null)
                {
                    AddText(ui, Details, view.AlsoUnlocksTitle, 12, Muted, TextAnchor.UpperLeft, Bold, "0 1", "1 1", "16 -282", "-16 -266");
                    AddText(ui, Details, string.Join("\n", view.AlsoUnlocks), 12, White, TextAnchor.UpperLeft, Regular, "0 1", "1 1", "16 -432", "-16 -282");
                }

                if (view.PrototypeText != null)
                {
                    AddButton(ui, Details, view.PrototypeText, 13, view.PrototypeCommand == null ? Grey : "0.55 0.38 0.12 1", view.PrototypeCommand, "0 0", "1 0", "10 134", "-10 164");
                    AddText(ui, Details, view.PrototypeNote, 10, Muted, TextAnchor.MiddleCenter, Regular, "0 0", "1 0", "10 166", "-10 194");
                }
                AddButton(ui, Details, view.ConfirmText, 16, view.ConfirmCommand == null ? Grey : Green, view.ConfirmCommand, "0 0", "1 0", "10 68", "-10 108");
                if (view.SalvageNote != null)
                    AddText(ui, Details, view.SalvageNote, 11, Muted, TextAnchor.MiddleCenter, Regular, "0 0", "1 0", "10 108", "-10 128");
            }

            private static string ColorOf(NodeState state)
            {
                switch (state)
                {
                    case NodeState.Unlocked: return Green;
                    case NodeState.Available: return Blue;
                    default: return Grey;
                }
            }

            private static void AddPanel(CuiElementContainer ui, string parent, string color, string anchorMin, string anchorMax, string offsetMin, string offsetMax)
            {
                ui.Add(new CuiPanel
                {
                    Image = { Color = color },
                    RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
                }, parent);
            }

            private static void AddIcon(CuiElementContainer ui, string parent, int itemId, string color, string anchorMin, string anchorMax, string offsetMin, string offsetMax)
            {
                ui.Add(new CuiPanel
                {
                    Image = { ItemId = itemId, Color = color },
                    RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
                }, parent);
            }

            private static void AddText(CuiElementContainer ui, string parent, string text, int size, string color, TextAnchor align, string font,
                string anchorMin, string anchorMax, string offsetMin, string offsetMax)
            {
                ui.Add(new CuiLabel
                {
                    Text = { Text = text, FontSize = size, Color = color, Align = align, Font = font },
                    RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
                }, parent);
            }

            private static void AddButton(CuiElementContainer ui, string parent, string text, int size, string color, string command,
                string anchorMin, string anchorMax, string offsetMin, string offsetMax)
            {
                ui.Add(new CuiButton
                {
                    Button = { Color = color, Command = command },
                    Text = { Text = text, FontSize = size, Color = White, Align = TextAnchor.MiddleCenter, Font = Bold },
                    RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
                }, parent);
            }

            private static string N(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
        }

        #endregion
    }
}
