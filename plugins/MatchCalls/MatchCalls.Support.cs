using System;
using System.Linq;
using System.Collections.Generic;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private sealed class FlashLink
    {
        public required Member Sender, Receiver;
        public required int Id;
        public required Point Landing,Start,Next;
        public int Entity=-1;
        public float Until,CheckAt=-1;
    }
    private readonly Dictionary<int,FlashLink> flashLinks=new();
    private int nextFlashId;
    private bool FlashReady(CCSPlayerController p,Point landing)
    {
        if(!Present(p) || IsOccupied(p) || !Equipped(p) || p.PlayerPawn.Value!.InBuyZone ||
            p.IsBot && (CarriesC4(p) || Fighting(p)))return false;
        Point at=Position(p);
        if(Distance3(at,landing)>=1150*1150 || Math.Abs(at.Z-landing.Z)>=360)return false;
        if(!IsNukeMap)return true;
        var zone=ZoneAt(at,p.PlayerPawn.Value?.LastPlaceName);
        int dest=ZoneAt(landing);
        if(zone is 1 or 2 && dest is 1 or 2 && dest!=zone)return false;
        return Math.Abs(at.Z-landing.Z)<176 || ClearWorldRay(at with{Z=at.Z+55},landing);
    }
    // Called on the game thread. A dry run never claims a receiver.
    public static int SupportOffer(int sender,int receiver,float x,float y,float z,bool claim)
    {
        if(activeInstance is not {} self || self.betweenRounds || sender==receiver || self.flashLinks.ContainsKey(receiver) ||
            self.RulesForSupport() is not {} || self.Nav() is not {} nav)return 0;
        var owner=Utilities.GetPlayerFromSlot(sender);
        var p=Utilities.GetPlayerFromSlot(receiver);
        var landing=new Point(x,y,z);
        if(owner==null || p is not {IsValid:true,PawnIsAlive:true} || !IsAvailableBot(owner) || owner.TeamNum!=p.TeamNum ||
            owner.TeamNum is not (2 or 3) || self.Busy(sender) || self.Paired(sender) || !self.FlashReady(p,landing) ||
            self.flashLinks.Values.Any(l=>l.Sender.Slot==sender || l.Sender.Slot==receiver) ||
            !self.waitingWave.ContainsKey(receiver) && p.IsBot && !self.CanBorrow(p,nav))return 0;
        // The receiver can already be looking away. Preserve the incoming lane
        // when moving, otherwise use the direction of the agreed play, never a glance.
        var start=Position(p);
        if(!SharedLevel(start,Position(owner)))return 0;
        if(self.plans.TryGetValue(owner.TeamNum,out var plan) && plan.Phase==0 &&
            plan.Roles.TryGetValue(owner.Slot,out var from) && plan.Roles.TryGetValue(p.Slot,out var to) &&
            (IsFake(plan.Play) && from.Lead!=to.Lead || from.Area is 1 or 2 && to.Area is 1 or 2 && from.Area!=to.Area))return 0;
        float dx=landing.X-start.X,dy=landing.Y-start.Y;
        float len=MathF.Sqrt(dx*dx+dy*dy);
        if(len<100)return 0;
        var dest=new Point(start.X+158*dx/len,start.Y+158*dy/len,start.Z);
        float speed=Pace(p);
        if(speed>65) {
            var v=p.PlayerPawn.Value!.AbsVelocity;
            if(v.X*dx+v.Y*dy < -.35f*speed*len)return 0;
            dest=new(start.X+158*v.X/speed,start.Y+158*v.Y/speed,start.Z);
        }
        if(!ClearLane(Position(p),dest))return 0;
        if(!claim)return 1;
        if(p.IsBot && !self.waitingWave.ContainsKey(receiver) &&
            !self.Borrow(p,Tempo.Support,5f))return 0;
        var link=new FlashLink { Sender=self.MemberOf(owner),Receiver=self.MemberOf(p),Id=++self.nextFlashId,
            Until=Server.CurrentTime+3.55f,Landing=landing,Start=Position(p),Next=dest };
        self.flashLinks[receiver]=link;
        self.Logger.LogInformation("sync flash reserved id={Id} sender={Sender} receiver={Receiver}",link.Id,sender,receiver);
        return link.Id;
    }
    private CCSGameRules? RulesForSupport()=>Rules() is {WarmupPeriod:false,FreezePeriod:false} r && !Urgent(r)?r:null;
    // A failed preflight, a spawned projectile, and detonation are separate events.
    public static bool SupportUpdate(int id,int entity)
    {
        var self=activeInstance;
        var f=self?.flashLinks.Values.FirstOrDefault(v=>v.Id==id);
        if(self==null || f==null)return false;
        var p=self.ResolveMember(f.Receiver);
        var sender=self.ResolveMember(f.Sender);
        if(entity==-1 || sender==null || p==null || !self.FlashReady(p,f.Landing) ||
            Server.CurrentTime>f.Until || Distance3(Position(p),f.Start)>250*250){
            self.DropFlash(f,"cancel");return false;
        }
        if(entity>0) {
            if(f.Entity!=-1)return false;
            f.Entity=entity;f.Until=Server.CurrentTime+2.65f;
            self.Signal(sender,p,"闪出了，等爆。");
            self.Logger.LogInformation("sync flash spawned id={Id} entity={Entity}",id,entity);
        }
        return true;
    }
    private void FlashEvent(int entity,CCSPlayerController? sender,Point at)
    {
        if(entity<=0 || sender is not {IsValid:true})return;
        var f=flashLinks.Values.FirstOrDefault(f=>f.Entity==entity && f.Sender.Controller==sender.EntityHandle.Raw &&
            f.Sender.Pawn==sender.PlayerPawn.Raw);
        if(f==null || f.CheckAt>=0)return;
        if(Server.CurrentTime>f.Until || Distance3(f.Landing,at)>390*390){DropFlash(f,"off course");return;}
        // Blindness events for this frame must be processed before the receiver can move.
        f.CheckAt=Server.CurrentTime+.09f;
        Logger.LogInformation("sync flash detonated id={Id} entity={Entity}",f.Id,entity);
    }
    private void DropFlash(FlashLink f,string reason)
    {
        if(!flashLinks.Remove(f.Receiver.Slot))return;
        EndShort(f.Receiver.Slot,true);
        Logger.LogInformation("sync flash end id={Id} reason={Why}",f.Id,reason);
    }
    private void TickFlashes(float now,bool urgent)
    {
        if(flashLinks.Count==0)return;
        foreach(var f in flashLinks.Values.ToArray()) {
            var p=ResolveMember(f.Receiver);
            if(urgent || p==null || now>f.Until || !FlashReady(p,f.Landing) ||
                (f.Entity<0 && ResolveMember(f.Sender)==null) || Distance3(Position(p),f.Start)>250*250) {
                DropFlash(f,"no longer ready");continue;
            }
            if(f.CheckAt<0 || now<f.CheckAt) {
                if(p.IsBot && shortMoves.TryGetValue(p.Slot,out var pause) && pause.Kind==Tempo.Support &&
                    !KeepNear(p,pause)) {
                    Logger.LogInformation("sync pause stopped id={Id} gap={Distance:F0} intent={Intent} previous={Previous}",f.Id,
                        MathF.Sqrt(Distance3(Position(p),pause.Start)),Intent(p),pause.Site);
                    DropFlash(f,"left position");
                }
                continue;
            }
            if(!ClearLane(Position(p),f.Next)){DropFlash(f,"blocked");continue;}
            bool free=Intent(p)==0;
            DropFlash(f,"confirmed");
            CountTeamAction(p.TeamNum,"flash");
            if(!p.IsBot)PromptTo(p,"配合  ·  接闪","闪已爆，可以跟进",6);
            Note(p.TeamNum,"相互掩护","闪已爆",ReportName(p)+" 接闪跟进");
            if(!p.IsBot) continue;
            string action=free?"native":"resume";
            if(waitingWave.TryGetValue(p.Slot,out var wave)) {
                waitingWave[p.Slot]=wave with {Due=now,Latest=now};
                action="wave";
            } else if(free && Distance3(Position(p),f.Next)>78*78 && Distance3(Position(p),f.Next)<260*260 &&
                Borrow(p,Tempo.Step,.85f,f.Next))action="step";
            Logger.LogInformation("sync flash follow id={Id} receiver={Receiver} action={Action}",f.Id,p.Slot,action);
            syncAfter[p.Slot]=now+3;
        }
    }
}
