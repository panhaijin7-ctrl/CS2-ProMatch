using System;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // A scoreboard kill alone says nothing about its location. Use the last
    // position that OUR team actually saw, only while the report was fresh.
    private readonly float[] laneWindow=new float[3];
    private void LostDefender(uint victim,float now) {
        if(victim==0 || !seen.TryGetValue(((byte)2,victim),out var report) ||
           now-report.Time is <0 or >Corroboration || report.Zone is not (1 or 2) ||
           betweenRounds || Rules()?.BombPlanted!=false)return;
        laneWindow[report.Zone]=now+4.25f;
    }
    private bool RecentOpening(int site,float now) => site is 1 or 2 && now<laneWindow[site];
    // Count deployed teammates, not scheduled roles. A player at a different
    // elevation or still crossing spawn cannot supply immediate support.
    private int ApproachCount(int area,CCSPlayerController[] live) {
        if(Layout() is not {} layout)return 0;
        var point=area==1?layout.A.Center:layout.B.Center;
        return live.Count(q=>q.TeamNum==2 && Present(q) && !CarriesC4(q) &&
            q.PlayerPawn.Value is {InBuyZone:false} pawn && pawn.BlindUntilTime<=Server.CurrentTime &&
            !Keeping(q.Slot) && !Saving(q.Slot) && !HoldingGrenade(q) &&
            Walk(Position(q),point)<=1150 && Math.Abs(Position(q).Z-point.Z)<165 &&
            SharedLevel(Position(q),point));
    }
    private bool AdvantageAt(int site,Reading board,float now,CCSPlayerController[] live) =>
        RecentOpening(site,now) && !board.At(site).Warning && ApproachCount(site,live)>=2;
    private static bool ContestedEntry(Evidence here) => here.Confirmed || here.Eyes>0 && here.Losses>0;
    private bool EarlyOpportunity(Plan p,Navigation nav,Reading board,CCSPlayerController[] team,float now,int site) {
        if(now-p.Started<7 || !AdvantageAt(site,board,now,team) || IsContact(p.Play) && !p.LeadContact ||
           IsFake(p.Play) && now-p.Started<10 || !HoldingReserve(p) &&
           !team.Any(x=>x.TeamNum==2 && x.IsBot && CarriesC4(x) && Present(x) && !Fighting(x)))return false;
        Logger.LogInformation("read attack window area={Area} mates={Mates} age={Age:F1}",site,ApproachCount(site,team),now-p.Started);
        Commit(p,nav,SiteText(site)+" 刚确认一人倒下，两名队友已靠近");
        return true;
    }
    private enum Response { Continue, Check, Redirect, Combine }
    // Classify only our side's information. Urgent objectives, player orders and
    // close contact take precedence over a tempo change requested by the model.
    private static Response AttackRead(Evidence here,Evidence there,bool route,bool due,bool checkedOnce,
                                      float sampleAge,bool supported,bool urgent) {
        if(urgent)return Response.Continue;
        if(here.Confirmed && !there.Warning && route &&
           (here.Eyes>=3 || sampleAge>=.75f))return Response.Redirect;
        if(here.Confirmed && route && !there.Warning && sampleAge<.75f && !checkedOnce)return Response.Check;
        if((here.Confirmed || here.Losses>0 || here.Eyes>0 && !supported) && due && !checkedOnce)
            return Response.Check;
        if(there.Confirmed && !here.Warning && supported)return Response.Combine;
        return Response.Continue;
    }
    private int ReadyToGo(Plan plan) {
        int n=0;
        foreach(var (slot,r) in plan.Roles) {
            if(!r.Waiting || Keeping(slot) || Busy(slot) || r.Lead && IsFake(plan.Play) ||
               !Alive(slot,r,2) || Utilities.GetPlayerFromSlot(slot) is not {} p ||
               !Present(p) || Fighting(p) || !Equipped(p))continue;
            n++;
        }
        return n;
    }
    private bool CanHurry(Plan plan,Reading board,float now) {
        if(plan.Phase!=0 || plan.Team!=2 || plan.Caller!=0 || !IsAttackPlan(plan.Play) ||
           now<plan.CheckUntil || now-plan.Started<10 || IsContact(plan.Play) ||
           playerDirectedSides.Contains(2) || pending.ContainsKey(2) ||
           IsTCommittedToSite() || Arming() || !HoldingReserve(plan) &&
           !LivePlayers().Any(p=>p.TeamNum==2 && p.IsBot && Present(p) && CarriesC4(p) &&
             !p.PlayerPawn.Value!.InBuyZone && !Fighting(p)))return false;
        int site=plan.FinalB?2:1;
        var a=board.At(site);
        if(a.Confirmed || a.Losses>0 || a.Burst || a.Near || a.Noise)return false;
        if(IsFake(plan.Play) && !board.At(3-site).Confirmed)return false;
        int ready=ReadyToGo(plan);
        return ready>=3 || ready>=2 && board.At(3-site).Confirmed && a.Eyes==0;
    }
    private string MidChoices(byte side,CCSGameRules rules,CCSPlayerController[] live,bool save) {
        float now=Server.CurrentTime;
        var board=ReadBoard(side,now);
        string choices="";
        if(side==2) {
            int site=ActiveTargetSiteForTeam(2);
            if(site is 1 or 2) {
                choices=SiteText(site);
                if(CanRedirect(3-site,rules,live))choices+=","+SiteText(3-site);
                if(plans.TryGetValue(2,out var p) && CanHurry(p,board,now))choices+=",Go";
            }
        } else {
            choices="Elastic";
            var r=DefenceFor(board);
            if(r.Level>=2)choices+=",Stack"+SiteText(r.Site);
        }
        return save?choices==""?"Save":choices+",Save":choices;
    }
    private bool ReviewAttack(Plan p,Navigation nav,float now,bool due,bool close) {
        if(p.Team!=2 || p.Caller!=0 || !IsAttackPlan(p.Play) || p.Phase!=0 ||
           close || now>=p.Deadline || BotsStopped() || playerDirectedSides.Contains(2) || pending.ContainsKey(2) ||
           Rules() is not {BombPlanted:false,WarmupPeriod:false,FreezePeriod:false} game ||
           now-p.Started<5f && !p.LeadContact && !due || Arming() || IsTCommittedToSite())return false;
        int site=p.FinalB?2:1;
        var board=ReadBoard(2,now);
        var a=board.At(site);var b=board.At(3-site);
        if(a.Confirmed) {
            if(p.CrowdSince<=0)p.CrowdSince=now;
        } else p.CrowdSince=0;
        bool checking=now<p.CheckUntil;
        if(!ContestedEntry(a) && !due && !checking && !RecentOpening(site,now))return false;
        var friends=LivePlayers().ToArray();
        if(friends.Count(x=>x.TeamNum==2)<3 ||
           !HoldingReserve(p) && !friends.Any(x=>x.TeamNum==2 && x.IsBot && Present(x) && CarriesC4(x)))return false;
        if(EarlyOpportunity(p,nav,board,friends,now,site))return true;
        bool route=ContestedEntry(a) && !b.Warning && CanRedirect(3-site,game,friends);
        bool support=ReadyToGo(p)>=2;
        var choice=AttackRead(a,b,route,due,p.CheckUntil>0,now-p.CrowdSince,support,false);
        bool established=route && AdvantageAt(3-site,board,now,friends);
        if(choice==Response.Redirect || established) {
            p.FinalB=!p.FinalB;
            string reason=established?$"{SiteText(site)} 受阻，{SiteText(3-site)} 刚打开局面，队友已到":
                $"{SiteText(site)} 确认 {a.Eyes} 人，{SiteText(3-site)} 路线可转";
            Logger.LogInformation("read attack redirect from={Site} seen={Eyes} to={Other} age={Age:F1}",site,a.Eyes,3-site,now-p.Started);
            Commit(p,nav,reason);
            return true;
        }
        if(choice==Response.Check) {
            // Only one short review per plan. Never extend its deadline or
            // block a teammate from answering an ongoing contact.
            p.CheckUntil=Math.Min(p.Deadline,now+(p.LeadContact||support?1.15f:2.6f));
            string why=a.Confirmed?$"{SiteText(site)} 目击 {a.Eyes} 人":a.Losses>0?"前点减员":"前点接触";
            Note(2,"临场判断","等队友再合点",why);
            TeamPrompt(2,"等队友  ·  "+SiteText(site),why+"，确认另一侧",2);
            Logger.LogInformation("read attack check site={Site} seen={Eyes} lost={Lost} ready={Ready} due={Due}",site,a.Eyes,a.Losses,support,due);
            TryTriggerMidRoundIgl(2,why+"，核对另一侧能否转点");
            return true;
        }
        if(checking && (a.Confirmed || !support))return true;
        if(choice==Response.Combine && due && !IsContact(p.Play) && now-p.Started>=10) {
            Commit(p,nav,"另一侧确认多人，本侧已集结");return true;
        }
        return false;
    }
}
