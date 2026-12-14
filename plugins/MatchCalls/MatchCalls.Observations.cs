using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // World time, game thread only. A report is a value snapshot, never a live entity.
    private const float VisualMemory = 4f, Corroboration = 2.25f, SoundMemory = 1.6f;
    private readonly record struct Sighting(Point At, float Time, int Zone, int Witness, bool Awp, bool Bomb,int Place);
    private readonly Dictionary<(byte Side,uint Raw),Sighting> seen = new();
    private readonly Dictionary<(byte Side,uint Raw),(Point At,float Time)> heard = new();
    private readonly Dictionary<int,(Point At,float Until)> smokeClouds = new();
    private readonly Dictionary<(byte Side,int Zone),int> lastAlert = new();
    private float heardDefuseUntil, lastCtCue, probeAfter;
    private int listenTick = -1;
    private CCSPlayerController[] listeners = Array.Empty<CCSPlayerController>();
    private int rotationStrength;
    private readonly float[] muffledUntil=new float[4];
    private readonly Dictionary<(byte Side,uint Raw),int> noiseAreas=new();
    private int HeardArea((byte Side,uint Raw) key)=>noiseAreas.GetValueOrDefault(key);
    private static bool IsNukeMap=>Server.MapName=="de_nuke";

    // The nav label may lag a ladder/vent transition. A point between decks
    // is not evidence of either site. High catwalks and the lower ramp are
    // intentionally distinct from the overlapping plant floors.
    private static int DeckArea(Point at,string tag) {
        if(!float.IsFinite(at.X+at.Y+at.Z))return 0;
        if(tag is "outside" or "yard" or "lobby" or "admin" or "hell" or "ramp" or "secret" or
            "roof" or "garage" or "tspawn" or "ctspawn" or "radio" || tag.Contains("vent") ||
            tag.Contains("tunnel") || tag.Contains("stair"))return 0;
        if(at.X is <188 or >1080 || at.Y is < -1505 or > -302)return 0;
        bool high=at.Z is >= -477 and <= -86;
        bool low=at.Z is >= -851 and <= -560;
        if(tag is "bombsitea" or "asite" or "heaven" or "rafters")return high?1:0;
        if(tag is "bombsiteb" or "bsite" or "decon")return low?2:0;
        if(high && at.X>=256 && at.Y>=-1420)return 1;
        if(low && at.Y<=-495)return 2;
        return 0;
    }
    public static int SiteAtLanding(float x,float y,float z) =>
        activeInstance is {} m ? m.ZoneAt(new Point(x,y,z)) : 0;
    private static bool ClearWorldRay(Point a,Point b) {
        try {
            var tr=Trace.TraceEndShape(new Vector(a.X,a.Y,a.Z),new Vector(b.X,b.Y,b.Z),
                options:new TraceOptions { InteractsWith=Masks.SolidBrushOnly });
            return tr.Fraction>=.999f;
        } catch {return false;}
    }
    private static bool SharedLevel(Point a,Point b) {
        if(!IsNukeMap || Math.Abs(a.Z-b.Z)<=109)return true;
        return ClearWorldRay(a with{Z=a.Z+48},b with{Z=b.Z+38});
    }
    // A model is allowed to suggest another site, but a kill elsewhere does
    // not establish that it is open. Recheck only our own current observations.
    private static bool RoomToTurn(int confirmed,bool otherContested,bool routeReady,float seconds,float travel) =>
        !otherContested && (confirmed>=3 || confirmed>=2 && routeReady) &&
        seconds>=Math.Max(32f,travel/155f+14f);

    private bool CanRedirect(int target,CCSGameRules rules,CCSPlayerController[] players) {
        if(target is not (1 or 2) || rules.BombPlanted || Arming() || IsTCommittedToSite() ||
            playerDirectedSides.Contains(2) || pending.ContainsKey(2) || waitingWave.Count>0 ||
            !plans.TryGetValue(2,out var plan) || plan.Phase!=0 || plan.Caller!=0 ||
            plan.FinalB==(target==2) || IsFake(plan.Play) || Layout() is not {} map)return false;
        var friends=players.Where(p=>p.TeamNum==2 && Present(p)).ToArray();
        bool staged=HoldingReserve(plan);
        var carrier=staged?PickCollector(friends,reserve!.Floor,reserve):friends.FirstOrDefault(CarriesC4);
        if(carrier==null || !carrier.IsBot || !staged && IsOccupied(carrier) || Fighting(carrier) || HoldingGrenade(carrier))return false;
        var goal=target==2?map.B.Center:map.A.Center;
        var start=staged?reserve!.Floor:Position(carrier);
        float travel=Walk(start,goal);
        if(travel>1350 && Walk(start,target==2?map.A.Center:map.B.Center)<travel*.85f) {
            saveSpawnT??=Spawns(2);
            if(saveSpawnT.Length>0)travel=Walk(start,saveSpawnT[0])+Walk(saveSpawnT[0],goal);
        }
        if(staged)travel+=RecoveryCost(Position(carrier),start)+140;
        float now=Server.CurrentTime;
        var reading=ReadBoard(2,now);
        bool contested=reading.At(target).Warning;
        bool lane=friends.Any(p=>p!=carrier && !p.PlayerPawn.Value!.InBuyZone && Walk(Position(p),goal)<1250 &&
            Math.Abs(Position(p).Z-goal.Z)<170 && (!p.IsBot || !Fighting(p) && !Busy(p.Slot)));
        float seconds=rules.RoundStartTime+rules.RoundTime-now;
        var from=reading.At(3-target);
        if(ContestedEntry(from) && AdvantageAt(target,reading,now,players) &&
           seconds>=Math.Max(32f,travel/155f+14f))return true;
        return RoomToTurn(from.Eyes,contested,lane,seconds,travel);
    }
    private void ClearObservations()
    {
        seen.Clear(); heard.Clear(); noiseAreas.Clear(); Array.Clear(muffledUntil); smokeClouds.Clear(); lastAlert.Clear();
        ClearRelief(); ClearSiteFight(); recentLoss.Clear();Array.Clear(utilityHeard);Array.Clear(laneWindow);
        heardDefuseUntil = 0; lastCtCue = -100; probeAfter = 0; rotationStrength = 0;
        listeners = Array.Empty<CCSPlayerController>(); listenTick = -1;
    }

    private static string AreaName(int zone) => zone switch { 1=>IsNukeMap?"上层A区":"A区", 2=>IsNukeMap?"下层B区":"B区", 3=>"中路",
        4=>"外场",5=>"大厅",6=>"铁板",7=>"三楼",8=>"三楼下",9=>"黄房",10=>"铁门",
        11=>"K1",12=>"上层管道",13=>"下层管道",14=>"管道",15=>"更衣室",16=>"A 上层横梁",
        17=>"B 观察室",18=>"电台",19=>"车库",20=>"小连接",21=>"斜坡",22=>"中门",23=>"A 大",
        24=>"B 洞",25=>"A 小",26=>"香蕉道",27=>"公寓",28=>"宫殿",29=>"拱门",30=>"A 坡",
        31=>"B 门",32=>"警家",33=>"匪家",34=>"B 坡", _=>"点外" };
    // Speak the last confirmed callout, not today's position of a hidden
    // pawn. Two players outside different sites must not become a fake stack.
    private static int PlaceKey(string? place,Point p,int zone) {
        var tag=(place??"").Replace(" ","").ToLowerInvariant();
        if(IsNukeMap){
            if(tag.Contains("vent"))return p.Z > -480 ? 12 : p.Z < -574 ? 13 : 14;
            int nuke=tag switch {
                "outside" or "yard"=>4,"lobby"=>5,"ramp"=>6,"heaven" when p.Z>-300=>7,
                "hell" when p.Z<-300=>8,"hut"=>9,"squeaky"=>10,"secret"=>11,"lockerroom"=>15,
                "rafters" when p.Z> -300=>16,"observation" when p.Z < -555=>17,"radio"=>18,
                "garage"=>19,"mini"=>20,_=>0};
            if(nuke>0)return nuke;
        }
        return tag switch {
            "middoors"=>22,"longa" or "longdoors" or "outsidelong"=>23,
            "uppertunnel" or "lowertunnel" or "btunnels" when Server.MapName=="de_dust2"=>24,
            "catwalk" or "shorta" or "shortstairs" when Server.MapName=="de_dust2"=>25,
            "banana"=>26,"apartments"=>27,"palaceinterior" or "palacealley"=>28,
            "connector"=>29,"aramp"=>30,"bdoors"=>31,"ctspawn"=>32,"tspawn"=>33,
            "bramp"=>34,_=>zone
        };
    }
    private int ZoneAt(Point at, string? place = null)
    {
        // Do not turn every contact into a site hit, especially on vertically stacked maps.
        string tag = (place??"").Replace(" ","").ToLowerInvariant();
        if(IsNukeMap)return DeckArea(at,tag);
        if (tag is "bombsitea" or "asite") return 1;
        if (tag is "bombsiteb" or "bsite") return 2;
        if (tag.Contains("middle") || tag is "mid" or "topmid" or "lowermid" or "middoors") return 3;
        if (tag.Contains("connector") || tag.Contains("tunnel") || tag is "outside" or "lobby" or "yard") return 0;
        if (defenseA is not {} a || defenseB is not {} b) return 0;
        float da = Distance3(at,a), db = Distance3(at,b);
        var nearest = da<db ? a : b;
        if (MathF.Abs(at.Z-nearest.Z)>175 || Math.Min(da,db)>900*900 ||
            MathF.Abs(MathF.Sqrt(da)-MathF.Sqrt(db))<115) return 0;
        return da<db ? 1 : 2;
    }

    // A listener must be present when the sound occurs. Never re-evaluate
    // audibility later at a new position, or promote a noise to a player count.
    private CCSPlayerController? Listener(byte side, Point at, float radius)
    {
        if (listenTick != Server.TickCount)
        {
            listeners = LivePlayers().Where(IsAvailableBot).ToArray();
            listenTick = Server.TickCount;
        }
        bool muffled=false;
        foreach(var p in listeners) {
            if(!p.IsValid || p.TeamNum!=side || !p.PawnIsAlive || p.PlayerPawn.Value?.AbsOrigin==null)continue;
            var here=Position(p);
            float dist=Distance3(at,here);
            if(dist>radius*radius)continue;
            if(SharedLevel(here,at))return p;
            // Only keep a generic noise when the floor blocks localization.
            // Try all other listeners first. There may be one downstairs.
            if(dist<=radius*radius*.36f)muffled=true;
        }
        if(muffled && side is 2 or 3)muffledUntil[side]=Server.CurrentTime+1.0f;
        return null;
    }
    private void RecordSound(CCSPlayerController source,float radius)
    {
        if (betweenRounds || radius<=0 || source.TeamNum is not (2 or 3) || !source.PawnIsAlive ||
            source.PlayerPawn.Value?.AbsOrigin is not {} origin) return;
        var at = Point.At(origin);
        byte side = (byte)(5-source.TeamNum);
        if (Listener(side,at,radius)==null) return;
        static float Cell(float a)=>MathF.Round(a/256f)*256f;
        var key=(side,source.PlayerPawn.Raw);
        var cell=new Point(Cell(at.X),Cell(at.Y),IsNukeMap?MathF.Round(at.Z/96f)*96f:Cell(at.Z));
        int area=ZoneAt(cell);
        // The coarse cell must agree with the source region. A sound at a
        // boundary does not acquire a site label merely by rounding.
        // Do not sample an opponent's dynamic LastPlaceName for an audio clue.
        noiseAreas[key]=IsNukeMap && area!=DeckArea(at,"")?0:area;
        heard[key]=(cell,Server.CurrentTime);
        if(side==3) lastCtCue = Server.CurrentTime;
    }
    private void RecordSight(byte side,uint raw,Point at,int zone,int witness,bool awp,bool bomb)
    {
        seen[(side,raw)] = new Sighting(at,Server.CurrentTime,zone,witness,awp,bomb,zone);
        if(side==3) lastCtCue = Server.CurrentTime;
    }
    // Cross-plugin contract: 0 unknown, 1 sound cell, 2 last observed position.
    public static (int Kind,float X,float Y,float Z) KnownContact(int team,uint raw)
    {
        var self=activeInstance;
        if (self==null || self.betweenRounds || team is not (2 or 3)) return default;
        var key=((byte)team,raw);
        float now=Server.CurrentTime;
        bool visual=self.seen.TryGetValue(key,out var v) && now-v.Time is >=0 and <=VisualMemory;
        if (self.heard.TryGetValue(key,out var a) && now-a.Time is >=0 and <=SoundMemory &&
            (!visual || a.Time-v.Time>.35f)) return (1,a.At.X,a.At.Y,a.At.Z);
        return visual ? (2,v.At.X,v.At.Y,v.At.Z) : default;
    }
    public static bool HeardDefuse() => activeInstance is {} m && !m.betweenRounds && Server.CurrentTime < m.heardDefuseUntil;
    private bool Obscured(Point eye,Point end)
    {
        float dx=end.X-eye.X,dy=end.Y-eye.Y,dz=end.Z-eye.Z;
        float d2=dx*dx+dy*dy+dz*dz;
        foreach(var cloud in smokeClouds.Values)
        {
            if (cloud.Until<=Server.CurrentTime) continue;
            float x=cloud.At.X-eye.X, y=cloud.At.Y-eye.Y, z=cloud.At.Z+54-eye.Z;
            float t=Math.Clamp((dx*x+dy*y+dz*z)/Math.Max(1,d2),0f,1f);
            x-=dx*t; y-=dy*t; z-=dz*t;
            if (x*x+y*y+z*z <= 146*146) return true;
        }
        return false;
    }
    // Project into the observer's real view, including pitch. Comparing two
    // independent world yaw angles fails when looking nearly straight down.
    private static bool InsideView(Point eye,Point at,float pitch,float yaw) {
        float x=at.X-eye.X,y=at.Y-eye.Y,z=at.Z-eye.Z;
        var (sy,cy)=MathF.SinCos(yaw*MathF.PI/180f);
        var (sp,cp)=MathF.SinCos(pitch*MathF.PI/180f);
        float along=cy*x+sy*y;
        float depth=cp*along-sp*z;
        return depth>.1f && MathF.Abs(cy*y-sy*x)<=1.32f*depth &&
            MathF.Abs(sp*along+cp*z)<=.985f*depth;
    }
    private bool VisibleSample(Point eye,Point end,float pitch,float yaw) =>
        InsideView(eye,end,pitch,yaw) && !Obscured(eye,end) && ClearWorldRay(eye,end);
    private bool ConfirmedSight(CCSPlayerController watcher,CCSPlayerController target)
    {
        var p=watcher.PlayerPawn.Value;
        if(p?.AbsOrigin==null || p.Bot is not {IsEnemyVisible:true} brain ||
            p.BlindUntilTime>Server.CurrentTime || p.EyeAngles is not {} look ||
            !target.PawnIsAlive || target.PlayerPawn.Value is not {IsValid:true,AbsOrigin:not null} other)return false;
        if(brain.Enemy.Raw!=target.PlayerPawn.Raw && !IsSpottedInMask(watcher,target))return false;
        var a=Position(watcher);var b=Position(target);
        var eye=a with {Z=a.Z+Math.Clamp(p.ViewOffset.Z,42f,68f)};
        float h=Math.Clamp(other.ViewOffset.Z,42f,68f);
        // The game must already confirm a visible enemy. A clear ray by
        // itself can never create a sighting through smoke, walls or floors.
        return VisibleSample(eye,b with{Z=b.Z+h-4},look.X,look.Y) ||
               VisibleSample(eye,b with{Z=b.Z+h*.63f},look.X,look.Y) ||
               VisibleSample(eye,b with{Z=b.Z+h*.29f},look.X,look.Y);
    }

    private Sighting[] Reports(byte side,int zone,float age) => seen.Where(kv=>kv.Key.Side==side &&
        kv.Value.Zone==zone && Server.CurrentTime-kv.Value.Time<=age).Select(kv=>kv.Value).ToArray();
    private static int Strength(Sighting[] facts) =>
        facts.Any(f=>f.Bomb) ? 3 : facts.Length>=2 ? 2 : facts.Length;
    private string CurrentIntel(byte side)
    {
        float now=Server.CurrentTime;
        var parts = seen.Where(k=>k.Key.Side==side && k.Value.Place!=0 && now-k.Value.Time<=VisualMemory)
            .GroupBy(k=>k.Value.Place).Select(g=>$"{AreaName(g.Key)}近4秒目击{g.Count()}人，最近{now-g.Max(x=>x.Value.Time):F1}秒前{(g.Any(x=>x.Value.Bomb)?"见包":"")}").ToList();
        foreach(int area in heard.Where(k=>k.Key.Side==side && now-k.Value.Time<=SoundMemory)
            .Select(k=>HeardArea(k.Key)).Distinct()) parts.Add($"{AreaName(area)}有声音，人数不明");
        if(side is 2 or 3 && now<muffledUntil[side])parts.Add("附近有动静，楼层和人数未确认");
        return parts.Count==0 ? "暂无可靠位置" : string.Join("，",parts);
    }
    // A sound-only rotation borrows one defender. A subsequent verified hit
    // upgrades it. Otherwise he returns once, unless his job or pawn changed.
    private sealed record Shift(int Slot,uint Pawn,int Area,int Original,float Until,Duty Job);
    private Shift? coverShift;
    private void RecheckCover(CCSGameRules rules)
    {
        if(WatchingDrop){coverShift=null;return;}
        if(coverShift is not {} shift) return;
        var mover=Utilities.GetPlayerFromSlot(shift.Slot);
        if (rules.BombPlanted || playerDirectedSides.Contains(3) || pending.ContainsKey(3) || HasHumanPlan(3) || mover==null || !Present(mover) || !IsAvailableBot(mover) ||
            mover.TeamNum!=3 || mover.PlayerPawn.Raw!=shift.Pawn || Busy(shift.Slot) ||
            Strength(Reports(3,shift.Area,Corroboration))>=2) { coverShift=null; return; }
        var other=ReadBoard(3,Server.CurrentTime).At(3-shift.Area);
        if(!other.Confirmed && (Server.CurrentTime<shift.Until || StillContested(shift.Area,Server.CurrentTime)) ||
           Nav() is not {} nav) return;
        if(Fighting(mover) || HoldingGrenade(mover) || !other.Package && (Reports(3,shift.Area,VisualMemory).Length>0 ||
            heard.Any(k=>k.Key.Side==3 && Server.CurrentTime-k.Value.Time<=SoundMemory && HeardArea(k.Key)==shift.Area)))
        {
            coverShift=shift with { Until=Server.CurrentTime+2f };
            return;
        }
        coverShift=null;
        ReturnToPost(shift,nav,other.Confirmed?"另一侧明确来人":"没有新增目击");
    }
    private void ReturnToPost(Shift shift,Navigation nav,string why) {
        var (a,b)=Sites();
        int idx=shift.Original==2?b:a;
        if(idx<0)return;
        Withdraw(shift.Slot,"cover expired");
        if(shift.Original==3 && Layout() is {} map && plans.TryGetValue(3,out var existing) &&
            existing.Roles.TryGetValue(shift.Slot,out var mobile)) {
            SetPost(mobile,3,Duty.Pivot,map.Pivot);Approach(existing,nav,shift.Slot,mobile,map.Pivot);
            aiControlledSlots.Add(shift.Slot);ReportRoles(existing);
            Track(3,"队内协同","恢复机动位",why,1);
            Logger.LogInformation("intel cover return slot={Slot} site=3",shift.Slot);
            return;
        }
        if(nav.MoveToSite(shift.Slot,idx))
        {
            assigned[shift.Slot]=(3,shift.Pawn,shift.Original);
            aiControlledSlots.Add(shift.Slot);
            if(plans.TryGetValue(3,out var plan) && plan.Roles.TryGetValue(shift.Slot,out var role)) {
                SetPost(role,shift.Original,shift.Job);ReportRoles(plan);
            }
            Track(3,"队内协同","恢复防区",why,1);
            Logger.LogInformation("intel cover return slot={Slot} site={Area}",shift.Slot,shift.Original);
        }
    }

    private void UpdateCalloutsAndRotations(CCSPlayerController[] players, CCSGameRules rules)
    {
        float now=Server.CurrentTime;
        foreach(var key in seen.Where(kv=>now-kv.Value.Time>VisualMemory).Select(kv=>kv.Key).ToArray()) seen.Remove(key);
        foreach(var key in heard.Where(kv=>now-kv.Value.Time>SoundMemory).Select(kv=>kv.Key).ToArray()) {heard.Remove(key);noiseAreas.Remove(key);}
        foreach(var key in smokeClouds.Where(kv=>now>=kv.Value.Until).Select(kv=>kv.Key).ToArray()) smokeClouds.Remove(key);
        foreach(var watcher in players)
        {
            if (!IsAvailableBot(watcher) || watcher.PlayerPawn.Value?.Bot?.IsEnemyVisible!=true) continue;
            foreach(var other in players)
            {
                if (other.TeamNum==watcher.TeamNum || !ConfirmedSight(watcher,other)) continue;
                var pawn=other.PlayerPawn.Value!;
                var at=Position(other);
                var item=pawn.WeaponServices?.ActiveWeapon.Value?.DesignerName;
                if(watcher.TeamNum==3 && dustRound>0)crossEvidence.Saw(other.EntityHandle.Raw,item);
                int zone=ZoneAt(at,pawn.LastPlaceName);
                if(watcher.TeamNum==3 && !rules.BombPlanted)FrontSight(zone,at,now);
                var contact=(watcher.TeamNum,other.PlayerPawn.Raw);
                RecordSight(contact.Item1,contact.Item2,at,zone,watcher.Slot,item=="weapon_awp",item=="weapon_c4");
                seen[contact]=seen[contact] with {Place=PlaceKey(pawn.LastPlaceName,at,zone)};
            }
        }
        if(!rules.BombPlanted) {
            var defence=ReadBoard(3,now);
            KeepReading(3,defence,now);KeepReading(2,ReadBoard(2,now),now);
            DirectDefence(defence,now);
            RecoverRelief(defence,now,rules);
        }
        // Collect first so two teammates seeing the same pawn still count as one.
        foreach(var group in seen.Where(k=>now-k.Value.Time<.24f)
            .GroupBy(k=>(k.Key.Side,k.Value.Place,k.Value.Zone)).ToArray())
        {
            var (side,place,zone)=group.Key;
            var local=seen.Where(k=>k.Key.Side==side && k.Value.Place==place && now-k.Value.Time<=Corroboration)
                .Select(k=>k.Value).ToArray();
            // Unknown locations are independent. Avoid a synthetic count
            // assembled from witnesses on opposite ends of the map.
            if(place==0)local=new[]{group.First().Value};
            var witness=Utilities.GetPlayerFromSlot(group.First().Value.Witness);
            string text=$"{AreaName(place)}目击 {local.Length} 人{(local.Any(f=>f.Bomb)?"，见包":"")}{(local.Any(f=>f.Awp)?"，有大狙":"")}";
            var key=(side,place);
            int priority=Strength(local);
            if(siteCalloutCooldown.GetValueOrDefault(key)<=now || lastAlert.GetValueOrDefault(key)<priority) {
                siteCalloutCooldown[key]=now+6f; lastAlert[key]=priority;
                RecordTeamObservation(side,text);
                TeamPrompt(side,"目击  ·  "+ReportName(witness),text,priority>=2?4:3);
                BroadcastTeamIntelChat(side,$"[信息 · {ReportName(witness)}] {text}");
                Logger.LogInformation("intel sight team={Team} zone={Zone} targets={Count} level={Level} place={Place}",side,zone,local.Length,priority,place);
            }
        }
    }
}
