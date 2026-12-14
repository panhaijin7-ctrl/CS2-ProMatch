using System;
using System.Linq;
using System.Collections.Generic;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // Only the team's own, expiring snapshots are admitted. The key in seen
    // already represents one pawn, regardless of how many observers saw it.
    private readonly record struct Evidence(int Eyes,bool Package,bool Noise,bool Burst,bool Near,int Losses) {
        public bool Confirmed=>Package || Eyes>=2;
        public bool Warning=>Eyes>0 || Noise || Near || Burst || Losses>0;
        public int Weight=>Package?4:Eyes>=3?3:Eyes>=2?2:Warning?1:0;
    }
    private readonly record struct Reading(Evidence A,Evidence B){
        public Evidence At(int i)=>i==1?A:i==2?B:default;
    }
    // Half-local notes. A rotation tendency never supplies a current sighting.
    private readonly record struct Clues(int First,int Mass,int HeardFirst,int Dropped,int Early);
    private readonly Clues[] clues=new Clues[4];
    private readonly float[,] utilityHeard=new float[4,3];
    private readonly Dictionary<(byte Team,uint Pawn),(int Area,float At)> recentLoss=new();
    private static int LaneHint(string map,int place)=> (map,place) switch {
        ("de_dust2",23 or 25)=>1, ("de_dust2",24 or 31)=>2,
        ("de_inferno",26)=>2, ("de_inferno",27)=>1,
        ("de_mirage",27)=>2, ("de_mirage",28 or 30)=>1,
        ("de_cache",30)=>1, ("de_cache",34)=>2,
        ("de_nuke",9 or 10 or 16)=>1, ("de_nuke",17)=>2,
        _=>0
    };
    private void RememberLoss(byte side,uint pawn,int area) {
        if(pawn!=0 && side is 2 or 3 && area is 1 or 2 && Rules()?.BombPlanted==false)
            recentLoss[(side,pawn)]=(area,Server.CurrentTime);
    }
    private Reading ReadBoard(byte side,float now) {
        var map=Server.MapName;
        Evidence Area(int i){
            int eyes=0,lost=0;bool item=false,hint=false,sound=false;
            foreach(var (id,s) in seen) {
                if(id.Side!=side || now-s.Time is <0 or >VisualMemory)continue;
                if(s.Zone==i && now-s.Time<=Corroboration) {eyes++;item|=s.Bomb;}
                else if(s.Zone==i || (s.Zone is not (1 or 2) && LaneHint(map,s.Place)==i))hint=true;
            }
            foreach(var (id,q) in heard) {
                if(id.Side==side && now-q.Time is >=0 and <=SoundMemory && HeardArea(id)==i){sound=true;break;}
            }
            foreach(var (id,q) in recentLoss)if(id.Team==side && q.Area==i && now-q.At is >=0 and <=4.5f)lost++;
            return new(eyes,item,sound,utilityHeard[side,i]>now,hint,lost);
        }
        return new(Area(1),Area(2));
    }
    private void KeepReading(byte side,Reading r,float now) {
        var c=clues[side];
        // Do not pick a convenient site if both became visible on the same tick.
        int first=r.A.Eyes>0 && r.B.Eyes==0?1:r.B.Eyes>0 && r.A.Eyes==0?2:0;
        int mass=(r.A.Confirmed?1:0)|(r.B.Confirmed?2:0);
        float elapsed=now-liveStartedAt;
        clues[side]=c with {
            First=c.First==0?first:c.First,Mass=c.Mass|mass,
            Early=c.Early|(elapsed is >=0 and <=24?mass:0)
        };
    }
    private void ClearReadings() {
        Array.Clear(clues); Array.Clear(laneWindow); Array.Clear(utilityHeard); recentLoss.Clear();
        ResetCalls();
    }
    private static int PlantArea(RoundMemory h)=>h.PlantSite=="A"?1:h.PlantSite=="B"?2:0;
    private static int LightSite(Order o)=>o==Order.RetakeA?1:o==Order.RetakeB?2:0;
    private static int Misdirections(IEnumerable<RoundMemory> records,int area) =>
        records.TakeLast(4).Count(h=>h.CTRead.HeardFirst==area && PlantArea(h)==3-area && (h.CTRead.Mass & area)==0);
    private static string SiteText(int i)=>i==1?"A":"B";
    private static string TeamLesson(byte side,RoundMemory[] history) {
        var window=history.TakeLast(4).ToArray();
        if(window.Length==0)return "";
        var reasons=new List<string>();
        foreach(int area in new[]{1,2}) {
            string s=SiteText(area);
            if(side==3) {
                int plant=window.Count(h=>PlantArea(h)==area);
                int fast=window.Count(h=>(h.CTRead.Early&area)!=0);
                int fake=Misdirections(window,area);
                if(plant>=2)reasons.Add($"{s}被下包{plant}次");
                if(fast>=2)reasons.Add($"{s}前24秒多次见人集中");
                if(fake>=2)reasons.Add($"{s}先听道具后异点下包{fake}次");
            } else {
                int losses=window.Count(h=>(h.TRead.Dropped&area)!=0);
                int blocked=window.Count(h=>(h.TRead.Mass&area)!=0 && h.Winner=="CT");
                if(losses>=2)reasons.Add($"{s}方向{losses}轮掉包");
                if(blocked>=2)reasons.Add($"{s}多轮见多人且失利");
                if(DrawsDefenders(window,area))reasons.Add($"{s}多次先见到多人，可先牵制再复核");
            }
        }
        return reasons.Count==0?"": "近"+window.Length+"轮"+string.Join("，",reasons.Take(3))+"。仅作预判。";
    }
    private static bool DrawsDefenders(IEnumerable<RoundMemory> rounds,int area) =>
        rounds.TakeLast(4).Count(h=>h.TRead.First==area && (h.TRead.Early&area)!=0 &&
            (h.TRead.Mass&(3-area))==0)>=2;
    // A caller may deliberately leave the objective at home. Only a previous
    // carrier death counts as evidence that sending it down this route failed.
    private static bool CautiousRoute(Order play,bool human,int allies,float left,float age,IEnumerable<RoundMemory> rounds) {
        if(human || !IsRoute(play) || allies<4 || left<=75 || age is <0 or >=7)return false;
        int site=Destination(play);
        return rounds.TakeLast(3).Any(h=>(h.TRead.Dropped&site)!=0);
    }
    // Dampen repeated exposure to the same weakness. Reuse a successful
    // read if public outcomes still support it. A reset never forces the mirror.
    private static (float Adjust,string Why) AdjustForHistory(OpeningFacts facts,Order play) {
        var recent=facts.History.TakeLast(4).Reverse().ToArray();
        if(recent.Length==0)return default;
        if(facts.Side==2) {
            int aim=Destination(play);
            if(aim==0)return default;
            int drops=recent.Count(h=>(h.TRead.Dropped&aim)!=0);
            int stalled=recent.Count(h=>(h.TRead.Mass&aim)!=0 && h.Winner=="CT");
            bool slow=play is Order.DefaultA or Order.DefaultB;
            if(drops>=2 || stalled>=2){
                string why=SiteText(aim)+(drops>=2?"多轮掉包":"多次遇到多人防守且失利");
                return slow?(1.1f,why+"，先控图再决定"):(IsFake(play)?-.35f:-2.65f,why+"，减少重复冒险");
            }
            if(IsFake(play) && DrawsDefenders(facts.History,3-aim))
                return (1.65f,SiteText(3-aim)+"多轮早早见到多人，先牵制再看反应");
            if(slow && recent.Count(h=>h.TRead.Dropped!=0)>=2)return (.65f,"近期多轮掉包，先控图");
            return default;
        }
        int light=LightSite(play);
        bool lastTwo=recent.Length>=2 && recent[0].OwnPlanCT==recent[1].OwnPlanCT &&
            recent[0].OwnPlanCT is "RetakeA" or "RetakeB";
        if(play==Order.Elastic && lastTwo)return (1.0f,"连续弱守同侧，恢复两边覆盖");
        if(light==0)return default;
        int heavy=3-light;
        int fast=recent.Count(h=>(h.CTRead.Early&light)!=0);
        int punished=recent.Count(h=>PlantArea(h)==light && h.Winner=="T");
        int repeated=recent.TakeWhile(h=>h.OwnPlanCT==play.ToString()).Count();
        bool hitLast=PlantArea(recent[0])==light && recent[0].Winner=="T";
        if(punished>=2 || fast>=2 || hitLast && repeated>=1)
            return (-12f,SiteText(light)+"近期承压，不再主动让点");
        if(repeated>=2) {
            bool useful=recent.Take(2).All(h=>h.Winner=="CT" && (h.CTRead.Mass&heavy)!=0 &&
                         (h.CTRead.Mass&light)==0 && PlantArea(h)!=light);
            if(!useful || repeated>=3)return (-12f,"连续选择同一弱侧，重新分防");
            return (-.35f,"强侧连续看到多人且奏效");
        }
        if(recent.Count(h=>h.OwnPlanCT==play.ToString())>=3)return (-5f,"此布局近期重复过多");
        if(recent.Count(h=>(h.CTRead.Early&heavy)!=0)>=2)
            return (1.2f,SiteText(heavy)+"多次早期见到多人，提前照应");
        if(repeated==1)return (-.8f,"上轮已用过同一弱侧");
        return default;
    }
}
