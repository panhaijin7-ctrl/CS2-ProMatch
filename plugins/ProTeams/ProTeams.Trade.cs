using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace ProTeams;

public partial class ProTeamsPlugin
{
    private sealed record TradeSeat(Seat Seat, uint Pawn, int Cash);
    private sealed record PrimaryTrade(int Round, byte Side, TradeSeat Sniper, TradeSeat Donor,
        CHandle<CBasePlayerWeapon> Awp, CHandle<CBasePlayerWeapon> Rifle);
    private readonly Dictionary<int,PrimaryTrade> primaryTrades=new();
    private readonly Dictionary<uint,(int Round,float Until)> tradeReservations=new();
    private int tradeEpoch;

    private void ClearTradeState()
    {
        tradeEpoch++;
        primaryTrades.Clear();
        tradeReservations.Clear();
    }

    private bool ReservePrimaryForTrade(CCSPlayerController bot) =>
        tradeReservations.TryGetValue(bot.PlayerPawn.Raw,out var reserved) &&
        reserved.Round==round && Server.CurrentTime<=reserved.Until;

    // A safe swap can fail if another player is standing on one of the spawn points. Keep both
    // original primaries in that case. The regular buyer can still handle armour and other items.
    private bool HasTransferableTeamAwp(CCSPlayerController bot)
    {
        if(!TradePawn(bot) || CurrentPrimary(bot.PlayerPawn.Value) is not {} own || own.DesignerName=="weapon_awp" ||
            !bySlot.TryGetValue(bot.Slot,out var seat) || seat.Player.Role!="awp")return false;
        return bySlot.Values.Where(s=>s.Team==seat.Team && s.Player.Role!="awp")
            .Select(s=>(Seat:s,Bot:Utilities.GetPlayerFromSlot(s.Slot))).Any(row=>
                TradePawn(row.Bot) && row.Bot!.TeamNum==bot.TeamNum && row.Bot.EntityHandle.Raw==row.Seat.Controller &&
                CurrentPrimary(row.Bot.PlayerPawn.Value)?.DesignerName=="weapon_awp");
    }

    private static bool TradePawn(CCSPlayerController? p) => p is {
        IsValid:true,IsBot:true,IsHLTV:false,PawnIsAlive:true,HasBeenControlledByPlayerThisRound:false,ControllingBot:false
    } && p.Connected==PlayerConnectedState.Connected && p.TeamNum is 2 or 3 &&
        p.InGameMoneyServices!=null && p.PlayerPawn.Value is
        {IsValid:true,Health:>0,LifeState:0,AbsOrigin:not null,ItemServices:not null,WeaponServices:not null,Bot:not null} pawn &&
        p.Pawn.Raw==pawn.EntityHandle.Raw && pawn.Controller.Raw==p.EntityHandle.Raw;

    private static bool TradePhase(int side)
    {
        var r=Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;
        return r is {WarmupPeriod:false,FreezePeriod:true,BuyTimeEnded:false} && !(side==2?r.TCantBuy:r.CTCantBuy);
    }

    private CCSPlayerController? CurrentTrader(TradeSeat entry,int side)
    {
        var p=Utilities.GetPlayerFromSlot(entry.Seat.Slot);
        return TradePawn(p) && p!.TeamNum==side && p.EntityHandle.Raw==entry.Seat.Controller &&
            p.PlayerPawn.Raw==entry.Pawn && bySlot.GetValueOrDefault(p.Slot)==entry.Seat ? p:null;
    }

    private static bool Owns(CCSPlayerController? bot,CBasePlayerWeapon gun) =>
        bot!=null && gun.IsValid && gun.OwnerEntity.Raw==bot.PlayerPawn.Raw &&
        bot.PlayerPawn.Value!.WeaponServices!.MyWeapons.Any(h=>h.Raw==gun.EntityHandle.Raw);

    private static bool PickupSpace(CCSPlayerController p)
    {
        var origin=p.PlayerPawn.Value!.AbsOrigin!;
        foreach(var other in Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller")){
            if(!other.IsValid || other.IsHLTV || other.Slot==p.Slot || other.Pawn.Value is not {IsValid:true,Health:>0,AbsOrigin:{} pos})continue;
            float dx=origin.X-pos.X, dy=origin.Y-pos.Y;
            if(Math.Abs(origin.Z-pos.Z)<66 && dx*dx+dy*dy<42*42)return false;
        }
        return true;
    }

    private bool ReserveGun(CCSPlayerController bot,Seat seat)
    {
        uint pawn=bot.PlayerPawn.Raw;
        if(controller==null || controller.BuyPlanItemCount(bot.Slot)>=0 && !seat.OwnBuyPlan)return false;
        if(seat.OwnBuyPlan)ClearRolePlan(seat);
        if(!controller.SetRoundBuyPlan(bot.Slot,pawn,"vesthelm"))return false;
        seat.OwnBuyPlan=true;
        seat.BuyPawn=pawn;
        seat.WaitForNativeBuy=0;
        tradeReservations[pawn]=(round,Server.CurrentTime+0.35f);
        return true;
    }

    private void ReleaseGun(uint pawn,Seat seat)
    {
        if(!tradeReservations.Remove(pawn))return;
        // A slot may have been reused while the two original entities were settling.
        var p=Utilities.GetPlayerFromSlot(seat.Slot);
        if(p is { IsValid:true,IsBot:true } && p.EntityHandle.Raw==seat.Controller && p.PlayerPawn.Raw==pawn &&
            seat.OwnBuyPlan && seat.BuyPawn==pawn)ClearRolePlan(seat);
    }

    private void ReleaseTrade(PrimaryTrade trade)
    {
        ReleaseGun(trade.Sniper.Pawn,trade.Sniper.Seat);
        ReleaseGun(trade.Donor.Pawn,trade.Donor.Seat);
    }

    private void TryTradeForAwper(int side,CCSPlayerController[] bots)
    {
        if(primaryTrades.TryGetValue(side,out var prior)){
            if(prior.Round==round)return;
            primaryTrades.Remove(side);
        }
        foreach(var key in tradeReservations.Where(p=>p.Value.Round!=round).Select(p=>p.Key).ToArray())tradeReservations.Remove(key);
        if(bots.Length<2 || !TradePhase(side) || ConVar<bool>.Find("bot_allow_snipers")?.Value==false ||
            ConVar<string>.Find("bot_loadout")?.Value is {Length:>0})return;
        var participants=bots.Where(p=>TradePawn(p) && p.TeamNum==side && bySlot.TryGetValue(p.Slot,out var s) &&
            s.Controller==p.EntityHandle.Raw).ToArray();
        var sniper=participants.FirstOrDefault(p=>bySlot[p.Slot].Player.Role=="awp");
        if(sniper==null || CurrentPrimary(sniper.PlayerPawn.Value) is not {} rifle || rifle.DesignerName=="weapon_awp")return;
        var sniperSeat=bySlot[sniper.Slot];
        var donors=participants.Where(p=>p.Slot!=sniper.Slot && bySlot[p.Slot].Team==sniperSeat.Team &&
            bySlot[p.Slot].Player.Role!="awp" && CurrentPrimary(p.PlayerPawn.Value)?.DesignerName=="weapon_awp").ToArray();
        if(donors.Length==0)return;
        if(!sniper.PlayerPawn.Value!.InBuyZone || !PickupSpace(sniper))return;
        var donor=donors.FirstOrDefault(p=>p.PlayerPawn.Value!.InBuyZone && PickupSpace(p));
        if(donor==null)return;
        var donorSeat=bySlot[donor.Slot];
        var awp=CurrentPrimary(donor.PlayerPawn.Value);
        if(awp?.DesignerName!="weapon_awp" || !Owns(donor,awp) || !Owns(sniper,rifle) || controller==null ||
            controller.BuyPlanItemCount(donor.Slot)>=0 && !donorSeat.OwnBuyPlan || !ReserveGun(sniper,sniperSeat))return;
        if(!ReserveGun(donor,donorSeat)){
            ReleaseGun(sniper.PlayerPawn.Raw,sniperSeat);
            return;
        }
        var trade=new PrimaryTrade(round,(byte)side,new(sniperSeat,sniper.PlayerPawn.Raw,sniper.InGameMoneyServices!.Account),
            new(donorSeat,donor.PlayerPawn.Raw,donor.InGameMoneyServices!.Account),new(awp.EntityHandle.Raw),new(rifle.EntityHandle.Raw));
        primaryTrades[side]=trade;
        Logger.LogInformation("AWP trade begin round={Round} awp={Awp} rifle={Item}#{Rifle} from={From} to={To} cash={FromCash}/{ToCash}",
            MatchRound(),trade.Awp.Raw,rifle.DesignerName,trade.Rifle.Raw,donorSeat.Player.Name,sniperSeat.Player.Name,trade.Donor.Cash,trade.Sniper.Cash);
        try {
            DropForTrade(donor,awp);
            if(!awp.OwnerEntity.IsValid) DropForTrade(sniper,rifle);
            if(!awp.OwnerEntity.IsValid && !rifle.OwnerEntity.IsValid) {
                GiveForTrade(awp,sniper);
                GiveForTrade(rifle,donor);
                SettleTrade(trade,0,false);
            } else SettleTrade(trade,0,true);
        } catch(Exception ex) {
            Logger.LogWarning("AWP exchange interrupted: {Error}",ex.Message);
            SettleTrade(trade,0,true);
        }
    }

    private static void DropForTrade(CCSPlayerController owner,CBasePlayerWeapon gun) =>
        owner.PlayerPawn.Value!.ItemServices!.As<CCSPlayer_ItemServices>().DropActivePlayerWeapon(gun);

    private static void GiveForTrade(CBasePlayerWeapon? gun,CCSPlayerController? player)
    {
        if(gun is not {IsValid:true} || gun.OwnerEntity.IsValid || player==null ||
            !player.PlayerPawn.Value!.InBuyZone || CurrentPrimary(player.PlayerPawn.Value)!=null || !PickupSpace(player))return;
        var pawn=player.PlayerPawn.Value!;
        var pos=pawn.AbsOrigin!;
        var w=gun.As<CCSWeaponBase>();
        w.RequireUseToTouch=false;
        w.NextOwnerTouchTime=w.NextPrevOwnerTouchTime=w.NextPrevOwnerUseTime=0;
        gun.Teleport(new Vector(pos.X,pos.Y,pos.Z+15),null,new Vector(0,0,0));
        gun.AcceptInput("Use",pawn,pawn);
    }

    private void SettleTrade(PrimaryTrade trade,int frame,bool returning)
    {
        if(!worldActive || trade.Round!=round || primaryTrades.GetValueOrDefault(trade.Side)!=trade)return;
        var sniper=CurrentTrader(trade.Sniper,trade.Side);
        var donor=CurrentTrader(trade.Donor,trade.Side);
        var awp=trade.Awp.Value;
        var rifle=trade.Rifle.Value;
        if(awp is not {IsValid:true} || rifle is not {IsValid:true}){
            if(TradePhase(trade.Side)){GiveForTrade(awp,donor);GiveForTrade(rifle,sniper);}
            ReleaseTrade(trade);
            Logger.LogWarning("AWP trade entity removed round={Round}",MatchRound());
            return;
        }
        if(Owns(sniper,awp) && Owns(donor,rifle)){
            ReleaseTrade(trade);
            Logger.LogInformation("AWP trade verified round={Round} team={Side} sniper={Name} awp={Awp} rifleman={Donor} rifle={Rifle} cash={Old1}->{New1}/{Old2}->{New2}",
                MatchRound(),trade.Side,trade.Sniper.Seat.Player.Name,trade.Awp.Raw,trade.Donor.Seat.Player.Name,trade.Rifle.Raw,
                trade.Sniper.Cash,sniper!.InGameMoneyServices!.Account,trade.Donor.Cash,donor!.InGameMoneyServices!.Account);
            return;
        }
        returning|=frame>=4 || sniper==null || donor==null || !TradePhase(trade.Side);
        if(returning && Owns(donor,awp) && Owns(sniper,rifle)){
            ReleaseTrade(trade);
            Logger.LogInformation("AWP trade rolled back both handles round={Round}",MatchRound());
            return;
        }
        if(frame>=9){
            ReleaseTrade(trade);
            Logger.LogWarning("AWP trade incomplete round={Round} awp={Awp} owner={Owner1} rifle={Rifle} owner={Owner2}",
                MatchRound(),trade.Awp.Raw,awp.OwnerEntity.Raw,trade.Rifle.Raw,rifle.OwnerEntity.Raw);
            return;
        }
        if(returning){
            // Undo a half-completed exchange while both identities remain ours. Never take an
            // entity from a third party, from a human-controlled pawn or from a dead pawn.
            if(sniper!=null && donor!=null && TradePhase(trade.Side) && PickupSpace(sniper) && PickupSpace(donor)) {
                if(Owns(sniper,awp) && !rifle.OwnerEntity.IsValid)DropForTrade(sniper,awp);
                if(Owns(donor,rifle) && !awp.OwnerEntity.IsValid)DropForTrade(donor,rifle);
            }
            GiveForTrade(awp,donor);GiveForTrade(rifle,sniper);
        } else if(frame>0){GiveForTrade(awp,sniper);GiveForTrade(rifle,donor);}
        int epoch=tradeEpoch;
        Server.NextFrame(()=>{if(epoch==tradeEpoch)SettleTrade(trade,frame+1,returning);});
    }
}
