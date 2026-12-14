<div align="center">
  <img src="assets/promatch.png" width="96" alt="CS2-ProMatch">
  <h1>CS2-ProMatch</h1>
  <p><strong>选两支职业战队，顶替一名选手，亲自上场打 5v5。</strong></p>
  <p>让本地千问当指挥，或者按下 <kbd>Enter</kbd>，让全队听你的。</p>
  <p><a href="docs/BUILD.md">构建与安装</a> · <a href="examples/ProTeams">阵容示例</a> · <a href="https://github.com/panhaijin7-ctrl">@panhaijin7-ctrl</a></p>
</div>

## 沙二，B 洞报了三个人。你还打 B 吗？

开局你叫了「分组默认，合 B」。包留在后场，放包的队友已经跟进 B 洞。中路两人正在接敌，A 大的队友一路没见人。

这时你按 **Enter**，改叫「双线夹 A」。队伍重新分工，优先让离包近、能脱身的后排回去取包，前面的队友分两路合 A。要是途中有人顺手捡了包，原先取包的人就转回进攻。

**同一局交给 AI，你可以看到它为什么改主意。** 它会区分队友亲眼看到的人、听到的动静和前几回合的交手记录，再结合时间、人数和剩余道具，决定等队友、继续打还是转点。回合结束后，打开复盘就能沿着时间线看双方的分工和改令。

## 你想打谁的位置？

- **当突破手**，自己去抢首杀。换到自由人位，就把正面交给队友，自己找绕后的时机。每名选手都有单独的能力值和角色，影响主动性、反应和支援方式。
- **当场上指挥**，开局定默认，打到一半照样能叫佯攻、双线夹击、转点或集合回防。主回车和小键盘回车都能打开菜单，输入 `!call auto` 交回指挥权。
- **专心打自己的位置**，把指挥交给本地千问。面板可以切换 **7B、35B 或纯规则模式**。队伍会根据经济安排购买，根据队友到位情况协调道具和进点时机。

## 开一局

按[构建说明](docs/BUILD.md)配置本地人机环境，导入[战队阵容](examples/ProTeams)。打开面板里的「整局竞技」，选好地图、双方战队和你要顶替的选手。

**七张地图**　沙二 · 荒漠迷城 · 炼狱小镇 · 核子危机 · 远古遗迹 · 阿努比斯 · 死城

[桌面面板](Panel) · [战术指挥](plugins/MatchCalls) · [选手与分工](plugins/ProTeams) · [经济](plugins/BotBuy) · [道具](plugins/NadeSystem) · [外观](plugins/PlayerKnifeCustomizer)

<sub>本版开发者 <a href="https://github.com/panhaijin7-ctrl">@panhaijin7-ctrl</a> · 上游 numakkiyu / ed0ard / XBribo / unicbm / Misaka17032 / Floretteee / RaycarlLei · <a href="NOTICE.md">来源</a> · <a href="LICENSE">AGPL-3.0</a></sub>
