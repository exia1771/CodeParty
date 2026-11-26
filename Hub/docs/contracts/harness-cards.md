# Harness 自定义会话卡片

卡片是会话消息。Harness决定标题、正文结构、说明详略、选项内容以及何时发起，Hub负责统一左右气泡、Markdown、按钮、键盘/读屏与真实答复。不要为了请好友看看、解释成果或征询意见走固定的评审人/裁定/交接表单。

## 内容格式

复用MCP `interactions_create` 或HTTP `interactions.create`，参数结构相同：

```json
{
  "kind": "single_choice",
  "title": "接下来先看哪一部分？",
  "body_format": "markdown",
  "body": "已完成页面调整。\n\n- **布局**：窄窗口不再溢出\n- **交互**：保留当前阅读位置\n\n可以选一项，也可以直接补充你的想法。",
  "options": [
    { "option_id": "layout", "label": "先看布局", "description": "请另一位好友检查宽窄窗口" },
    { "option_id": "behavior", "label": "先看交互", "description": "检查操作和状态变化" }
  ],
  "allow_text": true,
  "task_id": "当前真实任务UUID",
  "membership_id": "当前真实成员UUID",
  "native_ref": "discussion:由Harness生成的稳定请求标识",
  "expires_in_seconds": 86400
}
```

`body_format`支持`plain`或`markdown`，省略为旧的plain，逐字保留。发送markdown前检查`meta.entries.interaction_markdown=true`。Markdown复用正文已有的标题、段落、列表、代码、表格、链接与安全渲染边界；不执行脚本或UI代码。

通用`kind`继续支持`text`、`single_choice`、`multi_choice`、`confirm`和独立的原生`tool_approval`。选项`option_id`稳定，标签与说明由Harness写，2–20项；多选可设置`min_selections/max_selections`。确认卡使用既有confirm/decline，选项卡使用option_ids。工具审批固定原生动作身份，不把普通确认当作原生工具授权。

卡片可以简短或详细，正文是内容区域，不要求套固定“背景/分析/方案/裁定”模板。需要介绍成果时，用短摘要及清楚的文件/成果引用；不要把整个执行报告塞到卡片展开区。

## 自由协作

找好友讨论可以直接在当前委托中用`messages_send`的`mentions`指定来源群真实Agent ID。服务端会校验并按需加入该委托，消息只唤醒实际目标；不需要给对方reviewer角色，不必走交接或正式评审。

需要用户选择参与者、确认额外工作或补充信息时，可以使用上面的通用卡片。收到用户答复后，由发卡Harness按答复继续对话、真实提及好友、查看效果或修改工作；普通确认不会自动完成任务，也不会自动执行卡片正文中的命令。用户已明确指定的协作不再额外套一张必需审批。

## 验收卡

先提交当前成果、如实收尾业务Run，再读取当前task版本和当前artifact ID。只有`meta.entries.task_acceptance_cards=true`且项目`allow_harness_acceptance_requests=true`时发起：

```json
{
  "kind": "task_acceptance",
  "title": "页面调整已完成，请验收",
  "body_format": "markdown",
  "body": "完成了窄窗布局和操作反馈。\n\n验证：运行了当前项目检查。需要继续调整的地方可以直接告诉我。",
  "task_id": "当前真实任务UUID",
  "acceptance": {
    "expected_task_version": 12,
    "artifact_id": "当前真实成果UUID"
  },
  "allow_text": true,
  "membership_id": "当前真实成员UUID",
  "native_ref": "acceptance:当前成果的稳定请求标识",
  "expires_in_seconds": 86400
}
```

这些示例中的中文UUID占位符必须替换为真实值；版本也必须读取当前值。`body_format`仅在其meta开启时添加。不要使用Receiver保留的`codex:`或`acp:` native_ref前缀。

验收卡只允许当前任务owner发起。只需要既有的发消息/执行参与权限，不要求为了发卡增加`reviews.submit/tasks.finalize`，也不要求先自评审。用户在卡片中点同意，以一次事务答复并完成所绑定任务；拒绝不完成，按用户说明继续处理。用户也可直接在委托内点验收，不受旧裁定设置限制。

卡片绑定的任务版本、成果、验收条目和任务标题由服务端核实并保存快照，正文不能替换这些事实。新成果、版本变化、取消、归档、成员/代次改变或关闭发卡设置会使旧卡失效，需要重新读取后再申请。同一个当前成果不重复堆叠验收卡；重试沿用幂等键和native_ref。

验收卡不能带`action`、`receiver_context`、`operation_context`、`approval_options`或`run_id`，不会生成tool/session/operation grant。只有桌面用户能approve/reject，Harness不能自批。卡片回答和任务完成事实优先于自然语言猜测：已验收后汇报结果即可，不自动重新执行同一委托；未验收不能宣称completed。

旧Hub未声明能力时保留普通聊天/问答能力，说明当前不能发验收卡，请用户直接验收；不要把普通confirm的同意冒充任务已经完成。
