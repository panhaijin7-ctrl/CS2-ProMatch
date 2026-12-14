using System;
using System.Linq;
using System.Collections.Generic;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;

namespace NadeSystem;

public partial class NadeSystemPlugin
{
    private Func<int,(int Site,int Phase,int Lead,int Second)>? _utilityBrief;
    private Func<int,float,float,float,int>? _offerScreen;
    private Action<int,int>? _screenUpdate;
    private readonly Dictionary<(int Slot,string Id),float> _retryFlash=new();
    private readonly List<(int Side,string Kind,float X,float Y,float Z,float End)> _reservedLandings=new();
    private (int Site,int Phase,int Lead,int Second) Brief(int slot) {
        if(!_competitiveMatch)return (0,0,-1,-1);
        EnsureMatchCallsBridge();
        return _utilityBrief?.Invoke(slot)??(0,0,-1,-1);
    }
    // One decision across overlapping lineup triggers. Favor the covered
    // route and the need of the pair over database insertion order.
    private static int UtilityPriority(int phase,bool front,bool same,string kind,bool timed) {
        if(phase==6 && (kind is "flash" or "smoke" or "molotov" or "he"))return -1;
        if(phase==0)return timed?3:1;
        if(same && phase is 2 or 4) {
            if(front)return kind switch {"smoke"=>4,"flash"=>3,_=>1};
            return kind switch {"smoke"=>9,"flash"=>8,"molotov"=>6,_=>3};
        }
        if(same && phase==3)return kind switch {"smoke"=>9,"molotov"=>7,"flash"=>6,_=>4};
        if(same && phase==5)return kind switch {"smoke"=>8,"flash"=>7,_=>2};
        return timed?5:same?4:1;
    }
    private IEnumerable<GrenadeData> ByIntent(CCSPlayerController actor,IReadOnlyList<GrenadeData> records) {
        if(!_competitiveMatch || records.Count==0 || actor.PlayerPawn.Value?.AbsOrigin is not {} pos)return records;
        var brief=Brief(actor.Slot);
        if(brief.Phase==0)return records;
        // The global grid contains nearby spawn positions too. Sort only
        // those in range, preserving the original order on ties.
        List<(GrenadeData G,int Rank)>? items=null;
        foreach(var g in records) {
            float dx=g.ZoneX-pos.X,dy=g.ZoneY-pos.Y;
            float radius=Math.Max(g.ZoneRadius,165f);
            if(dx*dx+dy*dy>radius*radius || Math.Abs(pos.Z+64-g.ProjectilePosition.Z)>85)continue;
            if(brief.Phase==6)continue;
            int site=_siteForPoint?.Invoke(g.LandingPosition.X,g.LandingPosition.Y,g.LandingPosition.Z)??0;
            if(brief.Phase is 2 or 4 or 5 && site is 1 or 2 && site!=brief.Site &&
               g.GrenadeType is "smoke" or "flash" or "molotov")continue;
            int score=UtilityPriority(brief.Phase,actor.Slot==brief.Lead,site==brief.Site,g.GrenadeType,
                !string.IsNullOrEmpty(g.TeamTag));
            if(score<0)continue;
            items??=new();
            int index=items.Count;
            while(index>0 && items[index-1].Rank<score)index--;
            items.Insert(index,(g,score));
        }
        return items==null?Array.Empty<GrenadeData>():items.Select(i=>i.G);
    }
    private static bool SamePurpose(string kind,float dx,float dy,float dz) {
        int radius=kind=="smoke"?255:kind=="flash"?335:195;
        return Math.Abs(dz)<165 && dx*dx+dy*dy+dz*dz<radius*radius;
    }
    private bool LaneTaken(int side,GrenadeData lineup) {
        if(!_competitiveMatch || lineup.GrenadeType is not ("smoke" or "flash" or "molotov"))return false;
        var point=lineup.LandingPosition;
        foreach(var m in motions.Values) {
            if(m.Team!=side || m.SpawnedAt>=0 || m.Lineup is not {} g || g.GrenadeType!=lineup.GrenadeType)continue;
            var q=g.LandingPosition;
            if(SamePurpose(g.GrenadeType,q.X-point.X,q.Y-point.Y,q.Z-point.Z))return true;
        }
        float now=Server.CurrentTime;
        for(int i=_reservedLandings.Count-1;i>=0;i--) {
            var a=_reservedLandings[i];
            if(a.End<=now){_reservedLandings.RemoveAt(i);continue;}
            if(a.Side==side && a.Kind==lineup.GrenadeType &&
               SamePurpose(a.Kind,a.X-point.X,a.Y-point.Y,a.Z-point.Z))return true;
        }
        return false;
    }
    private void ConfirmLane(int side,GrenadeData g) {
        if(!_competitiveMatch || g.GrenadeType is not ("smoke" or "flash" or "molotov"))return;
        var p=g.LandingPosition;
        float seconds=g.GrenadeType switch {"smoke"=>14.5f,"flash"=>1.45f,_=>5.5f};
        _reservedLandings.Add((side,g.GrenadeType,p.X,p.Y,p.Z,Server.CurrentTime+seconds));
    }
    private bool MayRetrySupport(int slot,string id) {
        var brief=Brief(slot);
        if(brief.Phase is not (2 or 3 or 4 or 5))return false;
        var key=(slot,id);
        float now=Server.CurrentTime;
        if(_retryFlash.GetValueOrDefault(key)>now)return false;
        _retryFlash[key]=now+.55f;
        return true;
    }
}
