using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls : BasePlugin
{
    public override string ModuleName => "本地人机战术指挥";
    public override string ModuleVersion => "2.0.1";
    public override string ModuleAuthor => "panhaijin7-ctrl";

    private enum Order { A, B, Split, Follow, Hold, Release, FakeA, FakeB, DefaultA, DefaultB, Elastic, StackA, StackB, Go,
        ContactA, ContactB, RouteA, RouteB, RetakeA, RetakeB, Save, BoostA, BoostB }
    private static readonly string[] Labels = { "全队去 A", "全队去 B", "A、B 分点", "跟我走", "原地待命", "自由行动",
        "佯攻 A，转 B", "佯攻 B，转 A", "分组默认，合 A", "分组默认，合 B", "均衡分防，动态回防", "重防 A，留 B 锚点", "重防 B，留 A 锚点", "现在执行下一阶段",
        "接触 A，交火后集合", "接触 B，交火后集合", "双线夹 A", "双线夹 B", "放 A，集合回防", "放 B，集合回防", "撤回出生区保枪", "双架上山，合 A", "双架上山，合 B" };
    private static readonly Order[] AttackMenu = { Order.RouteA, Order.RouteB, Order.DefaultA, Order.DefaultB, Order.ContactA, Order.ContactB, Order.FakeA, Order.FakeB, Order.A, Order.B, Order.Split, Order.Follow, Order.Hold, Order.Save, Order.Release };
    private static readonly Order[] CacheMenu = AttackMenu.Take(2).Concat(new[]{Order.BoostA,Order.BoostB}).Concat(AttackMenu.Skip(2)).ToArray();
    private static readonly Order[] GenericAttackMenu = { Order.DefaultA, Order.DefaultB, Order.ContactA, Order.ContactB, Order.FakeA, Order.FakeB, Order.A, Order.B, Order.Split, Order.Follow, Order.Hold, Order.Save, Order.Release };
    private static readonly Order[] DefenseMenu = { Order.Elastic, Order.StackA, Order.StackB, Order.RetakeA, Order.RetakeB, Order.A, Order.B, Order.Split, Order.Follow, Order.Hold, Order.Save, Order.Release };
    private sealed class Menu
    {
        public int Index;
        public PlayerButtons Previous;
        public uint Controller;
        public byte Team;
        public float OpenedAt;
        public Order[] Choices = Array.Empty<Order>();
        public string Html = "";
        public Plan? Linked;
        public int OpenPhase, Seconds = int.MinValue;

        public int Stage(Plan? active,float now) => Linked==null ? -1 :
            StageSeconds(ReferenceEquals(Linked,active),OpenPhase,Linked.Phase,Linked.Deadline,now);
        public void Refresh(Plan? active,float now) {
            if(Linked==null)return;
            int left=Stage(active,now);
            if(Seconds==left)return;
            Seconds=left;
            Select(Index);
        }
        private string Item(int row) => Choices[row]!=Order.Go ? Title(Choices[row]) :
            Seconds<0 ? "阶段已切换，选其他指令" : OpenPhase==1 ? "佯攻组现在会合" : "现在执行下一阶段";

        public void Select(int index)
        {
            Index = (index + Choices.Length) % Choices.Length;
            int prev = (Index - 1 + Choices.Length) % Choices.Length;
            int next = (Index + 1) % Choices.Length;
            string heading=Linked==null || Seconds<0 ? "战术指挥" :
                $"{(OpenPhase==1?"会合":"合")} {(Linked.FinalB?"B":"A")} · 最迟 {Seconds} 秒";
            Html = $"<font color='#b0caff'>{heading}　{Index + 1}/{Choices.Length}</font><br>"
                + $"<font color='#777777'>↑ {Item(prev)}</font><br>"
                + $"<b><font color='#ffdf6b'>▶ {Item(Index)}</font></b><br>"
                + $"<font color='#aaaaaa'>↓ {Item(next)}</font><br>"
                + "<font color='#888888'>W/S选　A/D快翻　E/回车确认　R关</font>";
        }
    }

    private readonly Dictionary<int, Menu> menus = new();
    private readonly Dictionary<int,(int Tick,string Argument)> recent = new();
    private readonly Dictionary<byte, (uint Caller, Order Order)> pending = new();
    private readonly Dictionary<int, (byte Team, uint Pawn, int Site)> assigned = new();
    private bool betweenRounds;
    private Navigation? navigation;

    // CSS loads each plugin in its own assembly context. Bind BotNav's public API
    // to the instance the server already loaded, including after hot reload.
    private sealed class Navigation
    {
        public readonly Func<int, int, bool> MoveToSite;
        public readonly Action<int, int> Follow;
        public readonly Action<int> Hold;
        public readonly Func<int, bool> Release, IsControlled;
        private readonly MethodInfo setGoal;
        private readonly object fastest;
        private readonly object safest;
        private readonly object retreat;
        private readonly Func<object?> instance;
        private readonly object plugin;
        public bool Active => ReferenceEquals(instance(), plugin);
        public Navigation(Type type, object target)
        {
            plugin = target;
            instance = type.GetProperty("Instance")!.GetMethod!.CreateDelegate<Func<object?>>();
            T Method<T>(string name) where T : Delegate => type.GetMethod(name)!.CreateDelegate<T>(target);
            MoveToSite = Method<Func<int,int,bool>>("MoveToSite");
            Follow = Method<Action<int,int>>("Follow");
            Hold = Method<Action<int>>("Hold");
            Release = Method<Func<int,bool>>("Release");
            IsControlled = Method<Func<int,bool>>("IsControlled");
            setGoal = type.GetMethod("SetGoal")!;
            var routeType=setGoal.GetParameters()[4].ParameterType;
            fastest = Enum.Parse(routeType,"Fastest");
            safest = Enum.IsDefined(routeType,"Safest")?Enum.Parse(routeType,"Safest"):fastest;
            retreat=Enum.IsDefined(routeType,"Retreat")?Enum.Parse(routeType,"Retreat"):safest;
        }
        public void Point(int slot, Point p) => setGoal.Invoke(plugin,new object[]{slot,p.X,p.Y,p.Z,fastest});
        public void SafePoint(int slot, Point p) => setGoal.Invoke(plugin,new object[]{slot,p.X,p.Y,p.Z,safest});
        public void Retreat(int slot,Point p)=>setGoal.Invoke(plugin,new object[]{slot,p.X,p.Y,p.Z,retreat});
    }

    private Navigation? Nav()
    {
        if (navigation?.Active == true) return navigation;
        navigation = null;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies().Reverse()) {
            if (asm.GetName().Name != "BotNav") continue;
            var type = asm.GetType("BotNav.BotNavPlugin");
            var target = type?.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public)?.GetValue(null);
            if (target != null) { navigation = new Navigation(type!,target); break; }
        }
        return navigation;
    }

    private void ScheduleLocalConfig()
    {
        AddTimer(0.5f, () => {
            bool dedicated = Environment.GetCommandLineArgs().Contains("-dedicated", StringComparer.OrdinalIgnoreCase);
            if (dedicated && ConVar<bool>.Find("sv_lan")?.Value != true) return;
            var type = ConVar<int>.Find("game_type")?.Value;
            var mode = ConVar<int>.Find("game_mode")?.Value;
            var cfg = (type, mode) switch {
                (0, _) or (3, _) => "my_bot_normal_config.cfg",
                (1, 0) or (1, 2) => "my_bot_ffa_config.cfg",
                _ => null
            };
            if (cfg == null) return;
            Server.ExecuteCommand("exec " + cfg);
            if (!dedicated) Server.ExecuteCommand("exec local_match_controls.cfg");
            Logger.LogInformation("Local bot config {Config} on {Map} (type={Type}, mode={Mode})", cfg, Server.MapName, type, mode);
        }, TimerFlags.STOP_ON_MAPCHANGE);
    }

    public override void Load(bool hotReload)
    {
        LoadIglConfig();
        if (Environment.GetCommandLineArgs().Contains("-insecure", StringComparer.OrdinalIgnoreCase)) {
            RegisterListener<Listeners.OnMapStart>(_ => ScheduleLocalConfig());
            if (hotReload) ScheduleLocalConfig();
        }
        if (hotReload) AddTimer(0.7f, LogLocalTeam);
        AddCommand("css_call", "本地队伍指挥  a / b / split / follow / hold / auto", Command);
        AddCommandListener("say", Chat, HookMode.Pre);
        AddCommandListener("say_team", Chat, HookMode.Pre);
        AddCommand("css_callmenu", "打开战术菜单，再按一次确认", (p,c) => {
            if(p == null || !p.IsValid) return;
            string key = c.ArgCount>1 && c.GetArg(1)=="keypad" ? "keypad-enter" : "enter";
            if(p is {IsValid:true} && p.TeamNum is 2 or 3 && menus.TryGetValue(p.Slot,out var m) && m.Controller==p.EntityHandle.Raw) {
                if (m.Team != p.TeamNum) { CloseMenu(p); return; }
                if (Server.CurrentTime - m.OpenedAt < 0.20f) return;
                var choice=m.Choices[m.Index];
                Logger.LogInformation("menu confirm slot={Slot} key={Key} order={Order}",p.Slot,key,choice);
                ConfirmChoice(p,m);
            } else {
                Logger.LogInformation("menu open slot={Slot} key={Key}",p.Slot,key);
                Run(p,"");
            }
        });
        AddCommand("css_teamhud","切换三秒队内提示  on / off",(p,c)=>SetTeamHud(p,c.ArgCount>1?c.GetArg(1).ToLowerInvariant():""));
        RegisterListener<Listeners.OnTick>(UpdateMenus);
        RegisterListener<Listeners.OnTick>(TickFootwork);
        RegisterListener<Listeners.OnTick>(TickClimb);
        RegisterListener<Listeners.OnTick>(TickMid);
        RegisterEventHandler<EventHegrenadeDetonate>((e,i)=>{MidEvent(e);return HookResult.Continue;});
        AddTimer(0.125f, () => {CollectReplies();TickCooperation();}, TimerFlags.REPEAT);
        AddTimer(1f,()=>{if(!betweenRounds && reportedRound>0 && (reportDirty || Server.CurrentTime>=nextHeartbeat && FindHumanTeam().HasValue))PublishReport();},TimerFlags.REPEAT);
        AddTimer(0.25f, () => {
            if (betweenRounds) {
                if(autoSaves.Count>0 || Rules()?.BombPlanted==true) UpdateSaves();
                return;
            }
            CheckLooseWatch();
            if(!BotsStopped() && Rules() is {WarmupPeriod:false,FreezePeriod:false} game)
                UpdateCalloutsAndRotations(LivePlayers().ToArray(),game);
            UpdatePlans(); CheckAssignments(); UpdateOpening(); UpdateLurk(); UpdateSaves(); UpdateProIntel();
        }, TimerFlags.REPEAT);
        RegisterEventHandler<EventRoundEnd>((e, i) => {
            betweenRounds = true;
            TickPrompts();
            RecordIglRoundEnd(e.Winner);
            ConcludeReport(e.Winner);
            ClearOpening();
            ClearLurkRound();
            ClearProIntel();
            ClearIglRound();
            plans.Clear();
            ReleaseAll();
            return HookResult.Continue;
        });
        RegisterEventHandler<EventRoundStart>((e, i) => {
            betweenRounds = false;
            ClearSaves();
            ClearOpening();
            ClearLurkRound();
            ClearProIntel();
            ClearIglRound();
            plans.Clear();
            ReleaseAll();
            BeginMatchHistory();
            ScheduleIglDecisions();
            return HookResult.Continue;
        });
        RegisterEventHandler<EventRoundFreezeEnd>((e, i) => {
            var rules = Rules();
            lurkOpens = Server.CurrentTime + 5f;
            if (rules?.WarmupPeriod != true) {
                liveStartedAt=Server.CurrentTime;
                BeginOpening();
                foreach (var entry in pending.ToArray()) {
                    var caller = new CHandle<CCSPlayerController>(entry.Value.Caller).Value;
                    if (caller is { IsValid: true } && caller.TeamNum == entry.Key)
                        Apply(caller, entry.Value.Order);
                }
                pending.Clear();
                // The utility plugin performs its last purchase on this same event.
                int epoch=iglEpoch;
                Server.NextFrame(()=>{if(!betweenRounds && epoch==iglEpoch && activeInstance==this)ExecutePendingIglOrders();});
            }
            return HookResult.Continue;
        });
        RegisterListener<Listeners.OnMapEnd>(Reset);
        RegisterEventHandler<EventBombPlanted>((e,i) => {
            WhenPlanted();
            return HookResult.Continue;
        });
        RegisterEventHandler<EventBombDefused>((e,i)=>{
            Logger.LogInformation("finish result=defused slot={Slot}",e.Userid?.Slot??-1);
            EndDefuseJob();return HookResult.Continue;
        });
        RegisterEventHandler<EventBombAbortdefuse>((e,i)=>{
            Logger.LogInformation("finish abort slot={Slot}",e.Userid?.Slot??-1);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventBombExploded>((e,i)=>{
            Logger.LogInformation("finish result=expired cleared={Clear}",finishingClear);
            EndDefuseJob();return HookResult.Continue;
        });
        RegisterEventHandler<EventBombBegindefuse>((e,i) => {
            if(e.Userid is {IsValid:true} ct && ct.PlayerPawn.Value?.AbsOrigin is {} at &&
                Listener(2,Point.At(at),1100f)!=null) heardDefuseUntil=Server.CurrentTime+1.6f;
            Logger.LogInformation("finish begin slot={Slot} kit={Kit}",e.Userid?.Slot??-1,e.Haskit);
            TryFakeDefuseClutch(e.Userid, e.Haskit);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventItemPurchase>((e,i) => {
            if(e.Userid is {IsValid:true,IsBot:true} buyer) lastOpeningPurchase[buyer.Slot]=Server.CurrentTime;
            return HookResult.Continue;
        });
        RegisterEventHandler<EventWeaponFire>((e,i) => {
            if (e.Userid is {IsValid:true, IsBot:true} shooter) RecordGunshot(shooter);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventPlayerSound>((e,i) => {
            if(e.Userid is {IsValid:true} source && e.Duration>0) RecordSound(source,e.Radius);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventSmokegrenadeExpired>((e,i) => {
            smokeClouds.Remove(e.Entityid);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventSmokegrenadeDetonate>((e,i) => {
            smokeClouds[e.Entityid]=(new Point(e.X,e.Y,e.Z),Server.CurrentTime+20f);
            SmokeArrived(e.Entityid,e.Userid,new Point(e.X,e.Y,e.Z));
            if (e.Userid is {IsValid:true} thrower && thrower.TeamNum == 2)
                NoteTUtilityDetonation(new Vector(e.X, e.Y, e.Z));
            return HookResult.Continue;
        });
        RegisterEventHandler<EventFlashbangDetonate>((e,i) => {
            FlashEvent(e.Entityid,e.Userid,new Point(e.X,e.Y,e.Z));
            if (e.Userid is {IsValid:true} thrower && thrower.TeamNum == 2)
                NoteTUtilityDetonation(new Vector(e.X, e.Y, e.Z));
            return HookResult.Continue;
        });
        RegisterEventHandler<EventPlayerDeath>((e,i) => {
            MidFeed(e);
            var victim = e.Userid;
            if (victim is { IsValid: true } && victim.TeamNum is 2 or 3 && !betweenRounds) {
                var players = LivePlayers().ToArray();
                int aliveT = players.Count(p => p.TeamNum == 2);
                int aliveCT = players.Count(p => p.TeamNum == 3);
                var pawn=victim.PlayerPawn.Value;
                int area=pawn?.AbsOrigin is {} origin ? ZoneAt(Point.At(origin),pawn.LastPlaceName) : 0;
                string loc=AreaName(area);
                RememberLoss(victim.TeamNum,victim.PlayerPawn.Raw,area);
                if(victim.TeamNum==3 && e.Attacker is {IsValid:true,TeamNum:2})HomeContact(victim,true);
                if(victim.TeamNum==2 && lastCarrier!=0 && lastCarrier==victim.PlayerPawn.Raw) {
                    lostCarrier=lastCarrier;lostCarrierAt=Server.CurrentTime;
                }
                OnPartnerDown(victim,area);
                var key=((byte)(5-victim.TeamNum),victim.PlayerPawn.Raw);
                if(victim.TeamNum==3)LostDefender(victim.PlayerPawn.Raw,Server.CurrentTime);
                seen.Remove(key); heard.Remove(key); noiseAreas.Remove(key);
                if(victim.IsBot) BroadcastTeamIntelChat(victim.TeamNum,$"[信息 · {ReportName(victim)}] 我在{loc}阵亡！");
                RecordTeamObservation(victim.TeamNum,$"{loc}掉人");
                if(victim.TeamNum==3 && area is 1 or 2 && Rules()?.BombPlanted!=true) {
                    lastCtCue=Server.CurrentTime;
                    // A loss creates a vacancy, not proof of a full execute.
                }
                // The kill feed gives the other team a head count, not the victim's coordinates.
                if (aliveT>0 && aliveCT>0) {
                    if(victim.TeamNum==3 && aliveT>aliveCT)
                        TryTriggerMidRoundIgl(2,$"人数占优({aliveT}v{aliveCT})，击杀不代表点空");
                    if(victim.TeamNum==2 && aliveCT-aliveT>=2)
                        TryTriggerMidRoundIgl(2,$"我方在{loc}减员({aliveT}v{aliveCT})");
                    if(victim.TeamNum==3 && aliveT-aliveCT>=2)
                        TryTriggerMidRoundIgl(3,$"我方在{loc}减员({aliveCT}v{aliveT})");
                }
            }
            return HookResult.Continue;
        });
        RegisterEventHandler<EventPlayerHurt>((e,i) => {
            if (e.Userid is {IsValid:true} victim && e.Attacker is {IsValid:true} attacker && victim.TeamNum != attacker.TeamNum) {
                if(victim.TeamNum==3 && attacker.TeamNum==2 && e.DmgHealth>0)
                    HomeContact(victim,e.Health<=0);
                OfferTrade(victim);
                NoteContact(victim);
                NoteContact(attacker);
                GiveUpOpening(victim.Slot,"hurt");
                GiveUpOpening(attacker.Slot,"engaged");
            }
            if(lurk is {} active && e.Userid is {IsValid:true} hit && e.Attacker is {IsValid:true} enemy &&
                hit.TeamNum!=enemy.TeamNum && (hit.Slot==active.Slot || enemy.Slot==active.Slot)) StopLurk("firefight");
            Contact(e.Userid,e.Attacker);
            return HookResult.Continue;
        });
    }

    private static bool BotsStopped()
    {
        bool On(string name) {
            var cv=ConVar.Find(name);
            return cv?.Type==ConVarType.Int32 ? cv.GetPrimitiveValue<int>()!=0 :
                cv?.Type==ConVarType.Bool && cv.GetPrimitiveValue<bool>();
        }
        return On("bot_stop") || On("bot_freeze");
    }
    private static CCSGameRules? Rules() =>
        Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;
    private void LogLocalTeam()
    {
        var host = Utilities.GetPlayerFromSlot(0);
        if (host is not { IsValid:true, IsBot:false } || host.TeamNum is not (2 or 3)) return;
        var bots = Teammates(host);
        Logger.LogInformation("team ready map={Map} team={Team} eligible={Count} slots={Slots}",
            Server.MapName,host.TeamNum,bots.Length,string.Join(",",bots.Select(b => b.Slot)));
    }
    private static Order[] Options(byte team) => team == 2 ? (Server.MapName=="de_cache" ? CacheMenu : MapRoutes() != null ? AttackMenu : GenericAttackMenu) : DefenseMenu;

    private static Order? Parse(string arg) => arg.Trim().ToLowerInvariant() switch {
        "a" or "打a" or "去a" or "转a" or "一波a" => Order.A,
        "b" or "打b" or "去b" or "转b" or "一波b" => Order.B,
        "split" or "分点" => Order.Split,
        "follow" or "跟我" or "跟" => Order.Follow,
        "hold" or "待命" or "架枪" => Order.Hold,
        "auto" or "自由" or "取消" or "散" => Order.Release,
        "fakea" or "佯攻a" or "假a" => Order.FakeA,
        "fakeb" or "佯攻b" or "假b" => Order.FakeB,
        "defaulta" or "合a" or "默a" or "默认a" => Order.DefaultA,
        "defaultb" or "合b" or "默b" or "默认b" => Order.DefaultB,
        "boost" or "boosta" or "上山" or "双架" or "上山a" => Order.BoostA,
        "boostb" or "上山b" => Order.BoostB,
        "elastic" or "弹性" or "均衡" or "分防" => Order.Elastic,
        "stacka" or "重防a" or "重a" or "赌a" => Order.StackA,
        "stackb" or "重防b" or "重b" or "赌b" => Order.StackB,
        "contacta" or "接触a" => Order.ContactA,
        "contactb" or "接触b" => Order.ContactB,
        "splita" or "夹a" or "ja" => Order.RouteA,
        "splitb" or "夹b" or "jb" => Order.RouteB,
        "retakea" or "放a" => Order.RetakeA,
        "retakeb" or "放b" => Order.RetakeB,
        "save" or "保枪" or "保" => Order.Save,
        "go" or "执行" or "上" or "进" => Order.Go,
        _ => null
    };

    private void Command(CCSPlayerController? caller, CommandInfo info)
        => Run(caller, info.ArgCount == 1 ? "" : info.GetArg(1));

    private HookResult Chat(CCSPlayerController? caller,CommandInfo info)
    {
        var raw=info.ArgString.Trim().Trim('"').Trim();
        var words=raw.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        if(words.Length==0) return HookResult.Continue;
        if(words[0].Equals("!call",StringComparison.OrdinalIgnoreCase)
            || words[0].Equals("/call",StringComparison.OrdinalIgnoreCase))
        {
            Run(caller,words.Length>1?words[1]:"");
            return HookResult.Handled;
        }
        // Zero-prefix instant callouts in chat (e.g. "夹a", "重b", "跟我", "保枪", "a", "b").
        if(words.Length==1 && Parse(words[0])!=null)
        {
            Run(caller,words[0]);
            return HookResult.Continue;
        }
        return HookResult.Continue;
    }

    private void Run(CCSPlayerController? caller,string argument)
    {
        if (caller == null || !caller.IsValid) return;
        var input=(Server.TickCount,argument);
        if(recent.TryGetValue(caller.Slot,out var prior) && prior==input)return;
        recent[caller.Slot]=input;
        if (caller.TeamNum is not (2 or 3)) {
            caller.PrintToChat("[指挥] 加入 T 或 CT 后就能指挥本队人机。");
            return;
        }
        if (argument.Length == 0) {
            if (menus.ContainsKey(caller.Slot)) { CloseMenu(caller); return; }
            var choices=Options(caller.TeamNum);
            if(plans.TryGetValue(caller.TeamNum,out var play) && IsAttackPlan(play.Play))
                choices=choices.Prepend(Order.Go).ToArray();
            var menu = new Menu {
                Controller = caller.EntityHandle.Raw, Previous = caller.Buttons, Team = caller.TeamNum,
                OpenedAt = Server.CurrentTime, Choices = choices
            };
            if(choices[0]==Order.Go && play!=null) {
                menu.Linked=play;
                menu.OpenPhase=play.Phase;
                menu.Seconds=menu.Stage(play,menu.OpenedAt);
            }
            menu.Select(0);
            menus[caller.Slot] = menu;
            return;
        }
        var order = Parse(argument);
        if (order == null) {
            caller.PrintToChat("[指挥] 发 !call 查看本方战术，!call go 提前执行下一阶段，!call auto 取消。");
            return;
        }
        CloseMenu(caller);
        Request(caller, order.Value);
    }

    private void Request(CCSPlayerController caller, Order order)
    {
        var rules = Rules();
        if (rules == null) return;
        if(BoostOrder(order) && Server.MapName!="de_cache"){caller.PrintToChat("[指挥] 这条双架路线限死城。");return;}
        if ((IsAttackPlan(order) && caller.TeamNum != 2) || (IsDefensePlan(order) && caller.TeamNum != 3)) {
            caller.PrintToChat("[指挥] 这套战术属于另一方。按 Enter 查看本方战术。"); return;
        }
        if (order == Order.Go) { AdvanceManually(caller); return; }
        if (order == Order.Follow && LiveLeader(caller) < 0 && !betweenRounds && !rules.WarmupPeriod) {
            caller.PrintToChat("[指挥] 跟随需要你在场上。你可以改叫 A、B、分点或待命。");
            return;
        }
        // During freeze, reserve the human call, but do not destroy a live
        // assignment until the replacement has passed validation.
        if (betweenRounds || rules.FreezePeriod || rules.WarmupPeriod)
            MarkPlayerDirected(caller.TeamNum);
        if (order == Order.Release) {
            pending.Remove(caller.TeamNum);
            Apply(caller, order);
        } else if (betweenRounds || rules.FreezePeriod || rules.WarmupPeriod) {
            pending[caller.TeamNum] = (caller.EntityHandle.Raw, order);
            caller.PrintToChat($"[指挥] 已安排「{Labels[(int)order]}」，购买冻结结束后执行。");
            Server.PrintToConsole($"[MatchCalls] queued team={caller.TeamNum} caller={caller.Slot} order={order}");
        } else { pending.Remove(caller.TeamNum); Apply(caller, order); }
    }

    private static int LiveLeader(CCSPlayerController caller)
    {
        var body = caller.Pawn.Value;
        if (body == null || !body.IsValid || body.Health <= 0 || body.LifeState != 0) return -1;
        if (caller.PlayerPawn.Raw == caller.Pawn.Raw) return caller.Slot;
        var original = body.As<CCSPlayerPawn>().OriginalController.Value;
        return original is {IsValid:true} && original.PlayerPawn.Raw == caller.Pawn.Raw ? original.Slot : -1;
    }

    private static bool HasLivingPawn(CCSPlayerController p) => p.PlayerPawn.Value is {IsValid:true,LifeState:0,Health:>0};

    private static bool IsAvailableBot(CCSPlayerController p)
    {
        if (!p.IsValid || !p.IsBot || p.IsHLTV || !p.PawnIsAlive) return false;
        var pawn = p.PlayerPawn.Value;
        return pawn is {IsValid:true,LifeState:0,Health:>0}
            && p.Pawn.Raw == pawn.EntityHandle.Raw && pawn.Controller.Raw == p.EntityHandle.Raw;
    }

    // A local listen server can list just its host among the connected clients.
    private static IEnumerable<CCSPlayerController> TeamControllers(CCSPlayerController caller) =>
        Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller")
            .Where(p => p.IsValid && !p.IsHLTV && p.TeamNum == caller.TeamNum);

    private static CCSPlayerController[] Teammates(CCSPlayerController caller) => TeamControllers(caller)
            .Where(p => IsAvailableBot(p) && p.Slot != caller.Slot && p.PlayerPawn.Raw != caller.Pawn.Raw)
            .OrderBy(p => p.Slot).ToArray();

    // The engine designates site B on the trigger itself. The player resource provides a
    // fallback for maps with unnamed or duplicate triggers.
    private static (int A, int B) Sites()
    {
        var sites = Utilities.FindAllEntitiesByDesignerName<CBombTarget>("func_bomb_target")
            .Where(t => t.IsValid && t.Collision != null && t.AbsOrigin != null).ToArray();
        int a = Array.FindIndex(sites, s => !s.IsBombSiteB);
        int b = Array.FindIndex(sites, s => s.IsBombSiteB);
        if (a >= 0 && b >= 0) return (a,b);
        if (sites.Length == 0) return (-1,-1);
        var resource = Utilities.FindAllEntitiesByDesignerName<CCSPlayerResource>("cs_player_manager").FirstOrDefault();
        if (resource == null || !resource.IsValid || sites.Length < 2) return (a,b);
        int Nearest(Vector point)
        {
            return Enumerable.Range(0, sites.Length).MinBy(i => {
                var site = sites[i];
                var col = site.Collision!;
                var origin = site.AbsOrigin!;
                float dx = origin.X + (col.Mins.X + col.Maxs.X) / 2f - point.X;
                float dy = origin.Y + (col.Mins.Y + col.Maxs.Y) / 2f - point.Y;
                float dz = origin.Z + (col.Mins.Z + col.Maxs.Z) / 2f - point.Z;
                return dx*dx + dy*dy + dz*dz;
            });
        }
        int siteA = Nearest(resource.BombsiteCenterA), siteB = Nearest(resource.BombsiteCenterB);
        return siteA != siteB ? (siteA,siteB) : (-1,-1);
    }

    private void Apply(CCSPlayerController caller, Order order)
    {
        var nav = Nav();
        if (nav == null) { caller.PrintToChat("[指挥] 导航模块尚未加载。"); return; }
        byte team = caller.TeamNum;
        if (team is not (2 or 3)) return;
        if (order == Order.Release) {
            AcceptManual(team, order);
            plans.Remove(team);
            ReleaseSide(team);
            TrackManual(team,order,0);
            caller.PrintToChat("[指挥] 本队恢复自由行动。");
            Server.PrintToConsole($"[MatchCalls] applied team={team} caller={caller.Slot} order=Release");
            return;
        }
        if(order==Order.Save){StartManualSave(caller,nav);return;}
        if (IsAttackPlan(order) || IsDefensePlan(order)) { StartPlan(caller,order,nav); return; }
        var (a,b) = order is Order.A or Order.B or Order.Split ? Sites() : (-1,-1);
        if ((order is Order.A or Order.Split && a < 0) || (order is Order.B or Order.Split && b < 0)) {
            caller.PrintToChat("[指挥] 这张图没有识别到所选包点。还能用跟我、待命和自由行动。");
            return;
        }
        int leader = order == Order.Follow ? LiveLeader(caller) : -1;
        if (order == Order.Follow && leader < 0) {
            caller.PrintToChat("[指挥] 跟随需要你在场上。"); return;
        }
        var bots = Teammates(caller);
        if (bots.Length == 0) { NoTeammates(caller,order); return; }
        AcceptManual(team,order);
        plans.Remove(team);
        ReleaseSide(team);
        if(team==2 && order is Order.A or Order.B && Rules()?.BombPlanted!=true){
            DispatchStaggeredTExecute(bots.Select(p=>p.Slot).ToArray(),order==Order.B?b:a,order==Order.B,false);
            int moving=waitingWave.Values.Count(w=>w.Side==team);
            if(moving==0){NoRoute(caller,order,bots.Length);return;}
            TrackManual(team,order,moving);
            caller.PrintToChat($"[指挥] {moving} 名队友收到「{Labels[(int)order]}」，分组跟进。");
            return;
        }
        int count = 0, atA = 0, atB = 0;
        for (int i = 0; i < bots.Length; i++) {
            var bot = bots[i];
            if (bot.PlayerPawn.Value!.IsDefusing || bot.Slot==activePlanterSlot) continue;
            int site = -1;
            if (order == Order.Follow) nav.Follow(bot.Slot, leader);
            else if (order == Order.Hold) nav.Hold(bot.Slot);
            else {
                site = order == Order.A || (order == Order.Split && i % 2 == 0) ? a : b;
                bool toB = site == b;
                if (!MoveBotToSiteSafely(bot, nav, site, toB, aiOwned: false)) continue;
                if (site == a) atA++; else atB++;
            }
            if (!nav.IsControlled(bot.Slot)) continue;
            if (!safeRotates.ContainsKey(bot.Slot)) {
                int bombZone = site < 0 ? -1 : (site == a ? 1 : 2);
                assigned[bot.Slot] = (team, bot.PlayerPawn.Raw, bombZone);
            }
            count++;
        }
        // Separate queued teammates on the same frame as a site order.
        // Waiting until the next poll can put two hulls into the same lip.
        if(count>1 && (team==2 || team==3) && IsNukeMap && order is Order.A or Order.B or Order.Split &&
            Rules() is {WarmupPeriod:false,FreezePeriod:false} rules && !BotsStopped()) {
            CheckTravel(LivePlayers().ToArray(),rules);
        }
        if (count == 0) { iglDirectTargetSite.Remove(team); executeUtilityUntil.Remove(team); NoRoute(caller,order,bots.Length); return; }
        TrackManual(team,order,count);
        string detail = order == Order.Split ? $"（A {atA} 人，B {atB} 人）" : "";
        caller.PrintToChat($"[指挥] {count} 名队友收到「{Labels[(int)order]}」{detail}。");
        Logger.LogInformation("applied team={Team} caller={Slot} order={Order} bots={Count} A={A} B={B}",team,caller.Slot,order,count,atA,atB);
    }

    private void NoTeammates(CCSPlayerController caller,Order order)
    {
        var team = TeamControllers(caller).ToArray();
        var bots = team.Where(p => p.IsBot && p.Slot != caller.Slot).ToArray();
        var humanBodies = team.Where(p => !p.IsBot && p.ControllingBot)
            .Select(p => p.Pawn.Value).Where(body => body is { IsValid:true, LifeState:0, Health:>0 })
            .Select(body => body!.As<CCSPlayerPawn>()).ToArray();
        bool Taken(CCSPlayerController b) => humanBodies.Any(body => body.OriginalController.Raw == b.EntityHandle.Raw
            || body.EntityHandle.Raw == b.PlayerPawn.Raw);
        int taken = bots.Count(Taken);
        int dead = bots.Count(b => !Taken(b) && !HasLivingPawn(b));
        int other = bots.Length - dead - taken;
        string message = bots.Length == 0 ? "本队没有机器人队友。"
            : dead == bots.Length ? $"本队 {dead} 名机器人队友都已阵亡。"
            : $"本队 {dead} 名机器人已阵亡，{taken} 名由玩家接管。" + (other > 0 ? $"另有 {other} 名暂时无法接令。" : "");
        caller.PrintToChat("[指挥] " + message);
        Logger.LogInformation("no available teammates team={Team} caller={Slot} order={Order} total={Count} dead={Dead} taken={Taken}",
            caller.TeamNum,caller.Slot,order,bots.Length,dead,taken);
    }

    private void NoRoute(CCSPlayerController caller,Order order,int count)
    {
        caller.PrintToChat($"[指挥] 本队有 {count} 名存活机器人，导航暂时没能分配这条指令。");
        Logger.LogInformation("navigation declined team={Team} caller={Slot} order={Order} eligible={Count}",caller.TeamNum,caller.Slot,order,count);
    }

    private void ReleaseSide(byte team)
    {
        if(team==2)EndClimb("释放指令",false);
        ClearProgress(team);
        ClearCooperation(team);
        if(team==3)joining.Clear();
        if(team==2 && crossfireMoves.Count>0){
            foreach(var s in crossfireMoves.Keys){navigation?.Release(s);aiControlledSlots.Remove(s);}
            crossfireMoves.Clear();
        }
        foreach (var pair in assigned.Where(p => p.Value.Team == team).ToArray()) {
            Nav()?.Release(pair.Key);
            assigned.Remove(pair.Key);
            aiControlledSlots.Remove(pair.Key);
            safeRotates.Remove(pair.Key);
        }
        foreach (var k in safeRotates.Where(p => p.Value.Team == team).Select(p => p.Key).ToArray()) {
            Nav()?.Release(k);
            safeRotates.Remove(k);
        }
    }

    private void ReleaseAll() { ReleaseSide(2); ReleaseSide(3); }

    private void CheckAssignments()
    {
        if (assigned.Count == 0) return;
        var nav = Nav();
        if (nav == null) { assigned.Clear(); return; }
        foreach (var pair in assigned.ToArray()) {
            var p = Utilities.GetPlayerFromSlot(pair.Key);
            if(shortMoves.ContainsKey(pair.Key)||bypasses.ContainsKey(pair.Key)||InCover(pair.Key))continue;
            if (p != null && IsAvailableBot(p)
                && p.TeamNum == pair.Value.Team && p.PlayerPawn.Raw == pair.Value.Pawn && nav.IsControlled(pair.Key)) {
                var pawn = p.PlayerPawn.Value;
                // CRITICAL: Never keep BotNav locked on the C4 carrier once inside ANY bombsite — let native AI plant immediately!
                if (p.TeamNum == 2 && AllowsObjective(p.Slot) && CarriesC4(p) && pawn?.InBombZone == true) {
                    nav.Release(pair.Key);
                    assigned.Remove(pair.Key);
                    aiControlledSlots.Remove(pair.Key);
                    if (plans.TryGetValue(2, out var tp)) tp.Roles.Remove(pair.Key);
                    continue;
                }
                if (pair.Value.Site < 0 || pawn?.InBombZone != true || pawn.WhichBombZone != pair.Value.Site) continue;
                // Once a CT defender reaches their assigned site, RELEASE BotNav instead of pinning them with Hold!
                // Releasing lets CS2's native AI take real cover, peek angles, gather info, and rotate naturally.
                if (plans.TryGetValue(pair.Value.Team, out var plan) && IsDefensePlan(plan.Play)) {
                    nav.Release(pair.Key);
                    assigned.Remove(pair.Key);
                    aiControlledSlots.Remove(pair.Key);
                    continue;
                }
            }
            nav.Release(pair.Key);
            assigned.Remove(pair.Key);
            aiControlledSlots.Remove(pair.Key);
        }
    }

    // One confirmation belongs to the stage the player actually opened.
    // Do not let an old selection skip a fresh call or the end of a fake.
    private static int StageSeconds(bool same,int opened,int phase,float deadline,float now) =>
        same && opened==phase && phase is 0 or 1 && deadline>now ?
            (int)MathF.Ceiling(deadline-now) : -1;
    private void ConfirmChoice(CCSPlayerController caller,Menu menu) {
        var choice=menu.Choices[menu.Index];
        CloseMenu(caller);
        if(choice==Order.Go && menu.Stage(plans.GetValueOrDefault(caller.TeamNum),Server.CurrentTime)<0) {
            caller.PrintToChat("[指挥] 阶段已切换，未执行旧指令。");
            return;
        }
        Request(caller,choice);
    }
    private void CloseMenu(CCSPlayerController caller)
    {
        if (menus.Remove(caller.Slot)) caller.PrintToCenterHtml(" ",1);
    }

    private void UpdateMenus()
    {
        TickPrompts();
        if (menus.Count == 0) return;
        foreach (var (slot, menu) in menus.ToArray()) {
            var p = Utilities.GetPlayerFromSlot(slot);
            if (p == null || !p.IsValid || p.EntityHandle.Raw != menu.Controller) { menus.Remove(slot); continue; }
            if (p.TeamNum != menu.Team) { CloseMenu(p); continue; }
            menu.Refresh(plans.GetValueOrDefault(p.TeamNum),Server.CurrentTime);
            var buttons = p.Buttons;
            var pressed = buttons & ~menu.Previous;
            menu.Previous = buttons;
            if ((pressed & PlayerButtons.Reload) != 0) { CloseMenu(p); continue; }
            if ((pressed & PlayerButtons.Use) != 0) { ConfirmChoice(p,menu); continue; }
            int step = (pressed & PlayerButtons.Back) != 0 ? 1
                     : (pressed & PlayerButtons.Forward) != 0 ? -1
                     : (pressed & PlayerButtons.Moveright) != 0 ? 3
                     : (pressed & PlayerButtons.Moveleft) != 0 ? -3
                     : 0;
            if (step != 0) {
                menu.Select(menu.Index + step);
                Logger.LogInformation("menu select slot={Slot} row={Row} order={Order}",slot,menu.Index+1,menu.Choices[menu.Index]);
            }
            // The local HUD consumes this event on each update. Keep it present while the menu owns it.
            p.PrintToCenterHtml(menu.Html);
        }
    }

    private void Reset()
    {
        betweenRounds=true;
        // BotNav.Release only removes an entry from its managed dictionary. On map teardown
        // we must drop our goals without reading a game entity or rebinding the plugin.
        if (navigation != null) {
            foreach (int slot in assigned.Keys) navigation.Release(slot);
            if (lurk != null) navigation.Release(lurk.Slot);
        }
        ClearOpening();
        ClearSaves();saveSpawnT=saveSpawnCT=null;plantZones=null;
        ClearProIntel(dropController: true);
        ClearIglRound(resetHistory: true);
        navigation = null;
        peekCredit.Clear();
        assigned.Clear();
        lurk = null;
        recentShots.Clear();
        lurkUsed = playerDirectedT = false;
        lurkOpens = float.PositiveInfinity;
        rosters = Array.Empty<RosterApi>();
        nextRoleLookup = -1;
        plans.Clear();
        pending.Clear();
        menus.Clear();prompts.Clear();promptMuted.Clear();
        recent.Clear();
        betweenRounds = true;
    }
    public override void Unload(bool hotReload) { Reset(); activeInstance = null; }
}
