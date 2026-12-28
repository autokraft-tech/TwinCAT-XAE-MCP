# PLC 对象 API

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
