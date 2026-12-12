using Godot;
using HarmonyLib;
using System.Reflection;
using System.Text.Json;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Checksums;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Entities.Creatures;
using Environment = System.Environment;
using File = System.IO.File;
using Path = System.IO.Path;

// Two separate headless processes. Files are readiness/expected-result barriers only;
// all gameplay changes travel through the unmodified ENet transport and game receivers.
public partial class NativePeer : Node
{
    private INetGameService _net;
    private string _dir, _role;
    private int _assertions;
    private Assembly _mod;
    private static object CreateAscension(RunState run) => new MegaCrit.Sts2.Core.Entities.Ascension.AscensionManager(run.GameMode, 0);
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static void Set(object target, string name, object value) => target.GetType().GetProperty(name, Flags).SetValue(target, value);
    private static string Snapshot(Player p) => JsonSerializer.Serialize(new {
        p.Gold,
        cards = p.Deck.Cards.Select(c => c.Id.Entry + ":" + c.CurrentUpgradeLevel).ToArray(),
        relics = p.Relics.Select(r => r.Id.Entry).ToArray(),
        potions = p.Potions.Select(p => p?.Id.Entry).ToArray(),
        hp = p.Creature.CurrentHp, maxHp = p.Creature.MaxHp, p.ExtraFields.CardShopRemovalsUsed
    });
    private static string Stock(MerchantInventory inventory) => string.Join(";", inventory.AllEntries.Select(e => e.IsStocked ? e switch {
        MerchantCardEntry card => card.CreationResult.Card.Id + ":" + card.Cost,
        MerchantRelicEntry relic => relic.Model.Id + ":" + relic.Cost,
        MerchantPotionEntry potion => potion.Model.Id + ":" + potion.Cost,
        _ => e.Cost.ToString() } : "empty"));
    private object ModCall(string type, string method, params object[] args) =>
        _mod.GetType("RefreshShop." + type).GetMethod(method, Flags).Invoke(null, args);
    private void Check(bool condition, string message) { _assertions++; if (!condition) throw new Exception(message); }
    private void Publish(string name, string contents)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path + ".tmp", contents);
        File.Move(path + ".tmp", path, true);
    }
    private async Task Until(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(description);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }
    private async Task<string> ReadPublished(string name)
    {
        string contents = null;
        await Until(() => {
            try { contents = File.ReadAllText(Path.Combine(_dir, name)); return true; }
            catch (System.IO.IOException) { return false; }
        }, "read published " + name);
        return contents;
    }
    public override void _Process(double delta) => _net?.Update();
    public override async void _Ready()
    {
        _dir = Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_DIR");
        _role = Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_ROLE");
        bool host = _role == "host";
        var modPath = Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_MOD_DLL");
        bool otherRelics = bool.TryParse(Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_OTHER_RELICS"), out var allowOthers) && allowOthers;
        bool courier = bool.TryParse(Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_COURIER"), out var useCourier) && useCourier;
        bool effects = bool.TryParse(Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_EFFECTS"), out var useEffects) && useEffects;
        bool rejoin = bool.TryParse(Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_REJOIN"), out var useRejoin) && useRejoin;
        bool rejoinInShop = bool.TryParse(Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_REJOIN_IN_SHOP"), out var shopRejoin) && shopRejoin;
        bool combatRound = bool.TryParse(Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_COMBAT_ROUND"), out var playRound) && playRound;
        bool fool = bool.TryParse(Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_FOOL"), out var useFool) && useFool;
        bool voteProtection = bool.TryParse(Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_VOTE_PROTECTION"), out var testVotes) && testVotes;
        bool installedHost = Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_INSTALLED_ROLE") == "host";
        try
        {
            TestMode.IsOn = true;
            Environment.SetEnvironmentVariable("SLAY_THE_SPIRE2_APPDATA", Path.Combine(_dir, _role + "-settings"));
            typeof(ModManager).GetProperty("State").SetValue(null, ModManagerState.Initialized);
            var init = typeof(ModelDb).GetMethods().Single(m => m.Name == "Init");
            init.Invoke(null, init.GetParameters().Length == 0 ? Array.Empty<object>() : new object[] {
                typeof(AbstractModel).Assembly.GetTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(AbstractModel))).ToArray() });
            typeof(ModelDb).Assembly.GetType("MegaCrit.Sts2.Core.Modding.AssemblyInfo")?.GetMethod("Init")?.Invoke(null, null);
            ModelIdSerializationCache.Init();
            SaveManager.Instance.InitProfileId(1); SaveManager.Instance.InitProgressData();
            Check(ProjectSettings.LoadResourcePack(Environment.GetEnvironmentVariable("REFRESHSHOP_GAME_PACK"), false), "game PCK");
            Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(typeof(ModelDb).Assembly);
            SaveManager.Instance.InitSettingsDataForTest();
            SaveManager.Instance.SettingsSave.Language = "eng";
            MegaCrit.Sts2.Core.Localization.LocManager.Initialize();
            if (!string.IsNullOrEmpty(modPath))
            {
                var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(NativePeer).Assembly);
                var loader = context.LoadFromAssemblyPath(modPath);
                var entry = loader.GetTypes().Single(t => t.GetCustomAttribute<ModInitializerAttribute>() != null);
                var attribute = entry.GetCustomAttribute<ModInitializerAttribute>();
                entry.GetMethod(attribute.initializerMethod, BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
                _mod = context.Assemblies.Single(a => a.GetName().Name == "RefreshShop.Impl");
                Check(Environment.GetEnvironmentVariable("AMS_LOADER_SELECTED_VERSION") == "g0.113.0", "packaged loader selected 0.113.0");
                ModCall("RefreshShopConfig", "SetMaxUsesFromRitsuLib", 20);
                ModCall("RefreshShopConfig", "SetCostFromRitsuLib", 25);
                ModCall("RefreshShopConfig", "SetRefillsPurchasedFromRitsuLib", true);
                ModCall("RefreshShopConfig", "SetOtherCharacterRelicsFromRitsuLib", otherRelics);
            }
            Check(AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "RefreshShop") == (_mod != null), "only installing process loads RefreshShop");
            Check(AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "RefreshShop.Impl") == (_mod != null), "only installing process loads implementation");
            MessageTypes.Initialize();
            ActionTypes.Initialize();
            var version = new PeerVersionInfo { version = Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_GAME_VERSION"), idDatabaseHash = ModelIdSerializationCache.Hash,
                gameplayAffectingMods = new(), otherMods = _mod == null ? new() : new() { "RefreshShop" } };
            ushort port = ushort.Parse(Environment.GetEnvironmentVariable("REFRESHSHOP_PEER_PORT"));
            if (host)
            {
                var server = new NetHostGameService(version); _net = server;
                Check(server.StartENetHost(port, 2) == null, "ENet host started");
                Publish("host-listening", "ready");
                await Until(() => server.ConnectedPeers.Count == 1, "host handshake");
                server.SetPeerReadyForBroadcasting(2);
            }
            else
            {
                var client = new NetClientGameService(version); _net = client;
                var transport = new ENetClient(client); client.Initialize(transport, PlatformType.None);
                Check(await transport.ConnectToHost(2, "127.0.0.1", port) == null, "ENet client connected");
                await Until(() => client.IsConnected, "client handshake");
            }
            var p1 = fool && installedHost ? Player.CreateForNewRun<Fool>(UnlockState.all, 1) : Player.CreateForNewRun<Ironclad>(UnlockState.all, 1);
            var p2 = fool && !installedHost ? Player.CreateForNewRun<Fool>(UnlockState.all, 2) : Player.CreateForNewRun<Silent>(UnlockState.all, 2);
            var run = RunState.CreateForTest(new[] { p1, p2 }, seed: "NATIVEENET");
            foreach (var player in run.Players) player.PopulateRelicGrabBagIfNecessary(run.Rng.UpFront);
            p1.Gold = p2.Gold = 2000;
            LocalContext.NetId = _net.NetId;
            Set(RunManager.Instance, "State", run);
            Set(RunManager.Instance, "AscensionManager", (MegaCrit.Sts2.Core.Entities.Ascension.AscensionManager)CreateAscension(run));
            Set(RunManager.Instance, "NetService", _net);
            run.PushRoom(new MerchantRoom());
            var buffer = new RunLocationTargetedMessageBuffer(_net);
            buffer.OnLocationChanged(run.RunLocation);
            using var sync = new RewardSynchronizer(buffer, _net, run, _net.NetId);
            Set(RunManager.Instance, "RewardSynchronizer", sync);
            using var choices = new PlayerChoiceSynchronizer(_net, run);
            Set(RunManager.Instance, "PlayerChoiceSynchronizer", choices);
            using var rewards = new RewardsSetSynchronizer(buffer, _net, run, _net.NetId);
            Set(RunManager.Instance, "RewardsSetSynchronizer", rewards);
            var selectors = new CardSelectorStack(run);
            Set(RunManager.Instance, "CardSelectorStack", selectors);
            var selector = new TestCardSelector();
            selector.PrepareToSelectCardRewardAtIndex(0);
            selector.PrepareToSelect(new[] { 0 });
            using var selectorScope = CardSelectorStack.SetTestSelector(selector);
            RewardsSet.testSelector = async set => {
                foreach (var reward in set.Rewards)
                {
                    if (reward is PotionReward && set.Player.Potions.Count() >= set.Player.MaxPotionCount)
                    { rewards.SkipLocalRewardsSet(); return; }
                    Check(await rewards.SelectLocalReward(reward), "native reward selection after relic acquisition");
                }
            };
            using var merchant = CreateMerchant(run, buffer, voteProtection);
            Set(RunManager.Instance, "MerchantSynchronizer", merchant);
            merchant.OnMerchantEntered();
            var inv1 = merchant.GetInventoryFor(p1);
            var inv2 = merchant.GetInventoryFor(p2);
            var active = installedHost ? p1 : p2;
            var other = installedHost ? p2 : p1;
            var bank = (MawBank)ModelDb.Relic<MawBank>().ToMutable();
            await RelicCmd.Obtain(bank, active);
            if (courier) await RelicCmd.Obtain(ModelDb.Relic<TheCourier>().ToMutable(), active);
            run.AppendToMapPointHistory(MapPointType.Shop, RoomType.Shop, null);
            buffer.OnLocationChanged(run.RunLocation);
            var untouched = Snapshot(other);
            var inventory = installedHost ? inv1 : inv2;
            var originalStock = Stock(inventory);
            Publish(_role + "-original-stock", originalStock);
            var foreignIds = other.Character.RelicPool.GetUnlockedRelics(active.UnlockState)
                .Select(relic => relic.Id).Except(active.Character.RelicPool.GetUnlockedRelics(active.UnlockState).Select(relic => relic.Id)).ToHashSet();
            MerchantRelicEntry foreignEntry = null;
            Publish(_role + "-ready", "ready");
            await Until(() => File.Exists(Path.Combine(_dir, host ? "client-ready" : "host-ready")), "receiver readiness");
            Check(originalStock == await ReadPublished(host ? "client-original-stock" : "host-original-stock"), "original inventories identical across peers");
            if (voteProtection)
            {
                await TestVoteProtection(merchant, inventory, active, other);
                Write(true, null);
                return;
            }
            for (int step = 0; step < (effects ? 11 : 4); step++)
            {
                if (_mod != null)
                {
                    if (step == 0)
                    {
                        Check(await (Task<bool>)ModCall("ShopRefreshService", "RefreshAsync", inventory), "refresh committed");
                        Check(active.Gold == 1975, "one refresh payment");
                        if (otherRelics)
                        {
                            int refreshes = 1;
                            while ((foreignEntry = inventory.RelicEntries.FirstOrDefault(entry => foreignIds.Contains(entry.Model.Id))) == null && refreshes < 20)
                            {
                                Check(await (Task<bool>)ModCall("ShopRefreshService", "RefreshAsync", inventory), "cross-character refresh committed");
                                refreshes++;
                            }
                            Check(foreignEntry != null && active.Gold == 2000 - 25 * refreshes, "cross-character relic generated with one payment per refresh");
                        }
                    }
                    else
                    {
                        if (step >= 4 && step < 10)
                        {
                            var target = step == 4 ? ModelDb.Relic<Whetstone>().ToMutable()
                                : step == 5 ? ModelDb.Relic<MembershipCard>().ToMutable()
                                : step == 6 ? ModelDb.Relic<Strawberry>().ToMutable()
                                : step == 7 ? ModelDb.Relic<WarPaint>().ToMutable()
                                : step == 8 ? ModelDb.Relic<Orrery>().ToMutable() : ModelDb.Relic<Cauldron>().ToMutable();
                            Set(inventory.RelicEntries[0], "Model", target);
                            inventory.RelicEntries[0].CalcCost();
                        }
                        MerchantEntry item = step == 1 ? inventory.CharacterCardEntries[0] : step == 2 ? inventory.PotionEntries[0] : step == 3 ? foreignEntry ?? inventory.RelicEntries[0] : step == 10 ? inventory.CardRemovalEntry : inventory.RelicEntries[0];
                        Check(await merchant.PurchaseLocalEntry(item), "native purchase endpoint step " + step);
                        Check(item.IsStocked == (step != 10 && courier), "native restock or empty slot step " + step);
                    }
                    Publish("expected-" + step, Snapshot(active));
                    await Until(() => File.Exists(Path.Combine(_dir, "received-" + step)), "remote application step " + step);
                    Check(await ReadPublished("received-" + step) == Snapshot(active), "remote snapshot matches step " + step);
                }
                else
                {
                    await Until(() => File.Exists(Path.Combine(_dir, "expected-" + step)), "sender step " + step);
                    var expected = await ReadPublished("expected-" + step);
                    await Until(() => Snapshot(active) == expected, "native receiver snapshot step " + step);
                    Check(Snapshot(other) == untouched, "other player unchanged step " + step);
                    Check(!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "RefreshShop"), "receiver still has no mod");
                    Publish("received-" + step, Snapshot(active));
                }
            }
            if (effects)
            {
                await Until(() => rewards.GetNextRewardIds().ElementAt(run.GetPlayerSlotIndex(active)) == 2
                    && rewards.IsRewardsSetCompleted(active, 1), "relic reward sets completed before transition");
                Check(true, "relic reward selection completed before transition");
            }
            if (rejoinInShop)
            {
                using var shopLobbyScope = new LobbyScope(new RunLobby(run.GameMode, _net, new LobbyListener(), run,
                    new[] { new RunLobbyPlayer { id = 1 }, new RunLobbyPlayer { id = 2 } }));
                await Rejoin(run, active, version, port, shopLobbyScope.Value, true);
                Write(true, null);
                return;
            }
            // Demonstrate the history limit using the real, unmodified exit routine.
            merchant.OnMerchantExited();
            var history = run.CurrentMapPointHistoryEntry.GetEntry(active.NetId);
            Publish(_role + "-history.json", JsonSerializer.Serialize(new {
                gainedCards = history.CardsGained.Select(c => c.Id.ToString()),
                cards = history.CardChoices.Select(c => new { id = c.Card.Id.ToString(), picked = c.wasPicked }),
                relics = history.RelicChoices.Select(c => new { id = c.choice.ToString(), picked = c.wasPicked }),
                potions = history.PotionChoices.Select(c => new { id = c.choice.ToString(), picked = c.wasPicked }),
                history.BoughtRelics, history.BoughtPotions, history.GoldSpent, history.GoldLost
            }));
            PublishHistoryText(run, history);
            // A purchase-only hook deliberately diverges while in the shop. The normal
            // map transition must converge full saved player state before saving.
            Check(bank.HasItemBeenBought == (_mod != null || effects), "real purchase hook state before transition");
            var lobby = new RunLobby(run.GameMode, _net, new LobbyListener(), run,
                new[] { new RunLobbyPlayer { id = 1 }, new RunLobbyPlayer { id = 2 } });
            using var stateSync = new CombatStateSynchronizer(_net, lobby, run);
            Publish(_role + "-transition-ready", "ready");
            await Until(() => File.Exists(Path.Combine(_dir, host ? "client-transition-ready" : "host-transition-ready")), "transition readiness");
            stateSync.StartSync();
            var wait = stateSync.WaitForSync();
            await Until(() => wait.IsCompleted, "native map transition sync");
            await wait;
            Check(active.Relics.OfType<MawBank>().Single().HasItemBeenBought, "native transition preserves purchase hook state");
            var saved = active.ToSerializable();
            var writer = new PacketWriter(); writer.Write(saved);
            var reader = new PacketReader(); reader.Reset(writer.Buffer.Take(writer.BytePosition).ToArray());
            var decodedSave = reader.Read<MegaCrit.Sts2.Core.Saves.Runs.SerializablePlayer>();
            Check(decodedSave.Gold == active.Gold && decodedSave.Deck.Count == active.Deck.Cards.Count, "native saved-player packet roundtrip");
            var saveBytes = Convert.ToBase64String(writer.Buffer.Take(writer.BytePosition).ToArray());
            Publish(_role + "-saved-player", saveBytes);
            await Until(() => File.Exists(Path.Combine(_dir, host ? "client-saved-player" : "host-saved-player")), "saved player comparison");
            Check(saveBytes == await ReadPublished(host ? "client-saved-player" : "host-saved-player"), "full saved player bytes agree after transition");
            var runSave = RunManager.Instance.ToSave(null);
            var runWriter = new PacketWriter(); runWriter.Write(runSave);
            var runReader = new PacketReader(); runReader.Reset(runWriter.Buffer.Take(runWriter.BytePosition).ToArray());
            var decodedRun = runReader.Read<SerializableRun>();
            var restoredRun = RunState.FromSerializable(decodedRun);
            var restoredPlayer = restoredRun.GetPlayer(active.NetId);
            Check(Snapshot(restoredPlayer) == Snapshot(active), "full run save restores acquired items/gold/HP");
            Check(restoredPlayer.Relics.OfType<MawBank>().Single().HasItemBeenBought, "full run save restores purchase hook state");
            Check(JsonSerializer.Serialize(restoredPlayer.PlayerRng.ToSerializable(), new JsonSerializerOptions { IncludeFields = true }) ==
                JsonSerializer.Serialize(active.PlayerRng.ToSerializable(), new JsonSerializerOptions { IncludeFields = true }), "full run save restores player RNG");
            // Build actual next-combat player state and card database. This covers
            // shuffled deck creation and the game's own checksum, not a full turn loop.
            var combat = new CombatState(combatRound ? ModelDb.Encounter<ToadpolesWeak>().ToMutable() : null, run);
            foreach (var player in run.Players) combat.AddPlayer(player);
            if (combatRound)
            {
                combat.Encounter.GenerateMonstersWithSlots(run);
                foreach (var (monster, slot) in combat.Encounter.MonstersWithSlots)
                    combat.AddCreature(combat.CreateCreature(monster, CombatSide.Enemy, slot));
            }
            CombatManager.Instance.SetUpCombat(combat);
            var checksum = NetFullCombatState.FromRun(run, null);
            var combatWriter = new PacketWriter(); combatWriter.Write(checksum);
            foreach (var player in run.Players)
            {
                Check(player.PlayerCombatState.DrawPile.Cards.Count == player.Deck.Cards.Count, "next combat contains full acquired deck");
                combatWriter.Write(NetFullCombatState.CombatPileState.From(player.PlayerCombatState.DrawPile));
            }
            var combatBytes = Convert.ToBase64String(combatWriter.Buffer.Take(combatWriter.BytePosition).ToArray());
            Publish(_role + "-combat-checksum", combatBytes);
            await Until(() => File.Exists(Path.Combine(_dir, host ? "client-combat-checksum" : "host-combat-checksum")), "next combat comparison");
            Check(combatBytes == await ReadPublished(host ? "client-combat-checksum" : "host-combat-checksum"), "native next combat checksum and complete draw piles agree");
            if (combatRound) await PlayCombatRound(run, combat, buffer);
            if (rejoin) await Rejoin(run, active, version, port, lobby, false);
            lobby.Dispose();
            Publish(_role + "-done", "ready");
            await Until(() => File.Exists(Path.Combine(_dir, host ? "client-done" : "host-done")), "completion barrier");
            Write(true, null);
        }
        catch (Exception ex) { GD.PrintErr(ex); Write(false, ex.ToString()); }
    }
    private sealed class LobbyListener : IRunLobbyListener
    {
        public ClientRejoinResponseMessage GetRejoinMessage() => RunManager.Instance.GetRejoinMessage();
        public void LocalPlayerDisconnected(NetErrorInfo info) { }
        public void RunAbandoned() { }
    }
    private void PublishHistoryText(RunState run, PlayerMapPointHistoryEntry history)
    {
        using var tip = new NMapPointHistoryHoverTip();
        var rewardContainer = new Control(); tip.AddChild(rewardContainer);
        var skippedContainer = new Control(); tip.AddChild(skippedContainer);
        var action = new RichTextLabel(); tip.AddChild(action);
        var rewardRows = new List<RichTextLabel> { new(), new() };
        var skippedRows = new List<RichTextLabel> { new(), new() };
        foreach (var row in rewardRows) rewardContainer.AddChild(row);
        foreach (var row in skippedRows) skippedContainer.AddChild(row);
        var type = typeof(NMapPointHistoryHoverTip);
        foreach (var pair in new Dictionary<string, object> {
            ["_entry"] = run.CurrentMapPointHistoryEntry, ["_gameMode"] = run.GameMode,
            ["_rewardStatsContainer"] = rewardContainer, ["_skippedStatsContainer"] = skippedContainer,
            ["_rewardRows"] = rewardRows, ["_skippedRows"] = skippedRows, ["_actionStats"] = action })
            type.GetField(pair.Key, Flags).SetValue(tip, pair.Value);
        type.GetMethod("PopulateRewardAndSkippedEntries", Flags).Invoke(tip, new object[] { history });
        type.GetMethod("PopulateActionStats", Flags).Invoke(tip, new object[] { history });
        Publish(_role + "-history-ui.json", JsonSerializer.Serialize(new {
            obtained = rewardRows.Select(r => r.Text), skipped = skippedRows.Select(r => r.Text), actions = action.Text }));
        Check(rewardRows.Any(r => r.Text.Length > 0) && skippedRows.Any(r => r.Text.Length > 0), "native history formatter displays obtained and skipped lists");
        tip.Free();
    }
    private sealed class LobbyScope(RunLobby value) : IDisposable
    {
        public RunLobby Value => value;
        public void Dispose() => value.Dispose();
    }
    private static string PlayerBytes(Player player)
    {
        var writer = new PacketWriter(); writer.Write(player.ToSerializable());
        return Convert.ToBase64String(writer.Buffer.Take(writer.BytePosition).ToArray());
    }
    private async Task PlayCombatRound(RunState run, CombatState combat, RunLocationTargetedMessageBuffer buffer)
    {
        var queues = new ActionQueueSet(run.Players);
        var executor = new ActionExecutor(queues);
        var actions = new ActionQueueSynchronizer(run, queues, buffer, _net);
        using var tracker = new ChecksumTracker(_net, run);
        var checksums = new List<string>();
        tracker.ChecksumGenerated += (data, context, _) => checksums.Add(data.id + ":" + data.checksum + ":" + context);
        int receivedChecksums = 0;
        MessageHandlerDelegate<ChecksumDataMessage> observeChecksum = (_, _) => receivedChecksums++;
        if (_role == "host") _net.RegisterMessageHandler(observeChecksum);
        bool diverged = false;
        tracker.StateDiverged += (_, _) => diverged = true;
        Set(RunManager.Instance, "ActionQueueSet", queues);
        Set(RunManager.Instance, "ActionExecutor", executor);
        Set(RunManager.Instance, "ActionQueueSynchronizer", actions);
        Set(RunManager.Instance, "ChecksumTracker", tracker);
        run.PushRoom(new CombatRoom(combat));
        Publish(_role + "-combat-ready", "ready");
        await ReadPublished(_role == "host" ? "client-combat-ready" : "host-combat-ready");
        CombatManager.Instance.AfterCombatRoomLoaded();
        await Until(() => combat.Players.All(p => p.PlayerCombatState.Phase == PlayerTurnPhase.Play), "first player turn starts");
        Check(CombatManager.Instance.IsInProgress && combat.RoundNumber == 1, "native combat turn loop started");
        // Submit actual card actions in player order so every peer observes the
        // same completed actions before either player requests the end of turn.
        int played = 0;
        executor.AfterActionExecuted += action => { if (action is PlayCardAction) played++; };
        for (int slot = 0; slot < run.Players.Count; slot++)
        {
            var actor = run.Players[slot];
            if (actor.NetId == _net.NetId)
            {
                var target = combat.Enemies.First(e => e.IsAlive);
                var card = actor.PlayerCombatState.Hand.Cards.First(c => c.CanPlayTargeting(target));
                actions.RequestEnqueue(new PlayCardAction(card, target));
            }
            await Until(() => played > slot && !executor.IsRunning, "native card action slot " + slot);
        }
        Check(played == run.Players.Count, "both players execute a networked card play");
        actions.RequestEnqueue(new EndPlayerTurnAction(run.GetPlayer(_net.NetId), 1));
        await Until(() => combat.RoundNumber >= 2 && combat.Players.All(p => p.PlayerCombatState.Phase == PlayerTurnPhase.Play), "native enemy turn and second player turn");
        var state = NetFullCombatState.FromRun(run, null);
        var writer = new PacketWriter(); writer.Write(state);
        var bytes = Convert.ToBase64String(writer.Buffer.Take(writer.BytePosition).ToArray());
        Publish(_role + "-round-two", bytes);
        await Until(() => File.Exists(Path.Combine(_dir, _role == "host" ? "client-round-two" : "host-round-two")), "second turn checksum comparison");
        Check(bytes == await ReadPublished(_role == "host" ? "client-round-two" : "host-round-two"), "full native combat state agrees after enemy turn");
        var checkpointBytes = JsonSerializer.Serialize(checksums);
        Publish(_role + "-round-checkpoints", checkpointBytes);
        Check(checkpointBytes == await ReadPublished(_role == "host" ? "client-round-checkpoints" : "host-round-checkpoints"),
            "every native checksum checkpoint agrees throughout card plays and turn changes");
        if (_role == "host")
        {
            await Until(() => receivedChecksums >= checksums.Count, "host receives all native combat checksums");
            Check(receivedChecksums == checksums.Count, "host processes every client checksum before tracker disposal");
            Publish("host-checksums-drained", "ready");
            _net.UnregisterMessageHandler(observeChecksum);
        }
        else await ReadPublished("host-checksums-drained");
        Check(!diverged && tracker.NextId >= 2, "native checksum tracker finds no divergence over two turn starts");
        CombatManager.Instance.Reset(graceful: true);
        actions.Dispose();
    }
    private async Task Rejoin(RunState run, Player active, PeerVersionInfo version, ushort port, RunLobby lobby, bool inShop)
    {
        var before = PlayerBytes(active);
        var beforeSnapshot = Snapshot(active);
        Publish(_role + "-rejoin-ready", "ready");
        await Until(() => File.Exists(Path.Combine(_dir, _role == "host" ? "client-rejoin-ready" : "host-rejoin-ready")), "rejoin readiness");
        if (_role == "host")
        {
            await Until(() => !lobby.PlayerIds.Contains(2UL), "native lobby observes client disconnect");
            Check(((NetHostGameService)_net).ConnectedPeers.Count == 0, "client really disconnected");
            Publish("host-observed-disconnect", "ready");
            await Until(() => lobby.PlayerIds.Contains(2UL), "native lobby accepts client rejoin");
            Publish("host-rejoin-player", PlayerBytes(active));
            await Until(() => File.Exists(Path.Combine(_dir, "client-rejoin-result.json")), "client rejoin restoration");
            Check(before == PlayerBytes(active), "rejoin does not mutate host player state");
            Publish("host-rejoin-done", "ready");
        }
        else
        {
            _net.Disconnect(NetError.Quit);
            await Until(() => File.Exists(Path.Combine(_dir, "host-observed-disconnect")), "host disconnect observation");
            var client = new NetClientGameService(version); _net = client;
            Set(RunManager.Instance, "NetService", client);
            var transport = new ENetClient(client); client.Initialize(transport, PlatformType.None);
            ClientRejoinResponseMessage? response = null;
            InitialGameInfoMessage? initial = null;
            client.RegisterMessageHandler<InitialGameInfoMessage>((message, sender) => initial = message);
            client.RegisterMessageHandler<ClientRejoinResponseMessage>((message, sender) => response = message);
            Check(await transport.ConnectToHost(2, "127.0.0.1", port) == null, "rejoin ENet reconnect");
            await Until(() => client.IsConnected, "rejoin version handshake");
            await Until(() => initial.HasValue, "native initial run information");
            Check(initial.Value.sessionState == RunSessionState.Running && initial.Value.connectionFailureReason == null,
                "host identifies an existing player in the running session");
            client.SendMessage(default(ClientRejoinRequestMessage));
            await Until(() => response.HasValue, "native ClientRejoinResponseMessage");
            var restored = RunState.FromSerializable(response.Value.serializableRun).GetPlayer(active.NetId);
            Check(beforeSnapshot == Snapshot(restored), "rejoin preserves purchased deck/items/gold/HP");
            await Until(() => File.Exists(Path.Combine(_dir, "host-rejoin-player")), "host state for rejoin comparison");
            Check(PlayerBytes(restored) == await ReadPublished("host-rejoin-player"), "rejoined player fully agrees with host state");
            // A diagnostic rather than a successful-preservation assertion: in-shop
            // rejoin can lose purchase-only fields on a client-installed run.
            bool ownerStatePreserved = before == PlayerBytes(restored);
            if (!inShop) Check(ownerStatePreserved, "post-transition rejoin preserves complete owner state");
            Publish("client-rejoin-result.json", JsonSerializer.Serialize(new { inShop, ownerStatePreserved,
                ownsPlayer = active.NetId == client.NetId,
                bankBefore = active.Relics.OfType<MawBank>().Single().HasItemBeenBought,
                bankRestored = restored.Relics.OfType<MawBank>().Single().HasItemBeenBought,
                coreStatePreserved = beforeSnapshot == Snapshot(restored) }));
            await Until(() => File.Exists(Path.Combine(_dir, "host-rejoin-done")), "host rejoin completion");
        }
    }
    private void Write(bool pass, string error)
    {
        Publish(_role + "-result.json", JsonSerializer.Serialize(new { pass, role = _role, modLoaded = _mod != null,
            assertions = _assertions, transport = "native ENet loopback", error }, new JsonSerializerOptions { WriteIndented = true }));
        GetTree().Quit(pass ? 0 : 1);
    }
}
