# HuntOrchestrator

**作者**：HarunaAya, Gemini

基于 FFXIV 卫月（Dalamud API 15 / .NET 10）的独立 A/S 级狩猎总控调度插件，完整串联 **国服 Sonar**、**Lifestream**、**Navex** 与 **AEAssist 4**，支持 A 车（含落地开与倒数跟车）、S 怪（含 7S/其他 S 分流、S 车带车、SS 前置屏蔽与本体场景生成监测、本区吃完自动跨大区对策）、车头纯文本跨服/跨区集结指令、可选本地怪物狩猎招募板、战斗目标防 FATE 抢锁及本地 B 怪视作 S 怪调试模式。

## 核心架构

- `HuntOrchestrator.Core`：零 Dalamud 依赖的纯核心逻辑库，可直接运行离线单元测试。
  - `Fsm/HuntOrchestratorFsm.cs`：7 状态有限状态机（`Idle` → `PrepTravel` → `PartyFinderJoin` → `NavexTransit` → `HoverStandby` → `Combat` → `PostCombat`），严格保证单控制权互斥与独立超时/紧急停止复位。
  - `Gates/ChatPullGateEvaluator.cs` & `Gates/PullGateController.cs`：防抢开复合门控（条件 A 队内多人引战 + 条件 B 目标血量兜底 + **条件 C 聊天窗口喊话开怪词条**），支持 3 种组合策略、防误触排除词（如 `别开`/`秒后开`/`wait`）、整词/正则匹配、车头限定与有效时间窗。
  - `Gates/ShoutCoordinateRelayEvaluator.cs` & `Parsing/HuntExpansionCatalog.cs`：**7S（7.0 黄金的遗产）与其他版本 S 怪（2.0–6.0）区分**、同服队列剩余恶名精英检测（保留小队不退队，击杀后带短宽限窗等待喊话坐标）、以及**可勾选关键词列表驱动的喊话坐标自动传送与寻路**（支持 `<flag>` 与纯文本「地区 + 坐标」）。
  - `PartyFinder/PartyFinderFilter.cs`：招募板地区简称、分线号优先、无密码/未满员与黑白名单综合排序。
  - `Queue/TargetQueueManager.cs` & `Parsing/HuntChatParser.cs`：Sonar / A 车 `<flag>` 情报解析、去重、过期与击杀播报即时取消。
- `HuntOrchestrator`：Dalamud API 15 插件宿主、IPC 适配层与 ImGui 多页签控制台。
  - `Ipc/NavexIpcAdapter.cs`：完整对齐 [`AtmoOmen/Navex`](https://github.com/AtmoOmen/Navex) `PluginIPC.cs`（`Navex.Nav.*` / `Navex.Query.*` / `Navex.Plan.*` / `Navex.Move.*`）。
  - `Ipc/AEAssistIpcAdapter.cs`：完整对齐 [`AEAssistDev/AEAssist`](https://github.com/AEAssistDev/AEAssist) `CombatRoutineIpcProvider.cs`（`AEAssist4.AutorotationActive` / `TriggerNoCasting` / `EndNoCasting` 等）与 `HostCommandService.cs`（`/ae start` / `/ae stop` / `/ae target` / `/ae trust`）。
  - `Ipc/LifestreamIpcAdapter.cs`：完整对齐 [`NightmareXIV/Lifestream`](https://github.com/NightmareXIV/Lifestream) `IPCProvider.cs`（`Lifestream.IsBusy` / `ChangeWorld` / `ChangeWorldById` / `Teleport` / `ChangeInstance` / `Abort`）。
  - `Ipc/SonarAdapter.cs`：Sonar 聊天播报监听 + 只读本地追踪器安全降级轮询。
- `HuntOrchestrator.Tests`：离线自动化测试套件。

## 命令与快捷操作

- `/ho` 或 `/huntorchestrator`：打开/关闭总控面板
- `/ho start`：启用自动调度
- `/ho pause`：暂停自动出队
- `/ho stop`：全局紧急停止（释放 Navex / Lifestream / AEAssist 4 所有控制权并复位至 `Idle`）
- `/ho status`：在聊天栏输出当前状态机与队列摘要

## 构建与运行测试

```powershell
# 1. 运行核心逻辑与喊话门控离线测试
dotnet run --project HuntOrchestrator.Tests\HuntOrchestrator.Tests.csproj -p:Platform=x64

# 2. 构建卫月插件（输出位于 HuntOrchestrator\bin\x64\Release\HuntOrchestrator.dll）
dotnet build HuntOrchestrator\HuntOrchestrator.csproj -c Release -p:Platform=x64
```

在卫月开发插件设置中将 `HuntOrchestrator\bin\x64\Release\HuntOrchestrator.dll`（或对应 Debug 目录）加入本地开发插件路径即可加载运行。
