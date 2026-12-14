using System;
using System.Linq;

// All travel times here deliberately underestimate the time needed. A knife-speed straight line
// grants every reasonable path, even across floors, before a contested round can be abandoned.
public sealed partial class MatchCalls
{
    private const float OptimisticRunSpeed=265f;
    private sealed record SaveWindow(float Remaining,int Friends,int Enemies,bool Economy,float BestDefuse,
        bool ViableDefuse,bool PlantPossible,bool CarrierArming);
    private sealed record SaverState(byte Side,int Price,int Wallet,float BombDistance,bool Guard,bool GuardNear,bool Contact);

    private static float DefuseTime(float distance,bool kit) =>
        Math.Max(0,distance-85f)/OptimisticRunSpeed+(kit?5f:10f);

    private static string? SaveReason(SaveWindow w,SaverState self,bool planted)
    {
        if(self.Price<1200 || w.Friends==0 || w.Remaining<0 || w.Remaining>20)return null;
        if(planted && self.Side==3){
            if(w.ViableDefuse || w.Enemies==0 && w.BestDefuse<=w.Remaining+.25f)return null;
            if(w.BestDefuse>w.Remaining+.25f)return "defuse clock";
            // An isolated, poorly funded rifle/AWP gets an economic decision only when the round
            // still counts toward another buy and there is little time left after travel+defuse.
            if(w.Economy && w.Friends==1 && w.Enemies>=3 && self.Price>=2500 && self.Wallet<5500 &&
                self.BombDistance>=850 && w.Remaining-w.BestDefuse<4 && !self.Contact)return "unfavourable retake";
        }
        if(self.Side!=2)return null;
        if(!planted){
            if(!w.Economy || w.CarrierArming || w.PlantPossible || w.Enemies<=w.Friends || self.Contact)return null;
            if(w.Remaining<=10 && w.Friends<=2 && self.Price>=1500)return "plant clock";
            return null;
        }
        if(w.Remaining>7 || self.Contact)return null;
        // Never use enemy positions, their kits, or a hidden defuse to decide when T can leave.
        if(w.Enemies==0)return "blast escape";
        if(w.Friends>1 && !self.Guard && self.GuardNear)return "postplant escape";
        // A last T far off site cannot affect a defuse in the remaining clock. Keep the local
        // defender contesting the bomb, even below five seconds: a defuse may already be running.
        if(w.Friends>1 && !self.Guard && !self.GuardNear && self.BombDistance>1250 &&
            (self.BombDistance-600)/OptimisticRunSpeed>w.Remaining+.75f)return "out of reach";
        return null;
    }

    private static bool NextBuyMatters(int played,int max,int ot,int opposingScore,bool half=true)
    {
        if(max<2 || opposingScore<0)return false;
        if(played<max){
            if(half && played+1==max/2 || played+1>=max)return false;
            return opposingScore<max/2;
        }
        if(ot<2)return false;
        int offset=(played-max)%ot;
        if(offset+1==ot/2 || offset+1>=ot)return false;
        return opposingScore<max/2+(played-max)/ot*(ot/2)+ot/2;
    }

    private static float SegmentClosest(Point start,Point goal,Point hazard)
    {
        float x=goal.X-start.X,y=goal.Y-start.Y;
        float t=Math.Clamp(((hazard.X-start.X)*x+(hazard.Y-start.Y)*y)/Math.Max(1,x*x+y*y),0f,1f);
        return MathF.Sqrt((start.X+t*x-hazard.X)*(start.X+t*x-hazard.X)+(start.Y+t*y-hazard.Y)*(start.Y+t*y-hazard.Y));
    }
    private static Point? Refuge(Point start,Point? hazard,Point[] home,Point[] other)
    {
        if(hazard is not {} bomb)return home.OrderBy(x=>Distance3(x,start)).Cast<Point?>().FirstOrDefault();
        float here=MathF.Sqrt(start.Distance2(bomb));
        if(here>=1800)return start;
        // Both teams' real spawn points are walkable map destinations. Reject paths that would
        // cut back through the bomb. If already well away, hold rather than crossing the map.
        var options=home.Concat(other).Select(goal=>(P:goal,Range:MathF.Sqrt(goal.Distance2(bomb)),
                Walk:MathF.Sqrt(Distance3(start,goal)),Clear:SegmentClosest(start,goal,bomb)))
            .Where(o=>o.Range>=Math.Max(1375,here+200) && o.Clear>=here-70f)
            .OrderBy(o=>o.Walk+Math.Max(0,1850-o.Range)*2f);
        foreach(var o in options)return o.P;
        return here>=1175?start:null;
    }
}
