<div align="center">
  <img src="assets/promatch.png" width="104" alt="CS2-ProMatch">
  <h1>CS2-ProMatch</h1>
  <p>在 CS2 本地整局比赛里，选一个位置上场，随时接管队伍指挥。</p>
  <p>本版开发者 <a href="https://github.com/panhaijin7-ctrl">@panhaijin7-ctrl</a> · Windows x64 · <a href="LICENSE">AGPL-3.0</a></p>
</div>

**CS2-ProMatch** brings team roles, mid-round calls and match reports to local CS2 bot matches. This source distribution requires a compatible local bot environment. [Build notes](docs/BUILD.md) · [Credits](NOTICE.md)

## 先打一回合

在已配置好本地人机环境后，打开面板的「整局竞技」，选择双方队伍、地图和你要顶替的队员。回合中按 **Enter** 或小键盘回车打开战术菜单，再按一次确认。也可以输入 `!call auto`，让队伍恢复自动指挥。

例如在沙二，先选「分组默认，合 B」。如果开局满足安全存包条件，放包人会跟队控图。随后改叫 A，系统会根据队友的位置、分工和交火状态派一人取包。别人先捡到时，原取包人会重新跟队。

| 想调什么 | 对应源码 |
| --- | --- |
| 桌面面板、阵容选择、局后报告 | [Panel](Panel) |
| 局中改令、信息判断、协同与残局 | [MatchCalls](plugins/MatchCalls) |
| 队伍、选手位置和个人能力 | [ProTeams](plugins/ProTeams) |
| 预算、购买和队友支援 | [BotBuy](plugins/BotBuy) |
| 本地人机的道具行为 | [NadeSystem](plugins/NadeSystem) |
| 本地外观选择 | [PlayerKnifeCustomizer](plugins/PlayerKnifeCustomizer) |

面板支持沙二、荒漠迷城、炼狱小镇、核子危机、远古遗迹、阿努比斯和死城。地图可选并不代表每张图的所有战术都完成了实战验证。

## 构建和使用

这是面板和五个本地插件的**源码仓库**。需要自行准备匹配的 CS2、Metamod、CounterStrikeSharp 及上游人机运行环境。游戏文件、第三方运行库、真实选手数据、模型权重和个人设置均未打包。

1. 按[构建说明](docs/BUILD.md)准备依赖并编译。脚本只生成构建产物，不会修改游戏目录。
2. 先用[两支虚构战队](examples/ProTeams)验证阵容和位置选择。
3. 仅在自己的本地人机环境测试。首次使用可选纯规则指挥，无需加载模型。

## 验证范围

本版在 Windows 上构建了面板和五个插件，检查了开发者页、返回导航及项目链接。已有的整局测试覆盖沙二存包、改点、接应和清场拆包。运行时依赖随游戏版本变化，详见[构建说明](docs/BUILD.md)。

上游 · numakkiyu / ed0ard / XBribo / unicbm / Misaka17032 / Floretteee / RaycarlLei · [来源与许可](NOTICE.md)
