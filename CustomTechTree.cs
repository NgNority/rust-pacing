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
    [Info("Custom Tech Tree", "Nority", "0.2.0")]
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
        private const double ZoomPauseSeconds = 0.2;
        private const float EscapeStepSeconds = 0.3f;

        private const string SoundOpen = "open";
        private const string SoundClose = "close";
        private const string SoundUnlock = "unlock";
        private const string SoundPrototypeFailed = "prototype failed";

        // The vanilla window's own open and close sounds exist only on the client, so these are the nearest effects.
        private static readonly Dictionary<string, string> DefaultSounds = new Dictionary<string, string>
        {
            [SoundOpen] = "assets/bundled/prefabs/fx/notice/loot.start.fx.prefab",
            [SoundClose] = "assets/bundled/prefabs/fx/notice/loot.drag.dropsuccess.fx.prefab",
            [SoundUnlock] = "assets/bundled/prefabs/fx/item_unlock.prefab",
            [SoundPrototypeFailed] = "assets/bundled/prefabs/fx/build/repair_failed.prefab"
        };

        #endregion

        #region State

        private class Session
        {
            public BasePlayer Player;
            public Workbench Bench;
            public TechTreeData Tree;
            public int SelectedNode = -1;
            public int Zoom;
            public DateTime NextZoom;
            public string Message;
            public bool MessageIsError;

            // See the Escape key region.
            public bool WatchesEscape;
            public DateTime EscapeCountsFrom;
            public Timer EscapeTimer;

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
        private readonly Dictionary<ulong, int> _lastZoom = new Dictionary<ulong, int>();
        private readonly Dictionary<ulong, BasePlayer> _probes = new Dictionary<ulong, BasePlayer>();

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

            [JsonProperty("Sounds (effect prefab path, empty for none)")]
            public Dictionary<string, string> Sounds = new Dictionary<string, string>();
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
            if (config.Sounds == null) config.Sounds = new Dictionary<string, string>();

            foreach (var key in new[] { TreeWorkbench1, TreeWorkbench2, TreeWorkbench3, TreeEngineering })
            {
                if (config.DefaultPrices.ContainsKey(key)) continue;
                config.DefaultPrices[key] = 2;
                changed = true;
            }
            foreach (var pair in DefaultSounds)
            {
                if (config.Sounds.ContainsKey(pair.Key)) continue;
                config.Sounds[pair.Key] = pair.Value;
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
            foreach (var pair in _config.Sounds)
            {
                if (!string.IsNullOrEmpty(pair.Value) && !EffectExists(pair.Value))
                    PrintWarning($"Config: this version of the game has no effect \"{pair.Value}\", so the \"{pair.Key}\" sound is silent.");
            }
        }

        #endregion

        #region Messages

        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["Tab.workbench1"] = "LEVEL 1",
                ["Tab.workbench2"] = "LEVEL 2",
                ["Tab.workbench3"] = "LEVEL 3",
                ["Tab.engineering"] = "ENGINEERING",
                ["Close"] = "CLOSE",
                ["Upgrades"] = "UPGRADES",
                ["Zoom"] = "ZOOM",
                ["Unlocked"] = "UNLOCKED",
                ["NeedsDlc"] = "NOT OWNED",
                ["NeedsDlcHint"] = "Needs a DLC or skin that you do not own.",
                ["SingleCost"] = "SINGLE COST",
                ["UnlockButton"] = "UNLOCK",
                ["UnlockPathButton"] = "UNLOCK PATH",
                ["CantAfford"] = "CAN'T AFFORD",
                ["NeedMore"] = "You need {0} more.",
                ["PathTitle"] = "UNLOCKS {0} ITEMS",
                ["AndMore"] = "and {0} more",
                ["Salvage"] = "Salvage: {0}% chance to keep each blueprint",
                ["PrototypeButton"] = "PROTOTYPE {0}%",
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
            foreach (var player in _probes.Values)
            {
                if (player.IsConnected) CuiHelper.DestroyUi(player, TreeUi.Probe);
            }
            _probes.Clear();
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

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            CloseSession(player);
            if (player != null) _probes.Remove(player.userID);
        }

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

        [ConsoleCommand("ctt.zoom")]
        private void CommandZoom(ConsoleSystem.Arg arg)
        {
            var session = GetLiveSession(arg.Player());
            if (session == null || DateTime.UtcNow < session.NextZoom) return;

            var zoom = Mathf.Clamp(session.Zoom + Math.Sign(arg.GetInt(0)), 0, TreeScale.Count - 1);
            if (zoom == session.Zoom) return;

            session.Zoom = zoom;
            session.NextZoom = DateTime.UtcNow.AddSeconds(ZoomPauseSeconds);
            _lastZoom[session.Player.userID] = zoom;
            DrawTree(session);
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

        // Shows a small test panel inside the client's own tech tree window. If it appears there and can be clicked, our tree
        // can move into that window, which would give it the vanilla Escape key, sounds and background.
        [ConsoleCommand("ctt.probe")]
        private void CommandProbe(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null || !player.IsAdmin) return;

            if (arg.GetInt(0) == 1)
            {
                player.ChatMessage("Custom Tech Tree test: the click arrived.");
                return;
            }
            if (_probes.Remove(player.userID))
            {
                CuiHelper.DestroyUi(player, TreeUi.Probe);
                arg.ReplyWith("The test panel is off.");
                return;
            }

            _probes[player.userID] = player;
            var ui = new CuiElementContainer();
            TreeUi.AddProbe(ui);
            CuiHelper.AddUi(player, ui);
            arg.ReplyWith("The test panel is on. Open a vanilla tech tree, such as Workbench 2, and look for a green box. Run ctt.probe again to remove it.");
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
            PlaySound(player, SoundUnlock);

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
                PlaySound(player, SoundPrototypeFailed);
                return;
            }

            if (!GrantOrRefund(player, new List<ItemDefinition> { node.itemDef }, new List<RouteStep> { step }, currency, charged))
            {
                SetMessage(session, true, "UnlockFailed");
                return;
            }
            PlaySound(player, SoundUnlock);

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

            int zoom;
            if (!_lastZoom.TryGetValue(player.userID, out zoom)) zoom = TreeScale.Default;
            var session = new Session { Player = player, Bench = bench, Tree = tree, Zoom = zoom };
            _sessions[player.userID] = session;
            if (_sessionTimer == null) _sessionTimer = timer.Every(SessionCheckSeconds, CheckSessions);

            Draw(session);
            WatchEscape(session);
            PlaySound(player, SoundOpen);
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
            if (CanUseTree(player, session.Bench, session.Tree))
            {
                // The click that sent this command took the focus away from the Escape field.
                if (!session.WatchesEscape)
                {
                    EscapeUi.Focus(player);
                    WatchEscape(session);
                }
                return session;
            }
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
            session.EscapeTimer?.Destroy();
            if (session.Player.IsConnected)
            {
                CuiHelper.DestroyUi(session.Player, EscapeUi.Window);
                PlaySound(session.Player, SoundClose);
            }
            if (_sessions.Count > 0 || _sessionTimer == null) return;
            _sessionTimer.Destroy();
            _sessionTimer = null;
        }

        #endregion

        #region Sounds

        private static bool EffectExists(string path) => !string.IsNullOrEmpty(path) && StringPool.toNumber.ContainsKey(path);

        // Only this player hears it.
        private void PlaySound(BasePlayer player, string sound)
        {
            string path;
            if (!_config.Sounds.TryGetValue(sound, out path) || !EffectExists(path)) return;
            if (player.net == null || player.net.connection == null) return;
            EffectNetwork.Send(new Effect(path, player, 0, Vector3.zero, Vector3.forward), player.net.connection);
        }

        #endregion

        #region Escape key

        // The game does not tell plugins about the Escape key, but a text field does report when the player stops typing in it.
        // So the window sits inside an invisible text field that has the focus. Clicking a button also ends the typing, and the
        // text tells the two apart: Escape puts back the text the field had when it got the focus, and a click does not.
        // That is why the text is changed shortly after the field gets the focus.
        // Call it once the field has been given the focus.
        private void WatchEscape(Session session)
        {
            session.WatchesEscape = true;
            session.EscapeCountsFrom = DateTime.MaxValue;
            session.EscapeTimer?.Destroy();
            session.EscapeTimer = timer.Once(EscapeStepSeconds, () =>
            {
                if (!IsOpen(session)) return;
                EscapeUi.ChangeText(session.Player);
                // A click made before the new text arrives looks like Escape, so give it time to get there.
                session.EscapeCountsFrom = DateTime.UtcNow.AddSeconds(EscapeStepSeconds);
            });
        }

        [ConsoleCommand(EscapeUi.Command)]
        private void CommandTypingEnded(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            Session session;
            if (player == null || !_sessions.TryGetValue(player.userID, out session)) return;

            // The field gets the focus back with the next command. Doing it now could take the focus from the game's own console.
            session.WatchesEscape = false;
            if (arg.GetString(0) == EscapeUi.TextAtFocus && DateTime.UtcNow >= session.EscapeCountsFrom) CloseSession(session);
        }

        private static class EscapeUi
        {
            // The outermost element of the whole window. Destroying it removes everything.
            public const string Window = "CustomTechTree.window";
            public const string Field = "CustomTechTree.escape";
            public const string Command = "ctt.typingended";
            public const string TextAtFocus = "esc";
            private const string TextAfterwards = "-";

            public static void AddWindow(CuiElementContainer ui)
            {
                ui.Add(new CuiElement
                {
                    Name = Window,
                    Parent = "Overlay",
                    DestroyUi = Window,
                    Components = { new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1" } }
                });
                ui.Add(new CuiElement
                {
                    Name = Field,
                    Parent = Window,
                    Components =
                    {
                        new CuiInputFieldComponent
                        {
                            Text = TextAtFocus,
                            Command = Command,
                            Color = "0 0 0 0",
                            FontSize = 1,
                            CharsLimit = TextAtFocus.Length,
                            Autofocus = true
                        },
                        new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1" }
                    }
                });
            }

            public static void Focus(BasePlayer player) => Update(player, TextAtFocus, true);

            public static void ChangeText(BasePlayer player) => Update(player, TextAfterwards, false);

            // Leaves out everything that should stay as it is.
            private static void Update(BasePlayer player, string text, bool focus)
            {
                CuiHelper.AddUi(player, new CuiElementContainer
                {
                    new CuiElement
                    {
                        Name = Field,
                        Update = true,
                        Components = { new CuiInputFieldComponent { Text = text, Autofocus = focus } }
                    }
                });
            }
        }

        #endregion

        #region Drawing

        private void Draw(Session session)
        {
            var player = session.Player;
            var plan = PlanRoutes(player, session.Bench, session.Tree);

            var ui = new CuiElementContainer();
            EscapeUi.AddWindow(ui);
            TreeUi.AddFrame(ui, Msg(player, "Tab." + GetTreeKey(session.Bench, session.Tree)), Msg(player, "Zoom"),
                HasUpgradeSlots(session.Bench) ? Msg(player, "Upgrades") : null);
            AddTree(ui, session, plan);
            TreeUi.AddDetails(ui, BuildDetails(session, plan));
            CuiHelper.AddUi(player, ui);
        }

        // Redraws the tree alone, for a new zoom level.
        private void DrawTree(Session session)
        {
            var ui = new CuiElementContainer();
            AddTree(ui, session, PlanRoutes(session.Player, session.Bench, session.Tree));
            CuiHelper.AddUi(session.Player, ui);
        }

        private void AddTree(CuiElementContainer ui, Session session, RoutePlan plan)
        {
            var layout = GetLayout(session.Tree);
            var scale = new TreeScale(session.Zoom);
            TreeUi.AddTree(ui, layout, scale, session.SelectedNode);
            TreeUi.AddRoute(ui, layout, scale, GetRoute(session, layout, plan));

            session.Drawn.Clear();
            foreach (var view in BuildNodeViews(session, layout, plan))
            {
                session.Drawn[view.Id] = view.Fingerprint;
                TreeUi.AddNode(ui, layout, scale, view);
            }
        }

        // Sends only what changed, which also keeps the player's scroll position.
        private void Refresh(Session session)
        {
            var layout = GetLayout(session.Tree);
            var scale = new TreeScale(session.Zoom);
            var plan = PlanRoutes(session.Player, session.Bench, session.Tree);

            var ui = new CuiElementContainer();
            TreeUi.AddRoute(ui, layout, scale, GetRoute(session, layout, plan));
            foreach (var view in BuildNodeViews(session, layout, plan))
            {
                string drawn;
                if (session.Drawn.TryGetValue(view.Id, out drawn) && drawn == view.Fingerprint) continue;
                session.Drawn[view.Id] = view.Fingerprint;
                TreeUi.AddNode(ui, layout, scale, view);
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

        // The links that lead to the selected item and still have to be bought.
        private static List<KeyValuePair<int, int>> GetRoute(Session session, TreeLayout layout, RoutePlan plan)
        {
            var links = new List<KeyValuePair<int, int>>();
            var path = plan.GetPath(session.SelectedNode).Where(step => layout.Has(step.Id)).ToList();
            for (var i = 1; i < path.Count; i++)
            {
                if (path[i].IsBuyable) links.Add(new KeyValuePair<int, int>(path[i - 1].Id, path[i].Id));
            }
            return links;
        }

        private IEnumerable<NodeView> BuildNodeViews(Session session, TreeLayout layout, RoutePlan plan)
        {
            var player = session.Player;
            var currency = Workbench.GetTechTreeResearchItem(session.Tree.techTreeLevel);
            var route = new HashSet<int>(plan.GetMissing(session.SelectedNode).Select(step => step.Id));
            foreach (var node in session.Tree.nodes)
            {
                if (!layout.Has(node.id)) continue;

                var view = new NodeView { Id = node.id, IsSelected = node.id == session.SelectedNode, IsOnRoute = route.Contains(node.id) };
                if (node.itemDef == null)
                {
                    view.State = NodeState.Label;
                    view.Name = node.groupName;
                    yield return view;
                    continue;
                }

                var step = plan.Get(node.id);
                view.ItemId = node.itemDef.itemid;
                view.Name = node.itemDef.displayName.english;
                view.State = GetState(plan, step);
                if (view.State == NodeState.Unlocked) view.Footer = Msg(player, "Unlocked");
                else if (view.State == NodeState.NeedsOwnership) view.Footer = Msg(player, "NeedsDlc");
                else
                {
                    view.Footer = step.Price.ToString();
                    view.CurrencyItemId = currency.itemid;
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
                CloseText = Msg(player, "Close"),
                CurrencyItemId = currency.itemid,
                Balance = have.ToString(),
                Message = session.Message,
                MessageIsError = session.MessageIsError
            };

            var node = session.SelectedNode < 0 ? null : session.Tree.GetByID(session.SelectedNode);
            if (node == null || node.itemDef == null) return view;

            view.ItemId = node.itemDef.itemid;
            view.Name = node.itemDef.displayName.english;
            view.Description = node.itemDef.displayDescription == null ? null : node.itemDef.displayDescription.english;
            view.Ingredients = DescribeIngredients(node.itemDef);

            var step = plan.Get(node.id);
            var state = GetState(plan, step);
            if (state == NodeState.Unlocked)
            {
                view.UnlockedText = Msg(player, "Unlocked");
                return view;
            }
            if (state == NodeState.NeedsOwnership)
            {
                view.UnavailableText = Msg(player, "NeedsDlc");
                view.Note = Msg(player, "NeedsDlcHint");
                return view;
            }

            var missing = plan.GetMissing(node.id);
            var total = missing.Sum(s => s.Price);
            view.TotalCost = total.ToString();

            if (missing.Count > 1)
            {
                view.SingleCost = step.Price.ToString();
                view.SingleCostText = Msg(player, "SingleCost");

                var names = missing.Select(s => session.Tree.GetByID(s.Id).itemDef.displayName.english).ToList();
                view.PathTitle = Msg(player, "PathTitle", names.Count);
                view.PathItems = names.Take(TreeUi.MaxListedItems).ToList();
                if (names.Count > TreeUi.MaxListedItems)
                    view.PathItems.Add(Msg(player, "AndMore", names.Count - TreeUi.MaxListedItems));
            }

            if (have >= total)
            {
                view.ConfirmText = Msg(player, missing.Count > 1 ? "UnlockPathButton" : "UnlockButton");
                view.ConfirmCommand = $"ctt.unlock {node.id} {session.Offer} {total}";
            }
            else
            {
                view.ConfirmText = Msg(player, "CantAfford");
                view.Note = Msg(player, "NeedMore", total - have);
            }

            var saveChance = bench.GetTechTreeSaveChance();
            if (saveChance > 0f) view.SalvageNote = Msg(player, "Salvage", Mathf.RoundToInt(saveChance * 100f));

            if (state == NodeState.Locked && bench.HasTechTreeBypassUpgrade())
            {
                var price = GetPrototypePrice(bench, step.Price);
                var chance = Mathf.RoundToInt((1f - bench.GetTechTreeFailChance()) * 100f);
                view.PrototypeCost = price.ToString();
                view.PrototypeText = Msg(player, "PrototypeButton", chance);
                view.PrototypeNote = Msg(player, "PrototypeHint");
                if (have >= price) view.PrototypeCommand = $"ctt.prototype {node.id} {session.Offer} {price}";
            }
            return view;
        }

        private static string DescribeIngredients(ItemDefinition item)
        {
            if (item.Blueprint == null) return null;
            var ingredients = item.Blueprint.GetIngredients();
            return ingredients == null ? null : string.Join(", ", ingredients
                .Where(i => i.itemDef != null)
                .Select(i => $"{Mathf.RoundToInt(i.amount)} {i.itemDef.displayName.english}"));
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

            foreach (var pair in _config.Sounds)
                lines.Add($"sound {pair.Key}: {pair.Value} ({(EffectExists(pair.Value) ? "found" : "not found")})");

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

            // The route from the start of the tree to this node, ending with the node itself.
            public List<RouteStep> GetPath(int id)
            {
                var path = new List<RouteStep>();
                if (!_steps.ContainsKey(id)) return path;
                path.Add(_steps[id]);
                while (_previous.TryGetValue(id, out id)) path.Add(_steps[id]);
                path.Reverse();
                return path;
            }

            // Everything to buy to own this node, in order, ending with the node itself.
            public List<RouteStep> GetMissing(int id)
            {
                return GetPath(id).Where(step => step.IsBuyable).ToList();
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

        // Turns the game's own node positions into columns and rows, whatever units and direction they use.
        // The first row is 0 and the middle of the tree is column 0.
        public class TreeLayout
        {
            private readonly Dictionary<int, Vector2> _cells = new Dictionary<int, Vector2>();
            public readonly List<KeyValuePair<int, int>> Links = new List<KeyValuePair<int, int>>();

            // How far the outermost boxes are from the middle, and how far the last row is from the first.
            public float HalfColumns { get; private set; }
            public float LastRow { get; private set; }

            // The column above which the tree starts.
            public float TopColumn { get; private set; }

            public TreeLayout(List<LayoutNode> all)
            {
                // The entry node holds no item, and the vanilla window does not show it.
                var byId = all.ToDictionary(n => n.Id, n => n);
                var entry = all.FirstOrDefault(n => n.IsEntry);
                if (entry != null) entry.IsShown = false;
                var shown = all.Where(n => n.IsShown).ToList();
                if (shown.Count == 0) return;

                // The start of the tree goes at the top, so flip the tree if the game counts upwards.
                var flip = entry != null && entry.Y > shown.Average(n => n.Y);
                var unit = FindUnit(shown);
                var middle = (shown.Min(n => n.X) + shown.Max(n => n.X)) / 2f;
                var top = flip ? shown.Max(n => n.Y) : shown.Min(n => n.Y);

                foreach (var node in shown)
                {
                    var cell = new Vector2((node.X - middle) / unit, (flip ? top - node.Y : node.Y - top) / unit);
                    _cells[node.Id] = cell;
                    HalfColumns = Math.Max(HalfColumns, Math.Abs(cell.x));
                    LastRow = Math.Max(LastRow, cell.y);
                }
                TopColumn = _cells.Values.Where(c => c.y < 0.5f).Average(c => c.x);

                foreach (var node in shown)
                {
                    foreach (var parent in FindShownParents(node, byId)) Links.Add(new KeyValuePair<int, int>(parent, node.Id));
                }
            }

            public bool Has(int id) => _cells.ContainsKey(id);

            public Vector2 Cell(int id) => _cells[id];

            // The usual distance between neighbours. The middle value, so one badly placed pair does not stretch the tree.
            private static float FindUnit(List<LayoutNode> nodes)
            {
                var distances = new List<float>();
                foreach (var a in nodes)
                {
                    var nearest = float.MaxValue;
                    foreach (var b in nodes)
                    {
                        var distance = Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
                        if (distance > 0.001f) nearest = Math.Min(nearest, distance);
                    }
                    if (nearest < float.MaxValue) distances.Add(nearest);
                }
                if (distances.Count == 0) return 1f;
                distances.Sort();
                return distances[distances.Count / 2];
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

        // The sizes used at one zoom level. The proportions are those of the vanilla window, and so is the default size.
        // Everything is a whole, even number, because boxes and text on part of a pixel look blurry.
        public class TreeScale
        {
            private static readonly int[] CellWidths = { 36, 52, 72, 96, 118, 144 };

            public const int Default = 4;
            public static int Count => CellWidths.Length;

            public readonly int CellWidth;
            public readonly int CellHeight;
            public readonly int Box;

            public TreeScale(int level)
            {
                CellWidth = CellWidths[level];
                CellHeight = Even(CellWidth * 4f / 3f);
                Box = Even(CellWidth * 0.83f);
            }

            public bool ShowsNames => Box >= 76;

            public static int Even(float value) => Mathf.RoundToInt(value / 2f) * 2;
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
            public int CurrencyItemId;
            public NodeState State;
            public bool IsSelected;
            public bool IsOnRoute;

            public string Fingerprint => $"{State}|{Footer}|{IsSelected}|{IsOnRoute}";
        }

        public class DetailsView
        {
            public string CloseText;
            public int CurrencyItemId;
            public string Balance;
            public int ItemId;
            public string Name;
            public string Description;
            public string Ingredients;
            public string PathTitle;
            public List<string> PathItems;
            public string UnlockedText;
            public string UnavailableText;
            public string SingleCost;
            public string SingleCostText;
            public string TotalCost;
            public string ConfirmText;
            public string ConfirmCommand;
            public string PrototypeCost;
            public string PrototypeText;
            public string PrototypeCommand;
            public string PrototypeNote;
            public string SalvageNote;
            public string Note;
            public string Message;
            public bool MessageIsError;
        }

        public static class TreeUi
        {
            public const string Root = "CustomTechTree";
            public const string Probe = "CustomTechTreeProbe";
            public const int MaxListedItems = 8;

            private const string Scroll = Root + ".scroll";
            private const string RouteLayer = Root + ".routelayer";
            private const string Route = Root + ".route";
            private const string Details = Root + ".details";
            private const string Bold = "robotocondensed-bold.ttf";
            private const string Regular = "robotocondensed-regular.ttf";
            private const string BlurMaterial = "assets/content/ui/uibackgroundblur.mat";
            private const string LockSprite = "assets/icons/lock.png";
            private const string CloseSprite = "assets/icons/close.png";

            // The window is 1280 units wide. At 1920 pixels a unit is 1.5 pixels, so even numbers land on whole pixels.
            private const int DetailsWidth = 284;
            private const int HeaderHeight = 44;
            private const int ViewWidth = 1280 - DetailsWidth;
            private const int ViewHeight = 720 - HeaderHeight;
            private const int SideMargin = 60;
            private const int TopMargin = 60;

            // Taken from screenshots of the vanilla window. The backdrop lets the blurred world through.
            private static readonly string Backdrop = Rgb(28, 28, 23, 0.75f);
            private static readonly string Bar = Rgb(42, 42, 34);
            private static readonly string DarkBox = Rgb(28, 33, 27);
            private static readonly string BoxHeader = Rgb(85, 82, 75);
            private static readonly string BoxBody = Rgb(69, 66, 59);
            private static readonly string White = Rgb(228, 220, 212);
            private static readonly string Muted = Rgb(160, 154, 146);
            private static readonly string Yellow = Rgb(250, 200, 85);
            private static readonly string Green = Rgb(111, 137, 66);
            private static readonly string GreenText = Rgb(186, 214, 139);
            private static readonly string DarkGreen = Rgb(52, 64, 36);
            private static readonly string Orange = Rgb(176, 52, 1);
            private static readonly string OrangeText = Rgb(240, 115, 45);
            private static readonly string Amber = Rgb(140, 97, 31);
            private static readonly string LineColor = Rgb(95, 95, 95);
            private static readonly string RouteColor = Rgb(101, 137, 163);
            private static readonly string SelectedFill = Rgb(45, 80, 102);
            private static readonly string AvailableFill = Rgb(22, 22, 24);
            private static readonly string RouteFill = Rgb(34, 35, 32);
            private static readonly string LockedFill = Rgb(0, 0, 0, 0.4f);
            private const string Clear = "0 0 0 0";

            public static void AddFrame(CuiElementContainer ui, string tab, string zoom, string upgrades)
            {
                ui.Add(new CuiPanel
                {
                    Image = { Color = Backdrop, Material = BlurMaterial },
                    RectTransform = { AnchorMin = "0 0", AnchorMax = "1 1" },
                    CursorEnabled = true,
                    KeyboardEnabled = true
                }, EscapeUi.Field, Root, Root);

                AddPanel(ui, Root, Bar, "0 1", "1 1", $"0 -{HeaderHeight}", $"-{DetailsWidth} 0");
                AddPanel(ui, Root, Green, "0 1", "0 1", $"0 -{HeaderHeight}", "112 0");
                AddText(ui, Root, tab, 14, GreenText, TextAnchor.MiddleCenter, Bold, "0 1", "0 1", $"0 -{HeaderHeight}", "112 0");

                AddText(ui, Root, zoom, 14, Muted, TextAnchor.MiddleRight, Bold, "1 1", "1 1", $"-{DetailsWidth + 340} -{HeaderHeight}", $"-{DetailsWidth + 230} 0");
                AddButton(ui, Root, "-", 22, BoxBody, White, "ctt.zoom -1", "1 1", "1 1", $"-{DetailsWidth + 220} -38", $"-{DetailsWidth + 184} -6");
                AddButton(ui, Root, "+", 22, BoxBody, White, "ctt.zoom 1", "1 1", "1 1", $"-{DetailsWidth + 180} -38", $"-{DetailsWidth + 144} -6");
                if (upgrades != null)
                    AddButton(ui, Root, upgrades, 14, BoxBody, White, "ctt.upgrades", "1 1", "1 1", $"-{DetailsWidth + 120} -38", $"-{DetailsWidth + 12} -6");
            }

            // Draws the scrolling area and the lines. Sending it again replaces the tree on screen.
            public static void AddTree(CuiElementContainer ui, TreeLayout layout, TreeScale scale, int focusNode)
            {
                // The content fills the view, plus whatever the tree needs beyond that.
                var width = 2f * (layout.HalfColumns * scale.CellWidth + scale.Box / 2f + SideMargin);
                var height = layout.LastRow * scale.CellHeight + scale.Box + TopMargin * 2f;
                var extraWidth = TreeScale.Even(Math.Max(0f, width - ViewWidth) / 2f) * 2;
                var extraHeight = TreeScale.Even(Math.Max(0f, height - ViewHeight));

                // Starts at the top of the tree, or around the selected item.
                var focusX = layout.TopColumn * scale.CellWidth;
                var startY = 1f;
                if (layout.Has(focusNode))
                {
                    var cell = layout.Cell(focusNode);
                    focusX = cell.x * scale.CellWidth;
                    var focusY = TopMargin + scale.Box / 2f + cell.y * scale.CellHeight;
                    if (extraHeight > 0) startY = 1f - Mathf.Clamp01((focusY - ViewHeight / 2f) / extraHeight);
                }
                var startX = extraWidth > 0 ? Mathf.Clamp01(0.5f + focusX / extraWidth) : 0.5f;

                ui.Add(new CuiElement
                {
                    Name = Scroll,
                    Parent = Root,
                    DestroyUi = Scroll,
                    Components =
                    {
                        // Catches the mouse, so that dragging works between the boxes as well.
                        new CuiImageComponent { Color = Clear },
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
                                AnchorMin = "0 0",
                                AnchorMax = "1 1",
                                OffsetMin = $"-{extraWidth / 2} -{extraHeight}",
                                OffsetMax = $"{extraWidth / 2} 0"
                            },
                            HorizontalNormalizedPosition = startX,
                            VerticalNormalizedPosition = startY,
                            HorizontalScrollbar = CreateScrollbar(true),
                            VerticalScrollbar = CreateScrollbar(false)
                        },
                        new CuiRectTransformComponent
                        {
                            AnchorMin = "0 0",
                            AnchorMax = "1 1",
                            OffsetMin = "0 0",
                            OffsetMax = $"-{DetailsWidth} -{HeaderHeight}"
                        }
                    }
                });

                AddLines(ui, Scroll, layout, scale, layout.Links, LineColor);

                // Holds the highlighted route, so that it can be replaced and still stay behind the boxes.
                AddLayer(ui, Scroll, RouteLayer, null);
            }

            public static void AddRoute(CuiElementContainer ui, TreeLayout layout, TreeScale scale, List<KeyValuePair<int, int>> links)
            {
                AddLayer(ui, RouteLayer, Route, Route);
                AddLines(ui, Route, layout, scale, links, RouteColor);
            }

            private static void AddLayer(CuiElementContainer ui, string parent, string name, string replaces)
            {
                ui.Add(new CuiElement
                {
                    Name = name,
                    Parent = parent,
                    DestroyUi = replaces,
                    Components = { new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1", OffsetMin = "0 0", OffsetMax = "0 0" } }
                });
            }

            // Without "invert" the client draws a horizontal scrollbar back to front.
            private static CuiScrollbar CreateScrollbar(bool invert)
            {
                return new CuiScrollbar { Invert = invert, Size = 4f, AutoHide = true, HandleColor = White, TrackColor = Clear };
            }

            private static int CentreX(TreeLayout layout, TreeScale scale, int id) => TreeScale.Even(layout.Cell(id).x * scale.CellWidth);

            private static int TopY(TreeLayout layout, TreeScale scale, int id) => TopMargin + TreeScale.Even(layout.Cell(id).y * scale.CellHeight);

            // As in the vanilla window: down from the upper box, across half-way between the rows, down to the lower box.
            private static void AddLines(CuiElementContainer ui, string parent, TreeLayout layout, TreeScale scale, List<KeyValuePair<int, int>> links, string color)
            {
                var gap = scale.CellHeight - scale.Box;
                var space = gap / 10;
                var thickness = scale.CellWidth >= 96 ? 2 : 1;
                var drawn = new HashSet<string>();
                foreach (var link in links)
                {
                    var fromX = CentreX(layout, scale, link.Key);
                    var toX = CentreX(layout, scale, link.Value);
                    var fromY = TopY(layout, scale, link.Key) + scale.Box;
                    var toY = TopY(layout, scale, link.Value);
                    var turnY = toY - gap / 2;
                    if (turnY > fromY)
                    {
                        AddLine(ui, parent, color, fromX, fromY + space, fromX, turnY, thickness, drawn);
                        AddLine(ui, parent, color, fromX, turnY, toX, turnY, thickness, drawn);
                        AddLine(ui, parent, color, toX, turnY, toX, toY - space, thickness, drawn);
                        continue;
                    }

                    // Side by side, or upwards. The vanilla trees have none, but a future one might.
                    var middle = scale.Box / 2;
                    AddLine(ui, parent, color, fromX, fromY - middle, toX, fromY - middle, thickness, drawn);
                    AddLine(ui, parent, color, toX, fromY - middle, toX, toY + middle, thickness, drawn);
                }
            }

            private static void AddLine(CuiElementContainer ui, string parent, string color, int x1, int y1, int x2, int y2, int thickness, HashSet<string> drawn)
            {
                if (x1 == x2 && y1 == y2) return;
                var low = thickness / 2;
                var high = thickness - low;
                var offsetMin = $"{Math.Min(x1, x2) - low} {-Math.Max(y1, y2) - low}";
                var offsetMax = $"{Math.Max(x1, x2) + high} {-Math.Min(y1, y2) + high}";
                // Branches share parts of their lines.
                if (drawn.Add(offsetMin + "|" + offsetMax)) AddPanel(ui, parent, color, "0.5 1", "0.5 1", offsetMin, offsetMax);
            }

            // Sending a node again replaces the one on screen.
            public static void AddNode(CuiElementContainer ui, TreeLayout layout, TreeScale scale, NodeView view)
            {
                var name = $"{Root}.node.{view.Id}";
                var left = CentreX(layout, scale, view.Id) - scale.Box / 2;
                var top = TopY(layout, scale, view.Id);
                var isLocked = view.State == NodeState.Locked || view.State == NodeState.NeedsOwnership;

                string border = null;
                var fill = AvailableFill;
                if (view.IsSelected)
                {
                    border = RouteColor;
                    fill = SelectedFill;
                }
                else if (view.State == NodeState.Unlocked)
                {
                    border = Green;
                    fill = DarkGreen;
                }
                else if (view.IsOnRoute)
                {
                    border = RouteColor;
                    if (isLocked) fill = RouteFill;
                }
                else if (!isLocked) border = LineColor;

                ui.Add(new CuiButton
                {
                    Button = { Color = border ?? LockedFill, Command = view.State == NodeState.Label ? null : $"ctt.select {view.Id}" },
                    RectTransform =
                    {
                        AnchorMin = "0.5 1",
                        AnchorMax = "0.5 1",
                        OffsetMin = $"{left} {-top - scale.Box}",
                        OffsetMax = $"{left + scale.Box} {-top}"
                    },
                    Text = { Text = "" }
                }, Scroll, name, name);
                if (border != null)
                {
                    var edge = scale.CellWidth >= 96 ? 2 : 1;
                    AddPanel(ui, name, fill, "0 0", "1 1", $"{edge} {edge}", $"-{edge} -{edge}");
                }

                if (view.State == NodeState.Label)
                {
                    AddText(ui, name, view.Name, 12, White, TextAnchor.MiddleCenter, Bold, "0 0", "1 1", "2 2", "-2 -2");
                    return;
                }

                var fontSize = scale.Box >= 110 ? 12 : scale.Box >= 90 ? 11 : 10;
                var footerHeight = scale.Box >= 90 ? 18 : scale.Box >= 50 ? 16 : 12;
                var nameHeight = scale.ShowsNames ? fontSize * 2 + 6 : 0;
                // Text that is taller than its area disappears, so on the smallest boxes the price overlaps the icon instead.
                var icon = TreeScale.Even(scale.Box < 50 ? scale.Box - 8 : scale.Box - footerHeight - nameHeight - 6);
                var iconTop = scale.Box < 50 ? 2 : 4;
                AddIcon(ui, name, view.ItemId, "0.5 1", "0.5 1", $"-{icon / 2} -{icon + iconTop}", $"{icon / 2} -{iconTop}");
                if (isLocked)
                {
                    var size = Math.Max(8, TreeScale.Even(scale.Box * 0.2f));
                    AddSprite(ui, name, LockSprite, Muted, "0 1", "0 1", $"4 -{size + 4}", $"{size + 4} -4");
                }
                if (scale.ShowsNames)
                    AddText(ui, name, view.Name, fontSize, White, TextAnchor.MiddleCenter, Regular, "0 0", "1 0", $"2 {footerHeight}", $"-2 {footerHeight + nameHeight}");

                if (view.CurrencyItemId == 0)
                {
                    // The colour and the lock already say this where there is no room for the word.
                    if (scale.ShowsNames)
                        AddText(ui, name, view.Footer, fontSize, view.State == NodeState.Unlocked ? GreenText : Muted, TextAnchor.MiddleCenter, Bold, "0 0", "1 0", "2 2", $"-2 {footerHeight}");
                    return;
                }
                if (!scale.ShowsNames)
                {
                    AddText(ui, name, view.Footer, scale.Box >= 50 ? 12 : 9, White, TextAnchor.MiddleCenter, Bold, "0 0", "1 0", "0 0", $"0 {footerHeight}");
                    return;
                }
                AddIcon(ui, name, view.CurrencyItemId, "0.5 0", "0.5 0", "-18 4", "-4 18");
                AddText(ui, name, view.Footer, fontSize + 2, White, TextAnchor.MiddleLeft, Bold, "0.5 0", "1 0", "2 2", $"0 {footerHeight + 2}");
            }

            // The whole right-hand column, including the balance and the close button above it.
            public static void AddDetails(CuiElementContainer ui, DetailsView view)
            {
                ui.Add(new CuiPanel
                {
                    Image = { Color = Bar },
                    RectTransform = { AnchorMin = "1 0", AnchorMax = "1 1", OffsetMin = $"-{DetailsWidth} 0", OffsetMax = "0 0" }
                }, Root, Details, Details);

                AddPanel(ui, Details, DarkBox, "0 1", "0 1", $"0 -{HeaderHeight}", "142 0");
                AddIcon(ui, Details, view.CurrencyItemId, "0 1", "0 1", "8 -34", "32 -10");
                AddText(ui, Details, view.Balance, 16, White, TextAnchor.MiddleCenter, Bold, "0 1", "0 1", $"44 -{HeaderHeight}", "142 0");

                AddPanel(ui, Details, Muted, "0 1", "0 1", "154 -38", "186 -6");
                AddSprite(ui, Details, CloseSprite, Bar, "0 1", "0 1", "160 -32", "180 -12");
                AddButton(ui, Details, view.CloseText, 14, Clear, White, "ctt.close", "0 1", "1 1", $"142 -{HeaderHeight}", "0 0", 44);

                if (view.Name == null) return;

                AddIcon(ui, Details, view.ItemId, "0 1", "0 1", "12 -152", "100 -64");
                AddText(ui, Details, view.Name, 18, White, TextAnchor.MiddleCenter, Bold, "0 1", "1 1", "108 -152", "-12 -64");
                AddText(ui, Details, view.Description, 12, White, TextAnchor.UpperLeft, Bold, "0 1", "1 1", "12 -248", "-12 -164");
                AddText(ui, Details, view.Ingredients, 12, Yellow, TextAnchor.UpperLeft, Bold, "0 1", "1 1", "12 -286", "-12 -252");

                if (view.PathItems != null)
                {
                    var height = view.PathItems.Count * 16 + 12;
                    AddPanel(ui, Details, BoxHeader, "0 1", "1 1", "12 -316", "-12 -292");
                    AddText(ui, Details, view.PathTitle, 12, White, TextAnchor.MiddleLeft, Bold, "0 1", "1 1", "18 -316", "-12 -292");
                    AddPanel(ui, Details, BoxBody, "0 1", "1 1", $"12 -{316 + height}", "-12 -316");
                    AddText(ui, Details, string.Join("\n", view.PathItems), 12, White, TextAnchor.UpperLeft, Regular, "0 1", "1 1", $"18 -{316 + height}", "-18 -322");
                }

                AddCosts(ui, view);
            }

            // Built from the bottom of the column upwards.
            private static void AddCosts(CuiElementContainer ui, DetailsView view)
            {
                var y = 12;
                if (view.UnlockedText != null)
                {
                    AddPanel(ui, Details, Green, "0 0", "1 0", $"12 {y}", $"-12 {y + 54}");
                    AddText(ui, Details, view.UnlockedText, 18, GreenText, TextAnchor.MiddleCenter, Bold, "0 0", "1 0", $"12 {y}", $"-12 {y + 54}");
                }
                else if (view.UnavailableText != null)
                {
                    AddPanel(ui, Details, BoxBody, "0 0", "1 0", $"12 {y}", $"-12 {y + 54}");
                    AddText(ui, Details, view.UnavailableText, 18, Muted, TextAnchor.MiddleCenter, Bold, "0 0", "1 0", $"12 {y}", $"-12 {y + 54}");
                }
                else
                {
                    var canAfford = view.ConfirmCommand != null;
                    AddCostRow(ui, view, y, 54, view.TotalCost, canAfford ? White : OrangeText);
                    AddButton(ui, Details, view.ConfirmText, 16, canAfford ? Green : Orange, White, view.ConfirmCommand, "0 0", "1 0", $"142 {y}", $"-12 {y + 54}");
                }
                y += 54;

                if (view.SingleCost != null)
                {
                    AddCostRow(ui, view, y, 34, view.SingleCost, White);
                    AddText(ui, Details, view.SingleCostText, 16, White, TextAnchor.MiddleCenter, Bold, "0 0", "1 0", $"142 {y}", $"-12 {y + 34}");
                    y += 34;
                }
                y += 6;

                if (view.PrototypeText != null)
                {
                    var canTry = view.PrototypeCommand != null;
                    AddCostRow(ui, view, y, 36, view.PrototypeCost, canTry ? White : OrangeText);
                    AddButton(ui, Details, view.PrototypeText, 14, canTry ? Amber : BoxBody, canTry ? White : Muted, view.PrototypeCommand, "0 0", "1 0", $"142 {y}", $"-12 {y + 36}");
                    y += 38;
                    AddText(ui, Details, view.PrototypeNote, 11, Muted, TextAnchor.MiddleLeft, Regular, "0 0", "1 0", $"12 {y}", $"-12 {y + 30}");
                    y += 32;
                }
                if (view.SalvageNote != null)
                {
                    AddText(ui, Details, view.SalvageNote, 11, Muted, TextAnchor.MiddleLeft, Regular, "0 0", "1 0", $"12 {y}", $"-12 {y + 16}");
                    y += 18;
                }

                var note = view.Message ?? view.Note;
                if (note == null) return;
                var isGood = view.Message != null && !view.MessageIsError;
                AddText(ui, Details, note, 13, isGood ? GreenText : OrangeText, TextAnchor.LowerLeft, Bold, "0 0", "1 0", $"12 {y}", $"-12 {y + 36}");
            }

            private static void AddCostRow(CuiElementContainer ui, DetailsView view, int y, int height, string cost, string color)
            {
                AddPanel(ui, Details, DarkBox, "0 0", "1 0", $"12 {y}", $"-12 {y + height}");
                AddIcon(ui, Details, view.CurrencyItemId, "0 0", "0 0", $"20 {y + height / 2 - 10}", $"40 {y + height / 2 + 10}");
                AddText(ui, Details, cost, 16, color, TextAnchor.MiddleCenter, Bold, "0 0", "0 0", $"44 {y}", $"80 {y + height}");
            }

            // Sits in the layer that the client shows only while its own tech tree window is open.
            public static void AddProbe(CuiElementContainer ui)
            {
                ui.Add(new CuiPanel
                {
                    Image = { Color = Green },
                    RectTransform = { AnchorMin = "0.5 0.5", AnchorMax = "0.5 0.5", OffsetMin = "-160 -50", OffsetMax = "160 50" }
                }, "TechTree", Probe, Probe);
                AddText(ui, Probe, "Custom Tech Tree test panel", 16, White, TextAnchor.MiddleCenter, Bold, "0 0.5", "1 1", "0 0", "0 0");
                AddButton(ui, Probe, "CLICK ME", 14, DarkBox, White, "ctt.probe 1", "0.5 0", "0.5 0", "-60 10", "60 44");
            }

            private static void AddPanel(CuiElementContainer ui, string parent, string color, string anchorMin, string anchorMax, string offsetMin, string offsetMax)
            {
                ui.Add(new CuiPanel
                {
                    Image = { Color = color },
                    RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
                }, parent);
            }

            private static void AddIcon(CuiElementContainer ui, string parent, int itemId, string anchorMin, string anchorMax, string offsetMin, string offsetMax)
            {
                ui.Add(new CuiPanel
                {
                    Image = { ItemId = itemId, Color = "1 1 1 1" },
                    RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
                }, parent);
            }

            private static void AddSprite(CuiElementContainer ui, string parent, string sprite, string color, string anchorMin, string anchorMax, string offsetMin, string offsetMax)
            {
                ui.Add(new CuiPanel
                {
                    Image = { Sprite = sprite, Color = color },
                    RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
                }, parent);
            }

            private static void AddText(CuiElementContainer ui, string parent, string text, int size, string color, TextAnchor align, string font,
                string anchorMin, string anchorMax, string offsetMin, string offsetMax)
            {
                if (string.IsNullOrEmpty(text)) return;
                ui.Add(new CuiLabel
                {
                    Text = { Text = text, FontSize = size, Color = color, Align = align, Font = font },
                    RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
                }, parent);
            }

            private static void AddButton(CuiElementContainer ui, string parent, string text, int size, string color, string textColor, string command,
                string anchorMin, string anchorMax, string offsetMin, string offsetMax, int textIndent = 0)
            {
                var name = ui.Add(new CuiButton
                {
                    Button = { Color = color, Command = command },
                    RectTransform = { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax },
                    Text = { Text = "" }
                }, parent);
                AddText(ui, name, text, size, textColor, TextAnchor.MiddleCenter, Bold, "0 0", "1 1", $"{textIndent} 0", "0 0");
            }

            private static string Rgb(int red, int green, int blue, float alpha = 1f)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} {3:0.##}", red / 255f, green / 255f, blue / 255f, alpha);
            }
        }

        #endregion
    }
}
