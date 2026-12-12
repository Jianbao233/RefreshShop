using Godot;
using HarmonyLib;
using System;
using System.Reflection;

namespace RefreshShop;

public static class RefreshShopMod
{
    public const string ModId = "RefreshShop";

    private static bool _initialized;
    private static bool _patched;

    // The version loader owns initialization; the game only sees the loader assembly.
    public static void Initialize()
    {
        if (_patched) return;
        new Harmony(ModId).PatchAll(typeof(RefreshShopMod).Assembly);
        _patched = true;
        EnsureInitialized();
    }

    internal static void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;
        RefreshShopConfig.Initialize();
        GD.Print("[RefreshShop] Initialized (version loader, local refresh protocol).");
    }
}
