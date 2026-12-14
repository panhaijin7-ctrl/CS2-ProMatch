# 在 Windows x64 构建

## 先准备环境

- 面板使用 Node.js、npm、Rust 稳定版 MSVC 工具链、Visual Studio C++ Build Tools、Windows SDK 和 WebView2。请在 x64 Native Tools PowerShell 中运行命令。
- 插件使用 .NET 8 SDK，引用本机 CounterStrikeSharp 随附的 API 和运行时。验证环境为 .NET SDK 8.0.427 和随附运行时 10.0.3。
- 运行整局还需要兼容的 CS2 本地人机底座。[上游版本说明](../NOTICE.md)列出了源码基线。运行时需另备兼容版本的 Metamod、CounterStrikeSharp、BotController 及其共享 API、BotNav、BotAI、BotRandomizer、上游配置与地图道具数据。请先单独验证自己的本地人机环境。
- 源码不包含游戏、原生扩展、真实阵容数据库或模型。单独编译成功无法证明本机和某一版游戏的运行时兼容。

在仓库根目录运行下列命令。

## 面板

```powershell
.\scripts\Prepare-Panel.ps1
Set-Location Panel
npm ci
npm run build
Set-Location src-tauri
cargo test --locked --release --features tauri/custom-protocol --lib
cargo build --locked --release --features tauri/custom-protocol
Set-Location ..\..
```

准备脚本会从固定的上游提交下载源码压缩包到 `.cache`，只恢复 [清单](../scripts/panel-inputs.json)里的 40 张队标和 5 份静态物品数据，逐个核对 SHA-256。已有文件不一致时会停止。已有对应的本地存档可用 `.\scripts\Prepare-Panel.ps1 -Archive 'D:\Downloads\Local-Arena-1.4.2.1.zip'`，此步骤不再联网。

默认可执行文件在 `Panel\src-tauri\target\release\cs2-bot-improver-plus-panel.exe`。若设置了 `CARGO_TARGET_DIR`，请看该目录下的 `release`。仓库保留底本的构建目标名和配置标识以兼容现有安装。

## 插件

将参数替换为本机的 CounterStrikeSharp 目录。脚本会依次编译五个项目，各项目的输出位于 `plugins\模块名\bin\Release\net8.0\`。

```powershell
.\scripts\Build-Plugins.ps1 -CssRoot 'C:\Games\CS2\game\csgo\addons\counterstrikesharp'
```

若内嵌运行时目录名不同，可用 `-CssRuntimeVersion` 指定已安装的版本。控制 API 引用路径为 `shared\BotControllerApi\BotControllerApi.dll`。改变版本后仍需检查 API 兼容性。

## 接入已有的本地人机环境

1. 退出本地游戏和测试服，备份现有插件目录和配置。先在独立副本中验证。
2. 在 CounterStrikeSharp 的 `plugins` 下按模块同名目录放置各自的 DLL。将 [tactics_rules.txt](../plugins/MatchCalls/tactics_rules.txt) 放在 `MatchCalls` 目录中。保留上游的配置、共享 API 和地图数据，避免同时加载两份同名插件。
3. 在没有现有阵容的测试副本中，复制 [teams.example.json](../examples/ProTeams/teams.example.json) 和 [selection.example.json](../examples/ProTeams/selection.example.json) 到 `ProTeams`，分别命名为 `teams.json`、`selection.json`。示例的队伍 ID 相互对应，所以要成对使用。每队五名队员，角色可用 `entry`、`rifle`、`awp`、`support`、`lurk`。
4. 用面板选择 `game\csgo`，核对本地依赖。上游配置需要包含 `my_bot_normal_config.cfg` 和 `my_bot_ffa_config.cfg` 等文件。进入整局前选好队伍和地图。若自带的本地按键配置未绑定回车，可从控制台执行 `css_callmenu` 检查菜单。
5. 若只使用规则指挥，请在面板选纯规则模式。可选的本地引擎需要自行配置。Ollama 支持现有 `OLLAMA_MODELS`。自定义集成通过 `PROMATCH_AI_HOME` 查找本地工具，所需的 Strata 与 prompt-forge 服务脚本不在仓库内。

## 验证边界

本版通过桌面端单元测试和发布构建。面板前端用模拟桌面接口检查简体中文、繁体中文和英文下的页面与链接。五个 C# 项目编译时可见既有的过时 API 与平台兼容警告。此前沙二定向测试使用已安装的人机环境。没有在全新游戏安装上验证完整运行链，也没有覆盖七张地图的全部组合。
