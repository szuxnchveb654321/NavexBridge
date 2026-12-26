# 更新日志 / Changelog

## 1.0.0 — 2026-12-27（首次公开发布）

作者：**Xxqt**

### 兼容层与身份

- 提供 `vnavmesh.*`、`Ariadne.*`（基础集）和 `MappingTheRealm.*`（API 9）三套兼容接口，把寻路规划与移动统一交给 **Navex**；跨区传送与城内以太网换乘交给 **Lifestream**。
- `MappingTheRealm.*` 高层兼容实现路线状态机、PathTo/PathToInteractable*/PathToEnpc/FollowObject/CanReach/FindClosestDestination、状态与版本门（含 `ApiVersion=9`、`IsReady` 等）。
- 内置两个只提供“已加载身份”的伴随占位插件（InternalName：`vnavmesh`、`MappingTheRealm`），满足 QST/ADT 等按 Dalamud 已加载插件列表进行的依赖检查；它们不提供寻路。生产环境的原版 vnavmesh / Ariadne / MappingTheRealm 应禁用或卸载。
- 主插件作者为 `Xxqt`。
- 仓库维护：源码按职责整理到 `src/NavexBridge/`（`Facades`、`Services`、`Data`、`Ipc`）与 `src/Presence/`，安装器移入 `installer/`，新增 `scripts/build-release.ps1` 一键构建并打包；运行发布 zip 的内部布局保持不变。

### 安装与中控

- 统一发布包 `NavexBridge-1.0.0.zip`：主插件、两个占位、`install.cmd` / `install.ps1` / `uninstall.cmd`、README 与 CHANGELOG。
- 安装器使用 Windows PowerShell 5.1，自动备份 Dalamud 配置、迁移旧 dev 条目、复制文件到 `%APPDATA%\XIVLauncherCN\NavexBridge\package` 并幂等登记/启用三个插件；支持 `-DryRun`、`-Remove` 等选项。
- `/nxb` 中控窗口显示 Navex/Lifestream/网格/路线/占位状态；可开关各兼容接口、调整超时容差、热重载/重建 Navex 网格、取消寻路和停止移动、分别开关主城自动冲刺与速行。
- IPC 所有权巡检：每约 100 ms 检查三套接口槽是否被原提供方清空或覆盖，自动重新注册。

### 寻路、离线数据与路线

- 内嵌 MTR 2.0.0.2 快照导出的离线目录：`mtr-index.tsv.gz`（54,820 BaseId / 231,736 条 ENPC/EOBJ 摆放）与 `mtr-aetherytes.tsv`（197 个有效以太节点，含主以太与城内分站）。
- 跨区路线：目标区有主以太时直接 `Lifestream.Teleport`；目标区无主以太时使用城内以太网；在野外/其他城区时反查拥有目标以太组的主城枢纽，先传主城再换乘（如西萨纳兰 140 → 乌尔达哈 130 → 来生回廊 131）。
- 静态交互点精确坐标不可达（`PathStatus=Partial`）时：Hybrid 失败再试 Ground；利用 Navex 的最远可达 Partial 端点，或在目标附近做环形采样和可达性探测，最低回退半径 3.0 yalm。
- 自动上坐骑：MTR Hybrid 路线可在框架线程使用坐骑轮盘（GeneralAction 9）召唤坐骑，超时或失败则降级 Ground，避免 Navex 在 `Takeoff` 无限等待。请求移动时**先上坐骑、再等待 Navex 网格/寻路就绪**；构建期间只上坐骑并原地等待，不发送任何移动指令，就绪后才开始寻路移动。
- 主城自动加速：NavexBridge 管理的 Navex 移动处于 `Moving` 时，在城市/城区步行、脱战且终点直线距离至少 8 yalm 的条件下自动使用 **冲刺**（GeneralAction 4）与 **速行 Peloton**（Action 7557，仅适用职业生效）；冷却完成后仍在移动会自动再次使用。手动走路及绕过本桥的移动不触发。
- vnavmesh 运动状态语义：`Path.MoveTo` 后 Navex 计划会短暂处于 `Planning(1)`，下一帧才变为 `Moving(3)`。本桥的 `Path.IsRunning` 现在把 `Planning` 也视为运行中，修复 GatherBuddy Reborn 等消费方在 `MoveTo` 后立即检查时误判“未在寻路”、每帧取消并重启同一条路线的问题。实机验证 GatherBuddy Reborn 7.5.0.4 能沿 Navex 移动并完成自动采集。

### 验证与已知限制

- 本版本源码编译通过（0 警告 0 错误）。实机日志已验证：IPC 接入、身份占位加载、同城换乘、Partial 交互端点、自动上坐骑后由 Navex Hybrid 飞行到达，以及 GatherBuddy Reborn 7.5.0.4 经 `vnavmesh.Path.*` 沿 Navex 移动并完成自动采集；主城枢纽中转、自动冲刺/速行已通过离线检查/编译，建议升级后在游戏内确认。
- 高层 MTR 兼容为独立近似实现，不包含原版完整代价模型、已解锁/金币、修理商、住宅地块、任务状态等；详细的接口覆盖、限制与排错见 README。
