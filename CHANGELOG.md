# 更新日志 / Changelog

本项目遵循阶段迭代，版本号在首次公开发布时统一为 **1.0.0**（上一内部版本为 0.2.11）。

## 1.1.0 — 2026-12-27（主城自动冲刺 / 速行）

作者：**Xxqt**

- 新增 `CitySpeedService`：在桥梁驱动的 Navex 移动计划处于 `Moving(3)`、玩家步行且脱战时，自动使用 **冲刺 Sprint**（`ActionType.GeneralAction 4`）与 **速行 Peloton**（`ActionType.Action 7557`）。佩洛顿仅对已学会该技能的职业生效（如远敏；当前使用为机工士）。
- 生效范围限定为具有城内以太网的城市/城区：直接读取内嵌 `mtr-aetherytes.tsv`，判断当前 territory 是否含 `Group != 0` 的以太节点（共 20 个城市/城区 territory）；野外营地、只有主以太的聚落不会触发。
- 为避免浪费冷却：终点直线距离不足 **8 yalm** 不施放；骑乘/飞行、战斗中、切换区域中、忙碌状态（`BetweenAreas` / `Occupied`）不施放。冲刺与速行分别每 1 秒检查一次行动可用状态，冷却结束且仍在移动时自动再次使用；其他职业无法使用速行时安全忽略，不影响寻路。
- `/nxb` 新增“主城自动加速（仅 Navex 正在移动时）”设置区，两个独立开关默认开启，配置改动即时生效。日志关键字：`City speed active in territory ...`、`City speed: used Sprint/冲刺 (GeneralAction 4).`、`City speed: used Peloton/速行 (Action 7557).`。
- 覆盖所有由 NavexBridge 管理的 Navex 移动（MTR Travel、vnavmesh `Path.MoveTo`、Ariadne SimpleMove 等）；手动走路、由其他插件直接调用 Navex 且不经过本桥的移动不在监控范围。版本号升至 **1.1.0.0**，编译 0 警告 0 错误；尚待本次重载后的实机验证。

## 1.0.2 — 2026-12-27（野外往返主城城区：主城枢纽中转）

作者：**Xxqt**

- 实机日志：QST 任务 571 在西萨纳兰（140）完成战斗后要求返回乌尔达哈来生回廊（131）；旧版只检查目标区直达主以太或当前区同组城内以太，140 与 131 无交集，抛 `No normal aetheryte or same-city aethernet shard targeting territory 131 was found`，QST 停住。
- `MtrAetheryteIndex.MainNodesInGroup(group)` 反查拥有目标 AethernetGroup 的主城主以太；`TravelService.FindGatewayAethernetHubs` 在直达/当前同城路线不可用时规划一次主城枢纽中转：`Lifestream.Teleport(9,0)` → 到达乌尔达哈 130 → `AethernetTeleportById` 到 131 分站 → Navex 走最后一段。
- `CanReachCore`、`FindClosestDestinationCore`、最近 EOBJ/交互物候选统一纳入枢纽可达性；尊重 `UseAethernet=false` 与 `ExcludedAetheryteIds`。
- 目录全量检查：全部 5 个没有主以太的 territory 均有主城枢纽；140 → 131 路线离线模拟通过。编译 0 警告 0 错误，发布包 `NavexBridge-1.0.2.zip`。尚待游戏内重载回归。
- 同时记录 1.0.1 实机验证结果：自动召唤坐骑成功，Navex Hybrid 连续 Takeoff/Fly 约 26.3 秒飞行 493 yalm 到达 1.0.0 的野外目标；QST 战斗阶段连续切换怪物目标是 Questionable 的 BossMod 战斗模块，不是 NavexBridge 设置目标。

## 1.0.1 — 2026-12-27（Hybrid 自动上坐骑 / Takeoff 卡死修复）

作者：**Xxqt**

- 实机日志确认 QST 在可飞行区域停在“正在步行”：Navex 计划 `state=3 Moving`、`action=3 Takeoff` 持续 40 秒，角色位置不变；根因是 `FlightStepDriver.DriveTakeoff` 在 `FlightAllowedStatus.NotMounted` 时无限暂停，而 Navex 从不主动召唤坐骑。
- 新增 `MountService`：在 MTR Hybrid 移动前，于框架线程调用 `ActionManager.UseAction(ActionType.GeneralAction, 9)`（坐骑轮盘），最多等待 8 秒并记录每次尝试；成功后稳定 350 ms 再交给 Navex，失败则自动降级 Ground，避免无提示卡死。
- 自动上坐骑只针对 MappingTheRealm 路线（含 QST/ADT 的 Travel）；显式 Ground 或禁用坐骑/飞行的选项不受影响。
- 增补 `Navex move plan=... state/step/action/player/elapsed` 诊断日志，每 2 秒及状态/步骤变化时输出，便于区分 Navex 计划停滞与等待网格。
- 编译 0 警告 0 错误；发布包 `NavexBridge-1.0.1.zip`。实机回归：坐骑轮盘于 1882 ms 内成功召唤，Navex plan 54 从 Takeoff 转入 Fly 并到达目标。

## 1.0.0 — 2026-12-27（首次公开发布）

作者：**Xxqt**

- 主插件作者为 `Xxqt`；两个身份占位在各自原作者末尾追加 `Xxqt`（vnavmesh：`veyn, xan_0, Xxqt`；MappingTheRealm：`kawaii, Knightmore, Taurenkey, NightmareXIV, Xxqt`），安装器识别新旧作者标识以支持迁移。
- 统一版本号为 `1.0.0.0`，作为首个公开 GitHub Release：`NavexBridge-1.0.0.zip`。
- 重写并补全公开文档：项目定位、功能总览、架构、依赖与冲突、无需 Python/.NET 的安装步骤、QST/ADT 与其他消费方的使用教程、MTR 兼容细节、接口覆盖、已知限制、排错、源码构建、目录结构、鸣谢。
- 安装器兼容旧作者标识（`肥鱼` / 旧占位作者 `NavexBridge`）以迁移历史 dev 条目；新安装统一写入 `Xxqt`。
- 本版本功能与 0.2.11 相同，无行为改动；整理发布材料。

## 0.2.11 — 交互回退最低半径 2.0 → 3.0 yalm

- 实机日志：QST 的下一处目标 `<-96.147, 6.546, 21.286>` 最远可达 Navex Partial 端点为 `<-93.84, 6.62, 22.12>`，距目标 2.45 yalm（同层），超过 0.2.10 的 2.0 yalm 上限而被拒绝。
- 将交互点回退最低半径提高到 **3.0 yalm**；逐候选 Partial 日志降为 Debug。
- `TravelService.cs` 新增 `MinimumInteractionFallbackRangeInYalms = 3.0f`。

## 0.2.10 — 利用 Navex Partial 可达端点

- 交互类路线精确寻路失败（`PathStatus=Partial(3)`）后：
  - 首选 Hybrid 失败会再直接试 Ground；
  - 从 `Plan.GetInfo(...).Waypoints` 读取 Navex 计算的最远可达端点，在放宽半径内直接走过去并视为到达；
  - 否则在目标周围 GroundNearest + 16 方向 × 4 半径环采样，逐个 `Plan.Create` 探测，也接受探测得到的 Partial 端点。
- 实机：QST 首处交互目标 EOBJ 2000692 的 1.97 yalm Partial 端点被接受，连续完成两段 Travel。

## 0.2.9 — 内嵌 MTR 快照的以太节点目录（修复城内换乘）

- 实机确认 0.2.8 换乘仍失败：运行时枚举 Lumina `Aetheryte.Level` 在 `GetAethernetNodes` 抛 `InvalidOperationException` 并被 catch 成空表。
- 改为从 MTR 2.0.0.2 自带快照预导出的 `mtr-aetherytes.tsv`：197 个有效节点（107 个主以太、105 个带 AethernetGroup、15 个非零分组、67 个区域）；主以太传送候选、城内换乘选点、按 BaseId 查以太点都用它，不再运行时读 `Aetheryte/Level`。
- 实机：130（Steps of Nald）→ 131（Steps of Thal）城内换乘成功（源分站 34 → 目标分站 35），再由 Navex 走剩余段。

## 0.2.8 — 同城以太网换乘（初版）

- 目标 territory 无直达主以太时（如 Ul'dah 131），尝试走在当前城区同 AethernetGroup 分站并通过 `Lifestream.AethernetTeleportById` 换乘。
- `UseAethernet=false` 时禁用。**该初版运行时 Lumina 枚举有 bug，实际未生效，由 0.2.9 修复。**

## 0.2.7 — 交互点附近地面回退

- 修复 `PathToInteractableById` 把静态 ENPC/EOBJ 坐标直接交给 Navex，目标在柜台/道具里或离网格时只得到 Partial 并报错的问题。
- 精确目标失败后：GroundNearest + 周围环形采样、`Plan.Create` 探针、优先近点回退。初期回退半径约 2 yalm（详见 0.2.10/0.2.11）。

## 0.2.6 — 无需 Python 的统一安装器

- 使用 Windows 自带 Windows PowerShell 5.1 的 `install.cmd` / `install.ps1` / `uninstall.cmd`，不要求 Python 或 .NET SDK。
- 自动备份 `dalamudConfig.json`、复制到稳定目录、迁移旧 dev 路径、幂等登记/启用三个插件、检测运行中的游戏并拒绝修改；支持 `-DryRun`、`-Remove`、`-Force`、自定义配置副本测试。
- 在配置副本上验证了迁移、幂等、dry-run、remove 与运行中保护。

## 0.2.5 — 统一发布包

- 将主插件、两个身份占位、安装脚本和 README 打进**一个 zip**，提供一次安装/迁移入口（不再需要分别安装主插件与 `Presence-*.zip`）。
- 运行时仍为三个 DLL（NavexBridge + 两个身份占位），因为 Dalamud 每个插件只有一个 InternalName。

## 0.2.4 — MappingTheRealm 状态/版本门与 API 9 扩展

- 实机 QST 报 `MappingTheRealm is too old`：根因不是 AssemblyVersion，而是 QST `MappingTheRealmIpc.IsTooOld` 要求 `ApiVersion` **和** `IsReady` 等状态门都有响应。
- 补注册：`IsReady`、`GetMeshStatus`、`GetJumpsEnabled`、`IsMoving`、`IsPathfinding`、`IsPathingForCaller`、`GetNavigationStatus`、`GetLastRouteFailure`、`GetTravelSettings`、`StopAsync`。
- 补 API 9 扩展：`PathToNearestInteractable`、`GetObjectLocations`、`FollowObject`、`GetUnlocks`、`TravelToVesperBay`（不支持，抛 NotSupported 让 QST 回退普通路线）。
- 重写 `GetLastRouteFailure` 返回错误码/信息/路线名，`WithCode` 标注 `UnknownLocation`、`TargetNotLoaded` 等失败码。

## 0.2.3 — 身份占位插件

- 实机 QST/ADT 仍不动：它们还检查 Dalamud 已加载插件列表。QST 要求 `MappingTheRealm`、`TextAdvance`、`BossMod` 已加载；ADT 要求 `vnavmesh`。
- 新增只写日志、不注册 IPC、不寻路不移动的两个占位工程 `Presence/vnavmesh`、`Presence/MappingTheRealm`，并配 `install_presence.py`（0.2.6 起由 PowerShell 统一安装器取代）。

## 0.2.2 — 内嵌 ENPC/EOBJ 离线位置索引

- 从 MappingTheRealm 2.0.0.2 自带的 `mapping-snapshot.bin.gz` 导出 `mtr-index.tsv.gz`：54,820 BaseId / 231,736 条摆放（ENPC 165,974；EOBJ 65,762）。
- `PathToInteractableById`、零坐标 `PathToInteractable`/`PathToHousingInteractable`、`PathToEnpc`、`PathToNearestEobj` 等不再要求对象当前已加载；必要时仍回退实时对象扫描。验证 `BaseId=2003159 → territory 152 → (-202.24, 0.91, 278.834)`。

## 0.2.1 — IPC 所有权巡检

- 实机：先加载本桥再禁用原 vnavmesh/MTR 后，它们卸载清空同名 IPC 槽，`vnavmesh.Nav.IsReady` 变 IpcNotReadyError，BossMod/QST 报错。
- 每 100 ms 探测三套接口，被清空或被别的插件覆盖时立即重新注册并写日志；原提供方先开再关/先关再开都能恢复（仍推荐禁用原提供方）。

## 0.2.0 — MappingTheRealm.*（API 9）高层兼容与 Lifestream 跨区

- 三套接口同时注册：`vnavmesh.*`、`Ariadne.*` 基础、`MappingTheRealm.*` API 9。
- MTR 路线状态机由本桥规划：同区走 Navex；跨区先 Lifestream 传送到目标区主以太，再 Navex 走最后一段；实现版本/状态门与 21 个高层通道。
- 记录并修正若干 IPC 契约：`vnavmesh.Nav.Pathfind*` 必须返回 `Task<List<Vector3>>`；Navex `Plan.GetInfo` 元组、枚举值、移动模型按 Navex 源码核对。
- NavexBridge 0.1.0 仅作为内部起步版本（vnavmesh/Ariadne 基础 facade，未发布）。

---

早期内部版本（0.1.0–0.2.11）的完整开发记录与实机日志分析保留在本项目私有工作区；公开仓库从 1.0.0 起提供发行包。
