using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using Microsoft.Extensions.Logging;

namespace NadeSystem;

public partial class NadeSystemPlugin
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool BuyGrenade(int slot, [MarshalAs(UnmanagedType.LPStr)] string alias);

    private nint _shopLibrary;
    private BuyGrenade? _buyGrenade;

    private void LoadUtilityShop()
    {
        string path = Path.Combine(ModuleDirectory, "native", "UtilityBuy.dll");
        if (!OperatingSystem.IsWindows()) return;
        if (NativeLibrary.TryLoad(path, out _shopLibrary)
            && NativeLibrary.TryGetExport(_shopLibrary, "BuyBotGrenade", out var entry))
            _buyGrenade = Marshal.GetDelegateForFunctionPointer<BuyGrenade>(entry);
        else
            Logger.LogWarning("Could not open the competitive bot utility shop at {Path}", path);
    }

    public override void Unload(bool hotReload)
    {
        ClearAntiFlash(restoreView: false);
        ClearMatchThrows();
        ForgetMotionWorld();
        _buyGrenade = null;
        if (_shopLibrary != 0) NativeLibrary.Free(_shopLibrary);
        _shopLibrary = 0;
    }

    private int purchaseEpoch;
    private readonly HashSet<uint> donated=new(),received=new();
    private readonly HashSet<int> pausedShop=new();
    private delegate (string Kind,int Reserve,int Limit) ReadBudget(int slot,uint pawn,int round,bool primary);
    private ReadBudget[] buyerBudgets=Array.Empty<ReadBudget>();
    private static bool HasMain(CCSPlayerPawn pawn) => pawn.WeaponServices?.MyWeapons.Any(h=>
        h.Value is {IsValid:true} w && w.OwnerEntity.Raw==pawn.EntityHandle.Raw &&
        w.As<CCSWeaponBase>().VData?.GearSlot==gear_slot_t.GEAR_SLOT_RIFLE)==true;
    private void BeginBudget() {
        purchaseEpoch++;donated.Clear();received.Clear();pausedShop.Clear();
        buyerBudgets=AppDomain.CurrentDomain.GetAssemblies().Where(a=>a.GetName().Name=="BotBuy")
            .Select(a=>a.GetType("BotBuyPatch.BotBuyPatch")?.GetMethod("UtilityBudget")?.CreateDelegate<ReadBudget>())
            .OfType<ReadBudget>().ToArray();
    }
    private (string Kind,int Reserve,int Limit) BudgetFor(CCSPlayerController p,CCSGameRules rules,bool main,bool pistol) {
        foreach(var read in buyerBudgets){
            var snapshot=read(p.Slot,p.PlayerPawn.Raw,rules.TotalRoundsPlayed,main);
            if(!string.IsNullOrEmpty(snapshot.Kind))return snapshot;
        }
        // A missing buyer or a replacement pawn never implies an unlimited buy.
        if(pistol)return ("pistol",0,2);
        int cash=p.InGameMoneyServices?.Account??0;
        if(!main)return ("unknown",Math.Min(cash,2000),1);
        return ("equipped",0,4);
    }
    private static Dictionary<string,int> Belt(CCSPlayerPawn pawn) {
        var held=new Dictionary<string,int>();
        var ws=pawn.WeaponServices;
        if(ws==null)return held;
        foreach(var h in ws.MyWeapons) {
            if(h.Value is not {IsValid:true} w || w.OwnerEntity.Raw!=pawn.EntityHandle.Raw)continue;
            var data=w.As<CCSWeaponBase>().VData;
            if(data?.GearSlot!=gear_slot_t.GEAR_SLOT_GRENADES || (uint)data.PrimaryAmmoType>=ws.Ammo.Length)continue;
            int count=ws.Ammo[data.PrimaryAmmoType];
            if(count>0)held[w.DesignerName]=count;
        }
        return held;
    }
    private static bool Eligible(CCSPlayerController p) => p is {IsValid:true,IsHLTV:false,PawnIsAlive:true,TeamNum:2 or 3,ControllingBot:false} &&
        !p.HasBeenControlledByPlayerThisRound && p.InGameMoneyServices!=null && p.PlayerPawn.Value is
        {IsValid:true,LifeState:0,Health:>0,InBuyZone:true,WeaponServices:not null} body &&
        body.Controller.Raw==p.EntityHandle.Raw && p.Pawn.Raw==body.EntityHandle.Raw;

    private void BuyTeamUtility() {
        if(_botNadesMode=="off" || ConVar<int>.Find("game_type")?.Value!=0 ||
            ConVar<bool>.Find("bot_allow_grenades")?.Value!=true || ConVar<bool>.Find("mp_buy_allow_grenades")?.Value!=true ||
            !string.IsNullOrWhiteSpace(ConVar<string>.Find("bot_loadout")?.Value))return;
        var rules=Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;
        if(rules==null || rules.WarmupPeriod || _roundOver)return;
        int limit=Math.Clamp(ConVar<int>.Find("ammo_grenade_limit_total")?.Value??4,0,4);
        int flashCap=Math.Clamp(ConVar<int>.Find("ammo_grenade_limit_flashbang")?.Value??2,0,2);
        bool pistol=IsPistolRound();
        int items=0,paid=0,buyers=0,denied=0;
        var all=Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller").Where(Eligible).ToArray();
        var buyersBySpawn=all.Where(p=>p.IsBot);
        bool prioritizeMid=false;
        if(_competitiveMatch && !pistol && Server.MapName=="de_dust2") {
            EnsureMatchCallsBridge();
            prioritizeMid=_preferMid?.Invoke(_observedRound)==true;
            if(prioritizeMid)buyersBySpawn=buyersBySpawn.OrderBy(p=>p.TeamNum==3 && p.PlayerPawn.Value?.AbsOrigin is {} pos
                ? MathF.Pow(pos.X-111,2)+MathF.Pow(pos.Y-2182,2) : float.MaxValue);
        }
        foreach(var bot in buyersBySpawn) {
            if(pausedShop.Contains(bot.Slot))continue;
            var pawn=bot.PlayerPawn.Value!;
            var wallet=bot.InGameMoneyServices!;
            var held=Belt(pawn);
            bool main=HasMain(pawn);
            var budget=BudgetFor(bot,rules,main,pistol);
            int max=Math.Min(limit,budget.Limit), count=held.Values.Sum(), start=wallet.Account;
            if(count>=max || start-budget.Reserve<200) {if(!main && !pistol)denied++;continue;}
            void Buy(string alias,int wanted=1) {
                if(pausedShop.Contains(bot.Slot) || count>=max)return;
                string name="weapon_"+alias;
                int previous=held.GetValueOrDefault(name);
                if(alias=="flashbang")wanted=Math.Min(wanted,flashCap);
                int cost=alias switch{"flashbang"=>200,"incgrenade"=>500,"molotov"=>400,_=>300};
                int before=wallet.Account;
                if(previous>=wanted || before-budget.Reserve<cost || _buyGrenade==null)return;
                // The game owns the transaction. A failed purchase cannot be
                // converted to inventory by writing the ammo or spawning a second item.
                bool result=_buyGrenade(bot.Slot,alias);
                var after=Belt(pawn);
                int change=after.GetValueOrDefault(name)-previous, bill=before-wallet.Account;
                if(bill==0 && change==0)return;
                if(change!=1 || bill<=0 || wallet.Account<budget.Reserve || after.Values.Sum()>max) {
                    pausedShop.Add(bot.Slot);
                    Logger.LogWarning("shop reconciliation round={Round} slot={Slot} item={Item} paid={Spent} delta={Stock} engine={Result}",
                        rules.TotalRoundsPlayed+1,bot.Slot,alias,bill,change,result);
                    return;
                }
                held=after;count=after.Values.Sum();items++;paid+=bill;
            }
            int preference=(bot.Slot+rules.TotalRoundsPlayed)%3;
            if(!main) {
                if(preference==1)Buy("flashbang");
                Buy("smokegrenade");Buy("flashbang");
                if(budget.Kind=="last")Buy(bot.TeamNum==2?"molotov":"incgrenade");
                Buy("flashbang",2);
            } else {
                Buy("smokegrenade");
                Buy("flashbang");
                bool needHe=prioritizeMid && bot.TeamNum==3 &&
                    all.Count(p=>p.IsBot && p.TeamNum==3 && Belt(p.PlayerPawn.Value!).ContainsKey("weapon_hegrenade"))<1;
                if(needHe)Buy("hegrenade");
                if(!held.ContainsKey("weapon_molotov") && !held.ContainsKey("weapon_incgrenade"))
                    Buy(bot.TeamNum==2?"molotov":"incgrenade");
                if(preference==0)Buy("hegrenade");
                Buy("flashbang",2);Buy("hegrenade");
            }
            if(wallet.Account<start)buyers++;
        }
        Logger.LogInformation("shop settled round={Round} bots={Buyers} purchased={Items} paid={Paid} reserved={Held} paused={Paused}",
            rules.TotalRoundsPlayed+1,buyers,items,paid,denied,pausedShop.Count);
        if(_buyGrenade!=null)ShareSpareUtility(all,rules,limit,flashCap,pistol);
    }
    private void ShareSpareUtility(CCSPlayerController[] all,CCSGameRules rules,int limit,int flashCap,bool pistol) {
        if(limit<1 || pistol)return;
        foreach(var recipient in all.Where(p=>p.InGameMoneyServices!.Account<300).OrderBy(p=>p.IsBot)){
            if(!Eligible(recipient) || pausedShop.Contains(recipient.Slot) || received.Contains(recipient.PlayerPawn.Raw))continue;
            var body=recipient.PlayerPawn.Value!;
            bool main=HasMain(body);
            var budget=BudgetFor(recipient,rules,main,pistol);
            if(!main || budget.Kind is "save" or "unknown")continue;
            var held=Belt(body);
            if(held.Values.Sum()>=Math.Min(3,Math.Min(budget.Limit,limit)))continue;
            bool smoke=!held.ContainsKey("weapon_smokegrenade");
            string item=smoke?"weapon_smokegrenade":"weapon_flashbang";
            // No direct ammo mutation, duplicate grants, or second pass per donor.
            if(held.ContainsKey(item) || !smoke && flashCap<1)continue;
            int cost=smoke?300:200;
            var donor=all.Where(p=>p.TeamNum==recipient.TeamNum && p.IsBot && Eligible(p) && p.Slot!=recipient.Slot &&
                !donated.Contains(p.PlayerPawn.Raw) && !pausedShop.Contains(p.Slot) && HasMain(p.PlayerPawn.Value!) &&
                p.InGameMoneyServices!.Account>=1200 && Belt(p.PlayerPawn.Value!).Values.Sum()>=3)
                .OrderByDescending(p=>p.InGameMoneyServices!.Account)
                .FirstOrDefault(p=>p.InGameMoneyServices!.Account-cost>=BudgetFor(p,rules,true,false).Reserve);
            if(donor==null)continue;
            var money=donor.InGameMoneyServices!;
            int before=money.Account;
            var added=recipient.GiveNamedItem<CCSWeaponBase>(item);
            if(added==null || !added.IsValid || added.OwnerEntity.Raw!=body.EntityHandle.Raw || Belt(body).GetValueOrDefault(item)!=1){
                if(added is {IsValid:true} && !added.OwnerEntity.IsValid)added.Remove();
                continue;
            }
            money.Account=before-cost;
            Utilities.SetStateChanged(donor,"CCSPlayerController","m_pInGameMoneyServices");
            donated.Add(donor.PlayerPawn.Raw);received.Add(body.EntityHandle.Raw);
            if(!recipient.IsBot)recipient.PrintToChat($"[队友 · {donor.PlayerName}] 给你补了{(smoke?"烟雾弹":"闪光弹")}。");
            Logger.LogInformation("shop gift round={Round} from={From} to={To} item={Item} paid={Paid}",
                rules.TotalRoundsPlayed+1,donor.Slot,recipient.Slot,item,before-money.Account);
        }
    }
}
