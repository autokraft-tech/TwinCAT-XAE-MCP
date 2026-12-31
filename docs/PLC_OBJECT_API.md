# PLC 对象 API

## 已有会话取证

启用[多根配置](MCP_CONFIGURATION.md)后调用 xae_probe 空对象。只有 READY 返回的 sessionRef 与授权根可用于 xae_inspect，后者必填 sessionRef、rootId 和 section。environment 区分宿主与实际编译器，projects 回读路径，references 和 dependencies 报告直接引用及 effective、current 或 direct 来源。名称冲突、未解析版本和按名称判断的越界边须复核。缺失证据保留 null 和 PARTIAL，直接引用不能证明传递闭包或不存在环。

### evidenceB2 字段

协议 2 的 xae_inspect 响应可带 evidenceB2。只解释 schemaVersion 为 1 且 section 匹配的扩展。缺块或未知版本保留原字段，不自动调 status。每个观察含 value、source、observedAt（UTC）和 reason。false 是有效值。NO_SOURCE 表示没有可信来源，NOT_APPLICABLE 表示字段不适用，EMPTY 表示值为空，UNSUPPORTED_INTERFACE 表示不支持接口，READ_FAILED 表示读取失败，CONFLICT 表示版本约束矛盾。

|section|可核实的字段与限制|
|---|---|
|environment|fields.versionFixed、fields.pinnedVersion 描述工程的激活版本约束。DTE.Version 和活动平台独立观察。不能用这些值推断 XAE Build、工程或实际编译器版本。|
|projects|比对授权根与 NestedProject 的实际路径。身份不符则丢弃结果。projectGuid 仍无来源。|
|references、dependencies|rows 按本次 references 顺序从 0 编号。显式库、占位符名、默认、有效、当前解析分别给出。仅旧视图允许 current 回退。星号版本保留并标记 floating，重复名称不合并。未取得集合时返回 null，确认无引用时返回空数组。|

注册的仓库列表无法证明具体库来源。请求版本、Namespace、实际仓库和传递边仍未核实。按名称识别的冲突与自引用仅为调查线索。不得拼接多个请求推定同一时刻的完整图。

NO_DAEMON、NO_SESSION、MISMATCH、UNSUPPORTED、BUSY、STALE_SESSION 都应停止本次取证。禁止改用 status、open_solution 或旧工具自动补查。下文的 status 仅适用于另获授权的普通工程流程。

协议 2 中 tc_tree、plc_pou、plc_library、project_* 和 xae_build 必填 rootId。树路径与祖先必须属于同一根。保存先预览，禁止 save_all。构建按清单选择单个项目，核验平台，不切换平台。检查 lastBuildInfo、诊断来源与截断。implicitProjects 未知时 independentBuildVerified 为 false。project_export_library 仅允许同根已审计保存后导出到全新临时目录，返回 SHA-256，禁止安装。

先调用 `xae {"action":"status"}` 核对精确 Solution/System Manager。树路径用 `^` 分隔，以下 `<PLC_ROOT>` 均为待替换示例。

## 工具面

| 工具 | action / 用途 |
| --- | --- |
| `xae` | status、open_solution（固定 Solution）、save_all、error_list、dialog_probe（仅报告） |
| `tc_tree` | get、children，只读身份和子项 |
| `plc_pou` | tree、get_decl、get_impl、create、set_decl、set_impl |
| `xae_build` | build，waitForFinish=true，仅 Dev 离线 PLC build |
| `project_changes` | 无参数，完整 Git 差异、哈希及锁止原因 |
| `project_save_preview` | 无参数，保存前检查点和预期范围 |
| `project_save` | 无参数，固定 SaveAll 加审计 |
| `project_save_audit` | 无参数，最近审计或未完成 journal |

后四个工具仅向写入配置的 MCP 公布。其他工具见 [库工程](#nexplclibraries)。正式只读拒绝 create/set/save/build，raw pipe 同样受限。旧 save_all 和重载隐式保存也走同一审计入口。

## 类型与参数

| 类型 | subType | 创建/修改 |
| --- | --- | --- |
| ST FB | 604 | language=1，声明/实现；expectedHash 可选但推荐 |
| FB 直接子 ST Method | 609 | language=1、returnType、expectedHash=absent；更新各自声明/实现必须传哈希 |
| STRUCT | 606 | 创建 expectedHash=absent，再用哈希更新声明 |
| ENUM | 605 | 同上，保持 TYPE 名称和种类 |
| GVL | 615 | 同上，VAR_GLOBAL，可有 attribute 前缀 |
| ALIAS | 623 | 硬拒绝，启动配置不能开放 |

每个类型还需在 TE1000_PLC_WRITE_TYPES，默认只有 604。已有对象不覆盖、不改名。已有文件夹 Method 可 set_impl/set_decl，必须单独在启动 Profile 中授权完整 Method 路径；父 FB 或文件夹授权不能代替。目标必须为 609，中间文件夹为 601，归属 FB 为 604；跨 FB 或路径身份不符拒绝。嵌套创建仍禁用。DUT/GVL 无实现，set_impl 拒绝。

直接 Method 创建参数：

```json
{"action":"create","parent":"<PLC_ROOT>^03_POUs^FB_Example","name":"M_Value","subType":609,"language":1,"returnType":"DINT","expectedHash":"absent"}
```

验收 COM 参数为 `CreateChild(name,609,"",new object[]{1,"DINT","PUBLIC"})`，不将其他候选数组视为支持。

声明对象创建：

```json
{"action":"create","parent":"<PLC_ROOT>^01_DUTs","name":"ST_Example","subType":606,"expectedHash":"absent"}
```

ENUM 改为 605；GVL 改为 615，parent 改为 `<PLC_ROOT>^04_GVLs`。DUT/GVL 使用 `CreateChild(name,subType,"",null)`，再读声明并修改，create 不传 declText。父目录需已存在。

```json
{"action":"get_decl","path":"<PLC_ROOT>^01_DUTs^ST_Example"}
```

contentHash 为完整原始文本 UTF-8 SHA-256，含原始换行；range/grep 不改变完整哈希。更新原样传回：

```json
{"action":"set_decl","path":"<PLC_ROOT>^01_DUTs^ST_Example","expectedHash":"<get_decl.contentHash>","declText":"TYPE ST_Example :\nSTRUCT\n    nValue : DINT;\nEND_STRUCT\nEND_TYPE\n"}
```

Method set_impl 使用独立 get_impl 哈希。FB 完整示例声明：`FUNCTION_BLOCK FB_Example\nVAR_OUTPUT\n    nResult : DINT;\nEND_VAR\n`，配合 README 的实现示例。名称、类型、父项、权限或哈希不符时拒绝。

声明/实现使用 ITcPlcDeclaration.DeclarationText / ITcPlcImplementation.ImplementationText，身份由 XAE 维护。Method 保存在父 FB TcPOU 内，无独立 Compile 引用；其他新对象要求唯一引用，GVL LinkAlways 纳入审计。

## 保存与错误

preview 不能预测全部 COM 副作用。保存后检查 audit 的 safe/saved、GUID、配置和完整 diff，再同一路径 open_solution 携 closeExisting=true 重载自有 Dev 并读回。离线构建：

```json
{"action":"build","waitForFinish":true,"timeoutMs":180000}
```

随后 xae.error_list 查看诊断。构建也审计，之后可能需再次 SaveAll 形成恢复基线。MCP 使用 isError，管道使用 ok:false/error/errorKind；COM 成功不代表审计通过。未知结果/pending/blocked 时停止写入，不重试或清锁。

接口参考：[Beckhoff 对象创建](https://infosys.beckhoff.com/content/1033/tc3_automationinterface/21842468363.html)、[声明与实现](https://infosys.beckhoff.com/content/1033/tc3_automationinterface/21842480395.html)。见 [保存安全](XAE_SAVE_SAFETY.md)。

## Nested Method and ALIAS safety contract

Existing folder Methods require the exact startup-authorized path and type 609; a parent FB permission does not authorize them. The daemon verifies each actual COM Parent/PathName, all 601 folders and the owning 604 FB up to the configured POUs. ST language and full-content expectedHash remain mandatory. Profile metadata inspection refuses folder roots and nonexistent deep Methods; runtime COM ancestry remains authoritative. Nonstandard project layouts and nested creation remain unsupported.

Method auditing maps to the actual owning FB file and identifies the exact Method name plus FolderPath. Parent code, sibling Methods, folder metadata, GUIDs and Compile references remain protected. Multi-folder COM behavior requires its own real XAE specimen before being called verified; parser/ancestry fixtures alone do not establish COM support.

ALIAS 623 is unsupported and hard-disabled in the schema, raw-pipe daemon policy and internal creation builder; startup type configuration cannot enable it. CLR array shape or support for another DUT is not proof of ALIAS COM support. Do not retry failed experiments, synthesize XML/GUIDs, overwrite hashes, change pipes/restart or clear journals to bypass a failed/unknown result. Further ALIAS research requires separate explicit authorization, official-interface verification and a complete independently authorized XAE acceptance flow.

## NexPlcLibraries

独立库仓库固定使用根目录的 `NexPlcLibraries.sln` 和 `NexPlcLibraries/NexPlcLibraries.plcproj`。新建 Dev Profile 时使用 `daemon/new-dev-profile.ps1 -Library`，其余参数见 [开发流程](DEVELOPMENT_WORKFLOW.md)。使用独立 EXE、任务、管道和 Profile，明确授权当前非 main 分支。只读条目不设置写权限。

PLC 根为 `TIPC^NexPlcLibraries^NexPlcLibraries项目`。plc_pou.tree 传外层 `plcPath=TIPC^NexPlcLibraries`。写入必须列出 POUs、DUTs、GVLs 下每个目标的完整路径。父目录、FB 和属性权限均不向下继承。创建时传 `expectedHash=absent`，更新使用完整声明或实现的 contentHash。先单独保存并审计新建的父对象，再创建其成员。编辑成员前也应先单独保存所有者的声明或实现更改。

| 类型 | 参数和约束 |
| --- | --- |
| 601 目录、618 接口 | 已有 PLC 目录下创建 |
| 603 函数、609 方法、610 接口方法 | 必须指定 returnType，方法直接隶属 FB 或接口 |
| 611 属性、612 接口属性 | 指定 returnType，单独保存属性再创建访问器 |
| 613/614 | FB 属性下的 Get/Set，使用 ST 实现 |
| 654/655 | 接口属性下的 Get/Set 标记。只读父级 612 的签名。禁止对标记调用声明和实现文本接口 |

`plc_library` 的 `list_references` 读取固定 References 的直接引用、版本和来源。effective 代表有效解析，current 仅表示当前库。库工程还返回已保存的项目元数据。此结果不证明传递依赖，禁止据此自动锁定或替换库。

`project_export_library {}` 只对已授权的库 Dev 开放。先执行审计保存、重载、离线构建和再次审计保存。导出使用 XAE SaveAsLibrary，在系统临时目录生成独立 .library，返回路径和 SHA-256。禁止传入路径或安装选项。导出后再次审计保存。元数据写入、编译库发布和安装未开放。

首次构建前查看 project_save_preview 的 initialBuildWarning。缺少 TMC 引用时，构建后的 SaveAll 可能同时改变任务上下文、优先级和周期。遇到 blocked 停止并保留现场。严禁对这类变化做通用放行。

真实 XAE 已验证函数、FB、接口、方法、属性、目录的创建及直接引用读取。访问器创建和导出仍待真实验收。完整验收还需重载读回、GUID 和引用复核、编译诊断及最终安全保存。类型参数参考 [Beckhoff CreateChild](https://infosys.beckhoff.com/content/1033/tc3_automationinterface/21842468363.html)。

## 创建独立空库

仅限固定 NexPlcLibraries checkout 的 Dev 配置。专用 v2 清单只列一个目标，actions 精确为 `["read","create"]`。写根为 `TIPC^NexPlc_Core` 等精确路径，不授予 POU、引用、构建或导出权限。旧 write 权限不包含 create。模板固定为 [Empty PLC Template](https://infosys.beckhoff.com/content/1033/tc3_automationinterface/242730891.html)，本机版本及模板效果必须单独验证。绝不回退 Standard。

1. 保留 NexPlcLibraries 原根，按 Core、Components、Process、Simulation 顺序每次创建一个。先核对 Git、Solution、Manager、专用会话及无未结写入。目标目录必须不存在，已有根须与磁盘及预期前序集合一致。
2. `project_create_library` 传 `{"rootId":"NexPlc_Core","action":"preview","expectedHash":"absent"}`。检查 existingRoots、tree、expectedFiles、template。预检摘要绑定会话、授权与工程快照。
3. 同会话将 action 改为 create，增加原样返回的 previewHash。单次 CreateChild 前持久化 Journal。结果 pending 时按同一 rootId 调用 project_changes、project_save_preview、project_save、project_save_audit。创建不自动保存。未知结果禁止重试。
4. 仅接受目标目录同名 plcproj 和 NexPlcLibraries.tsproj 新增的一项 PLC 登记。验证新 GUID、名称、路径、无 Compile 或应用任务，原根和其余工程保持。具体模板引用须另核有效解析。拒绝或身份不符保留审计和现场，禁止以再次保存覆盖证据。
5. 审核差异，按正常生命周期关闭自有会话，建立干净基线，按后续阶段重新绑定权限。该接口不配置全部库属性，也不安装库。

## Pinned library acceptance methods

For NexPlcLibraries, call `library_capabilities(rootId)` first. It reads startup scope only. Check `xae_probe` READY, solution, mode, manager, root and a fresh sessionRef before every new session. Do not persist sessionRef, tickets or object hashes as reusable credentials.

1. Read `xae_inspect(section="projects", rootId, sessionRef)`. On the owned Build 4026.20 Core trial the root exposed PlcProjectDef.ProjectGUID and the nested IEC project exposed ProjectInfo. The returned librarySurface separates disk SHA-256, unconditioned MSBuild property values, live ProjectInfo fields and the comparison of project GUIDs. Missing fields remain unknown. ProgramVersion is not compiler evidence. The references tool reports direct effective references only.
2. With an exact ProjectInfo write root, use `project_library_info` with action preview, rootId and expectedHash from librarySurface.live.hash. Check the fixed Company, Author, Title, Description, Version and DefaultNamespace. Only a reviewed empty or matching project is eligible. Call apply once with the same hash in the same session. No arbitrary paths, XML, commands, categories, release or licensing settings are accepted. The request selects only those six scalar fields from the XAE response. A pending readback is not a successful save. Unspecified vendor fields require separate evidence.
3. The member workflow uses `tc_tree` children on the exact nested tree, then `plc_pou` create with expectedHash absent. An absent POUs, DUTs or GVLs folder requires its own startup path and type 601. The folder does not authorize its descendants. A function needs a separate exact child path, subType 603, language 1 and approved returnType. Use get_decl/get_impl and their fresh content hashes for subsequent edits. Verify actual Compile membership and GUID after saving. A folder alone is not a member.
4. After each distinct write batch run project_changes, project_save_preview, project_save, project_save_audit with the same rootId. Require safe, saved and completed_and_audited. Reload and read independently. Stop on ambiguity or drift. Never replay a write.
5. Use `xae_build(action="build",rootId)` under a build-authorized manifest. For a real DTE the daemon observes project begin, project end and completion around BuildProject. A missing event, extra target, mismatched configuration, unsuccessful result or incomplete diagnostics cannot prove isolation. A single observed project is not a transitive Library Manager resolution graph. Never infer Runtime results.

A new profile normally needs a clean checkout. To continue an already audited creation under a narrower object list, after normal shutdown use `new-dev-profile.ps1 -ResumeAudit <source-policy-sha256>:<baseline-file-sha256>` with one existing root on the original branch and commit. This does not grant permissions by itself. Verify the previous archive, policy, Git status and diff, full file hashes and session identity. The new policy binds the source digest. A pending journal or a different project blocks the handoff. Never edit or copy a journal to simulate a handoff.

References for the Automation Interface are [ProduceXml](https://infosys.beckhoff.com/content/1033/tc3_automationinterface/21841662475.html), [ConsumeXml](https://infosys.beckhoff.com/content/1033/tc3_automationinterface/21841594123.html) and [ProjectInfo documentation format](https://infosys.beckhoff.com/content/1033/tc3_automationinterface/21842514699.html). The last example applies from Build 4026.7 and covers DocFormat only. It does not certify the other fields. See also [BuildProject](https://learn.microsoft.com/en-us/dotnet/api/envdte.solutionbuild.buildproject?view=visualstudiosdk-2022) for dependency scheduling.
