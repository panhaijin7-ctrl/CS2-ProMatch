using Microsoft.Extensions.Logging;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Utils;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Timers;
using System.Collections.Generic;
using System.Linq;

namespace BotBuyPatch;

public sealed partial class BotBuyPatch : BasePlugin
{
    public override string ModuleName        => "BotBuyPatch";
    public override string ModuleVersion     => "1.0.16-local.5";
    public override string ModuleAuthor      => "ed0ard & XBribo";
    public override string ModuleDescription => "Enable bots to take more buy options";

    private int purchaseRound;
    private void ObserveRounds() {
        RegisterListener<Listeners.OnMapEnd>(ClearAccounts);
        RegisterListener<Listeners.OnClientDisconnect>(EndSlotPlan);
        RegisterEventHandler<EventRoundPrestart>((_,_)=>{ClearAccounts();return HookResult.Continue;});
    }
    private void ClearAccounts() {
        EndProPlans();
        budgets.Clear();
        purchaseRound++;
        purchasedRound=-1;
    }
    private static string? RosterRole(CCSPlayerController p)
    {
        return AppDomain.CurrentDomain.GetAssemblies().Where(a=>a.GetName().Name=="ProTeams")
            .Select(a=>a.GetType("ProTeams.ProTeamsPlugin")?.GetMethod("RoleForSlot")?
                .CreateDelegate<Func<int,string?>>()(p.Slot)).FirstOrDefault(role=>role!=null);
    }
    private static bool ReserveAwpBudget(CCSPlayerController p,int cost) =>
        p.IsBot && !p.HasBeenControlledByPlayerThisRound && p.InGameMoneyServices?.Account is int cash &&
        cash>=4750 && cash-cost<4750 && AppDomain.CurrentDomain.GetAssemblies()
            .Where(a=>a.GetName().Name=="ProTeams")
            .Any(a=>a.GetType("ProTeams.ProTeamsPlugin")?.GetMethod("ReserveAwpCashForSlot")?
                .CreateDelegate<Func<int,bool>>()(p.Slot)==true);
//----------------------------------------------------------------------------------------------
    [GameEventHandler]
    public HookResult OnItemPurchase(EventItemPurchase @event, GameEventInfo info)
    {
        var player = @event.Userid;
        string weaponName = @event.Weapon.StartsWith("weapon_")
            ? @event.Weapon : "weapon_" + @event.Weapon;
        if (player == null || !player.IsValid || !player.IsBot ||
            player.SteamID == 0 || CoreConfig.FollowCS2ServerGuidelines)
            return HookResult.Continue;

        var weapons = player.PlayerPawn.Value?.WeaponServices?.MyWeapons;
        if (weapons == null) return HookResult.Continue;

        foreach (var handle in weapons)
        {
            var weapon = handle.Value;
            if (weapon == null || !weapon.IsValid || weapon.DesignerName != weaponName) continue;

            var csWeapon = weapon.As<CCSWeaponBase>();
            // Do not claim a previously owned weapon when handling native purchases.
            if (csWeapon.PrevOwner.IsValid || csWeapon.OriginalOwnerXuidLow != 0 ||
                csWeapon.OriginalOwnerXuidHigh != 0) continue;

            SetWeaponOriginalOwner(csWeapon, player);
        }
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnRoundEnd(EventRoundEnd @event, GameEventInfo info)
    {
        EndProPlans();
        RecordWin(@event.Winner);
        SchedulePostRoundScavenge();

        return HookResult.Continue;
    }
//----------------------------------------------------------------------------------------------
    [GameEventHandler]
    public HookResult OnRoundStart(EventRoundStart @event, GameEventInfo info)
    {
        // Don't Buy on Aim_Rush or Rush_001
        if (Server.MapName == "aim_rush" || Server.MapName == "rush_001") return HookResult.Continue;

        List<CCSPlayerController> allPlayers = new();
        List<CCSPlayerController> allCT = new();
        List<CCSPlayerController> ctBots = new();
        List<CCSPlayerController> tBots = new();

        foreach (var player in Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller"))
        {
            if (!player.IsValid) continue;
            allPlayers.Add(player);

            if (player.Team == CsTeam.CounterTerrorist)
            {
                allCT.Add(player);
                if (player.IsBot) ctBots.Add(player);
            }
            else if (player.Team == CsTeam.Terrorist)
            {
                if (player.IsBot) tBots.Add(player);
            }
        }
        int economyRound=purchaseRound;
        var match=GiftRules();
        if(match!=null)EstablishBudget(allPlayers,match);
        ConVar<string>? botLoadout = ConVar<string>.Find("bot_loadout");
        if (botLoadout != null && !string.IsNullOrEmpty(botLoadout.Value))
        {
            return HookResult.Continue;
        }
        if(match!=null)SetProPlans(allPlayers,match);
        // Preserve the spawned sidearm through the team introduction. Stock
        // pistols are often not available for a swap in the round_start callback.
        // Coordinated Team Economy Sync (Force Buy / Eco Discipline)
        AddTimer(0.45f, () =>
        {
            if (economyRound!=purchaseRound || IsFirstRoundOfHalf() ||
                GiftRules() is not {FreezePeriod:true,WarmupPeriod:false})return;
            ApplyTeamEconomy(ctBots,true);
            ApplyTeamEconomy(tBots,false);
        });
        // Keep saved and picked-up items intact. The previous random sell/buy
        // callbacks competed with receipt-backed purchases and roster trades.
        // Pro CT Defuser discipline: max 1 kit on pistol round, save $400 for smoke/flash if team already has >=2 kits and bot is tight on cash.
        AddTimer(2.2f, () =>
        {
            if(economyRound!=purchaseRound || GiftRules() is not {WarmupPeriod:false,FreezePeriod:true} now)return;
            bool pistol=now.TotalRoundsPlayed==0 || now.TotalRoundsPlayed==(ConVar<int>.Find("mp_maxrounds")?.Value??24)/2 &&
                (ConVar<bool>.Find("mp_halftime")?.Value??true);
            int existingKits = allCT.Count(c =>
                c.IsValid && c.PlayerPawn.Value?.ItemServices is { Handle: not 0 } svc &&
                new CCSPlayer_ItemServices(svc.Handle).HasDefuser);

            foreach (var p in allCT.OrderByDescending(c => RosterRole(c) == "support").ThenByDescending(c => c.InGameMoneyServices?.Account ?? 0))
            {
                if (!p.IsValid || !p.IsBot || p.InGameMoneyServices == null) continue;
                if(!GiftPlayer(p)||p.HasBeenControlledByPlayerThisRound||p.PlayerPawn.Value?.InBuyZone!=true ||
                    ReceiptFor(p,now.TotalRoundsPlayed) is not {} entry || entry.Kind=="save")continue;
                int cash = p.InGameMoneyServices.Account-entry.Reserve;
                if (cash < 400) continue;

                if (pistol)
                {
                    if (existingKits >= 1 || cash < 700) continue;
                }
                else
                {
                    if (entry.Start<2800 && HeldPrimary(p)==null)continue;
                    // If team already has 2+ kits and this bot has < $1100 left, save the $400 for Smoke + Flash!
                    if (existingKits >= 2 && cash < 1100) continue;
                }

                var pawn = p.PlayerPawn.Value;
                if (pawn == null || !pawn.IsValid || pawn.ItemServices == null || pawn.ItemServices.Handle == nint.Zero)
                    continue;

                var itemServices = new CCSPlayer_ItemServices(pawn.ItemServices.Handle);
                if (itemServices.HasDefuser) continue;

                if (Buy(p, "item_defuser")) existingKits++;
            }
        });
        // After the introduction the engine finally accepts buys. Coordinate
        // the pistol roles once, including when a match begins on a fresh map.
        if(budgets.Values.Any(v=>v.Kind=="pistol")) {
            void PistolShop() {
                if(economyRound!=purchaseRound || GiftRules() is not
                    {WarmupPeriod:false,FreezePeriod:true,BuyTimeEnded:false} current)return;
                if(current.TeamIntroPeriod || !allPlayers.Any(p=>GiftPlayer(p) && p.IsBot && p.PlayerPawn.Value!.InBuyZone)){
                    AddTimer(.24f,PistolShop,TimerFlags.STOP_ON_MAPCHANGE);
                    return;
                }
                PistolPlan(allPlayers,current);
            }
            AddTimer(.32f,PistolShop,TimerFlags.STOP_ON_MAPCHANGE);
        }
        ScheduleRifleGifts(allPlayers);
        // Gear stays with its buyer. Support a teammate by dropping a paid item,
        // never transfer armor or debit an unrelated player.
        AddTimer(2.05f,()=>CoverMissingBuys(allPlayers,economyRound),TimerFlags.STOP_ON_MAPCHANGE);
        AddTimer(2.15f,()=>OwnArmor(allPlayers,economyRound),TimerFlags.STOP_ON_MAPCHANGE);
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnRoundFreezeEnd(EventRoundFreezeEnd @event, GameEventInfo info)
    {
        ConVar<string>? botLoadout = ConVar<string>.Find("bot_loadout");
        if (botLoadout != null && !string.IsNullOrEmpty(botLoadout.Value))
        {
            return HookResult.Continue;
        }

        // The AI has finished its purchases. This cvar prepares the next freeze.
        if(GiftRules() is {WarmupPeriod:false} game && ConVar<float>.Find("bot_eco_limit") is {} eco) {
            int limit=FinalBuy(game,1)?0:2800;
            if(eco.Value!=limit)Server.ExecuteCommand("bot_eco_limit "+limit);
        }
        return HookResult.Continue;
    }

    private static void SetWeaponOriginalOwner(CCSWeaponBase weapon, CCSPlayerController owner)
    {
        ulong ownerId = owner.SteamID;
        if (ownerId == 0 || CoreConfig.FollowCS2ServerGuidelines) return;

        weapon.OriginalOwnerXuidLow = (uint)ownerId;
        weapon.OriginalOwnerXuidHigh = (uint)(ownerId >> 32);
        Utilities.SetStateChanged(weapon, "CEconEntity", "m_OriginalOwnerXuidLow");
        Utilities.SetStateChanged(weapon, "CEconEntity", "m_OriginalOwnerXuidHigh");
    }

    private static int Cost(string name,bool ct,int armor,bool helmet) => name switch {
        "item_kevlar" when armor<100=>650,
        "item_assaultsuit" when !helmet || armor<100=>helmet?650:armor>=100?350:1000,
        "item_defuser" when ct=>400,
        "weapon_galilar" when !ct=>1800,
        "weapon_famas" when ct=>1950,
        "weapon_mp9" when ct=>1250,
        "weapon_mac10" when !ct=>1050,
        "weapon_p250"=>300,
        "weapon_deagle"=>700,
        "weapon_tec9" when !ct=>500,
        "weapon_fiveseven" when ct=>500,
        _=>-1
    };
    private bool MayBuy(CCSPlayerController p,out Allocation entry) {
        entry=null!;
        if(!GiftPlayer(p) || !p.IsBot || p.HasBeenControlledByPlayerThisRound || p.PlayerPawn.Value!.InBuyZone==false ||
            GiftRules() is not {TeamIntroPeriod:false,BuyTimeEnded:false,FreezePeriod:true,WarmupPeriod:false} rules ||
            (p.TeamNum==2?rules.TCantBuy:rules.CTCantBuy) ||
            ReceiptFor(p,rules.TotalRoundsPlayed) is not {} b)return false;
        entry=b;return true;
    }
    private bool Buy(CCSPlayerController player,string itemName) {
        if(!MayBuy(player,out var entry))return false;
        var pawn=player.PlayerPawn.Value!;
        var services=pawn.ItemServices!.As<CCSPlayer_ItemServices>();
        int oldArmor=pawn.ArmorValue;
        bool helmet=services.HasHelmet;
        int price=Cost(itemName,player.TeamNum==3,oldArmor,helmet);
        if(price<0 || Balance(player)-entry.Reserve<price || ReserveAwpBudget(player,price))return false;
        if(itemName.StartsWith("weapon_")) {
            bool primary=itemName is "weapon_galilar" or "weapon_famas" or "weapon_mp9" or "weapon_mac10";
            if(primary && HeldPrimary(player)!=null)return false;
            var weapon=player.GiveNamedItem<CCSWeaponBase>(itemName);
            if(weapon==null || !weapon.IsValid)return false;
            if(weapon.OwnerEntity.Raw!=pawn.EntityHandle.Raw) {
                if(!weapon.OwnerEntity.IsValid)weapon.Remove();
                return false;
            }
            int listed=weapon.VData?.Price??0;
            if(listed>0 && listed!=price) {
                if(Balance(player)-entry.Reserve<listed || ReserveAwpBudget(player,listed)){
                    weapon.Remove();
                    return false;
                }
                price=listed;
            }
            SetWeaponOriginalOwner(weapon,player);
        } else if(itemName=="item_defuser") {
            if(player.TeamNum!=3 || services.HasDefuser || price!=400)return false;
            // A loose item is picked up asynchronously. That can move the kit
            // onto a different pawn after the immediate ownership check fails.
            // Kits are represented by the inventory flag. Set it on the payer
            // only and verify that same flag before charging the receipt.
            services.HasDefuser=true;
            if(!services.HasDefuser)return false;
        } else {
            player.GiveNamedItem(itemName);
            if(pawn.ArmorValue<=oldArmor && (helmet || !services.HasHelmet))return false;
        }
        player.InGameMoneyServices!.Account-=price;
        Utilities.SetStateChanged(player,"CCSPlayerController","m_pInGameMoneyServices");
        if(itemName=="item_defuser"){
            Utilities.SetStateChanged(pawn,"CBasePlayerPawn","m_pItemServices");
            Logger.LogInformation("budget kit round={Round} slot={Slot} paid={Price} remaining={After}",
                entry.Round+1,player.Slot,price,Balance(player));
        }
        return true;
    }
    // Upgrade only a zero-cost starter. There is intentionally no cash refund
    // path for a teammate's equipment, an earlier buy or a picked-up item.
    private bool Swap(CCSPlayerController p,string starter,string next) {
        if(starter is not ("weapon_glock" or "weapon_hkp2000" or "weapon_usp_silencer") ||
            !MayBuy(p,out var budget))return false;
        var pawn=p.PlayerPawn.Value!;
        var old=pawn.WeaponServices!.MyWeapons.Select(w=>w.Value).FirstOrDefault(w=>w is {IsValid:true} &&
            w.OwnerEntity.Raw==pawn.EntityHandle.Raw && w.DesignerName==starter && !w.As<CCSWeaponBase>().PrevOwner.IsValid);
        if(old==null)return false;
        int price=Cost(next,p.TeamNum==3,0,false);
        if(price<=0 || Balance(p)-budget.Reserve<price || ReserveAwpBudget(p,price))return false;
        // Keep the original until the engine confirms ownership of the replacement.
        if(!Buy(p,next))return false;
        if(old.IsValid && old.OwnerEntity.Raw==pawn.EntityHandle.Raw)old.Remove();
        return true;
    }

    private bool IsFirstRoundOfHalf()
    {
        try
        {
            var gameRules = Utilities
                .FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules")
                .FirstOrDefault()?.GameRules;

            if (gameRules == null)
                return false;

            int played = gameRules.TotalRoundsPlayed;
            int maxRounds = ConVar<int>.Find("mp_maxrounds")?.Value ?? 24;
            int otMaxRounds = ConVar<int>.Find("mp_overtime_maxrounds")?.Value ?? 6;

            if (maxRounds <= 0) maxRounds = 24;
            if (otMaxRounds <= 0) otMaxRounds = 6;

            int half = maxRounds / 2;
            int otHalf = Math.Max(1,otMaxRounds / 2);

            return played == 0
                || played == half && (ConVar<bool>.Find("mp_halftime")?.Value??true)
                || played == maxRounds
                || (played > maxRounds && (played - maxRounds) % otHalf == 0);
        }
        catch
        {
            return false;
        }
    }
}
