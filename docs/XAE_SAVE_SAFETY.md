# 保存审计与安全恢复

## 多根审计

同一 Solution 一次只允许一个根有未完成的编辑。首次对象写入前持久记录意图。project_save_preview 在当前会话内绑定根、策略、HEAD 与全域快照。project_save 消费最近一次匹配预览，文件漂移、其他根在途、项目或编辑器脏状态不明时拒绝。构建后需再次预览、保存并检查 project_save_audit。多根响应仅投影所选根的摘要，完整审计留在本地。审计不是回滚。

发现跨根或共享文件副作用、空产物、超时或未知写结果时停止。保留现场、临时导出目录、Pending、归档、租约与基线。仅由授权人核查差异与恢复条件，禁止重放或改用新清单绕过。

单目录模式首次写入仍要求干净 checkout，固定分支和提交；每个策略 baseline 独立保存，所有历史 Pending Journal 都会阻断新会话。提交/分支切换前必须完成最终审计并正常关闭 XAE。旧审计不删改，详见 [流程](DEVELOPMENT_WORKFLOW.md) 与 [待验收事项](TESTING.md#single-checkout-release-gate)。

所有可达 SaveAll 路径经过 STA 上的 SaveAudited，包括 project_save、xae.save_all、重载隐式保存。对象修改也审计磁盘，因为 CreateChild 可能在 SaveAll 前写文件。

## 范围与检查

首次编辑要求隔离 Git Worktree 干净。修改前记录初始哈希、预期对象并持久化 pending。保存前核对最近检查点、未保存编辑器文档、顶层项目归属，拒绝外部修改。

快照覆盖 Solution 目录内跟踪文件及递归工程源码、工程/XML/xti 文件；排除 .git、.vs、构建/库缓存，拒绝扫描到的链接目录/源码。不能保证目录外没有副作用。

| 内容 | 允许的预期变化 |
| --- | --- |
| 既有 PLC 对象 | 授权代码；名称、GUID、结构稳定 |
| 新对象 | XAE GUID 保持一致，唯一 Compile 引用 |
| Method | 实际归属 FB 内的精确方法及 FolderPath，父/子 GUID 稳定 |
| GVL | TcGVL 身份、声明、预期 LinkAlways |
| plcproj | 仅预期对象的允许引用变化 |
| tsproj | 仅 TmcHash 构建元数据及格式，其他配置变化全部锁止 |
| 其他工程文件/删除 | 默认阻断 |

TargetNetId、工程/PLC GUID、Task/Runtime、AMS/EtherCAT、TwinCAT 版本不得静默改变。真实 SaveAll 曾出现目标配置副作用，因此不能视为仅保存一个 POU。

报告记录前后 SHA-256、完整文本、Git binary diff、XML 属性/叶节点差异。XML 仅读分析，格式处理不改代码 CDATA。构建单独前后审计，要求先保存编辑批次。

## 持久状态

| 状态 | 处理 |
| --- | --- |
| 完成审计的保存，baseline 全匹配 | 验证自有 XAE/未保存标志后可恢复，返回 recovered |
| 已保存但无可验证 baseline | 不接管脏副本，保留并诊断 |
| 未保存编辑 | 不作恢复基线，不自动保存/丢弃 |
| pending/executing/blocked 或 COM 未知 | 拒绝写入、保存、编译及不安全停止；不新建 XAE、不重放 |
| 文件/Git/归档/策略/租约失配 | 锁止，不覆盖哈希接受差异 |
| 元数据风险 | 锁止并保留完整差异，无自动修复 |

恢复检查精确 Solution、启动策略、Git HEAD/status/diff、全部工程文件哈希、归档哈希及 saved/safe/state。构建审计不建立保存基线，构建后需再次 audited SaveAll。已审计保存下的 Daemon 重附加及继续编辑经过真实隔离验收。

本机记录位于 `%LOCALAPPDATA%\NexPlcXaeMcp\save-audits`，包含工程文本，不发布。采用先 pending、持久刷新和完整审计后退休 pending 的保守协议。损坏或不匹配记录拒绝恢复，无 MCP 清锁入口。

## 失败与限制

冻结副本，保留 XAE 状态、journal、日志、完整 diff 和快照。人工核对实际结果；只有能证明无未保存内容且所有权匹配时才正常关闭自有实例。需要新起点时从已知提交另建干净 Worktree，逐项授权重建；旧失败现场不清理，不自动应用异常 diff。

审计在写盘后发生，不能回滚副作用，不是文件事务或防文件所有者篡改的签名系统。Project.Save/ProjectItem.Save 未单独验证，不能作为更安全替代。Flush(true) 不是断电事务保证。

GUI 并发、真实 COM 写超时/晚返回、全部崩溃点、断电及非标准/外链布局尚未完整实测。专用 Dev 避免 GUI 并发修改。见 [生命周期](XAE_LIFECYCLE.md)、[故障排查](TROUBLESHOOTING.md)。

## Output cleanup and recovery evidence

Ordinary temporary reports, build output and disposable task data are not source. Preserve Pending Journals, leases, audit baselines, failure workspaces and audit archives while any running instance, unknown write result, unfinished audit or recovery dependency remains. Prove ownership and the absence of unique user modifications before cleanup; never clear recovery state to make Git clean or bypass a safety lock.

## Dev 异常终止归档

[resolve-dev-save.ps1](../daemon/resolve-dev-save.ps1) 是本机运维命令，仅用于 NexPlcLibraries 固定主 checkout 的非 main 开发分支。它处理旧 Dev 实例已退出、构建后 SaveAll 已知写盘但元数据审计拒绝的终态。原记录保持 blocked、safe=false。此操作不接受工程变化、不恢复旧会话、不创建成功基线，也不替代发布验收。禁止用来处理未知 COM 结果、未保存编辑、执行中或仍存活的实例。

1. 在所有 XAE 与守护进程正常停止后，复核原始失败记录、对应归档、旧租约、构建前基线和 Git 差异。确认旧设备实例归属、变更范围、实际磁盘结果及每项偏移的原因。不能确认时继续保留现场。
2. 使用 Windows PowerShell 5.1 在同一登录会话预览。检查 evidence 的历史策略、原提交和当前提交、受阻文件、changedSinceFailure、当前状态和文件哈希。仅当人工接受终止这一次失败会话并确认完整 review 指纹后，单独运行第二条命令。禁止自动将预览输出传给执行命令。

~~~powershell
& ./daemon/resolve-dev-save.ps1 -Checkout '<PLC_REPOSITORY>' | ConvertTo-Json -Depth 8
& ./daemon/resolve-dev-save.ps1 -Checkout '<PLC_REPOSITORY>' -Approval '<人工批准的64位指纹>' -Reason '<复核依据与批准记录>'
~~~

3. 工具持有同一 Solution 互斥锁。仅支持唯一待处理日志、同身份失效 Dev 租约、匹配的预构建基线及连续的保存、离线构建、失败归档。只接受项目元数据类别，拒绝未知写入。先独占创建并刷盘 abandoned 回执，重新检查全部证据，再依次同目录改名保存原租约和原日志。最后一步之前 pending 仍阻断。原失败归档及旧基线不变。
4. 核对回执、原始 SHA-256 和归档路径。中途失败或结果未知须停机保留所有文件，禁止自动重试或手动清锁。回执包含本机路径和摘要，不提交。若存在其他阻断，仍须独立解决。新开发须使用新的独立授权及新策略，不复用旧 Profile。

预览涵盖 checkout 内除 .git 外的普通文件，包含被 Git 忽略的产物，拒绝链接。审批到执行期间禁止并行修改。该指纹依赖本机文件权限和人工核验，不提供防篡改签名或断电事务。运行离线测试前应先关闭 XAE 和守护进程，测试使用合成数据及独立临时状态目录。

### Historical Core creation rejection

Use `resolve-dev-save.ps1 -Checkout <primary> -InspectCreation` to compare the live owned lease, pending journal, Git identity, original files and new Core GUID. This is read-only. The pre-save hashes in this legacy report do not establish the final disk state.

Only the legacy Empty PLC Template rejection raised after SaveAll during protected manager validation qualifies. Pending, executing, unknown, unrelated and already terminal records do not qualify. Keep the original process, lease and journal intact until the owner verifies saved state and completes normal shutdown. If the installed lifecycle refuses shutdown, stop and escalate to the session owner. Never force termination or edit the evidence.

After normal offline handoff, run `resolve-dev-save.ps1 -Checkout <primary> -AbandonCreation` without approval. Review the complete diff, GUID, current hashes and recovery baseline independently. Only an explicitly reviewed digest may be supplied with `-AbandonCreation -Approval <review> -Reason <decision>`. The tool checks the exclusive mutex, idle environment and evidence again before archiving the lease and journal. A receipt records abandonment only. It does not accept the saved files, create a baseline, restore the checkout, or authorize a build. Any change requires a fresh review. Preserve incomplete receipts for investigation.

### Reviewed library creation metadata

The optional startup action `generated` is valid only with `read` and `create` on one pinned library. Old profiles retain their two-file scope. The extended preview includes NexPlcLibraries.sln. Only a byte-exact copy of the original PLC configuration rows for the newly verified GUID at the end of ProjectConfigurationPlatforms is admissible. Existing configuration changes, duplicate inserts and unrelated edits block the batch.

For Core only, a reviewed first-save exception binds the raw SHA-256 values of the original manager, solution, PLC project, task and MAIN at NexPlcLibraries 3a54a96. After validating and removing the new registration in memory, the complete remaining manager must match the reviewed XML digest (XDocument with formatting disabled). This captures the original instance TMC path, hash, PlcTask context, priority 20, 10 ms cycle and task binding as a single transition. Any different baseline requires separate review. No other library receives this exception. Original file bytes, changes and audit hashes remain visible. A successful creation audit alone does not prove independent compilation or acceptance.
