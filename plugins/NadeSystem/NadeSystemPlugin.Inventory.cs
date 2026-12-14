using System;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Utils;

namespace NadeSystem;

public partial class NadeSystemPlugin
{
    private bool _matchInventory;
    private bool _competitiveMatch;

    private void ReadInventoryRules()
    {
        bool classic = ConVar<int>.Find("game_type")?.Value == 0;
        _competitiveMatch = classic && ConVar<int>.Find("game_mode")?.Value == 1;
        _matchInventory = classic
            || ConVar<bool>.Find("bot_allow_grenades")?.Value == true;
    }

    private static CBasePlayerWeapon? HeldGrenade(CCSPlayerController bot, string kind)
    {
        if (!bot.IsValid || !bot.IsBot || !bot.PawnIsAlive || bot.HasBeenControlledByPlayerThisRound) return null;
        var pawn = bot.PlayerPawn.Value;
        var services = pawn?.WeaponServices;
        if (pawn == null || services == null) return null;
        foreach (var handle in services.MyWeapons)
        {
            var w = handle.Value;
            if (w == null || !w.IsValid || w.OwnerEntity.Raw != pawn.EntityHandle.Raw) continue;
            bool matches = kind switch
            {
                "flash" => w.DesignerName == "weapon_flashbang",
                "smoke" => w.DesignerName == "weapon_smokegrenade",
                "he" => w.DesignerName == "weapon_hegrenade",
                "molotov" or "incgrenade" => w.DesignerName is "weapon_molotov" or "weapon_incgrenade",
                _ => false
            };
            if (!matches) continue;
            var grenade = w.As<CBaseCSGrenade>();
            var data = w.As<CCSWeaponBase>().VData;
            if (data == null) continue;
            int index = data.PrimaryAmmoType;
            if (!grenade.PinPulled && grenade.ThrowTime <= 0 && (uint)index < services.Ammo.Length && services.Ammo[index] > 0)
                return w;
        }
        return null;
    }

    // The engine charges for the native purchase. Only a successful replay uses a unit.
    private static bool UseInventoryGrenade(CCSPlayerController bot, string kind, CBasePlayerWeapon? expected)
    {
        var w = HeldGrenade(bot, kind);
        if (w == null || expected == null || !expected.IsValid || w.EntityHandle.Raw != expected.EntityHandle.Raw) return false;
        var pawn = bot.PlayerPawn.Value!;
        var services = pawn.WeaponServices!;
        int index = w.As<CCSWeaponBase>().VData!.PrimaryAmmoType;
        ushort remaining = (ushort)(services.Ammo[index] - 1);
        // Inventory handles may linger until the next engine tick.
        services.Ammo[index] = remaining;
        if (remaining == 0)
        {
            uint handle = w.EntityHandle.Raw;
            pawn.RemovePlayerItem(w);
            var detached = new CHandle<CBasePlayerWeapon>(handle).Value;
            if (detached is { IsValid: true }) detached.Remove();
        }
        Utilities.SetStateChanged(pawn, "CBasePlayerPawn", "m_pWeaponServices");
        return true;
    }

    private bool ConfirmProjectile(CCSPlayerController bot, string kind, CBasePlayerWeapon? expected, CBaseEntity projectile)
    {
        string? itemName = expected?.DesignerName;
        if (_matchInventory && !UseInventoryGrenade(bot, kind, expected))
        {
            if (projectile.IsValid) projectile.Remove();
            return false;
        }
        AnnounceGrenadeThrow(bot, kind, itemName);
        return true;
    }

    private bool AuthorizeThrow(CCSPlayerController bot, string kind)
    {
        if (_matchInventory) return HeldGrenade(bot, kind) != null;
        var money = bot.InGameMoneyServices;
        bool isCT = bot.TeamNum == (int)CsTeam.CounterTerrorist;
        uint index = bot.Index;
        if (money == null || !(isCT ? CostCT : CostT).TryGetValue(kind, out int cost)
            || money.Account < cost || !HasLockedNadeMoney(index, cost)) return false;
        _roundSpendPerBot.TryGetValue(index, out int spent);
        // Keep the existing round allowance in modes that have no native shopping.
        if (spent + cost > GetRoundSpendCap(isCT, _poorBots.Contains(index))) return false;
        money.Account -= cost;
        Utilities.SetStateChanged(bot, "CCSPlayerController", "m_pInGameMoneyServices");
        _roundSpendPerBot[index] = spent + cost;
        SpendLockedNadeMoney(index, cost);
        return true;
    }
}
