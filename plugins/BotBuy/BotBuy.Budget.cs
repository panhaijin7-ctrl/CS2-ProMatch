using BotControllerApi;
using CounterStrikeSharp.API.Core.Capabilities;
using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using Microsoft.Extensions.Logging;

namespace BotBuyPatch;

public sealed partial class BotBuyPatch
{
    // ProTeams owns normal rifle/AWP buys and trades. When its money check fails,
    // the engine otherwise gets the first order (before the budget pass at +0.45s).
    private readonly PluginCapability<IBotControllerApi> buyController=new("botcontroller:api");
    private readonly Dictionary<int,(uint Controller,bool Skip)> ourPlans=new();
    private IBotControllerApi? CurrentShop() {
        try {return buyController.Get();} catch(KeyNotFoundException) {return null;}
    }
    private void EndSlotPlan(int slot) {
        if(!ourPlans.Remove(slot,out var own) || CurrentShop() is not {} api)return;
        var p=Utilities.GetPlayerFromSlot(slot);
        if(p is {IsValid:true} && (!p.IsBot || p.EntityHandle.Raw!=own.Controller))return;
        int count=api.BuyPlanItemCount(slot);
        if(count>=0 && (!own.Skip || count==0))api.ClearBuyPlan(slot);
    }
    private void EndProPlans() {
        foreach(int slot in ourPlans.Keys.ToArray())EndSlotPlan(slot);
    }

    // Rates are weights per eligible opportunity, not measured purchase counts.
    // HLTV CS2 buy-zone histories, reviewed 2026-12-13. Saved guns and drops
    // are in those histories too. Never roll again on an engine retry.
    private static string? OrderFor(bool ct,string name,string role,string kind,int start,int reserve,
                                    int armor,bool rareTaken,int draw) {
        if(kind=="pistol" || start<2350 || role=="awp" && start>=4750 || draw is <0 or >=10000)return null;
        int cash=start-reserve, vest=armor<50?650:0;
        bool second=kind=="convert";
        if(!rareTaken && role!="awp" && reserve==0) {
            // Rare CT choices are scaled against that player's AUG + M4 sample.
            int aug=name switch {
                "karrigan"=>665, "ropz"=>418, "mezii"=>32, "donk"=>12, "apEX"=>6,
                "NiKo" or "TeSeS"=>0, _=>10
            };
            // Only an affordable pistol-round conversion, never a short buy.
            int p90=name switch {
                "donk"=>150, "ropz"=>50, "karrigan"=>20, _=>role=="entry"?30:0
            };
            if(ct && kind=="full" && cash>=3300+vest+500 && draw<aug)
                return vest>0?"aug vest":"aug";
            if(second && cash>=2350+1000+300 && draw<p90)return "p90 vesthelm";
        }
        // Leave a funded ProTeams rifle order untouched.
        if(reserve==0 && start>=(ct?2900:2700)+(armor>=80?0:1000)+500)return null;
        if(kind=="save")return cash>=700?"deagle":"p250";
        if(second) return "vesthelm";
        // A short buy needs to keep its reserve, even before the native shop runs.
        string? gun=AffordableMain(ct,cash-200,armor);
        if(gun!=null)return gun+(vest==0?"":" vest");
        int remaining=cash-vest;
        string? sidearm=remaining>=900?"deagle":remaining>=700?(ct?"fiveseven":"tec9"):remaining>=300?"p250":null;
        return vest==0?sidearm:sidearm==null?"vest":sidearm+" vest";
    }
    private void SetProPlans(List<CCSPlayerController> all,CCSGameRules game) {
        if(game.WarmupPeriod || !game.FreezePeriod || game.BuyTimeEnded || game.TeamIntroPeriod ||
           ConVar<int>.Find("game_type")?.Value!=0 || ConVar<int>.Find("game_mode")?.Value!=1 ||
           !(ConVar<bool>.Find("bot_allow_rifles")?.Value??true) ||
           !(ConVar<bool>.Find("bot_allow_sub_machine_guns")?.Value??true) ||
           CurrentShop() is not {} api)return;
        int rareSides=0;
        foreach(var p in all) {
            if(!GiftPlayer(p)||!p.IsBot||p.HasBeenControlledByPlayerThisRound||
               (p.TeamNum==2?game.TCantBuy:game.CTCantBuy) ||
               ReceiptFor(p,game.TotalRoundsPlayed) is not {} a || a.Kind=="pistol" || a.Start<2350 ||
               Balance(p)!=a.Start || api.BuyPlanItemCount(p.Slot)>=0 || RosterRole(p) is not {} role)continue;
            if(HeldPrimary(p) is {} held) {
                // A carried rifle is not an invitation to replace it with a stock
                // AUG or P90. Suppress only that buyer, not pickup or paid gear.
                // ProTeams must still be free to swap or upgrade a saved AWP.
                if(a.Start>=4750 || held.DesignerName=="weapon_awp" ||
                   role=="awp" && all.Any(t=>GiftPlayer(t) && t.IsBot && t.TeamNum==p.TeamNum &&
                       !t.HasBeenControlledByPlayerThisRound && HeldPrimary(t)?.DesignerName=="weapon_awp"))continue;
                if(api.SetBuySkip(p.Slot)) {
                    ourPlans[p.Slot]=(a.Controller,true);
                    Logger.LogInformation("pro keep r={Round} slot={Slot} held={Held}",a.Round+1,p.Slot,held.DesignerName);
                }
                continue;
            }
            int side=1<<p.TeamNum;
            var plan=OrderFor(p.TeamNum==3,p.PlayerName,role,a.Kind,a.Start,a.Reserve,p.PlayerPawn.Value!.ArmorValue,
                              (rareSides&side)!=0,Random.Shared.Next(10000));
            if(plan==null)continue;
            bool queued=api.SetRoundBuyPlan(p.Slot,a.Pawn,plan);
            if(queued) {
                ourPlans[p.Slot]=(a.Controller,false);
                if(plan.StartsWith("aug",StringComparison.Ordinal) || plan.StartsWith("p90",StringComparison.Ordinal))
                    rareSides|=side;
            }
            Logger.LogInformation("pro plan r={Round} slot={Slot} role={Role} start={Cash} plan={Plan} ok={Result}",
                a.Round+1,p.Slot,role,a.Start,plan,queued);
        }
    }

    // One snapshot per buyer and round. Do not interpret cash *after* purchases
    // as the team's starting budget or re-open it on the second utility pass.
    private sealed record Allocation(int Round,uint Pawn,uint Controller,byte Team,string Kind,int Start,int Reserve,int Limit);
    private readonly Dictionary<int,Allocation> budgets=new();
    private static BotBuyPatch? budgetOwner;
    private int purchasedRound=-1,wonRound=-1,winner;
    private void RecordWin(int side) {
        if(side is not (2 or 3) || purchasedRound<0)return;
        winner=side;wonRound=purchasedRound;
    }
    private static bool LastBuy(int played,int max,int ot,bool half)
    {
        if(played<0||max<2)return false;
        if(played<max)return played+1==max || half && played+1==max/2;
        int length=ot/2;
        return length>0 && (played-max+1)%length==0;
    }
    private static bool FinalBuy(CCSGameRules rules,int ahead=0) =>
        LastBuy(rules.TotalRoundsPlayed+ahead,ConVar<int>.Find("mp_maxrounds")?.Value??24,
            ConVar<int>.Find("mp_overtime_maxrounds")?.Value??6,ConVar<bool>.Find("mp_halftime")?.Value??true);
    private static (int Reserve,int Limit) Limits(string kind,bool hasPrimary,int cash)
    {
        if(kind=="pistol")return (0,2);
        if(kind=="last")return (0,4);
        if(kind=="save")return (Math.Min(cash,2000),hasPrimary?2:cash>=2200?1:0);
        if(kind=="partial")return (Math.Min(cash,1550),hasPrimary?3:1);
        if(kind=="force")return (0,hasPrimary?3:1);
        return (0,hasPrimary?4:2);
    }
    private static string Classify(bool pistol,bool last,bool second,bool won,int count,double average,int equipped)
    {
        if(last)return "last";
        if(pistol)return "pistol";
        if(equipped>=Math.Min(count,3))return "full";
        if(second && won && average>=2750)return "convert";
        if(second && !won)return average>=2550?"force":"save";
        if(average<2400 && equipped<=1)return "save";
        if(average<3650)return "partial";
        return "full";
    }
    private void EstablishBudget(IEnumerable<CCSPlayerController> players,CCSGameRules rules) {
        budgets.Clear();
        if(rules.WarmupPeriod)return;
        int played=rules.TotalRoundsPlayed;
        purchasedRound=played;
        if(played<=0){wonRound=-1;winner=0;}
        int limit=ConVar<int>.Find("mp_maxrounds")?.Value??24;
        bool pistol=played==0 || played==limit/2 && (ConVar<bool>.Find("mp_halftime")?.Value??true);
        foreach(var g in players.Where(p=>p.TeamNum is 2 or 3 && GiftPlayer(p)).GroupBy(p=>p.TeamNum)) {
            var team=g.ToArray();
            double before=team.Average(Balance);
            int primaries=team.Count(p=>HeldPrimary(p)!=null);
            bool won=wonRound==played-1 && winner==g.Key;
            string kind=Classify(pistol,FinalBuy(rules),IsSecondRoundOfHalf(),won,team.Length,before,primaries);
            // Cash alone undervalues a win with two retained rifles. Only lift the
            // short-buy reserve if everyone can cover armor, a smoke and any
            // missing rifle without relying on a drop or knowing enemy money.
            if(kind=="partial" && won && primaries>=2 &&
               team.Count(p=>WeaponTier(HeldPrimary(p))>=4)>=2 &&
               team.All(p=>Balance(p)>=(p.PlayerPawn.Value!.ArmorValue<50?650:0)+300+
                   (HeldPrimary(p)!=null?0:g.Key==3?1950:1800)))
                kind="full";
            foreach(var p in team) {
                var (reserve,cap)=Limits(kind,HeldPrimary(p)!=null,Balance(p));
                budgets[p.Slot]=new(played,p.PlayerPawn.Raw,p.EntityHandle.Raw,p.TeamNum,kind,Balance(p),reserve,cap);
            }
            Logger.LogInformation("budget round={Round} side={Side} kind={Buy} initial={Cash:F0} held={Primary} seats={Count}",
                played+1,g.Key,kind,before,primaries,team.Length);
        }
    }
    private Allocation? ReceiptFor(CCSPlayerController p,int played) {
        return budgets.TryGetValue(p.Slot,out var entry) && p.IsValid && entry.Round==played &&
            entry.Team==p.TeamNum && entry.Controller==p.EntityHandle.Raw && entry.Pawn==p.PlayerPawn.Raw ? entry:null;
    }
    public static (string Kind,int Reserve,int Limit) UtilityBudget(int slot,uint pawn,int played,bool primary) {
        var p=Utilities.GetPlayerFromSlot(slot);
        if(p==null || !GiftPlayer(p) || p.PlayerPawn.Raw!=pawn || p.HasBeenControlledByPlayerThisRound ||
            budgetOwner?.ReceiptFor(p,played) is not {} entry)return ("",0,0);
        var (reserve,limit)=Limits(entry.Kind,primary,entry.Start);
        if(ReserveAwpBudget(p,1600))reserve=Math.Max(4750,reserve);
        return (entry.Kind,reserve,limit);
    }
    private void PistolPlan(List<CCSPlayerController> all,CCSGameRules rules) {
        foreach(var group in all.Where(p=>GiftPlayer(p) && p.IsBot && !p.HasBeenControlledByPlayerThisRound &&
            p.PlayerPawn.Value!.InBuyZone && !(p.TeamNum==2?rules.TCantBuy:rules.CTCantBuy) &&
            ReceiptFor(p,rules.TotalRoundsPlayed)?.Kind=="pistol").GroupBy(p=>p.TeamNum)) {
            var crew=group.OrderByDescending(p=>RosterRole(p)=="support").ThenByDescending(Balance).ThenBy(p=>p.Slot).ToArray();
            int utility=crew.Length>=4?2:crew.Length>=2?1:0;
            // The introduction can overlap the regular kit timer. Buy inside
            // the same live pistol pass, accounting for a human's existing kit.
            bool needsKit=group.Key==3 && utility>=2 && !all.Any(c=>GiftPlayer(c) && c.TeamNum==3 &&
                c.PlayerPawn.Value?.ItemServices?.As<CCSPlayer_ItemServices>().HasDefuser==true);
            for(int i=0;i<crew.Length;i++){
                var p=crew[i];
                if(Balance(p)!=800 || p.PlayerPawn.Value!.ArmorValue>0)continue;
                if(i>=utility)Buy(p,"item_kevlar");
                else if(needsKit && Buy(p,"item_defuser"))needsKit=false;
                else if(i==1 && p.TeamNum==2)Swap(p,"weapon_glock","weapon_p250");
            }
        }
    }
    // The native buyer and the roster get first choice. After teammate drops,
    // fill genuinely vacant seats on funded rounds from the same budget.
    private static string? AffordableMain(bool ct,int cash,int armor) {
        int available=cash-(armor<50?650:0);
        if(available>=(ct?2900:2700))return ct?"m4a1_silencer":"ak47";
        if(available>=(ct?1950:1800))return ct?"famas":"galilar";
        if(available>=(ct?1250:1050))return ct?"mp9":"mac10";
        return null;
    }
    private void CoverMissingBuys(List<CCSPlayerController> all,int current){
        if(current!=purchaseRound || rifleShop==null || GiftRules() is not
            {WarmupPeriod:false,FreezePeriod:true,TeamIntroPeriod:false,BuyTimeEnded:false} rules ||
            ConVar<int>.Find("game_type")?.Value!=0 || ConVar<int>.Find("game_mode")?.Value!=1 ||
            !(ConVar<bool>.Find("bot_allow_rifles")?.Value??true))return;
        foreach(var p in all) {
            if(!GiftPlayer(p)|| !p.IsBot || p.HasBeenControlledByPlayerThisRound || HeldPrimary(p)!=null ||
                (p.TeamNum==2?rules.TCantBuy:rules.CTCantBuy) || p.PlayerPawn.Value is not {InBuyZone:true} pawn ||
                ReceiptFor(p,rules.TotalRoundsPlayed) is not {} entry || entry.Kind is not ("full" or "convert" or "last") ||
                ReserveAwpBudget(p,3400))continue;
            int before=Balance(p);
            if(AffordableMain(p.TeamNum==3,before,pawn.ArmorValue) is not {} item)continue;
            if(item is "mp9" or "mac10" && !(ConVar<bool>.Find("bot_allow_sub_machine_guns")?.Value??true))continue;
            if(item is "m4a1_silencer" or "ak47")rifleShop(p.Slot,item);
            else Buy(p,"weapon_"+item);
            if(item=="m4a1_silencer" && HeldPrimary(p)==null && Balance(p)==before)rifleShop(p.Slot,"m4a1");
            Logger.LogInformation("budget fill round={Round} slot={Slot} choice={Choice} held={Held} cost={Cost}",
                rules.TotalRoundsPlayed+1,p.Slot,item,HeldPrimary(p)?.DesignerName??"-",before-Balance(p));
        }
    }
    private void OwnArmor(List<CCSPlayerController> all,int current){
        if(current!=purchaseRound || GiftRules() is not {WarmupPeriod:false,FreezePeriod:true} rules)return;
        foreach(var p in all) {
            if(!GiftPlayer(p) || !p.IsBot || p.HasBeenControlledByPlayerThisRound || HeldPrimary(p)==null ||
                p.PlayerPawn.Value is not {InBuyZone:true,ArmorValue:0} || ReceiptFor(p,rules.TotalRoundsPlayed) is not {} entry)continue;
            int amount=Balance(p)-entry.Reserve;
            if(amount>=650)Buy(p,amount>=1000?"item_assaultsuit":"item_kevlar");
        }
    }
}
