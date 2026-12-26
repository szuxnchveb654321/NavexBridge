# NavexBridge

**让只认 vnavmesh / Ariadne / MappingTheRealm 的 FFXIV 插件，统一使用 Navex 寻路。**

> 当前版本：**1.0.0** · 作者：**Xxqt** · 运行环境：FFXIV + Dalamud（API 15）· 平台：Windows

NavexBridge 是一个 Dalamud 插件兼容层。它不自己生成导航网格、不算路、也不直接推角色，而是把其他插件发来的寻路请求翻译给 **Navex** 的 `Plan.*` / `Move.*` IPC；涉及跨地图时，再通过 **Lifestream** 的传送 IPC 完成区域切换。

---

## 目录

- [1. 为什么需要 NavexBridge](#1-为什么需要-navexbridge)
- [2. 做了什么（功能总览）](#2-做了什么功能总览)
- [3. 工作原理](#3-工作原理)
- [4. 依赖与冲突须知](#4-依赖与冲突须知)
- [5. 安装教程](#5-安装教程)
- [6. 首次启动与 `/nxb` 设置](#6-首次启动与-nxb-设置)
- [7. 使用教程](#7-使用教程)
- [8. MappingTheRealm 兼容层细节](#8-mappingtherealm-兼容层细节)
- [9. 接口覆盖与行为近似](#9-接口覆盖与行为近似)
- [10. 已知限制](#10-已知限制)
- [11. 常见问题与排错](#11-常见问题与排错)
- [12. 从源码构建](#12-从源码构建)
- [13. 项目结构](#13-项目结构)
- [14. 鸣谢](#14-鸣谢)

---

## 1. 为什么需要 NavexBridge

FFXIV 的日常/寻路生态里存在多套寻路后端和调用约定：

- **vnavmesh** 是最常见的底层寻路/移动接口，大量插件（BossMod、各类自动任务、辅助插件等）直接调用 `vnavmesh.*` IPC。
- **Ariadne** 提供了自己的 `Ariadne.*` 接口和 vnavmesh 风格接口。
- **MappingTheRealm（MTR）** 提供高层旅行接口 `MappingTheRealm.*`（API 9），例如“走到某个任务目标/交互物/区域”。Questionable（QST）、AutoDailyTribes（ADT）等插件通过它完成自动赶路。

如果你的目标是用 **Navex** 做唯一的寻路/移动引擎，就会遇到三个现实问题：

1. 消费插件只认识原来的 IPC 名字，不会突然改调 `Navex.*`；
2. 消费插件不只在调接口，还会检查 Dalamud **已加载插件列表**里有没有 `MappingTheRealm`、`vnavmesh`，甚至检查版本/就绪状态；
3. MappingTheRealm 不只是一个“算路函数”，它包含离线 NPC/交互物位置目录、跨区传送与城内换乘、交互点可达性等高层逻辑。

**NavexBridge 1.0.0** 就是解决这三件事的完整兼容与转接层：

- 对外保留与原提供方相同的 IPC 名字；
- 对外提供两个只负责“已加载身份”的占位伴随插件；
- 对内把请求统一交给 Navex，跨区传送交给 Lifestream；
- 把 MTR 消费方真正需要的高层路线逻辑在我们自己的代码里重新实现，并补齐它运行所需的离线数据与状态门。

---

## 2. 做了什么（功能总览）

| 模块 | 实现内容 |
|---|---|
| `vnavmesh.*` 兼容 | 接收寻路、移动路径、单步移动、查询网格、取消/停止、暂停/恢复、容差/状态等 IPC，转成 Navex 的 `Plan.Create/GetInfo/Release` 与 `Move.To/Stop/SetPaused`。多数寻路消费方不需要改任何代码。 |
| `vnavmesh` 运行状态语义 | `Path.IsRunning` 把刚由 `Path.MoveTo` 创建、仍在 Navex `Planning(1)` 阶段的当前计划也视为运行中，下一帧过渡到 `Moving(3)` 期间不会出现“未运行”的假空窗。修复 GatherBuddy Reborn 7.5.0.4 等在高频帧循环中误判路径已停止、不断取消并重发同一条路线而原地不动的问题；实机已能沿 Navex 路线移动并采集。 |
| `Ariadne.*` 基础兼容 | 提供状态、查询、寻路、跟随路径与 SimpleMove 等常用接口，使只调 `Ariadne.*` 的基础消费方能落到 Navex；不提供 Ariadne 的高级专属特性（见限制）。 |
| `MappingTheRealm.*`（API 9）高层兼容 | 实现 `PathTo`、`PathToTerritory`、`PathToArea`、`PathToAllowPartial`、`PathToInteractable*`、`PathToEnpc`、`PathToNearestEobj`、`FollowObject`、`CanReach`、`FindClosestDestination` 及状态/版本门。路线模型、跨区、交互回退都在本桥内。 |
| 身份占位插件 | 两个极小的伴随 DLL，InternalName 分别为 `vnavmesh`、`MappingTheRealm`。它们只输出一行加载日志，不注册 IPC、不寻路、不移动，专门满足 QST/ADT 等按“已加载插件”检查依赖的逻辑。 |
| IPC 所有权巡检 | 原提供方卸载时会清空同名 IPC 槽，后加载者也会覆盖。本桥每 100 ms 检查三套接口是否仍归自己，发现被清空/覆盖就自动重新注册并写日志。 |
| 离线位置目录 | 内嵌从 MTR 2.0.0.2 快照导出的 **231,736 条 ENPC/EOBJ 摆放**（54,820 个 BaseId）和 **197 个以太节点**（主以太之光 + 城内分站）。`PathToInteractableById`、`PathToEnpc`、`PathToNearestEobj`、传送选点不依赖运行时游戏表枚举。 |
| 跨区路线 | 目标区有主以太之光：`Lifestream.Teleport` → 等切区 → Navex 走剩余路程。目标区没有主以太之光（典型：乌尔达哈 131）：优先使用当前区的同组**同城以太网**；若当前在野外或其他主城（如西萨纳兰 140），先传送到拥有目标以太组的**主城枢纽**（id 9，乌尔达哈 130），再换乘城内以太网到目标城区（131），最后继续 Navex 寻路。 |
| 交互点可达性回退 | 静态 NPC/交互物坐标可能落在不可行走的柜台/道具里，或位于另一层。对 `PathStatus=Partial`：先试 Ground；失败时利用 Navex 给出的**最远可达端点**（3 yalm 内）；再不行就在目标附近做环形采样+地面吸附+逐个 `Plan.Create` 探测，直接找到可达的 Partial 端点或可行走落点。 |
| 发布包安装器 | 发布 zip 包含主插件、两个占位、`install.cmd` / `install.ps1` / `uninstall.cmd`。安装与卸载使用 Windows PowerShell 5.1 脚本；自动备份配置、迁移旧 dev 条目、登记三个插件并启用。 |
| `/nxb` 中控窗口 | 查看 Navex/Lifestream/网格/路线/占位加载状态；开关三套兼容接口；调整寻路超时、容差、MTR 路线超时；开关主城自动冲刺/速行；热重载/重建网格、取消寻路、停止移动。 |
| 自动上坐骑 | 当玩家步行且所在区域可飞行时，MTR 路线进入 Hybrid 前会在框架线程使用坐骑轮盘（GeneralAction 9）自动召唤坐骑并等待骑乘状态；若 Navex 还在构建网格，会**先上坐骑、原地等待，不发送任何移动指令**。8 秒内失败则降级为 Ground，就绪后才开始移动，不再让 Navex 在 Takeoff 空等。 |
| 野外往返主城城区 | 目标城区没有主以太、玩家又不在同一组城内以太网时，自动选择拥有目标组的主城枢纽完成一次 Lifestream 中转，再走城内以太网。修复 QST 从西萨纳兰（140）返回乌尔达哈来生回廊（131）时报 `No normal aetheryte or same-city aethernet shard ...` 的路线缺口。 |
| 主城自动加速 | NavexBridge 管理的移动正在执行时，若处于有城内以太网的城区、步行、脱战且终点直线距离至少 8 yalm，自动使用 **冲刺 Sprint**（`GeneralAction 4`）与 **速行 Peloton**（`Action 7557`，仅学会该技能的职业生效）。骑乘/飞行、战斗、忙碌、短距离挪步不施放；冷却结束仍在移动会自动再用。`/nxb` 可分别关闭。 |

---

## 3. 工作原理

```text
   ┌──────────────────────────┐
   │ BossMod / QST / ADT /     │
   │ 其他消费插件               │
   └─────────────┬────────────┘
                 │ IPC 调用（原名不变）
   ┌─────────────▼────────────────────────────┐
   │              NavexBridge                 │
   │  VnavmeshFacade / AriadneFacade /         │
   │  MappingTheRealmFacade                    │
   │  PlanService · MoveService · TravelService │
   └───────┬──────────────────────┬────────────┘
           │ Navex.* IPC          │ Lifestream.* IPC（仅传送）
   ┌───────▼─────────┐     ┌──────▼───────┐
   │ Navex           │     │ Lifestream   │
   │ 规划 + 实际移动  │     │ 跨区/城内传送 │
   └─────────────────┘     └──────────────┘

   Dalamud 已加载插件列表:
   NavexBridge + 占位 vnavmesh + 占位 MappingTheRealm
```

- **计划（异步）**：`NavexBridge.Nav.Pathfind*` → `Navex.Plan.Create` → 轮询 `Plan.GetInfo` → 返回 `Task<List<Vector3>>` → `Plan.Release`。支持取消、CancelAll 与超时清理。
- **移动**：`vnavmesh.Path.MoveTo` / `SimpleMove.*` / MTR 路线都最终落到 `Navex.Move.To` 并消费 Navex 托管计划状态。
- **MTR 路线状态机**：每条路线在后台运行，限制同一时间一条 MTR 路由（或消费方的 Stop/超时/取消），分阶段执行传送、等待、移动。`IsPathing` 等状态由本桥与 Navex 当前状态共同提供。
- **零自研寻路**：仓库不包含寻路算法和地图网格；所有实际路径和移动都来自 Navex。

---

## 4. 依赖与冲突须知

| 插件 | 必要性 | 说明 |
|---|---|---|
| **Navex**（契约版本 1.0.4.0） | **必需** | 所有本地算路、飞行/地面移动、实际角色位移都由它完成。 |
| **Lifestream**（契约版本 2.6.0.18） | **MTR 跨区必需** | 只用其传送/城内以太网 IPC。同区寻路或 vnavmesh 接口测试不要求。 |
| TextAdvance、BossMod | 取决于消费插件 | QST 的 `RequiredPlugins` 会检查它们真实已加载；不是占位范围，需自行安装并启用。 |
| 原版 vnavmesh / Ariadne / MappingTheRealm | **必须禁用/卸载** | 同名 IPC 是全局单槽，最后注册者生效。本桥虽然会巡检夺回，但强烈建议禁用原提供方并在 `/nxb` 关掉不需要的接口。 |

> 不要把本桥与原版 vnavmesh、原版 MappingTheRealm 同时加载。两个身份占位是给本桥配套的，不是让你再启用原插件。

其他注意：

- 本桥只兼容 **Dalamud CN API 15** 当前契约；插件/游戏大版本更新后原接口可能变化。
- OmniToolbox 的 `AutoSwitchVnavmesh` 会来回切 Navex/vnavmesh，请关闭它，保持 Navex 启用。
- 同一时间只有一个 Navex 托管移动；多个插件同时发出的移动/路径会互相覆盖，本桥不做优先级仲裁。
- 安装脚本会登记为 Dalamud dev 插件。

---

## 5. 安装教程

### 5.1 下载

在 GitHub 的 **Releases** 页面下载当前版本的统一包 **`NavexBridge-1.0.0.zip`**。

统一包内包含：

```text
NavexBridge.dll / NavexBridge.deps.json / NavexBridge.json   主插件
Presence/vnavmesh/bin/Release/vnavmesh.dll + json            vnavmesh 身份占位
Presence/MappingTheRealm/bin/Release/MappingTheRealm.dll + json   MTR 身份占位
install.cmd / install.ps1 / uninstall.cmd                   安装/卸载脚本
README.md / CHANGELOG.md
```

### 5.2 安装步骤

1. **完全退出游戏**（不是回主菜单；任务管理器里也不能有 `ffxiv_dx11.exe`）。请在退出后再启动安装器。
2. 将 `NavexBridge-1.0.0.zip` **解压到任意文件夹**（不要在压缩包里直接双击）。
3. 双击解压目录里的 **`install.cmd`**。
   - 不需要管理员权限，不需要手工运行 PowerShell 脚本，不需要改系统执行策略。
   - 如果检测到游戏仍在运行，会提示并拒绝修改配置。
4. 安装器会：
   - 备份 `%APPDATA%\XIVLauncherCN\dalamudConfig.json`；
   - 把主插件与两个身份占位复制到稳定目录 `%APPDATA%\XIVLauncherCN\NavexBridge\package\`；
   - 迁移本机旧版本 NavexBridge / 占位的 dev 条目到新目录（同时识别旧版作者标识，升级不用手工清理）；
   - 幂等写入三个 dev 启动位置与启用项；不会动真实原版 vnavmesh / MappingTheRealm 的条目。
5. 看到“安装完成”后关闭窗口，**启动游戏**。

### 5.3 安装后核对

启动游戏后：

1. 打开 `/xlplugins`，确认已启用：
   - **NavexBridge**
   - **Navex**
   - **Lifestream**（要使用 QST/ADT 等会跨区的 MTR 消费方时）
   - TextAdvance、BossMod（QST 要求）
2. `/xlplugins` 的 dev 插件列表里应能看到 NavexBridge 和两个 **NavexBridge presence**（占位）；它们由脚本自动启用，不要替换成原版 DLL。
3. 确认原版 **vnavmesh**、**Ariadne**、**MappingTheRealm** 均已禁用或卸载（它们显示为原版名称，与 `NavexBridge presence` 不同）。
4. 关闭 OmniToolbox 的 `AutoSwitchVnavmesh`。
5. 在游戏聊天框输入 **`/nxb`** 打开中控窗口。顶部应显示 Navex 已就绪、Lifestream 已连接，且末尾**不应出现**“身份占位未加载”提示。

### 5.4 更新与卸载

- **更新**：完全退游戏 → 解压新版本统一包 → 双击 `install.cmd`。脚本会覆盖稳定目录中的文件并保留/修正条目。
- **卸载**：完全退游戏 → 双击 `uninstall.cmd`（在安装包或 `%APPDATA%\XIVLauncherCN\NavexBridge\package\` 中）。脚本会先备份配置，再移除三个 dev 条目与启用项；**不删除已复制文件**。确认不再使用后可手动删除 `%APPDATA%\XIVLauncherCN\NavexBridge\`。
- 高级选项：`install.ps1 -DryRun` 仅预览；`-Remove` 仅移除登记；`-Config <副本> -Target <临时目录> -Force` 可在不动真实配置的情况下测试。

---

## 6. 首次启动与 `/nxb` 设置

默认配置（首次加载自动生成）：

- `vnavmesh.*` 兼容：**开**
- `Ariadne.*` 基础兼容：**开**
- `MappingTheRealm.*` 兼容：**开**
- 单次寻路超时：15000 ms
- 默认终点容差：0.25 yalm（传给 Navex `Move.To` 的终点范围；`Path.SetTolerance` 也调整这个值）
- MTR 整条路线超时：600 秒
- 主城自动冲刺（Sprint）：**开**
- 主城自动速行（Peloton）：**开**

`/nxb` 里的三套接口开关**修改后要重载 NavexBridge 才生效**（`/xlplugins` 重载或重启游戏）。如果你保留了某个原提供方并想让它负责那套接口，就关掉本桥对应开关后重载。

中控窗口还有：

- **热重载 Navex 网格** / **重建当前区域网格**：调用 Navex `Nav.Reload/Rebuild`
- **取消等待中的寻路**：取消本桥挂起的 Navex 规划
- **停止移动**：调用 Navex `Move.Stop`
- `AutoLoad` / `AlignCamera`：纯状态位模拟，仅供读取这些设置的消费者查询；不影响 Navex 本身行为
- 状态区显示 Navex IPC 可达性、网格构建、Lifestream 连接、当前移动/MTR 路线及占位是否已加载

### 6.1 主城自动加速

在 `/nxb` 中新增以下两个开关（默认均开启，修改后即时生效，不需要重载）：

- **自动使用冲刺 / Sprint**：在冲刺冷却结束后，若仍在主城内自动移动，自动再次使用。
- **自动使用速行 / Peloton**：仅对已学会该技能的职业生效；其他职业不会施放，也不会影响移动或模拟器。

触发条件：

1. 当前位于具有城内以太网的城市或城区（内嵌目录中该 territory 含非零 AethernetGroup 节点，如乌尔达哈各区、格里达尼亚各区、利姆萨·罗敏萨各区等；野外和只有主以太的聚落不算）。
2. NavexBridge 管理的 Navex 移动计划正在实际执行（`state=Moving`），包括 MTR Travel、vnavmesh `Path.MoveTo` 等；仅处于规划中、暂停或等待时不会施放。
3. 玩家处于**步行、脱战**状态，没有骑乘/飞行，也不在切区或交互忙碌状态。
4. 当前计划终点与玩家的直线距离至少 **8 yalm**，避免为两步路的短距离交互浪费冷却。

不会监控或干涉手动走路，也不会干涉其他插件绕过 NavexBridge 直接发给 Navex 的移动。成功施放时日志会出现 `City speed: used Sprint/冲刺 (GeneralAction 4).` 或 `City speed: used Peloton/速行 (Action 7557).`；进入加速监控状态时会出现 `City speed active in territory ...`。如果技能在冷却、动画锁定或职业没有速行，会按行动状态静默等待下次重试。该功能依赖 `ActionManager.GetActionStatus/UseAction` 直接调用游戏动作，因此与坐骑轮盘类似，属于客户端模组功能；使用风险请自行评估。

---

## 7. 使用教程

### 7.1 其他只调 `vnavmesh.*` 的插件（如 BossMod 等）

只要它通过 IPC 调用 `vnavmesh.Nav.*`、`vnavmesh.Query.Mesh.*`、`vnavmesh.Path.*` 或 `vnavmesh.SimpleMove.*`，就无需修改插件设置，本桥已经注册同名接口并转发给 Navex。

- `Nav.IsReady` 映射为 Navex 地面网格就绪。
- `Nav.Pathfind*` 返回 `Task<List<Vector3>>`，内部使用 Navex `Plan.Create`，支持取消。
- `Path.MoveTo(waypoints, fly)` 会把**最终目的地**交给 Navex `Move.To` 重新规划并执行（不会逐点跟随你传入的中间路线；见限制）。
- `SimpleMove.PathfindAndMove*` 直接调用 Navex 托管移动。

### 7.2 Ariadne 系消费方

本桥提供 `Ariadne.*` 常用接口（状态、NearestPoint/IsPointOnMesh/PointOnFloor、FindPath/Pathfind、Path.MoveTo、SimpleMove 等），使用时不要加载原版 Ariadne。它是基础兼容集，不是 Ariadne 全功能替代；依赖下列“未注册高级接口”的插件可能失败。

### 7.3 正确的启用顺序

推荐：**启用 Navex（+ Lifestream）→ 禁用原 vnavmesh/Ariadne/MappingTheRealm → 重载/启用 NavexBridge**。顺序反了也可以：所有权巡检会在约 100 ms 内重新夺回被清空或覆盖的 IPC 槽。但不要长期同时加载两个会实际执行移动的提供方。

---

## 8. MappingTheRealm 兼容层细节

实现文件：`MappingTheRealmFacade.cs`、`TravelService.cs`、`MtrPlaceIndex.cs`、`MtrAetheryteIndex.cs`、`Ipc/MappingTheRealmTypes.cs`、`Ipc/LifestreamIpc.cs`。

### 8.1 能做什么

- **版本/状态门**：`ApiVersion`=9、`IsReady`、`GetMeshStatus`、`GetJumpsEnabled`、`IsMoving`、`IsPathfinding`、`IsPathing`、`IsPathingForCaller`、`GetNavigationStatus`、`GetLastRouteFailure`、`GetTravelSettings`、`Stop`、`StopAsync`。这些是 QST 判定“MappingTheRealm 是否太旧/是否正在工作”的实际依赖。
- **同区路线**：`PathTo`、`PathToTerritory`、`PathToArea`、`PathToAllowPartial`、`PathToHousing`、`PathToInteractable`（坐标或 BaseId）等。
- **离线查找**：`PathToInteractableById`、`PathToEnpc`、`PathToNearestEobj`、`PathToHousingInteractable`、`PathToNearestInteractable`、`GetObjectLocations`、`GetUnlocks`。目录里查不到但在当前区已加载的对象可退回实时对象扫描。
- **动态跟随**：`FollowObject` 每 100 ms 读取对象当前位置；目标移动超过阈值或计划停止时重新 `Navex.Move.To`，进入 max 距离即完成。
- **跨区传送**：
  1. 当前 territory == 目标：不需要传送。
  2. 有直达主以太之光：走到/直接调用 `Lifestream.Teleport(id, 0)`，轮询切区，再由 Navex 走最后一段（PathTo 终点容差 1.5 yalm）。
  3. 目标 territory 没有主以太（如 Ul'dah 131），但当前区与目标区有同组节点（如 Ul'dah 130 → 131）：取内嵌 `mtr-aetherytes.tsv` 同 `AethernetGroup` 的节点。源分站按离玩家最近、目标分站按离最终终点最近排序；Navex 先走到源分站 3 yalm 内（带近点回退），等 Lifestream 空闲后调用 `AethernetTeleportById`（最多重试 6 次），切区后最多等 8 秒确认落在目标分站 20 yalm 内，再继续 Navex。
  4. 目标 territory 没有主以太，且当前区与目标区没有同组节点（如西萨纳兰 140 → 131）：从内嵌目录中反查拥有目标 AethernetGroup 的主城枢纽（组 3 → 乌尔达哈主以太 id 9，territory 130）；先 `Lifestream.Teleport(9, 0)` 到主城，等切区成功后从主城重新计算第 3 条的同城路线，走到分站/主以太并用 `AethernetTeleportById` 到目标城区。
- **传送选项**：遵循 `UseAetherytes=false`（完全不跨区传送）、`UseAethernet=false`（不走城内换乘和主城枢纽）、`ExcludedAetheryteIds`（排除直达主以太及枢纽候选）；`UseMount=false` 或 `UseFlight=false` 时改用 Navex Ground 模式。
- **路线控制**：单路线；`Stop` 会取消 token、必要时 `Lifestream.Abort()`、`Navex.Move.Stop()`；默认整条 600 秒超时可在 `/nxb` 调整。

### 8.2 离线数据来源与规模

MTR 的高层接口大量依赖它自带的离线地图快照。本桥不引用原 MTR DLL，而是在构建时把公开行为所需的数据压缩内嵌：

- `mtr-index.tsv.gz`：ENPC/EOBJ 摆放，**54,820 个 BaseId / 231,736 条摆放**（ENPC 165,974；EOBJ 65,762）。
- `mtr-aetherytes.tsv`：**197 个有效以太节点**（107 个主以太之光、105 个带 AethernetGroup、15 个非零分组，过滤 TargetOnly/住宅以太/零坐标）。数据与 MTR 2.0.0.2 内嵌快照一致。
- 两个表由 `MtrPlaceIndex` / `MtrAetheryteIndex` 在首次需要时惰性加载并输出就绪日志。

### 8.3 交互点 Partial 回退

游戏静态目录里的交互坐标经常在柜台/桌椅后面，精确点不在 Navex 可行走网格上。本桥处理流程：

1. 先用目标模式（Hybrid/Flight/Ground）精确 `Move.To`；若返回 `NavexNoPathException`（含 `PathStatus=3 Partial`）且已到达目标区：
2. 若首选是 Hybrid，再用 **Ground** 试同一坐标。
3. 读取失败计划 `Plan.GetInfo(...).Waypoints` 的最后一点（Navex 实际可达端点）：
   - 若该端点距目标 **≤ max(range, 3.0 yalm) + 0.05**，直接 `Move.To(partialEnd, Ground, 0.15)` 走过去并算完成；
   - 否则在目标周围至少 3.0 yalm 半径内生成候选：GroundNearest + 16 方向 × 4 个半径环采样去重；
   - 每个候选先用 `Plan.Create` 探测：`Ready` 就走过去；`PlanFailed + Partial` 则读取 `PartialWaypoints` 最后一点，若在放宽半径内也走过去。
4. 到达后只保证角色站在可行走地面，不验证视线与游戏交互判定（通常下一步 QST 的 Interact 会在范围内自动使用目标）。

`range=0` 默认交互距离 1.5 yalm；若显式传入 range 则交互路线使用 `max(range, 1.0)` 或相应范围。回退阈值最低 3.0 yalm；实测中 2.45 yalm 的同层柜台前 Partial 端点已可被接受。

### 8.4 自动上坐骑与 Ground 回退

**问题：** Navex 的 `FlightStepDriver.DriveTakeoff` 在 `FlightAllowedStatus.NotMounted` 时只返回 `PauseTimer`，**永远不会主动召唤坐骑**。Hybrid 计划在可飞行区域会包含 `Takeoff`/`Fly`，所以步行状态直接把 Hybrid 请求交给 Navex 时，QST 会显示“正在步行”但角色停住不动。

**修复：**

1. `MountService` 在当前区域允许飞行（沿用 Navex 的判定：`Control.GetFlightAllowedStatus`、`UIState.PlayerState.CanFly` 及 TerritoryInfo 限制）且玩家未骑乘时，通过框架线程调用 `ActionManager.UseAction(ActionType.GeneralAction, 9)`（坐骑轮盘）。
2. 每 500 ms 尝试一次，最多等 8 秒；成功后等 350 ms 让上坐骑状态稳定。上坐骑在等待 Navex 网格就绪**之前**执行：如果 Navex 仍在构建，角色只坐在坐骑上原地等待，不会收到 `Move.To` 或任何桥接移动指令；直到所选模式确认就绪后才发送移动请求。
3. 超时或无法上坐骑（例如战斗、冷却/限制）时记录警告并**自动降级为 Ground 模式**，随后等待地面网格就绪再移动，而不是卡在起飞步骤。
4. 日志关键字：`Hybrid route needs a mount`、`Mount summoned after`、`Waiting for Navex ready`、`Navex mesh ready for mode`、`Auto-mount failed`、`falling back to Ground`；其中 `Mount summoned after` 应先于 `Navex mesh ready for mode` 出现（网格本已就绪时除外）。
5. 该自动召唤目前作用于 MappingTheRealm 路线（含 QST/ADT 的 Travel）；显式 `UseMount=false` / `UseFlight=false` 仍走 Ground，不会强行上坐骑。

### 8.5 主城枢纽中转

**问题：** 同城换乘只看当前 territory 里的带组节点。玩家在野外（例如西萨纳兰 140）准备回乌尔达哈来生回廊（131）时，目标 131 没有主以太，当前 140 也没有组 3 的分站，原逻辑得到 0 条路线并抛出 `No normal aetheryte or same-city aethernet shard targeting territory 131 was found`，QST 因此停住。

**修复：**

1. `MtrAetheryteIndex.MainNodesInGroup(group)` 从内嵌目录反查拥有指定 AethernetGroup 的主城主以太。
2. `TravelService.TeleportToTerritoryAsync` 在直达主以太和当前同城换乘都不可用时调用 `FindGatewayAethernetHubs`：收集目标城区的非零分组，找到对应主城枢纽（本次 140 → 131 解析为 **id 9 @ territory 130, group 3**，不写死区域编号）。
3. 先通过 Lifestream 传送到该主城并等待实际切区；随后以主城为当前位置重新走同城路线：主以太/分站 → `AethernetTeleportById` → 目标分站（131）。主城 id 9 本身带组 3，Lifestream 允许在主以太或分站范围内发起城内以太传送。
4. `CanReachCore`、`FindClosestDestinationCore`、最近 EOBJ/交互物候选也改用统一的可达性判断，包含枢纽路径。
5. 仍尊重 `UseAethernet=false` 与 `ExcludedAetheryteIds`。全量目录检查：5 个没有主以太的 territory（128、131、133、388、419）均有可用主城枢纽；140 → 131 路径离线模拟通过。
6. 日志关键字：`Gateway aetheryte 9 in territory 130 owns target aethernet group 3`、`City aethernet: source shard ... -> target shard ...`。

### 8.6 尚未实现/明确不支持

- `GetMenders` 返回空数组；`PathToNearestMender` 未实现（抛 `NotSupportedException`）。
- `PathToHousingPlot` 未实现（无地块/街区入口目录）。
- `TravelToVesperBay` 抛 `NotSupportedException`，QST 会回退普通旅行。
- `GetUnlocks` 返回空（无风脉/魔晶石/任务解锁模型）。
- `FollowObject` 的 approach 与 follow 目前都是“进入范围内即完成”的简化模型。
- 没有 MTR 原版的完整代价模型、已解锁/金币/坐骑收费、陆行鸟房、渡船、飞空艇、住宅入口、任务状态等；MTR 路线是近似实现，不是完整复刻。跨区支持直达主以太、同城单跳以及“主城枢纽 + 城内换乘”一次中转，但不是任意多跳交通规划。
- `UseWarps`、`UseChocoboPorter`、`UseConnectionCheck`、`MinimumGilReserve`、冲刺/坐骑距离等 MovementOptions 其余字段被忽略。是否使用飞行由 Hybrid 计划决定；MTR Hybrid 路线会在框架线程自动尝试召唤坐骑（轮盘），失败则降级 Ground。

---

## 9. 接口覆盖与行为近似

### 9.1 vnavmesh.*

已注册约 40 个 IPC 名称，涵盖：

- `Nav.*`：`IsReady`、`BuildProgress`、`Reload`、`Rebuild`、`Pathfind`、`PathfindWithTolerance`、`PathfindAvoid`、`PathfindCancelable`、`PathfindCancelAll`、`PathfindInProgress`、`PathfindNumQueued`、`IsAutoLoad/SetAutoLoad`、Bitmap 调试接口（返回 NaN bounds 作为不支持的安全占位）。
- `Query.Mesh.*`：`NearestPoint`、`NearestPointReachable`、`IsPointOnMesh`、`PointOnFloor`、`FlagToPoint`。
- `Path.*`：`MoveTo`、`Stop`、`IsRunning`、`NumWaypoints`、`ListWaypoints`、`Get/SetMovementAllowed`、`Get/SetTolerance`、`Get/SetAlignCamera`。
- `SimpleMove.*`：`PathfindAndMoveTo`、`PathfindAndMoveCloseTo`、`PathfindInProgress`。
- `Window.IsOpen/SetOpen`、`DTR.IsShown/SetShown`（本地状态位，不是 Navex 窗口）。

行为差异：

- **`Path.MoveTo(List<Vector3> waypoints, bool fly)` 只取最终目的地重新交给 Navex 规划**；不会严格要求逐点跟随传入的中间路线。外部路径规避路线可能因此丢失，但目的地不变。
- `Nav.PathfindAvoid` 的 avoid 球被忽略（Navex IPC 无此参数）；`PathfindWithTolerance` 的 tolerance 会传给 Navex `Plan.Create`。
- `Nav.Pathfind*` 是异步 `Task<List<Vector3>>`；`PlanFailed + Partial` 在 vnavmesh 查询里按空路径/无完整路径返回，不会假装成功。
- `NearestPointReachable` 近似为 Navex 最近地面点，不验证从玩家可达；`PointOnFloor` 用地面/飞行 NearestPoint 近似。
- `GetTolerance` / `SetTolerance` 的 vnavmesh 原义是跟随路径切换点容差；本桥把它适配为 Navex `Move.To` 的默认终点容差（默认 0.25）。Navex 没有逐点跟随容差参数。
- `Path.IsRunning` / `ListWaypoints` / `NumWaypoints` 反映当前 Navex 托管计划（全局），其他插件发起的移动也可能被看到。
- `Window` / `DTR` 状态只持久化本桥配置，打开它们不会出现原版窗口。

### 9.2 Ariadne.*

已注册基础集：`IsConnected`、`ServesVnavmesh`、`CurrentCacheKey`、`ZoneStatus`、`RequestMesh`、`SeedVnavCache`、`CaptureZone`、`ReportTraversal`、`FindPath`、`Nav.IsReady/BuildProgress/Pathfind*/BuildBitmap*`、`Query.Mesh.*`、`Path.*`（含 MoveToWithTolerance / StallCount）、`SimpleMove.PathfindAndMove*`、`Query.Mesh.FlagToPoint` 等。

限制：缓存/网格相关接口只返回 Navex 状态的近似值（`RequestMesh` 空、`SeedVnavCache` false、`CaptureZone` 转发 Navex Rebuild）；未提供 Ariadne 的 Avoid 租约、SteerTo/IsSteering/RemainingDistance、SimpleMove 的交互/传送/LastResult 等高级接口。不是完整 Ariadne。

### 9.3 MappingTheRealm.*（API 9）

接口与行为已列于第 8 节。关键近似：

- `CanReach`：同区直接 true（不验证网格）；跨区看是否有直达主以太或同组城内以太换乘且允许传送。不移动。
- `FindClosestDestination`：同区按直线距离；跨区可达者统一大权重排在后面；不是 Navex 实测代价值。
- `PathToArea`：NearestPoint 吸附后走点，includeHeight 只是近似高度范围。
- `PathToAllowPartial`：先精确试；失败后沿目标方向采样 6 个点吸附后逐个尝试，不保证朝目标推进最优。
- 传送候选距离是直线启发式，不是 MTR 原版的解锁/费用模型。

### 9.4 身份与安装

三个已加载 DLL：NavexBridge（作者 Xxqt，InternalName NavexBridge）+ vnavmesh 占位（作者 `veyn, xan_0, Xxqt`）+ MappingTheRealm 占位（作者 `kawaii, Knightmore, Taurenkey, NightmareXIV, Xxqt`）。占位 DLL 的 AssemblyName/InternalName 与原插件相同是为了满足消费方检查；因此**原插件必须禁用**。QST 的 TextAdvance、BossMod 仍需要真实安装；本桥不占位这两个。

---

## 10. 已知限制

1. **高层 MTR 兼容是近似**，不是把闭源 MTR 完整重写。复杂任务（多城联运、住宅、修理商、特殊票据、任务解锁门控）可能失败或降级。
2. 仅支持当前版本 FFXIV/Dalamud API 15；游戏更新可能破坏 Lumina/ImGui/目标接口。
3. IPC 是全局单槽；同时启用原提供方会出现抢槽。本桥有所有权巡检但不建议这样用；多个插件同时移动也没有队列仲裁。
4. 跨区支持直达主以太、**同城单跳**以太网换乘，以及**主城枢纽中转 + 城内换乘**（例如野外 140 → 乌尔达哈主城 130 → 城区 131）；仍不做任意多主城连续中转，也不模拟金币、陆行鸟房、渡船或飞空艇路线。
5. 交互回退只保证走到可达地面，不保证游戏一定显示可交互；3 yalm 半径是实机日志反馈后的近似值。若目标更远或不可达，可能仍报 Navex 原始错误。
6. `GetMenders`/`PathToHousingPlot`/`PathToNearestMender`/`TravelToVesperBay` 未实现；`GetUnlocks` 空。
7. 部分消费方可能不只用已加载 InternalName 检查，还会检查强类型 DLL/缓存/版本/内部对象，这类检查本桥不能保证通过。
8. 本发布不附带自研寻路算法；所有移动依赖 Navex，所有跨区依赖 Lifestream。请遵守 FFXIV 用户协议及第三方插件相关规定，自行评估使用风险。
9. **主城自动加速只跟随 NavexBridge 管理的移动**：手动走路、其他插件绕过本桥直接调用 Navex 的移动不会触发。自动速行依赖职业已学会 Peloton；8 yalm 距离门槛、城市范围和脱战/步行条件是为节省冷却而设的近似策略，不保证每个城区每一步都使用加速。

**验证状态：** 当前版本编译通过，0 警告 0 错误。实机日志已验证本桥的 vnavmesh/MappingTheRealm IPC 接入、身份占位加载、同城以太网换乘、Partial 交互端点利用，以及自动上坐骑后由 Navex Hybrid 连续 Takeoff/Fly 并到达目标（约 26.3 秒、493 yalm）。另已实机验证 GatherBuddy Reborn 7.5.0.4：`Path.IsRunning` 在 `Planning` 阶段返回运行中后，同一条路线不再每帧重启，角色沿 Navex 移动到目标并继续自动采集。主城枢纽中转已通过内嵌目录全量解析与 140 → 131 路径模拟；主城自动冲刺/速行已通过 API15 编译和内嵌目录检查（20 个带城内以太网的城市/城区）。这两个新增功能建议在游戏内实测确认；如遇到问题请附 `/xllog` 中的 `NavexBridge` 日志。

---

## 11. 常见问题与排错

| 现象 | 原因与处理 |
|---|---|
| QST 报 `MappingTheRealm is too old` | 加载了旧版本 DLL，或 `MappingTheRealm.IsReady` 等状态门不响应。确认 `/xlplugins` / dev 条目加载的是 1.0.0（`%APPDATA%\XIVLauncherCN\NavexBridge\package\NavexBridge.dll`），卸载旧 dev 条目后重载。 |
| QST/ADT 不启动，提示缺 vnavmesh / MappingTheRealm | 先看 `/nxb` 末尾是否有“身份占位未加载”；没运行 `install.cmd`、游戏没完全退出就安装、或原版插件禁用后把占位也禁用了。重新退出游戏运行安装器。 |
| `/xlplugins` 只看到 NavexBridge，没有两个 presence | 安装器没有成功写入或占位 DLL 被杀软删除。查看安装窗口输出；确认 `%APPDATA%\XIVLauncherCN\NavexBridge\package\Presence\...` 存在。 |
| 日志里出现 `GetAethernetNodes InvalidOperationException` | 当前版本已改用内嵌 `mtr-aetherytes.tsv`，不再运行时枚举 Lumina；请确认加载的是最新 1.0.0。 |
| 目标区没有直达以太之光，MTR 报 `NotSupportedException` | 确保允许 `UseAethernet`、目标城区属于带组城区且该组有主城枢纽、未排除对应 aetheryte。日志应出现 `Gateway aetheryte ... owns target aethernet group ...` 后接 `City aethernet: ...`。若仍报 `No normal aetheryte or same-city aethernet shard ...`，请确认已重载 1.0.0。 |
| 交互物到达失败 `Navex found no path ... PathStatus=3` | 本桥会尝试 Ground、Partial 最远端点与环形采样回退；查看日志是否出现 `Navex returned a partial route` / `moved along Navex partial route`。如果端点距目标超过 3 yalm 或所有候选都无 Partial，会抛原始错误；附日志反馈。 |
| 关掉原版后 IPC 失效 | 等约 100ms 看日志 `IPC slot ... reclaimed`；若关闭的是 OmniToolbox 自动开关已把 Navex 关掉，请重新启用 Navex。 |
| QST 显示“正在步行”但角色站着不动 | 根因：玩家步行时拿到 Hybrid 计划，Navex 停在 `Takeoff`（日志 `state=3 ... action=3`）却不会自己召唤坐骑。自动上坐骑启用后应在日志看到 `Hybrid route needs a mount` → `Auto-mount: UseAction(GeneralAction 9)` → `Mount summoned after...`；若上坐骑失败会自动 `falling back to Ground`。若仍停住，检查是否加载了旧 DLL，或把该段日志发来。 |
| 主城内自动移动没有用冲刺/速行 | 自动加速只在有城内以太网的城市/城区、Navex `state=Moving`、步行、脱战、终点直线距离≥8 yalm 时触发；速行还要求当前职业已学会 Peloton。检查 `/nxb` 两个开关是否开启，以及 `/xllog` 的 `City speed active` / `City speed: used ...`。技能冷却中不会重复使用。 |
| 移动被打断/路线乱跳 | 同一时刻只能有一个移动。其他插件或 Navex 自身 UI 发的新移动会覆盖；停止其他自动任务后再试。 |
| GatherBuddy Reborn 一直显示“正在生成路径/统计”，角色原地不动 | Navex `Move.To` 返回后的首帧计划是 `Planning(1)`，尚不是 `Moving(3)`。旧版 `vnavmesh.Path.IsRunning` 把 `Planning` 当作未运行，GBR 因而每帧取消并重新规划同一条路线。1.0.0 最终构建已将 `Planning` 纳入运行中判定；请确认加载的是最新 DLL，重载后启动采集即可。 |
| 想调试 | `/nxb` 看状态；`/xllog` 过滤 `NavexBridge`；日志关键字：`loaded.`、`MTR offline placement index ready`、`MTR offline aetheryte index ready`、`Gateway aetheryte`、`City aethernet`、`Trying aethernet route`、`Navex returned a partial route`、`MTR route ... failed`。 |

---

## 12. 从源码构建

环境：Windows、.NET SDK 10、可访问 NuGet（`Dalamud.CN.NET.Sdk 15.0.0`）。运行时不需要 SDK，只有开发者构建需要。

在仓库根目录可分别构建三个工程：

```powershell
dotnet build .\src\NavexBridge\NavexBridge.csproj -c Release
dotnet build .\src\Presence\vnavmesh\vnavmesh.csproj -c Release
dotnet build .\src\Presence\MappingTheRealm\MappingTheRealm.csproj -c Release
```

也可以一条命令完成构建并生成统一发布包：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build-release.ps1
# 如果 dotnet 不在 PATH 中：
powershell -ExecutionPolicy Bypass -File .\scripts\build-release.ps1 -Dotnet D:\path\to\dotnet.exe
```

- 发布脚本 `scripts\build-release.ps1` 会构建三个工程，按运行时布局暂存主插件、两个占位、安装器和文档，生成 `dist\NavexBridge-<版本>.zip` 并输出 SHA-256；不会修改源文件。
- 主插件输出：`src\NavexBridge\bin\Release\NavexBridge.dll`（SDK 同时生成 `src\NavexBridge\bin\Release\NavexBridge\latest.zip`，只含主插件，不含安装器和占位）。脚本使用 SDK 生成的 `src\NavexBridge\bin\Release\NavexBridge\NavexBridge.json` 作为包内 manifest。
- 占位输出：`src\Presence\vnavmesh\bin\Release\`、`src\Presence\MappingTheRealm\bin\Release\`。
- 离线目录与内嵌资源位于 `src\NavexBridge\Data\`；构建不需要游戏客户端或 `_research` 参考源码。

---

## 13. 项目结构

```text
NavexBridge/
├─ README.md / CHANGELOG.md
├─ src/
│  ├─ NavexBridge/
│  │  ├─ NavexBridge.csproj / NavexBridge.json  主插件工程与源 manifest
│  │  ├─ Plugin.cs                              Dalamud 生命周期、所有权巡检、/nxb 命令
│  │  ├─ BridgeConfig.cs / ConfigWindow.cs      配置持久化与 /nxb 中控窗口
│  │  ├─ Facades/
│  │  │  ├─ VnavmeshFacade.cs                   vnavmesh.* IPC 兼容
│  │  │  ├─ AriadneFacade.cs                    Ariadne.* 基础兼容
│  │  │  └─ MappingTheRealmFacade.cs            MappingTheRealm.* API 9 注册
│  │  ├─ Services/
│  │  │  ├─ PlanService.cs / MoveService.cs     Navex 规划/移动薄封装
│  │  │  ├─ TravelService.cs                    MTR 路线状态机、跨区/换乘、交互回退
│  │  │  ├─ MountService.cs                     未骑乘时自动召唤坐骑
│  │  │  └─ CitySpeedService.cs                 主城自动冲刺 / 速行
│  │  ├─ Data/
│  │  │  ├─ MtrPlaceIndex.cs                    内嵌 ENPC/EOBJ 离线目录读取
│  │  │  ├─ MtrAetheryteIndex.cs                内嵌以太节点目录读取
│  │  │  ├─ mtr-index.tsv.gz                    ENPC/EOBJ 离线摆放表
│  │  │  └─ mtr-aetherytes.tsv                  主以太/城内分站目录
│  │  └─ Ipc/
│  │     ├─ NavexIpc.cs                         Navex IPC 订阅
│  │     ├─ LifestreamIpc.cs                    Lifestream IPC 订阅
│  │     └─ MappingTheRealmTypes.cs             API 9 DTO（MovementOptions 等）
│  └─ Presence/
│     ├─ vnavmesh/                              vnavmesh 身份占位工程
│     └─ MappingTheRealm/                       MappingTheRealm 身份占位工程
├─ installer/
│  ├─ install.cmd / install.ps1                 统一安装器（无需 Python）
│  └─ uninstall.cmd                             卸载入口
├─ scripts/
│  └─ build-release.ps1                         构建三工程并打包统一 zip
└─ dist/                                        本地发布产物（不纳入版本控制）
```

---

## 14. 鸣谢

- [Navex](https://github.com/AtmoOmen/Navex)：寻路/移动核心
- [Lifestream](https://github.com/NightmareXIV/Lifestream)：跨区/传送自动化
- [vnavmesh](https://github.com/awgil/ffxiv_navmesh)、[Ariadne](https://github.com/ofnature/Ariadne)：接口契约参考
- MappingTheRealm：高层旅行 API 9 契约与离线快照数据来源（本桥为独立兼容实现，与原插件无隶属关系）
- 所有测试与反馈者

> NavexBridge 是非官方社区兼容项目，与 Square Enix、Dalamud 或上述项目作者无隶属关系。使用第三方插件存在账号风险，请自行阅读并遵守相关条款。
