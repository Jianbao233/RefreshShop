using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

public partial class NativePeer
{
    private MerchantSynchronizer CreateMerchant(RunState run, RunLocationTargetedMessageBuffer buffer, bool testVotes)
    {
        // The 0.113/0.114 constructor takes three arguments. 0.115 also takes
        // a vote synchronizer and an optional lobby for disconnect handling.
        if (typeof(MapSelectionSynchronizer).GetMethod("HoldLocalVote") == null)
        {
            if (testVotes) throw new NotSupportedException("Vote protection requires the 0.115 map vote API.");
            return (MerchantSynchronizer)Activator.CreateInstance(typeof(MerchantSynchronizer), _net, run, buffer);
        }

        ActionQueueSynchronizer actions = null;
        if (testVotes)
        {
            var queues = new ActionQueueSet(run.Players);
            actions = new ActionQueueSynchronizer(run, queues, buffer, _net);
            Set(RunManager.Instance, "ActionQueueSet", queues);
            Set(RunManager.Instance, "ActionExecutor", new ActionExecutor(queues));
            Set(RunManager.Instance, "ActionQueueSynchronizer", actions);
        }
        var votes = new MapSelectionSynchronizer(_net, actions, run);
        Set(RunManager.Instance, "MapSelectionSynchronizer", votes);
        return (MerchantSynchronizer)Activator.CreateInstance(typeof(MerchantSynchronizer), _net, run, buffer, votes, null);
    }

    private async Task TestVoteProtection(MerchantSynchronizer merchant, MerchantInventory inventory, Player buyer, Player teammate)
    {
        var votes = RunManager.Instance.MapSelectionSynchronizer;
        var executor = RunManager.Instance.ActionExecutor;
        var coord = new MapCoord(1, 1);
        bool local = _mod != null;
        int voteActions = 0;
        executor.AfterActionExecuted += action => { if (action is VoteForMapCoordAction) voteActions++; };
        // Let the native move action run up to the fade, before EnterMapCoord
        // sets IsChangingRooms. The two test processes exit at this boundary.
        var travel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool fading = false;
        RunManager.Instance.TestFadeOut += () => { fading = true; return travel.Task; };
        async Task Barrier(string stage)
        {
            Publish(_role + "-" + stage, "ready");
            await ReadPublished((_role == "host" ? "client-" : "host-") + stage);
        }
        async Task CheckVotes(int count, bool buyerVoted, bool teammateVoted)
        {
            // Wait for actual ENet actions, not the local client's predicted vote.
            await Until(() => voteActions >= count && (!executor.IsRunning || fading), "vote action " + count);
            Check(voteActions == count && votes.GetVote(buyer).HasValue == buyerVoted
                && votes.GetVote(teammate).HasValue == teammateVoted && !fading, "votes before travel " + count);
            await Barrier("vote-" + count);
        }
        Task<bool> Refresh() => (Task<bool>)ModCall("ShopRefreshService", "RefreshAsync", inventory);
        int Remaining() => (int)_mod.GetType("RefreshShop.RefreshCounter").GetProperty("RemainingUses", Flags).GetValue(null);

        var otherBefore = Snapshot(teammate);
        await Barrier("votes-ready");
        if (local) votes.OnLocalPlayerVotedFor(coord);
        await CheckVotes(1, true, false);
        if (local)
        {
            Check(await Refresh(), "paid refresh after voting");
            Check(!votes.GetVote(buyer).HasValue && Remaining() == 19, "refresh withdraws vote and costs one use");
        }
        await Until(() => buyer.Gold == 1975, "both peers see one refresh payment");
        await CheckVotes(2, false, false);

        // Pin one slot to Orrery so the buyer is guaranteed to stay in a real
        // five-card reward selection until the other player votes.
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var autoSelect = RewardsSet.testSelector;
        RewardsSet.testSelector = async set =>
        {
            Publish("rewards-pending", set.Rewards.Count.ToString());
            await release.Task;
            await autoSelect(set);
        };
        if (local) votes.OnLocalPlayerVotedFor(coord);
        await CheckVotes(3, true, false);
        Task<bool> purchase = null;
        int initialCards = buyer.Deck.Cards.Count;
        if (local)
        {
            var item = inventory.RelicEntries[2];
            Set(item, "Model", ModelDb.Relic<Orrery>().ToMutable());
            item.CalcCost();
            purchase = merchant.PurchaseLocalEntry(item);
        }
        Check(await ReadPublished("rewards-pending") == "5", "all five Orrery choices pending");
        await Until(() => buyer.Relics.OfType<Orrery>().Any(), "Orrery acquisition reached both peers");
        await CheckVotes(4, false, false);
        if (local)
        {
            votes.OnLocalPlayerVotedFor(coord);
            Check(!votes.GetVote(buyer).HasValue && !purchase.IsCompleted, "re-vote ignored during selection");
        }
        await Barrier("re-vote-checked");
        if (!local) votes.OnLocalPlayerVotedFor(coord);
        await CheckVotes(5, false, true);
        if (local)
        {
            Check(!purchase.IsCompleted, "teammate vote precedes completion");
            release.SetResult(true);
            Check(await purchase && buyer.Deck.Cards.Count == initialCards + 5, "five rewards chosen before completion");
            Publish("purchase-complete", Snapshot(buyer));
        }
        string expected = await ReadPublished("purchase-complete");
        await Until(() => Snapshot(buyer) == expected, "both peers agree on rewards and gold");
        await Barrier("rewards-applied");

        if (local) votes.OnLocalPlayerVotedFor(coord);
        await Until(() => fading && executor.CurrentlyRunningAction is MoveToMapCoordAction, "re-vote starts native travel");
        Check(voteActions == 6 && !RunManager.Instance.IsChangingRooms, "travel started before room change");
        await Barrier("fading");
        if (local)
        {
            string before = Stock(inventory);
            var potion = inventory.PotionEntries[0];
            Check(potion.IsStocked && potion.EnoughGold && buyer.Potions.Count() < buyer.MaxPotionCount, "potion is affordable and space available");
            Check(!await merchant.PurchaseLocalEntry(potion), "no purchase during map travel");
            Check(!await Refresh(), "no refresh during map travel");
            Check(Stock(inventory) == before && Remaining() == 19, "no stock or refresh count change");
        }
        await Barrier("blocked");
        Check(Snapshot(buyer) == expected && Snapshot(teammate) == otherBefore, "no extra payment or item on either peer");
        Check(local || !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name is "RefreshShop" or "RefreshShop.Impl"),
            "peer remains unmodded throughout vote test");
        await Barrier("votes-complete");
    }
}
