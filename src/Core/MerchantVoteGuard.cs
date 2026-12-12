using System;
using System.Reflection;
using System.Threading.Tasks;

namespace RefreshShop;

// v0.115 starts moving before IsChangingRooms becomes true. Use the game's
// withdrawal acknowledgement and keep its hold through async reward selection.
internal static class MerchantVoteGuard
{
    private sealed class NoVoteRequired : IDisposable
    {
        public void Dispose() { }
    }

    private static readonly IDisposable NoVote = new NoVoteRequired();
    private static readonly MethodInfo Hold = GameApi.Find("MegaCrit.Sts2.Core.Multiplayer.Game.MapSelectionSynchronizer")
        ?.GetMethod("HoldLocalVote", Type.EmptyTypes);

    internal static bool IsLeaving(object manager)
    {
        if (Hold == null) return false;
        var merchant = GameApi.Get(manager, "MerchantSynchronizer");
        return merchant != null && (bool)GameApi.Read(merchant, "_isLocalPlayerLeaving");
    }

    // A null result means the party moved first. Never interpret a failed
    // withdrawal as an older game without the protocol.
    internal static async Task<IDisposable> AcquireAsync(object net)
    {
        var manager = GameApi.RunManager;
        if (Hold == null || (bool)GameApi.Get(manager, "IsSingleplayerOrFakeMultiplayer")) return NoVote;
        var map = GameApi.Get(manager, "MapSelectionSynchronizer");
        if (map == null || IsLeaving(manager)) return null;
        var hold = await (Task<IDisposable>)Hold.Invoke(map, null);
        if (hold == null) return null;
        bool keep = false;
        try
        {
            // A queued withdrawal may complete after a disconnect or room change.
            keep = ReferenceEquals(net, GameApi.Get(manager, "NetService")) && (bool)GameApi.Get(net, "IsConnected")
                && ReferenceEquals(map, GameApi.Get(manager, "MapSelectionSynchronizer"))
                && !IsLeaving(manager) && GameApi.CanUseMerchantResults;
            return keep ? hold : null;
        }
        finally
        {
            if (!keep) hold.Dispose();
        }
    }
}
