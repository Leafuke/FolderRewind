# Minecraft 联动协议 v3 与协作设计

状态为已采纳设计的实施规范候选，真实中继与游戏验收是发布前置条件，适用于 FolderRewind、MineRewind、MineBackup 及 MineBackup-Mod 的协同升级。基线核对日期为 2026-11-25。本文中的 v3 指 Minecraft 联动应用协议。现有发行版的行为以各自发行说明为准。

## 1. 背景、证据与决策

| 项目与分支 | 调查的远端提交 | 必须处理的现状 |
|---|---|---|
| FolderRewind 1.11.x | `e3b346804416e1c3e24ef3c02b121d2f68309785` | 部分路径先广播受理、后校验并排后台；History 已有 Run、Version 和还原恢复事实。[接单入口](https://github.com/Leafuke/FolderRewind/blob/e3b346804416e1c3e24ef3c02b121d2f68309785/src/FolderRewind/Services/KnotLink/KnotLinkService.Commands.cs#L57) · [还原结果](https://github.com/Leafuke/FolderRewind/blob/e3b346804416e1c3e24ef3c02b121d2f68309785/src/FolderRewind.Core/History/Application/HistoryRestoreModels.cs#L11) |
| MineRewind 1.11.x | `ed67662e6731305d59775dc3a7a1910900bb0eb5` | 握手使用固定互操作版本，保存、退出回执缺少原任务归属；世界名与 Source 显示名可能不同。现有 150 秒窗口只约束在线世界活读。[握手](https://github.com/Leafuke/FolderRewind-Plugin-Minecraft/blob/ed67662e6731305d59775dc3a7a1910900bb0eb5/MineRewind/V3/MinecraftSavesPlugin.KnotLink.cs#L10) · [来源租约](https://github.com/Leafuke/FolderRewind-Plugin-Minecraft/blob/ed67662e6731305d59775dc3a7a1910900bb0eb5/MineRewind/V3/MinecraftSavesPlugin.RunCoordination.cs#L124) |
| MineBackup develop | `ded75b79aba227374df32ccb8223ab5da316a0fc` | GUI 与 serve 的受理和目录查询有差异；还原引擎知道回滚是否失败，热还原层可把它压成普通 failure。[serve 活跃表](https://github.com/Leafuke/MineBackup/blob/ded75b79aba227374df32ccb8223ab5da316a0fc/MineBackup/src/runtime/ProfileKnotLinkCommands.cpp#L303) · [回滚事实](https://github.com/Leafuke/MineBackup/blob/ded75b79aba227374df32ccb8223ab5da316a0fc/MineBackup/src/runtime/RestoreService.cpp#L584) |
| MineBackup-Mod main | `d24e59dded87f0dcaa0b4d6c93207befeac8c9c0` | 10 分钟从冻结自动保存起算，尚未冻结的等待可能持续；Sidecar 收到匹配的失败也可能启动脚本。[冻结看门狗](https://github.com/Leafuke/MineBackup-Mod/blob/d24e59dded87f0dcaa0b4d6c93207befeac8c9c0/Fabric/Fabric-26.1/src/main/java/com/leafuke/minebackup/runtime/AutoSaveController.java#L29) · [脚本启动](https://github.com/Leafuke/MineBackup-Mod/blob/d24e59dded87f0dcaa0b4d6c93207befeac8c9c0/Fabric/Fabric-26.1/src/main/java/com/leafuke/minebackup/dedicated/DedicatedRestoreSidecar.java#L118) |

实施接续一代本地 `bc988d7e8e968b6e49a3e608ff336833ebb8ee0d` 的占用三态与恢复改进，以及 Mod 本地 `ae50a9a0b13b010bce6275688d7bc72eb294b18e` 已移植到八目标的会话、超时和 Sidecar 校验。上述条件性故障来自源码追踪，真实游戏故障验收见第 10 节。

| 决策 | 采用的边界与原因 |
|---|---|
| D1 传输 | 复用 KnotLink TCP SDK 和中继，在独立路由使用一种 JSON 应用主版本。两代共享语义，保留各自引擎。 |
| D2 寻址 | 每个运行实例有独立应答路由，按产品、配置域和物理世界选择。单纯增加产品字段无法解决中继同键后注册覆盖。 |
| D3 完成 | 可查询的后端快照是任务事实。推送唤醒游戏，丢包后补查。短动作有单独的回执和截止时间。 |
| D4 防重 | 一个业务意图使用一个跨端操作号，软件保留受理和结果收据，引用现有引擎证据。接受少数崩溃窗口留下未知。 |
| D5 世界安全 | 区分文件结果、是否允许重开、游戏是否已打开。冻结仅覆盖需要一致性的世界活读。 |
| D6 暂缓 | 沿用同机 KnotLink 部署、本地发现、游戏命令权限与软件已有目标限制。本期不设计用户信任、配对、凭据或跨账户认证。产品和实例标记用于关联与防误投。 |
| D7 呈现 | 正常流程只呈现必要的开始和结果；异常文本告诉用户已经确认什么、可采取什么行动。普通终态不额外要求游戏确认送达。 |
| D8 维护 | 本规范是四仓的共同依据，三种语言共用协议样例。Mod 在仓内共享纯 Java 协议与会话逻辑，平台桥接按目标保留。 |

适用范围为 Java 世界的本机联动。通用 Host 插件命令、Bedrock 的离线目录操作、profile CLI IPC、外部面板的进程托管、归档格式与云协议保留各自契约。回环以外部署、抵御同机恶意进程、永久收件箱和跨进程分布式事务不在本版承诺内。

## 2. 四端职责与身份

```mermaid
flowchart LR
    G["Mod 命令 / API / 自动备份"] --> M["游戏会话与操作句柄"]
    S["专服 Sidecar"] --> K["KnotLink 查询与定向信号"]
    M <--> K
    K <--> B["MineBackup GUI 或 serve"]
    K <--> H["FolderRewind Host"]
    H <--> P["MineRewind 世界识别与协调"]
    B --> F["一代历史与还原工作区"]
    H --> C["Core / History 与事务恢复"]
```

软件对自己的任务、队列、归档与目标变更负责。MineRewind 解释 Java 世界语义，向 Host 提供已解析目标、协调租约和只读安全检查。Mod 独占游戏线程中的保存、退出和重进，并拥有用户主动切世界的事实。Sidecar 只接管指定还原的释放和重启步骤。一代 GUI 与 serve 必须经过同一受理/查询适配。二代使用现有 Config Kind 所有者和 Runtime lease；Abstractions 只传通用操作上下文/受控能力，不引入游戏类型。严格停机交接、写前世界集合和锁复核、嵌套安全快照与一次性还原延续继续生效。[Host 协调 ADR](../adr/0004-minecraft-backup-degrades-restore-fails-closed.md) · [插件边界 ADR](../adr/0002-plugin-v3-capability-boundary-and-identities.md)

| 身份 | 分配、有效期和用途 |
|---|---|
| `product`、`appVersion`、`pluginVersion` | 产品枚举 `minebackup` / `folderrewind`；版本仅用于诊断。`pluginVersion` 在已激活 MineRewind 时返回。 |
| `domainId`、`instanceId` | 软件首次在配置域生成并保存 UUID；每次进程启动另生成实例 UUID。GUI/serve 若接管同一 profile，应保持相同域。Host 用本机 Host 配置域。并存的克隆域 ID 冲突应拒绝选定并提示检查配置。 |
| `sessionId`、`bindingId` | Mod 每次实际打开一个世界生成 session UUID，已卸载后的受控还原交接可延续该 session。后端确认游戏与受管目标匹配后分配 binding UUID，作用域为本次 instance。普通退出/改选解绑；新世界不能继承旧动作。 |
| `targetRef`、`backupRef` | 后端在同一域内解释的不透明引用。前者指精确的受管操作范围，后者指该目标的特定本地版本。二代映射 Config/Source、VersionId；一代映射 profile/config、规范世界及历史记录。相同文件名被替换后须验证原记录/归档身份，歧义或失效应拒绝。 |
| `operationId`、`stepId`、`rid` | 发起方在首次提交前生成 UUID，整笔业务复用 operationId；每次世界动作由后端分配一个 stepId；每个 OpenSocket 往返可新建 rid。配置域与 operationId 联合识别收据。引擎 RunId、事务 ID 由收据映射。 |

### 发现与选择

1. 固定发现目录为 Windows `%LOCALAPPDATA%/FolderRewind/interop-v3/endpoints`，macOS `~/Library/Application Support/FolderRewind/interop-v3/endpoints`，Linux 使用 OS 账户数据库所给主目录下 `.local/state/folderrewind/interop-v3/endpoints`。共同目录按账户或 OS known folder 解析，GUI、启动器及 serve 的 HOME/XDG 环境差异不得改变发现和门禁位置。相同机器/用户下的 Java、C++、C# 使用相同约定。
2. 启用联动的后端先注册应答端，并通过其路由作有界的只读自检，核实回来的正是自己的 instanceId，再原子替换 `<instanceId>.json`。对象必含 `format:1, product, domainId, instanceId, label, protocolMajor:3`。`label` 为可展示的软件配置名，默认产品名。固定 loopback 中继、SDK appId `frmc3`、openSocketId `q.<instanceId>`、signalId `s.<instanceId>.<sessionId>`；地址不取自任意发现文件。SDK 每个应答连接只注册一个键，一个订阅连接也只能订一个键；并存时使用独立连接，不能换键挤掉旧连接。信号端的 send 成功仅为发送尝试。正常退出删除自身记录。仅在能证实该启动身份已经退出时才将其记录视为陈旧；可在详情中核对并清理。单次 HELLO 超时或畸形帧属于暂不可验证，不能据此认定只有另一个候选。已有偏好保持，首次发现可重新检测或让用户显式选一个已核验的候选。
3. 世界启动、用户诊断、后端文件变化、订阅重连时重新发现；无任务时不轮询任务。HELLO 核实描述文件与实际 endpoint、主版本、插件状态和能力。只读 `match` 对候选提交本机世界目录及环境。FolderRewind 逐项核验配置范围与当前世界的物理身份，保留有效直接来源和容器来源。路径只用于本地匹配，不进入信号、偏好或常规日志。
4. 唯一确切匹配可自动选；多个候选默认在本次世界会话首次手动备份时选择，亦可按世界固定项目。旧偏好仅作为上次使用。模组在世界外保存策略及 `product/domainId/targetRef`；离线、插件未加载、版本不匹配均给出该产品的提示，不能改投。同名候选显示配置名及能在对应软件中对照的域短号。用户选定后先订阅，再 `bind`。两者走不同连接，不能靠调用顺序证明中继已处理订阅；bind 成功及订阅重连后立即 sync 一次。绑定须重新验证 `match` 的结论；匹配过期重新选择。游戏请求恢复若将覆盖兄弟世界，应拒绝，交由用户在软件中明确选择整个来源。
   改选时先解除旧绑定并等待确认，再建立新绑定。专服重启先按原事务的域、目标和交接凭据核对实际占用的非容器世界；旧插件只能用已有的唯一占用核验。交接确认不代替新会话的备份项目选择。
5. 软件主动任务从所选世界已有绑定取得游戏 session，发出定向提示；游戏可用 `sync` 找回待处理步骤。没有有效绑定时，不发无目标的“保存所有游戏”广播，按原有离线、Prefer、Require 或热还原规则处理。用户主动退出撤销旧动作；还原所需的标题画面/Sidecar 交接保留对原操作的观察。这种受控离开不注册成另一个世界。

FolderRewind 的 Windows MSIX 对 `LocalAppData\FolderRewind\interop-v3` 声明目录级虚拟化排除。包的 `MaxVersionTested` 使用 `10.0.26100.0`。同样的声明在 `10.0.19041.0` 的包兼容配置下可能继续把首装写入重定向到私有目录。主程序分别验证实际 `guards` 与 `endpoints`，并迁移可验证的旧包私有保护记录。只要共享 `guards` 可用，登记失败仍允许按适用的备份一致性规则读取存档。

## 3. 线协议

### 编码、相关性与上限

每个 SDK 应用载荷为一个 UTF-8 JSON 对象，无 BOM。写端必须把 JSON 中的字面 `&` 编码为 `\u0026`（其他标准 JSON 转义均可）。SDK 外层路由分隔符保留 `&*&`。官方 3.2 中继在第二个分隔符处截断，若仅对字符串做普通 JSON 序列化，备注或世界名可能被截断。所有三个方向均适用。`offline` 是中继返回的观测，不能解码为业务失败。[查询切分](https://github.com/KnotLink-Protocol/KnotLinkService/blob/81d5d7437b9f480ca3f857e0b8fa1e558708c58d/opensocketservice.cpp#L6) · [信号切分](https://github.com/KnotLink-Protocol/KnotLinkService/blob/81d5d7437b9f480ca3f857e0b8fa1e558708c58d/signalservice.cpp#L6)

以下为 v3 互操作约束。每个请求和应答（含信封）限 256 KiB，每条信号限 4 KiB，JSON 深度最多 16。UUID 采用小写带连字符的标准文本。`rev` 是 1 至 `2^53−1` 的整数；时间字段为 UTC RFC 3339 字符串，剩余时长为非负整毫秒。本地安全截止用单调钟。字段名/枚举区分大小写，拒绝重复键、错类型、非法 UTF-8、非有限数及命令的不支持参数。字段不存在即未提供；除明确定义外不接受 null。接收端可忽略新增的展示字段；遇未知状态、控制动作、结果或许可应停止执行相关副作用并报告协议问题。每页至多 100 条，超出单帧预算提前分下一页。业务响应不能直接转发异常正文。

| 消息 | 必需信封与语义 |
|---|---|
| 查询请求 | `{v:3, type, rid, instanceId, body}`。instanceId 为预期应答进程；发现后的每笔请求都检验。 |
| 正常应答 | `{v:3, type:"reply", rid, instanceId, ok:true, body}`。必须核对 rid、应答端和所请求的业务对象。提交成功始终返回该操作的当前快照，可能已结束。 |
| 拒绝/错误 | `{v:3, type:"reply", rid, instanceId, ok:false, error:{code,…}}`。可选 `supportedMajor`、`product`、`field` 为类型明确的定位字段。只有确认尚未受理或输入冲突时，才可将本次提交显示为拒绝。无有效应答属于未确认。 |
| 定向信号 | `{v:3,type:"changed",instanceId,sessionId,operationId,rev}`。只表示状态可能变化，可合并、重复或丢失。收到后调用 `get` 确认；信号本身不授权世界动作。 |

### 请求与字段字典

专服交接有一个可选的绑定字段。新 JVM 已实际打开原世界，且保存的交接记录、域和目标一致时，可在 `bind.body.handoffId` 回送原 UUID。后端须核实原任务持久的 `scriptStarted`、同一交接、当前占用及还原后目录对象身份，在交接锁内确认原 guard 已由合法继任者接管，才在 bind 应答回显 `handoffId`。bind 先于 Sidecar 回执到达时可以正常绑定但不回显；游戏保留记录并有限退避补查。仅传一个同名世界或收到普通 bind 成功不能清除恢复门禁。

以下字段位于 `body`。`[]` 表示数组，`?` 表示可省略。资源引用均来自当前后端。只读请求允许原意重试。

| type | 请求 | 成功响应 |
|---|---|---|
| `hello` | `{}` | `{product,domainId,appVersion,protocolMajor:3,pluginState,pluginVersion?,minecraftInterop,capabilities[],admissionRef,admissionTtlMs}`。pluginState 为 `active/missing/disabled/unavailable/notApplicable`。minecraftInterop 为 `ready/unavailable/upgradePlugin`，按真实联动适配能力填写。Plugin API 可以激活的旧插件也可能要升级。错误主版本只许读兼容提示。 |
| `match` | `{sessionId,worldRoot,environment}`，environment 为 `integrated/dedicated` | `{targets:[{targetRef,label,scope}]}`，scope 为 `world/container`。FolderRewind 的 label 含项目和来源名，另可提供 projectLabel。旧版标签可用只读 catalog 核实。FolderRewind 按已知世界根验证直接来源和父来源，跳过与该世界无关或无法访问的来源。世界根无法验证时返回 `target_unverified`。无匹配可返回空数组。MineBackup 检出归档目录冲突时返回 `storage_conflict`。 |
| `bind` / `leave` | bind 为 `{sessionId,targetRef,worldRoot,environment,folderCopy?}`。仅当 hello 的 capabilities 含 `folderCopy` 且客户端支持副本回执时传 `folderCopy:true`；leave 为 `{sessionId,bindingId}` | bind 返回 `{bindingId,targetRef,admissionRef,admissionTtlMs}`，同一实例/会话/目标重复绑定返回已有值；leave 返回 `{}`，重复无害，已受理任务仍归后端。 |
| `catalog` | `{view,configRef?,targetRef?,backupRef?,cursor?,limit?}` | 目录/单项格式见下。读列表不占写操作槽。 |
| `submit` | `{operationId,admissionRef,sessionId,bindingId?,kind,targetRef,options}` | `Snapshot`。kind 为 `backup/restore/setImportance/backupAll`。前三者作用于精确目标；backupAll 的 targetRef 为用户显式选出的配置引用。 |
| `get` | `{operationId,sessionId?}` | `Snapshot`（包括当下有效步骤）。允许在绑定释放或后端重启后对相同域读取。找不到收据返回 `result_unknown`。 |
| `sync` | `{sessionId,bindingId}` | `{operations:[{operationId,rev}]}`，列出此会话仍有待办/正在执行的相关操作。Mod 对自己的未决 ID 同时执行 get，不能以缺席推断完成。 |
| `step` | `{operationId,sessionId,stepId,verb,outcome?,handoffId?,continuous?}`。verb 为 `claim/ack`，仅 ack 带 outcome | claim 返回 `{stepId,kind,remainingMs}`，ack 返回更新后的 Snapshot。均校验当前实例、步骤所有权、世界和阶段。重复相同回执返回已有决定，冲突回执返回 `step_conflict`。 |

`capabilities` 是字符串集合，基线包含 `backup` 与 `catalog` 的后端才可提供世界备份；`hotBackup,restoreIntegrated,restoreSidecar,protect,importance,backupAll,selectedRegions,restorePreservePaths,preservePlayerData,backupOverrides,partialCleanConfirm` 仅在实现支持时声明。两代可声明不同组合。插件重载使旧绑定与缓存失效。已受理操作仅在原所有者及证据仍有效时用保留的 lease 收尾；原租约失效则按失去协调进入降级、失败或恢复。握手成功不足以证明某一存档可以还原。

`catalog` 各 view 的返回值如下。集合统一为 `{items:[],nextCursor?}`。游标绑定查询和域，过期返回 `cursor_expired`，调用方从首项重查。

| view | 参数 | 条目或单项返回 |
|---|---|---|
| `configs / targets` | targets 需要 configRef | `{configRef,label}` / `{targetRef,label,scope}`。显示名、文件系统路径和列表序号不能代替写入引用。 |
| `backups / latest` | targetRef | 条目 `{backupRef,label,createdAt?,comment?,completeness,local,important?}`。completeness 为 `complete/partial/unknown`。latest 返回同形单项，使用产品既有规则选取，歧义拒绝。 |
| `importance / config / status` | importance 需要 targetRef、backupRef；config 需要 configRef | `{backupRef,important}` / `{configRef,label}` 加可选只读描述 / `{accepting,activeOperations}`。状态总数不决定个别任务状态。 |

`comment` 是历史中的原始注释，允许为空字符串。旧后端或超出单帧预算的注释可以省略此字段。悬停及确认可用 `label` 显示完整归档名或版本名。还原使用 `backupRef`，实际可还原性由后端预检确定。

游戏的“还原最新”先取 `latest` 的精确引用，确认及倒计时指向同一份备份。显式目标命令复用 submit。若没有当前世界绑定或 targetRef 与当前绑定不同，须系用户在有权限的目标命令中显式选定，`options.explicitTarget=true`。显式目标/backupAll 可在调用者自身世界未被管理时省略 bindingId，但须已选择并核实后端，持有其有效受理窗口，使用该域目录确认的目标引用；不得据此向无绑定的游戏发动作。普通当前世界提交必须提供 bindingId。软件按自身目标验证/占用策略执行，必要动作只投递到真实目标的游戏会话。普通当前世界 API 和自动化不能设置该标志。专服显式 target restore 沿用禁用边界。

| kind | options 及约束 |
|---|---|
| `backup`、`backupAll` | 可选 `comment` 字符串、`protect` 布尔（仅单世界）、`mode:"full"或"smart"`。声明 backupOverrides 可接收 `compression:{method,level},blacklist:[string],whitelist:[string]`；method 使用 `LZMA2/Deflate/BZip2/zstd`，级别依实际算法校验。selectedRegions 允许 `scope:{kind:"selectedRegions",dimensions:[string],areas:[[x1,z1,x2,z2]]}` 或 `{kind:"full"}`，坐标整数、维度名规范化。未指定继承产品配置，数组合并按现有一次性规则。部分范围与保护备份互斥；一代 smart 映射本地 incremental 策略。 |
| `restore` | 必需 `backupRef`，可选 `mode:"clean"或"overwrite", preservePlayerData:bool, preservePaths:[string], whitelist:[string], confirmPartialClean:bool`。强保留、白名单与玩家数据沿用各自既有语义；危险组合、能力缺失或无法证明同一目标时拒绝。省略 mode 按产品/备份规则计算，在受理快照中给出 effectiveMode。 |
| `setImportance` | 必需 `backupRef,important:bool`；只有精确匹配并持久化后完成。只读 importance 不走 submit。 |

v3 公开的写操作限上表。Mod 的按世界定时器通过普通 backup 提交，每次独立 operationId。Host 自己的计划、一次全项目备份和一代系统调度由各自所有者运行。通用 Host v2 命令/扩展需另做弃用评估，不把远程定时器、引擎内部信号或全部第三方插件命令塞进游戏协议。

## 4. 任务收据、快照和重试

一次写意图对应一个 operationId。Mod 在首次发送前，将域、原实例、操作号、目标和操作类型写入世界外的未决记录。后端以 `(domainId,operationId)` 唯一受理。收据只保存复核和取回结果所需的信息；已有 History、还原工作区和恢复日志仍是业务事实来源。

1. 解码并检查字段类型。鉴别预期实例后，先查同域同 ID 收据：同一逻辑意图返回已有快照；同号改动 kind、目标、发起 session 或参数返回 `request_conflict`。比较解码后的类型化输入；对象键序无关，数组按定义保序，省略与显式默认值须按该字段的继承语义比较。重试不重新求“最新”、不重新解释显示名。仅对新键执行动态权限、绑定、目标、能力和容量校验，固定意图指纹、确切引用、有效模式和一次性设置。
2. 在上述检查与派发之间，用单一事务或文件域级互斥再次查同键，原子检查容量、预留槽位并持久预约，竞争提交至多一个成为执行者。收据可重读、持久化成功才可入队、执行或回受理；有记录的提交即使回复丢失，get 也必须可见。先前已受理的重复请求优先回原决定。首次受理必须出示该实例在 hello 或 bind 中给出的 admissionRef。它是可复用的不透明受理窗口引用，由软件按单调钟计期，自签发起最多 120,000 ms，随进程重启失效。admissionTtlMs 返回窗口剩余毫秒。客户端在首次发送前若窗口不足，先 hello 取得新窗口并固定入原意图。首次发送之后不得为原意图更换窗口。防重覆盖保留原操作号与原窗口的所有重传。收据清理后无法识别违规客户端给旧 UUID 换了新窗口，调用方禁止这样重放。软件保留所有未过期引用或等效的单调计时槽；不依赖客户端日期、签名或秘密。查已有记录与收尾均不要求旧窗口有效。旧实例地址的提交不能迁至新实例重发。
3. “已替换但未证实持久”的写入结果禁止派工及肯定应答，重启对账时不能补跑。持久收据写入 profile 的持久 state 目录；Linux 易失的 XDG_RUNTIME_DIR 不用于持久收据和恢复门禁。对可能变更世界的还原，即使引擎无法证明最后结果，首次可能写入前也必须持久登记原物理目标、作用范围和独立恢复门禁，失败不得写入。用收据关联实际 Run/事务/归档标识，在第一个可能改变目标或提交产物的步骤前建立可持久验证的关联；若旧引擎无法在该点提供证明，显式保留未知窗口。预约成功后排队取消须由队列所有者收尾，即使业务委托从未运行。受理后无法调度且能证明尚未执行，写入有明确原因的失败/取消；进程崩溃时绝不根据“委托可能没跑”重排。
4. 本地提交或回滚有权威结论后持久化结果，再发变更提示。保护备份须完成验证及 pin 持久化，同时返回实际版本和 created/reused。云上传、保留清理、投递或重进发生在本地提交之后；它们的失败或取消可追加后续告警，不可把已提交改为业务失败。无变更也是可查结果。
5. 软件重启后以相同 domainId、新 instanceId 对账，按已关联的 Run/事务读取证据；有证据才推进。未能查明的记录标记为 unresolved 并保留目标恢复门禁。Mod 独立发现同域新实例，只读 get；普通新游戏会话不能消费旧动作。get/sync 不执行恢复写盘；即使恢复请求来自同一配置的另一 Source，实际回放仍须按旧事务记录的物理目标、目录身份与有效边界重新准入。普通旧 journal 没有 stoppedSource 或新关联证据时，不能借新请求的门禁推定可写。无法复原证据时交由恢复流程处理。受控标题页/Sidecar 只有在保留原 operation/session/目标且能重新核实所有权时才可接续。脚本可能已经启动时，恢复程序不得自动再启动。
6. 至少保留已结束收据 **24 小时**，从业务和必要步骤均已落定开始。一世界每分钟一次可达 1,440 笔/天。建议起始预算每域 16,384 个活跃及近期终态槽，按部署负载校准并为每个已受理项预留终态空间；先清理超过保证期的终态，未到期且存储满时拒绝新写 `busy`，查询和回执继续服务。活跃项和未消除的恢复门禁不按 TTL 回收。久悬的未决任务可退出内存队列，收据和目标阻止条件独立保存；管理员依据引擎证据处理。删除过期项后统一答 `result_unknown`，无需为区分“未见/已过期”永久存墓碑。
7. 同实例、原绑定有效、首次提交仍在两分钟窗内、已确认为 v3 端点（去重是必需语义）时，普通备份在 ACK 未到后先 get，仍无记录可按原 ID 和原输入最多补交一次。还原、保护备份、批量任务和设置重要标记在确认不明时默认只查。恢复副作用不通过换 UUID 重试；恢复/确定旧作业不会继续后，由用户产生新的意图。同步响应、通知、查询可任意乱序，迟到应答不能反转终态。无需 Exactly-once 消息队列。

### Snapshot

必需字段为 `operationId,kind,targetRef,rev,state`。state 为 `queued/running/unresolved/finished`。可选 `phase` 为 `preflight/waitingGame/reading/processing/committing/recovering/postAction`，只在有证据时报告；`lastProgressAt` 表示引擎观察到的实质进展。活跃连接、重复查询和相同百分比均不能更新进展时间。`effectiveMode` 为 restore 的 `clean/overwrite`。`warningCodes` 为机器码数组；展示代码不依赖对方的语言。

| 字段 | 约束 |
|---|---|
| `result` | finished 必含。`outcome` 为 `succeeded/failed/cancelled`，失败须带 `code`。backup 成功含 `effect:created/unchanged/reused/copied`，创建和保护复用均带精确 `backupRef`，保护成功另需 `important:true`。setImportance 成功含精确 `backupRef,important`。restore 包含实际 `backupRef`。副本更新的 `copied` 无 backupRef，`updatedFiles` 为实际更新文件数。存在未完成项时返回 failed 并保留已更新数。副本项目不支持 protect、restore、setImportance 及版本查询。backupAll 返回 `counts:{created,unchanged,failed,cancelled}`，副本项目另列本轮成功更新的来源数 `updated` 和带来源引用的失败摘要，不把单源成功当父任务成功。 |
| `disk` / `recoveryPending` | restore 从受理起必含。disk 为 `untouched/committed/rolledBack/unknown`，表示有证据的文件结果；无法说明写入状态时使用 unknown。recoveryPending 为布尔。即使已证实 committed，恢复/检出收尾仍可能未完成。 |
| `reopen` | restore 必含，`blocked/eligible/notRequested`。eligible 是当前可请求一次重开的条件；执行前必须成功 claim 当前 open 步骤。失败、取消、超时和一份旧快照均不授予打开权。 |
| `step` | 有相关游戏动作时包含 `{stepId,kind,sessionId,targetRef,status,remainingMs,releasesStepId?}`，kind 为 `saveAndFreeze/thaw/saveAndExit/open`，status 为 `pending/claimed`。thaw 必须提供 releasesStepId 指向原冻结步骤。每个 operation/session 只投影一个待办，批次动作按会话顺序派发；同一物理世界同时仅一个待办。get 若涉及批次多方，调用方提供 `sessionId`，只投影分配给该会话的当前步骤。 |
| `followUp` | restore 的游戏后续事实为 `waiting/opened/scriptStarted/openFailed/abandoned/unconfirmed`；scriptStarted 仅说明创建了脚本进程。文件结果确认后不等待此字段才答 get。 |

```mermaid
stateDiagram-v2
    [*] --> queued: 收据已持久化
    queued --> running: 实际开始
    queued --> finished: 证实未执行且已取消或失败
    queued --> unresolved: 所有者中断且证据不足
    running --> finished: 已有业务结果
    running --> unresolved: 无法确定或需要恢复
    unresolved --> finished: 原始事务给出证据
    finished --> [*]
```

unresolved 可携带已知的 disk。消费者的“暂时失联/结束前台等待”只改变观察状态，不得替后端写入 unresolved 或 finished。业务 finished 后，后端仍可通过新修订更新 followUp、必要动作及告警，不改原 result。rev 在同一 instance、同一 operation 内随可见事实单调增加，相同修订不得载有矛盾事实；一次查询或进度采样无需逐次落盘。实例改变后先核实域、重新 get 作为基准，忽略旧实例所有推送。已有的持久业务终态跨实例不可反转。每任务至多一个进行中的 get，合并更高修订的唤醒。玩家反馈按语义事件（开始、业务终态、需要处理的后续问题）去重，不能按每个新 rev 重新播放或弹窗。

## 5. 游戏动作、世界停机与重开

`changed` 只唤醒接收端。游戏在有效操作、相同世界和会话下查询待办，执行前 claim；软件在同一准入区复核目标、截止、步骤和所有者。重复 claim 对同一执行者返回原步骤和剩余时间；游戏用 `(operationId,stepId)` 锁定本地唯一执行者，已完成只重发原 ack。已过期、被替换或属于其他 session 的动作不可执行。未决保存、退出和重开须在对应游戏线程入口再次校验所捕获的 session/generation。从客户端发出 claim 的单调时间起保守计算 remainingMs；到达应答、排入游戏线程、即将执行时若已到期，必须作废。禁止通过重复 claim 延长时间。

| 步骤 | 游戏责任与允许的 ack.outcome | 软件判断 |
|---|---|---|
| `saveAndFreeze` | 按原逻辑在游戏线程 flush，记住由本步骤实际冻结的维度。`frozen/failed/abandoned` | 仅匹配 frozen 且窗口尚有效才授予一致性活读；同任务重读不刷新窗口。 |
| `thaw` | 恢复本步骤所属冻结改动。已按看门狗恢复的同一冻结可回 `thawed`，另可回 `failed/abandoned`。thawed 必带布尔 continuous，仅在该冻结持续至请求解冻且无任何本地撤销时为 true；看门狗到期、换代或提前解冻后为 false。旧解冻不能碰新冻结。 | 最后一次活读或输入封存后尽早发出，丢失可查/重发。彻底中断也由本地看门狗恢复保存。 |
| `saveAndExit` | 集成服保存、退出并确认释放；专服预检、持久交接、Sidecar 准备就绪后才停父 JVM。`released/failed/abandoned`。Sidecar 只在父进程退出和稳定世界释放探测后回 released。 | 收到 released 后仍独立验证世界身份与真实占用，延续至多一次；写前再次验证，到期或结果未知时禁止开始目标变更。 |
| `open` | 确认用户仍愿意进入原世界且当前未选择其他世界。集成服返回 `opened/failed/abandoned`；Sidecar 返回 `scriptStarted/failed/abandoned`。先记录“可能已经启动”再产生跨进程副作用；记录丢失或崩溃时不重放。 | 先证实目标未变、恢复已结束、没有竞争写入，再授予短时启动权。重进失败不改变文件结果。 |

**动作所有权。** 后端在发布请求后登记可读待办，直到完成或显式过期；唤醒丢失时有限重发同一 stepId。游戏在本地记录 claim 的实际执行阶段及回执，尚未成功发回可重发；软件重复收到同一 ack 时不得再次调用 mutation continuation。若 ack 到达时步骤已经过期，记录诊断并拒绝推进；软件不得把迟到的 released 欠账留给下一笔还原。专服交接明确转移同一 operation/session/step 的执行权，交接记录使用 operationId、sessionId、stepId 和 handoffId（本次交接 UUID）作条件比较；ready、接管、结案与删除均核实同一所有者和代次。新 JVM 不得按固定等待时间清掉仍活跃的旧 Sidecar 记录。线上专服 saveAndExit 的 released 回执附 handoffId，后续 open 的 claim/ack 须携带相同 handoffId；无匹配 ID 的同名事件不生效。父 JVM 在 Sidecar ready 后持久提交本次所有权转移，父进程消失本身不能授权 Sidecar。跨进程在同一交接锁下比较 owner/handoffId 并持久原子地从“未启动”改为“可能已启动”，仅赢得转换者能启动一次脚本。普通文件替换而无条件比较不够。父进程不再提交竞争回执，Sidecar 继承原身份和收据引用，不产生新还原任务。

**活读与解冻。** 二代继续采用从发出保存请求前开始的 150 秒活读窗口和已有 Prefer/Require 规则。v3 游戏端冻结自实际冻结起设 180 秒单调钟硬上限，仅短暂断连不提前解冻；硬上限、世界停止等本地强制清理须记为冻结连续性已失，不能用历史 frozen 回执覆盖；软件端不得按晚到的 ACK 或心跳续租。协调在读取中失效时停止宣称一致性；能降级的普通备份须带持久警告，Require/保护备份不接受不满足证据的输出。凡把游戏冻结作为一致性依据，最后一次活读结束时通过同一冻结步骤的 thaw/continuous 回执或等价的本地可信封存证据确认读取期间保护有效，之后才接纳该输入。证据不够时 Prefer 带持久告警，Require/保护拒绝该输出；已取得有效封存证据后再断线不推翻提交。保护备份可能在压缩进程结束后重新比对源，提前解冻必须以该模式最后一次真正读取世界为准。已封存后慢压缩、校验离线副本、写 History 和云后处理可以继续。Mod 消失与输入仍在活读的交界，继续采用各引擎现有的保守观测，不凭在线心跳声称世界保持不变。

**重开准入。** 预检失败且证实世界未改，或完整回滚且已验证原世界可用，可为原受控交接给出 eligible；数据提交并完成必要恢复也可给出。仅有 `failed/cancelled`、锁状态未知、待恢复或提交后仍需恢复，一律 blocked。外层 Host 的严格停机交接持有原租约时不得发出会与租约冲突的 open。普通热还原、严格停机作业和外部面板需要各自真实的释放证据。

**联动不可用时的桌面备份。** 主程序独立验证世界读保护。在普通桌面备份中，若游戏保存步骤可以确定尚未发布，主程序可通过进程内 `ICorrelatedOperationSteps` 返回空 stepId 和 `unavailable`。普通版本历史允许带提示读取磁盘。允许降级的文件夹副本也可在原目标发布，先封存并复核运行世界的文件内容、身份及目录清单，记录独立的未协调基线。磁盘读取可能包含不同保存时刻的数据。已发布的冻结、未知释放、明确要求一致性的备份和远程副本继续核实各自要求的证据。该进程内结果无需新增 KnotLink 帧字段。

open 的 claim 同时取得后端对该目标的写入排斥，使从获准到实际打开之间不会插入另一笔受管写入；跨重启保留“许可可能已经消费”的收据。受理另一笔覆盖同一目标的写操作时，必须先走相同世界的占用/恢复门禁。双产品各管各的配置域时，绑定只能选出本次联动所有者，不能充当跨产品文件锁。对同一物理目标的协作写入，采用可由两个后端共同遵守的本机目标排斥，或已有可验证的等价存储保护；不能排除竞争的路径停在 blocked，不能声称已允许自动重开。只在联动所涉及的目标/交接区实施，不建立全局事务协调器。脚本启动、CLAIM 超时和旧所有者消失均不足以证明世界已打开或一定不会再打开；未完成的交接需用世界占用、新进程绑定或明确的放弃证据对账。临时动作令牌超时只撤销尚未执行的许可，不得单凭它解除待恢复的磁盘状态。

用户已切换世界、取消自动重进或手动进入原世界时，原 UI 意图失效；已经打开的不再打开第二次。标题页对受控世界保留未决保护提示，游戏/启动器可拦截的手动打开入口在实际打开前也必须经过当前交接门禁，在 blocked/unknown 时阻止并说明原因。无原控制上下文时只恢复观察。手工启动另一 JVM、主机面板立即重启、非协作的第三方写入超出 Mod 的控制；不能证明安全的专服部署不得启用自动重启流程。

### 目标交叠与崩溃回放的共同门禁

跨语言登记文件为 `<operationId>.json`，公共字段为 `format:1, operationId, domainId, product, roots:[…], access?`。roots 是可在该机器重新解析的绝对物理目录数组；在 Windows 上对 DOS 路径、扩展路径及 junction 的实际祖先按同一物理位置比较。access 缺省为写，显式 `read` 允许与其他读取并存。受控手开客户端的 product 为 `minebackup-mod`。各产品的进程所有者证明由其创建方解释，其他产品只能尊重占用，不能根据 PID 或时间删除它。脚本交接需在签发重开许可前保存写入完成后的目录对象身份。

配置域锁解决同一后端的任务竞争。对实际目标另以路径位置、已存在的目录/父目录身份与有效范围判交叠，必须覆盖别名、父子目录和目录换位。范围不能证明互不相交时按交叠处理。v3 参与者使用同一用户持久 state 下的小型目标占用记录，或能被全部参与者同时遵守的等价锁。最小实现用一个短时跨进程文件锁串行执行“比较交叠并登记/撤销”，耗时备份和文件操作不持这个短锁。记录包含 product/domainId、operationId、目标位置和物理证据、阶段以及交接代次；所有者按条件更新/删除，不通过 PID 消失或超时自动清理不确定写入。严禁把本机门禁写进存档或当成用户认证。

共同目录为 Windows/macOS 上第 2 节目录的同级 `guards`，Linux 为同一个 OS 账户主目录下 `.local/state/folderrewind/interop-v3/guards`，忽略进程自己的 XDG_STATE_HOME。对规范覆盖的受管世界，GUI、serve、CLI、自动或恢复入口对交叠范围的写入以及自动重开的许可均经过此准入，原有引擎事务/文件锁继续负责业务安全。活读在等待/发生冲突时遵守引擎原有一致性策略；跨产品存在未决写入时禁止把受影响读取声称为一致输入。重入安全快照借用父操作权，子备份不完成父还原。恢复者使用原目标登记，不能清除他人的交接。在切换配置、软件退出或收据过期后，仍可能被写入的目标继续保持门禁；运营者通过可验证的恢复或交接结果解除。跨平台实现至少约定相同锁文件及字节范围：`guards/admission.lock` 的第 0 字节、长度 1，Windows 用互斥字节范围锁，POSIX 用 fcntl 进程间写锁，进程内另行串行。每笔记录在同一锁下持久原子替换，进入副作用前确认写入可恢复。无法获得所有参与者共同遵守的保护时，拒绝该目标的冲突写/无人值守重开，说明需要先停用竞争入口。

严格 Handoff 还要求受支持的固定 NTFS、已有普通 session.lock、可验证环境、有效范围与持有租约的后端操作兼容；一代目录换位后旧目录中的锁不代表新目标。普通恢复不能冒充严格模式。现存普通 Host journal 的回放以及一代可能变更但缺少持久恢复结论的路径，都是实施门槛。每笔回放重新验证同一目的地并取得写入排斥；原物理身份被允许的交换替换时，只接受原事务记载并可核验的后继身份，否则停在恢复待办。一代没有等价证据时保留 unresolved，不能靠最近归档或遗留 staging 名称清除保护。[Host 回放入口](../../src/FolderRewind.Core/History/Application/HistoryRestoreTransactionJournal.cs) · [还原服务调用顺序](../../src/FolderRewind/Services/History/NativeHistoryApplicationService.cs)

## 6. 时钟、资源与游戏生命周期

以下时间是默认实现策略，除 24 小时防重保证、受理有效窗和冻结硬上限等互操作约束外，无需做成用户配置。

| 条件 | 建议预算及到期行为 |
|---|---|
| 连接、读取单次应答 | 各 5 秒；后台线程执行。查询失败只更新通道观测。初始发现或断线重连按 1、2、4、8、16、30 秒封顶退避，每实例合并并加少量抖动。 |
| 任务运行且通道健康 | 推送立即唤醒；任务持有者约每 60 秒补查一次，单任务一笔在途。收到更高修订、ACK 未到、订阅重连立即查。若预期待执行短动作或仅查询通，约 2 秒补查，或在无法及时协调时停止启动热操作。 |
| 游戏动作 | 默认等待 claim 5 秒；软件在约第 1、3 秒可重发同一步骤的 changed。get/sync/step 的快路径用单调时间把连接、读取和线程切换都计入剩余动作窗，超过窗口即按原安全规则退出。已 claim 的 flush/有序退出另给完成预算（初值 30 秒；其后的文件释放探测分别计时）。软件原有更严格的安全截止优先。允许游戏与软件独立失败，禁止迟到 released 开始写盘。open 的启动许可建议 5 秒，重进结果观察约 30 秒；启动许可不能延长成永久重开权。 |
| 停机交接与长任务 | Sidecar 的父进程/释放探测、工作预算和游戏 tick 的本地保护是不同的计时器。1 小时专服观察预算到期，保存未决指针并保持停机，不能自动重启或重提还原。后续只读核实。 |
| 失联或无进展 | 持续约 2 分钟不能联系权威端时只提示一次，解除前台等待并保留可查询记录。恢复联系后继续取原任务。可联系但长时间无实质进展时展示阶段、上次进展和在软件中查看的方法；不能因计时结束把业务标失败。 |
| 取消和释放 | 倒计时结束前可按本地句柄取消。提交后 v3 不提供一个普适的远程取消写接口；在所属软件已有取消能力处请求，待引擎给出实际结果。“停止等待”仅停止呈现。世代切换撤销旧执行意图、取消计时器，按冻结和租约规则清理句柄及订阅，未决磁盘门禁单独保留。 |

队列和线程必须有界。查询与游戏动作回执走独立快速分派，慢目录扫描、归档预检和工作线程不堵接收循环；不得在主游戏/UI 线程等待网络、子进程或释放探测。控制面不在持有引擎状态锁时等待需要同一锁的回执。Mod 的现有 4 工作线程/64 队列可作起点，预留动作回执容量；同目标的补全查询合并，过期结果直接丢弃。World 或 Plugin 失效时释放租约与连接，普通退世界后停止无用订阅，受控退世界期间仅保留该操作需要的通道。日志与诊断的输入有界，不落盘逐 tick 进度。

## 7. 时序与故障处理

```mermaid
sequenceDiagram
    participant G as 游戏
    participant A as 所选软件
    participant E as 备份引擎
    G->>A: submit(操作号,目标)
    A->>A: 原子预约并持久化收据
    A-->>G: queued 或更新的快照
    A-->>G: changed(保存待办)
    G->>A: get / claim
    G->>G: 保存并冻结
    G->>A: ack(frozen)
    A->>E: 获取一致输入
    E-->>A: 此世界最后一次活读结束
    A-->>G: changed(解冻待办)
    G->>A: get / claim / ack(thawed)
    E-->>A: 本地归档及历史提交
    A-->>G: changed(新修订)
    G->>A: get(原操作号)
    A-->>G: 完成及确切结果
```

```mermaid
sequenceDiagram
    participant G as 集成服或 Sidecar
    participant A as 软件
    participant E as 还原引擎
    A->>E: 固定版本并预检
    A-->>G: 保存退出待办
    G->>A: claim 并在真实释放后 ack
    A->>E: 校验占用、安全快照、写前复核、一次变更
    E-->>A: 文件结果、恢复状态
    alt 已证明允许打开且用户仍在等待
        A-->>G: open 待办
        G->>A: claim 当前许可
        G->>G: 打开世界或一次启动脚本
        G->>A: ack(opened 或 scriptStarted)
    else 仍需恢复或证据不足
        A-->>G: blocked，保持停机
    end
```

| 场景 | 端到端处理与用户结果 |
|---|---|
| 正常备份 | 游戏发一笔提交，软件先预约后受理；在线世界按需保存，结束活读即解冻；提交 History 后观察一次终态。自动提醒仅提醒，实际按世界自动备份每次用新操作号。 |
| 超过十分钟的备份 | 封存后可继续慢压缩；游戏正常保存，后台补查。仍在活读而窗口到期则按原策略拒绝或降级，保护备份不能降级成成功。 |
| 已接单但 ACK 丢失 | 游戏用原 ID 查。如果尚未能确认，普通备份仅在第 4 节的原窗内有限补交，后端竞争命中同一收据；还原不补交。 |
| 终态或解冻指令丢失 | 快照保留决议；get/重连补回，解冻另有本地看门狗。不可从解冻推断备份已成功，也不因重复信号重复通知。 |
| 执行中连接断开/恢复 | 两条角色分别恢复；重新识别实例、绑定或接续原受控交接，sync 已知会话并 get 自己已发出的操作。尚在读世界且失去保证时记录一致性变化。 |
| 后端崩溃/重启 | 改用同一域的新 instance，旧帧无效；从本地收据和引擎事实重建。无法证实则提示结果待确认/需恢复，旧键只能查。 |
| 主动离开、换世界、新 JVM | 撤销旧世界执行者和自动重进意图；新世界不能解冻、退出或打开旧世界。游戏外的指针用于查询。正常离开不取消后端已受理任务。 |
| 重复、迟到、乱序 | 同键同意图只返回已有作业；同键异义拒绝。实例、步骤或修订不符不驱动游戏。业务结果稳定，后续问题独立显示。 |
| 两代/多 profile、多游戏 | 各自独立路由与域；物理世界匹配后选定。另一代退出、先启动或恢复都不能改变绑定；同一个世界的不同写入口仍遵守目标门禁。 |
| 正常还原与回到游戏 | 确认精确备份；退出、独立释放证据、目标变更、可重开许可、成功打开分别记录。若用户手动改选，只提供已有结果。 |
| 还原断线、回滚失败、脚本状态未知 | 无权威许可保持停机；重连只查，完整回滚且已确认安全时可返回原世界。脚本可能已启动不得重发。已提交但未能重进时仅处理重进问题。 |
| 部分升级/端口异常 | 对错误帧、旧主版本、无应答者、缺插件分别诊断。仅使用确认无副作用的旧版探测，不发送旧写命令。旧 Mod 无法显示新提示时由软件与发布页提示。 |

## 8. 用户提示与跨仓库诊断

玩家提示只说有证据的事实，每条有需要时给一个当场可做的动作。使用实际产品显示名和世界名；默认省略 UUID、绝对路径、协议术语和异常栈。明确“还可正常玩”“请暂时保持世界关闭”或“操作只需在软件里处理”的前提。前台显示由 Mod 自身还是附属调用者负责，沿用 CALLER_MANAGED；必要的踢出/停机提示不受可选反馈静音影响。

| 触发条件 | 面向用户的中文基准文本 | 位置或操作 |
|---|---|---|
| 真实排队，短任务已经结束则合并 | “{软件} 已接收「{世界}」的备份，正在排队。无需再次备份。” | 游戏聊天/调用方；同一任务只发一次开始类消息 |
| 正常完成、有保护标记或无变化 | “「{世界}」已备份。”／“备份已保存并标为重要。”／“世界内容没有变化，已有备份仍可使用。” | 最后一种仅在已有可用备份也有证据时用；否则“世界内容没有变化，本次没有创建新备份。” |
| 还未选过软件、没有可核实的应答 | “请打开你使用的 MineBackup 或 FolderRewind，启用联动后点击「重新检测」。” | 不从旧 PING 猜是哪一代；提供可点的重新检测入口 |
| 软件在线但查不到原还原、世界已经退出 | “{软件} 暂时查不到这次还原的结果。请先保持世界关闭，在 {软件} 的联动状态中核对操作 {短号}。” | 已结束观察时不承诺后台还会继续；可只读核对，不能再次提交 |
| 无法确认启动脚本是否已运行 | “服务器可能已经在启动。请先检查原服务器进程或管理面板，再决定是否手动启动。” | 脚本状态未知不能显示为启动失败或自动重试 |
| 后台确认未及时回来 | “暂时联系不上 {软件}。尚未确认这次备份的结果，请先不要重复备份。恢复连接后会自动核对。” | 游戏仍运行可用 `/mb status`；本地观察器已结束时改为“请在 {软件} 查看这次操作。” |
| 无可联系的后端／中继连接失败 | “暂时连不上本机联动服务。请检查 KnotLinkService 是否正在运行。”／“联动服务已连上。请打开 {软件}，并检查是否已启用 KnotLink。” | 只对中继明确 offline 或等价证据使用第二句；未知应答只说“收到无法识别的响应，请检查联动服务及组件版本。” |
| 未绑定或多个确切匹配 | “请在 {软件} 将「{世界}」添加为备份来源，再重新检测。”／“多个配置都管理「{世界}」。请选择这次使用的备份软件和配置。” | 仅在完整扫描确定没有匹配时提示添加。显示产品 + 配置可读名称；有偏好时先展示原选择 |
| Host 在线，插件不可用 | “FolderRewind 已连接。请在插件页启用 MineRewind，再重新检测。” | 已知 missing 改为“安装”，已知加载失败改为“查看 MineRewind 的加载错误”；若已激活但 minecraftInterop 为 upgradePlugin，提示“请更新 MineRewind，再重新检测。”；无法确定原因时不声称未安装 |
| 主版本不兼容 | “当前 MineBackup-Mod 与 {软件} 的联动版本不匹配。请按本次发布说明更新 {组件列表}。” | 一代列一代软件及 Mod；二代列 Host、MineRewind 和 Mod，详情列出已识别版本 |
| 协调降级、有告警 | “备份已保存，但没能确认游戏已完成保存。详情可在 {软件} 查看。” | 只用于持久化的成功带告警；保护失败不能用此文案 |
| 文件已还原、自动重进失败 | “「{世界}」的文件已还原。自动返回游戏失败，请在世界选择页查看「联动状态」。” | 只有实时核实可安全重开时，提供“打开这个世界”，点击时重新取得当前目标门禁和有效许可。无需再次还原 |
| 回滚不明/世界需要修复 | “请先保持「{世界}」关闭。在 {软件} 查看这次还原的恢复提示，确认可以打开后再进世界。” | 标题页/选世界页持续可见；专服改为“请先保持服务器关闭”，软件 UI 或 serve 状态可查 |
| 已回滚且原世界经验证可用 | “本次还原未完成，已恢复到还原前的世界。” | 提供重开前仍实时检查许可；没有验证成功不使用这句话 |
| 专服完成交接／启动脚本已运行 | “世界已保存，服务器正在关闭以进行还原。”／“还原已完成，启动脚本已运行。请等待服务器可连接。” | 后一句仅用于已确认提交并启动脚本。脚本启动失败给配置的脚本检查入口，不能显示“服务器已上线” |

游戏内 `/mb status` 与标题/世界选择页的轻量“联动状态”共用独立于活动 MinecraftServer 的只读诊断；可通过未决指针按原域 get，不能复用“无世界即 UNAVAILABLE”的短路；专服 JVM 停止时由软件 UI 或在原配置域运行 `minebackup-cli --data-dir "<原配置域目录>" serve status` 提供原任务号、结果、下一步。软件/serve 未运行时，先打开原软件/启动对应 profile 的 serve，再查编号，不先启动 Minecraft 世界。不得要求用户进入一个仍被保护的世界才能诊断。已授权的游戏命令仍检查原有权限；状态展示无副作用，不自动执行还原/重进。zh-CN、en-US 和 Mod 对应资源同时维护，使用占位符与按证据选择的完整句子。英文基准例如 “The world files have been restored. Automatic rejoin failed. Open Link Status on the world selection screen.”、 “Keep the server stopped. Check this restore in {product} before starting it again.”。

| code | 阶段与语义 |
|---|---|
| `protocol_mismatch / invalid_message / unsupported_option` | 只读识别有版本证据、解析/约束失败、选项不支持。未知或畸形响应不能宣称识别出了旧产品。 |
| `wrong_instance / stale_binding / plugin_unavailable` | 错应答端、世界/插件代次失效、缺少已激活语义。重新只读识别。 |
| `target_unverified / target_ambiguous / target_not_found / stale_ref` | 观察不完整、多个候选、确实无目标、备份引用不再匹配。需要分别显示。 |
| `busy / request_conflict / submission_expired / cursor_expired` | 达容量、同号不同意图、新提交超窗、目录翻页失效。busy 需明确新操作未受理才提示稍后提交。 |
| `step_expired / step_conflict / world_in_use` | 步骤已撤销/过期、回执不一致、占用或交接阻止写入。 |
| `result_unknown / recovery_required / operation_failed / rejoin_failed` | 收据/结果无法确定；已有恢复待办；有确证的业务失败；文件处理后的重进问题。后两者不能互换。 |

可在 error/code 或 Snapshot result.code 中按所属阶段使用上述码，底层细分保留在本地日志。连接失败、响应超时、连接关闭属于客户端观测，不能让后端假装返回拒绝。软件正常日志每笔写操作记录“受理或拒绝”和“本地结果/需恢复”，游戏记录“提交”和“观察到结果”；跨端用完整 operationId 检索，UI 可显示短号。字段包括 product、域/实例短标识、阶段、原因码、耗时和必要的运行/事务引用。断连记录一次、恢复一次及中间重试总数。正常心跳、补查、重复 ACK、完整 JSON、目录清单、世界绝对路径和重启脚本参数不写常规日志。后端“已发送”与游戏“已观察”分别取证，不承诺玩家已读。

## 9. 跨语言消息样例

每个代码块是一份独立、可解析的线路载荷。1–5 表示同一意图；6–7 表示不同的故障观测。示例身份仅供一致性测试。

1. 游戏提交一次受保护备份。备注解码为字符 `岩&*&矿`。

```json
{
  "v": 3,
  "type": "submit",
  "rid": "10000000-0000-4000-8000-000000000001",
  "instanceId": "20000000-0000-4000-8000-000000000001",
  "body": {
    "operationId": "30000000-0000-4000-8000-000000000001",
    "admissionRef": "w7",
    "sessionId": "40000000-0000-4000-8000-000000000001",
    "bindingId": "50000000-0000-4000-8000-000000000001",
    "kind": "backup",
    "targetRef": "world-27",
    "options": {
      "protect": true,
      "comment": "岩\u0026*\u0026矿"
    }
  }
}
```

2. 同一往返返回持久受理事实。

```json
{
  "v": 3,
  "type": "reply",
  "rid": "10000000-0000-4000-8000-000000000001",
  "instanceId": "20000000-0000-4000-8000-000000000001",
  "ok": true,
  "body": {
    "operationId": "30000000-0000-4000-8000-000000000001",
    "kind": "backup",
    "targetRef": "world-27",
    "rev": 1,
    "state": "queued"
  }
}
```

3. 只有该世界订阅的变更提示；缺此帧仍可查原任务。

```json
{
  "v": 3,
  "type": "changed",
  "instanceId": "20000000-0000-4000-8000-000000000001",
  "sessionId": "40000000-0000-4000-8000-000000000001",
  "operationId": "30000000-0000-4000-8000-000000000001",
  "rev": 5
}
```

4. 游戏用新的网络往返号查询原任务。

```json
{
  "v": 3,
  "type": "get",
  "rid": "10000000-0000-4000-8000-000000000002",
  "instanceId": "20000000-0000-4000-8000-000000000001",
  "body": {
    "operationId": "30000000-0000-4000-8000-000000000001",
    "sessionId": "40000000-0000-4000-8000-000000000001"
  }
}
```

5. 已验证并复用了精确版本；即使先收到此答复再收到上面的 queued，也只展示这次终态。

```json
{
  "v": 3,
  "type": "reply",
  "rid": "10000000-0000-4000-8000-000000000002",
  "instanceId": "20000000-0000-4000-8000-000000000001",
  "ok": true,
  "body": {
    "operationId": "30000000-0000-4000-8000-000000000001",
    "kind": "backup",
    "targetRef": "world-27",
    "rev": 5,
    "state": "finished",
    "result": {
      "outcome": "succeeded",
      "effect": "reused",
      "backupRef": "version-78",
      "important": true
    }
  }
}
```

6. 另一笔还原已发生目录提交、后续恢复未完成；这份查询答复不能启动游戏。

```json
{
  "v": 3,
  "type": "reply",
  "rid": "10000000-0000-4000-8000-000000000003",
  "instanceId": "20000000-0000-4000-8000-000000000001",
  "ok": true,
  "body": {
    "operationId": "30000000-0000-4000-8000-000000000002",
    "kind": "restore",
    "targetRef": "world-27",
    "rev": 7,
    "state": "unresolved",
    "phase": "recovering",
    "disk": "committed",
    "recoveryPending": true,
    "reopen": "blocked",
    "effectiveMode": "clean",
    "warningCodes": [
      "recovery_required"
    ]
  }
}
```

7. 一笔已过时的重开请求收到拒绝，不重做动作。

```json
{
  "v": 3,
  "type": "reply",
  "rid": "10000000-0000-4000-8000-000000000004",
  "instanceId": "20000000-0000-4000-8000-000000000001",
  "ok": false,
  "error": {
    "code": "step_expired"
  }
}
```

在集成测试中对三种 SDK 分别送入包含 `&*&`、普通 `&`、六个字面字符 `\u0026`、反斜线、分号、逗号和非 ASCII 的同一逻辑字符串。先做 JSON 序列化，再替换载荷中的字面 &，最后交给 SDK 加外层标识。断言线上 payload 没有字面 &，帧长按实际 UTF-8 字节数计，三条方向经 3.2 中继后的解码值逐字相同。按转义后大小校验 256 KiB/4 KiB 上限。未知动作、重复键、冲突操作、旧实例和错误类型需拒绝且副作用计数为零。

## 10. 改造、协同升级与验收

| 所有者 | 改造与保留 | 完成标志 |
|---|---|---|
| Host / Core / Runtime | Host 管路由、收据、任务快照、通用可取消的受控动作转发；Core 提供最少的证据关联与写/回放准入。保留现有锁顺序、不可变 History、目标安全与恢复机制。插件卸载期间的任务保留其已有 lease；没有适配能力时明确禁用相关功能。 | 在同域可按 operationId 查到已证实的实际作业；不能证实的保守返回。读状态不会间接执行回放。 |
| MineRewind | 移除伪装一代版本的逐操作握手及无关联单一等待器；用业务会话、操作和步骤标识保存/退出/重进，继续提供 Scope、观察、严格停机保护和语义降级。 | 容器和别名不能扩大游戏还原范围；普通与严格停机不混用，失去证据后拒绝重开。 |
| MineBackup | GUI、serve 的协议层共用预约、快照、有效目标及归档引用、结果投影。与本地领先版的目录身份验证/隔离回滚衔接。保留跨平台运行与本机 profile IPC。 | 取消排队有收尾、云端异常不反转本地提交、回滚失败保留跨重启目标门禁；Windows/Linux/macOS 分别验证。 |
| MineBackup-Mod | 标题/游戏/Sidecar 共用纯 Java 协议、收据观察、错误语义；世界动作/权限/GUI/loader 钩子按实际版本保留。去掉正常轮询日志、远端终态先全局解冻和不带动作身份的重开。 | 一个业务结果只完成/呈现一次，世界改变使旧执行意图失效。端点和世界尚未绑定时不得无条件切换绑定；支持已提交但观察未知的处理。 |

**Java API 兼容。** 保留 v2 现有方法、record 构造器、调用方反馈归属与保护成功语义。对旧方法，观察超预算必须有界完成；其有限结果类型可返回 FAILED 加现有 `CROSS_PROCESS_STATE_UNCERTAIN`，仅表示调用句柄未能证实结果，不能当作写操作确实失败/允许重试。只要实际已知为成功、拒绝、取消或已交接，仍按既有语义完成。新的只读观察入口提供完整快照和不确定性，可继续按句柄 ID 核对。客户端呈现优先看不确定原因，不把观察失败翻译为“还原失败”。保护的未知结果不得带已保护标记。旧调用者若只检查 FAILED 可能仍显示泛化失败，需要在发布说明及附属模组适配中明确。旧 ABI 不直接增加需要由已编译 exhaustive switch 处理的结果枚举。倒计时仍能安全取消，已提交不得假称取消。

**消息清理。** 快查询仅经 OpenSocket 应答；移除查询后的 list/status 镜像广播。用同一 Snapshot 替换 `command_accepted/started/progress/completed/failed` 与重叠的领域完成广播，保留保护回执中的精确引用、重要性及复用语义。用动作步骤承接 `handshake/pre_hot_*/WORLD_SAVED/WORLD_SAVE_AND_EXIT_COMPLETE/rejoin_world/REJOIN_RESULT` 的实际副作用。每源警告与批次汇总各归其层。诊断、重要标记、目录和软件自动化不会向所有游戏广播；新增功能必须有已知消费者。

**发布次序。** 先冻结本文及样例并向各仓钉同一 commit/摘要；随后两代分别实现、Mod 接新适配。若需要增加 BCL-only 的通用 Plugin API 小版本，先发布可验证契约和 Host 候选，再由 MineRewind 固定 SDK 来源构建精确 .frplugin；当前插件基线 `3.19`，新线协议自身不改变这个最低值。Host 交叉测试按制品摘要取包，不链接插件源码或在插件内捆绑 Abstractions。八个 Mod 候选完成跨仓验收后同窗发布。发布说明按产品写明经过测试的 Host/插件/Mod 或一代/Mod 组合，用实际发布版本号填表，不能把设计版本当成已发布支持。

**部分升级。** v3 使用独立路由键。若只有旧服务，Mod 可在旧键发白名单内的只读 PING/能力探测，提示更新；探测未能识别协议时如实提示。新 Host 与可加载的旧插件必须实测 upgradePlugin 提示；新后端的旧 Minecraft 专用协调回执和变更路径须在产生副作用前拒绝（包括 current_save 和 Mod 的显式 target 写请求），不给旧客户端发驱动冻结/重进的广播。通用 v2 如保留，针对受管 Java 世界的显式目标同样做安全准入；无法识别调用者/无法保证交接的旧在线目标写入拒绝，不能用通用通道旁路。互不相关的通用插件能力独立迁移，不注册额外应答者去抢旧键。纯旧软件与旧 Mod 仍可能按原语义互联；新版无法替它们保证安全，发布页与管理端需明说升级组合。既有世界、历史、配置覆盖、自动化计划都不因升级被重建。

**验收顺序。**

1. 三种语言读取同版样例。测试保留字、大小上限、严格解析、错误原因、清单能力、目标/版本歧义、不同 OS 的目录解析、陈旧发现文件与域冲突。用真实中继检验 query/reply/signal 及注册恢复。
2. 可控时钟、可丢/重复/乱序的通道驱动第 7 节全部场景。检验同号并发只有一个实际引擎调用、入队前后取消、线程启动失败、预约已替换但不确定持久、先到结果后到 ACK、收据满载仍可补查；失联解除前台等待后仍可只读核对。模拟 24 小时单世界每分钟受理和多个世界满载。
3. 对业务证据做故障验收。覆盖提交后写收据前崩溃、保护备份归档完成后仍在重读、冻结释放与世界切换竞态、可恢复/不可恢复回滚、普通旧事务回放碰到已手开的世界、相交父子目标的另一后端操作、许可已签发后两端分别重启、脚本可能已启动且 Sidecar 未写结果。安全快照成功只属于子步骤，不证明父还原成功。
4. UI 用例覆盖两代同开、产品离线、缺插件、部分升级、端口异常、无活动世界时的标题页诊断、JVM 已退出后的软件状态入口。实际触发一条开始与一条终态，多次 get/重复推送不能重复播放。聊天、标题页和日志均不得显示原始请求或敏感本地明细。验证两种语言、已编译旧附属 API、保护/重要标记、CALLER_MANAGED；需人工行动的文案要能从所在界面完成。
5. 一代 GUI/serve 各走真实备份与还原；二代拿精确 .frplugin 在可丢弃世界联调。八目标均跑共享协议/会话测试和构建（Forge 1.20 用 JDK 17；Fabric/NeoForge 1.21 系维护目标用 21；26.x 维护目标用 25）。真实场景至少覆盖 Fabric、Forge、NeoForge，集成服和专服；一代各 OS 单独验证占用、回放和脚本行为。沿用仓库隔离故障注入构建，禁止把探针打入正式应用。

本版的实现门槛是能给每个承诺提供事实。对不具备持久关联、物理目标排斥或受控停机证据的平台/路径，规范允许返回未知、保持停机及关闭该项自动能力。不要求重写归档格式、备份/还原引擎、历史和云协议，不依赖新公共服务、配对体系、永久队列或代码生成器。

## 当前世界的分支切换

FolderRewind 在 hello 中声明 `branchCheckout`，match 逐目标给出同名布尔值。只读 `catalog` 视图 `branches` 和 `branch` 需要当前 sessionId、bindingId、targetRef，且来源必须是直接绑定的版本历史世界。两者沿用目录分页，合并后的首行包含项目、来源和原工作区的活动分支及更新编号。分支行包括名称、branchId、唯一 updateId、checkpointId 和状态；预览请求附带 branchId 和 updateId，并在允许提交时返回 preview。线上的 UUID 使用小写带连字符格式。

`submit(kind=checkout)` 的 options 包含 branchId、updateId 和原 preview。预览关联后端绑定、配置签名及工作区修订。确认后可以准备指定版本，退出前核验绑定和唯一分支末端，写入前核验世界释放与原工作区。由原生 checkout 完成安全快照和活动分支变更。收据从排队起即携带 branchId、updateId，沿用 disk、reopen、followUp、recoveryPending 和 handoffConfirmed。成功结果的 effect 为 already_current 或 switched。旧客户端继续使用原有还原流程。能力缺失、目录容器、文件夹复制、目标过期和当前进度冲突都不能提交替代目标。

### 分支目录和云任务

`hello` 能力及 `match` 目标标志分别声明 `branchBackupCatalog`、`cloudUpload`、`cloudHistoryPull`。目录视图 `branchBackups` 接收绑定会话、绑定标识、目标和可选 `branchId`。省略分支时取当前活动分支。第一项给出 `activeBranch`、`activeName`、`branchId`、`name`、`divergent` 和 `revision`。其余各项为所选来源各有效末端的可达历史，按版本去重。分页游标校验查询及结果修订。备份条目的 `ready` 表示本机数据及依赖已准备。原 `backups` 查询继续返回来源级目录。

`submit` 的 `cloudUpload` 只接受 `options.backupRef`，`cloudHistoryPull` 使用空选项，两者均要求当前直接世界绑定。连接由绑定项目选择。前者持久关联云任务，成功回执包括精确备份、归档、元数据和索引状态；后者只拉取项目历史，回执以 `packs` 为单位报告 `imported` 和 `conflicts`。两种任务均无游戏操作步骤。同一操作编号沿用既有回执；通过 `get` 可重新核对云上传任务的终态。

### 还原时自动准备云端归档

`hello` 的 `restoreCloud` 和 `match` 的同名目标标志共同声明能力。支持该能力的目录可在 `backups` 或 `branchBackups` 条目上返回 `cloudRestorable: true`。这表示已知云副本可作为还原候选，提交后仍需核验。缺省视为 false。`local`、`ready` 和 `latest` 保持原有含义。

当前世界的指定版本还原可随 `backupRef` 发送 `allowCloudDownload: true`。主程序持久化原操作的受理回执后，在后台准备并校验所需归档。校验成功后复核原世界与绑定，再派发 `saveAndExit`。准备阶段的失败保留 `disk: untouched`，可使用 `cloud_unavailable`、`restore_cloud_download_failed` 或 `restore_verification_failed`。成功回执中的 `backupRef` 沿用原请求的引用。兼容行为由 `restoreCloud` 声明控制，沿用现有帧和操作种类。
