using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using RefreshShop;

public partial class Runner
{
    // Older builds construct MerchantSynchronizer without a map synchronizer.
    // These tests never vote. The two-process tests supply the real action queue.
    private static object InstallMapVotes(TestNet net, RunState run)
    {
        var type = GameApi.Find("MegaCrit.Sts2.Core.Multiplayer.Game.MapSelectionSynchronizer");
        if (type?.GetMethod("HoldLocalVote", Type.EmptyTypes) == null) return null;
        var map = Activator.CreateInstance(type, net, null, run);
        GameApi.Set(RunManager.Instance, "MapSelectionSynchronizer", map);
        return map;
    }

    private void CheckVoteHold(object map, bool expected)
    {
        if (map != null)
            Check((int)GameApi.Read(map, "_localVoteHolds") == (expected ? 1 : 0), "native vote hold lifetime");
    }

    private async Task PurchaseBoundaries()
    {
        var player = Player.CreateForNewRun<Ironclad>(UnlockState.all, 11);
        var run = RunState.CreateForTest(new[] { player }, seed: "PURCHASEBOUNDARIES");
        LocalContext.NetId = 11;
        var net = new TestNet { NetId = 11, Type = NetGameType.Host };
        var manager = RunManager.Instance;
        GameApi.Set(manager, "State", run);
        GameApi.Set(manager, "AscensionManager", CreateAscension(run));
        GameApi.Set(manager, "NetService", net);
        using var sync = new RewardSynchronizer(new RunLocationTargetedMessageBuffer(net), net, run, 11);
        GameApi.Set(manager, "RewardSynchronizer", sync);
        RefreshShopConfig.SetCostFromRitsuLib(0);
        RefreshShopConfig.SetMaxUsesFromRitsuLib(0);
        var inventory = MerchantInventory.CreateForNormalMerchant(player);
        player.Gold = 2000;
        var h = new Harmony("RefreshShop.Tests.Purchases");
        h.PatchAll(typeof(GameApi).Assembly);
        try
        {
            var map = InstallMapVotes(net, run);
            var buffer = new RunLocationTargetedMessageBuffer(net);
            using var merchant = (IDisposable)Activator.CreateInstance(GameApi.Type("Multiplayer.Game.MerchantSynchronizer"),
                map == null ? new object[] { net, run, buffer } : new object[] { net, run, buffer, map, null });
            GameApi.Set(manager, "MerchantSynchronizer", merchant);
            GameApi.Call(merchant, "OnMerchantEntered", (object)null);
            var untouched = GameApi.Call(merchant, "GetInventoryFor", player);
            var nativeCard = GameApi.Items(GameApi.Get(untouched, "CharacterCardEntries"))[0];
            Check(await (Task<bool>)GameApi.Call(merchant, "PurchaseLocalEntry", nativeCard), "unrefreshed inventory uses native purchase endpoint");
            Check(net.Sent.Count == 1 && net.Sent[0].GetType().Name == "MerchantEntryPurchasedMessage", "unrefreshed purchase retains native entry message");
            net.Sent.Clear(); player.Gold = 2000;
            if (map != null)
            {
                GameApi.Call(merchant, "BeforeLocalMerchantExited");
                var count = net.Sent.Count;
                Check(!await ShopRefreshService.RefreshAsync(inventory) && !await Purchase(inventory, inventory.CharacterCardEntries[0]),
                    "leaving merchant refuses both operations");
                Check(player.Gold == 2000 && net.Sent.Count == count, "exit does not charge or send results");
                GameApi.Call(merchant, "SetMerchantInventory", player, inventory);
                net.Sent.Clear();
            }
            Check(await ShopRefreshService.RefreshAsync(inventory), "bridge inventory refreshed");
            var blitz = GameApi.Call(typeof(MerchantInventory), "CreateForBlitzMerchant", player);
            RefreshCounter.Bind(blitz);
            var blitzUses = RefreshCounter.RemainingUses;
            var blitzGold = player.Gold;
            var blitzMessages = net.Sent.Count;
            Check(!await ShopRefreshService.RefreshAsync(blitz), "Blitz services reject ordinary item refresh");
            Check(player.Gold == blitzGold && net.Sent.Count == blitzMessages && RefreshCounter.RemainingUses == blitzUses,
                "unsupported Blitz refresh cannot charge gold, consume a use or send a message");
            var card = inventory.CharacterCardEntries[0];
            var before = Items(inventory);
            var messages = net.Sent.Count;
            GameApi.Call(inventory, "TryBeginPurchase");
            try
            {
                Check(!await ShopRefreshService.RefreshAsync(inventory) && !await Purchase(inventory, card), "purchase lock excludes refresh and purchase");
                Check(Items(inventory) == before && player.Gold == 2000 && net.Sent.Count == messages, "locked operations have no effects");
            }
            finally { GameApi.Call(inventory, "EndPurchase"); }

            GameApi.Set(manager, "IsChangingRooms", true);
            try
            {
                Check(!await ShopRefreshService.RefreshAsync(inventory) && !await Purchase(inventory, card), "room transition rejects mutations before sync");
                Check(Items(inventory) == before && player.Gold == 2000 && net.Sent.Count == messages, "transition guard preserves stock/gold/messages");
            }
            finally { GameApi.Set(manager, "IsChangingRooms", false); }
            net.IsConnected = false;
            Check(!await Purchase(inventory, card) && Items(inventory) == before && player.Gold == 2000, "disconnected purchase changes nothing");
            net.IsConnected = true;

            PurchaseStatus? failure = null;
            card.PurchaseFailed += status => failure = status;
            player.Gold = 0;
            Check(!await Purchase(inventory, card) && failure == PurchaseStatus.FailureGold, "insufficient gold retains native failure event");
            Check(Items(inventory) == before && net.Sent.Count == messages, "failed purchase sends no result");
            player.Gold = 2000;
            while (player.Potions.Count() < player.MaxPotionCount)
                await PotionCmd.TryToProcure(ModelDb.Potion<FlexPotion>().ToMutable(), player);
            var potion = inventory.PotionEntries[0];
            potion.PurchaseFailed += status => failure = status;
            Check(!await Purchase(inventory, potion) && failure == PurchaseStatus.FailureSpace, "full potion slots retain native failure event");
            Check(potion.IsStocked && player.Gold == 2000 && net.Sent.Count == messages, "full potion slots preserve stock/gold/messages");

            _paymentGate = new TaskCompletionSource();
            var delayed = new Harmony("RefreshShop.Tests.PurchaseDelay");
            delayed.Patch(typeof(PlayerCmd).GetMethod("LoseGold"), prefix: new HarmonyMethod(typeof(Runner).GetMethod(nameof(DelayPayment), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)));
            try
            {
                var pending = Purchase(inventory, card);
                Check(!pending.IsCompleted && !await Purchase(inventory, card) && !await ShopRefreshService.RefreshAsync(inventory), "in-flight purchase excludes repeat purchase and refresh");
                CheckVoteHold(map, true);
                _paymentGate.SetResult();
                Check(await pending && net.Sent.Count == messages + 2, "pending purchase sends exactly one cost and item");
                CheckVoteHold(map, false);
            }
            finally { delayed.UnpatchAll(delayed.Id); }
            Check(!card.IsStocked, "native purchase empties card slot");
            messages = net.Sent.Count;
            Check(!await Purchase(inventory, card) && failure == PurchaseStatus.FailureOutOfStock, "out-of-stock purchase retains native failure event");
            Check(net.Sent.Count == messages, "empty slot sends no duplicate reward");

            var freeCard = inventory.CharacterCardEntries[1];
            GameApi.Write(freeCard, "_cost", 0);
            var goldBeforeFree = player.Gold;
            Check(await Purchase(inventory, freeCard), "free purchase succeeds");
            Check(player.Gold == goldBeforeFree && net.Sent.Count == messages + 1 && net.Sent.Last() is RewardObtainedMessage,
                "free purchase sends item without a zero-gold loss event");

            // Failure before either result and after the cost has been sent are both
            // ambiguous: keep native effects, block retries, and release the native lock.
            foreach (int successfulSends in new[] { 0, 1 })
            {
                inventory = MerchantInventory.CreateForNormalMerchant(player);
                Check(await ShopRefreshService.RefreshAsync(inventory), "fault scenario refreshed");
                card = inventory.CharacterCardEntries[0];
                messages = net.Sent.Count;
                net.FailAfterMessages = messages + successfulSends;
                bool failed = false;
                try { await Purchase(inventory, card); }
                catch { failed = true; }
                Check(failed && !ShopRefreshService.IsAvailable(inventory), "purchase send failure blocks inventory");
                CheckVoteHold(map, false);
                var gold = player.Gold;
                var count = player.Deck.Cards.Count;
                Check(!await Purchase(inventory, card) && !await ShopRefreshService.RefreshAsync(inventory), "ambiguous purchase cannot retry or refresh");
                Check(player.Gold == gold && player.Deck.Cards.Count == count && net.Sent.Count == messages + successfulSends, "blocked retry cannot double-charge or grant");
                Check((bool)GameApi.Call(inventory, "TryBeginPurchase"), "native purchase lock released after fault");
                GameApi.Call(inventory, "EndPurchase");
                net.FailAfterMessages = int.MaxValue;
            }
            Check(net.Sent.All(m => m is GoldLostMessage || m is RewardObtainedMessage), "adapted purchase emits only native result messages");
            _passed.Add("new merchant boundaries: concurrent/transition/disconnected/full slots/native failure events/partial send");
        }
        finally
        {
            GameApi.Set(manager, "MerchantSynchronizer", null);
            h.UnpatchAll(h.Id);
        }
    }
}
