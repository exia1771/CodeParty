# 改动文件的 worktree 归属

本增补扩展 `receiver-work.md` 的 `ReceiverWorkFile`，复用 `ReceiverWorktreeView`，不增加授权或新的 Harness 读取接口。

只有 Hub 宣告 `meta.entries.receiver_work_file_worktrees=true` 时，Receiver 才探测并发送每个文件可选的 `worktree: {path, branch, head}`。缺省或 null 表示未提供；旧 Hub 不发送新字段，旧快照和 Receiver 继续有效。这个能力独立于工作区回执的 `receiver_worktrees`。

| 字段 | 语义 |
| --- | --- |
| `file.path` | 原有工作区相对路径或原生绝对路径，保持不变，不变为 worktree 相对路径。 |
| `file.worktree.path` | 该文件所在 Git 工作树根目录的绝对路径，最长 2000，无控制字符，不得位于私有 `.harness` 目录。常规 checkout 也是 Git 工作树；同仓库的不同 linked worktree 有不同根目录。 |
| `file.worktree.branch` | 分支名，最长 255，无控制字符；detached HEAD 时为 null。 |
| `file.worktree.head` | 40 或 64 位十六进制提交 ID；尚无首个提交或无法观察时为 null。 |

示例（快照的 `files` 字段）：

```json
[
  {
    "path": "Hub/.worktrees/ui-phase1/src/example.cs",
    "change": "modified",
    "added_lines": 3,
    "removed_lines": null,
    "updated_at": "2026-11-10T12:00:00Z",
    "worktree": { "path": "D:\\Develop\\HarnessHub\\Hub\\.worktrees\\ui-phase1", "branch": "ui-phase1", "head": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
  },
  {
    "path": "unobserved.txt",
    "change": "modified",
    "added_lines": null,
    "removed_lines": null,
    "updated_at": "2026-11-10T12:00:00Z"
  }
]
```

Receiver 根据实际文件绝对路径查询；相对路径只有在可信的原生 cwd 或已绑定工作区内解析后才可探测。已删除文件可以查询其最近的现存父目录。Git 不可用、非 Git 或归属无法验证时省略整个 worktree，不从好友工作区猜测。WSL 盘符挂载路径规范为 Windows 盘符路径，使同一主机上的 Windows/WSL Receiver 使用一致的根目录键。

查询是有界、可缓存的本地元数据查询，不扫描 Git 变更来冒充当前会话的文件记录。只处理 Harness 已实际观察到的文件；原生接口未提供的子代理文件不会因此被补造。

同目录切换分支仍属于同一 worktree；按上报节拍刷新 branch/head，不能沿用启动时的旧值。元数据变化递增 work revision，不重新计入文件行数，也不修改文件的最近编辑时间。会话重置和接收端租约、代次围栏保持原规则。

Hub 校验后将元数据与工作快照一并存入现有 JSON，桌面 `GetReceiverWorkAsync` 原样返回，无数据库迁移。它仍属于仅桌面可读的工作面板，不进入 Harness HTTP/MCP 查询、日志或同步响应。

客户端按 `file.worktree.path` 与该好友 `workspace.applied.host_name` 分组。无文件归属时放入“未提供 worktree”，好友工作区只显示为环境提示。不能把成员工作区根目录赋给该好友所有文件，也不能按 branch 名称合并不同工作树。

部署需要支持该能力的租户服务、三个 Receiver 共用的新 common 实现，以及读取文件字段的桌面客户端。只更新客户端或主楼源码不会使运行中的服务和 Receiver 产生该字段。旧快照可以继续显示未知，只有可信路径可用时才补探测，不凭环境信息回填。
