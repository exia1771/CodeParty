# 有序多选与多步骤交互卡片

好友通过现有 MCP `interactions_create` 创建普通问答。Hub 通过 `meta.entries.interaction_forms` 宣告扩展题型。旧版 `text`、`single_choice`、`multi_choice`、`confirm` 的载荷和答复保持原样。

## 有序多选

`kind="ordered_multi_choice"` 使用 `options`、`min_selections` 和 `max_selections`。答复的 `option_ids` 按用户选中的顺序表示位置，取消后后续选项顺位移动。Hub 校验数量、成员关系和重复项，并保持收到的顺序。

## 多步骤

`kind="multi_step"` 使用按展示顺序排列的 `steps`。每步包含唯一 `step_id`、`kind`、标题和该题型需要的正文、选项或数量限制。可用题型为文本、单选、多选、有序多选和确认。`required` 默认 true，显式 false 的步骤可以跳过。

桌面允许在提交前往返步骤，保留本地选择和文字。最后在已有版本校验的答复请求里发送一次 `step_answers`。每个已填写步骤提交一次，按展示顺序排列并覆盖必填步骤。多步骤卡片的答复使用该数组，选项、文字和确认字段位于各自的步骤答复中。

Hub 在一次事务中验证整份答复，失败时保留待回答状态。请求方沿现有 `interaction.answered` 投递与查询读取按步骤保留的答案。普通问答继续沿用普通卡片的安全展示与答复路径。

## 桌面兼容

当前桌面客户端携带 `X-HarnessHub-Conversation-Features: 1`。服务端为旧桌面保留可显示的消息正文，并裁剪扩展卡片字段。旧卡片在新客户端仍使用旧答复格式。验证应覆盖旧卡片读取和答复、混合题型步骤往返、顺序保持，以及真实好友发出后收到结构化回答。
