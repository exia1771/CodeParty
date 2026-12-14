# 会话正文搜索与历史位置 SE1/SE2

## 当前桌面入口与跨会话查询

主窗左轨搜索按钮和各聊天窗口的 Ctrl+F 打开同一套窗内面板。每个窗口按自己正在查看的分支确定优先级。消息命中按当前分支、同群或私聊的其余分支、其他已列出的群和私聊依次展示，各范围内按创建事件序号倒序。后台任务页沿用当前群或私聊的独立查询。

桌面管理员调用 `SearchGlobalMessagesAsync(projectId, viewedBranchId, otherProjectIds, query, cursor, cancellationToken)`，沿用下文的公开正文和摘要约束。服务端每页排除已归档项目、历史任务会话、已删除分支和已清除的消息。游标固定创建上界并绑定来源项目、浏览分支、项目集合与原词，按范围和序号续读。命中可携带 `branch_title`，回复数按项目和话题共同统计。旧服务不支持该方法时继续使用单项目查询。

只读上下文按命中的项目加载。跨会话定位通过主窗切换左轨归属和浏览分支，旁问在对应的固定分支窗定位。切换浏览位置不改变接收端的主分支。下文的旧入口和独立历史窗口说明保留作历史记录。

2026-11-05：桌面搜索窗口另行调用`IAdminService.SearchBackgroundTasksAsync`检索后台任务记录（receiver-background-tasks.md §6）；群聊本地浏览下其他分支的消息命中可先浏览该分支再跳转，服务端读取规则不变。

日期：2026-11-01；`contract_version=1.0`的兼容新增进程内查询。桌面经ServiceGateway调用IQueryService，不新增HTTP/MCP路由，不将查询词放URL、日志、命令记录或事件。

## 范围与文本

- 搜索命中兼容新增`has_thread`和`thread_reply_count`。HasThread为回复或有至少一条公开回复的根；ThreadReplyCount为命中所属ThreadId的公开回复总数，根与其reply命中同口径，统计所有回复而非仅匹配关键词的回复。服务端按每页不同ThreadId在同project批量SQL GroupBy/Count，仅物化至多页大小的聚合行，不读取整段回复正文、thought或附件；每页重新授权。统计为本次查询时当前公开数据，可包含搜索冻结创建上界后的新回复。缺字段默认false/0，客户端旧reply可由ParentMessageId识别话题、未知数不伪造0条。

当前桌面操作：结果卡片右侧是小图标与精确回复数，悬停说明“查看话题/跳转到会话”；同一固定结果的右键/菜单键上下文菜单提供相同命令。无话题根隐藏topic图标、计数及菜单项，jump保留。菜单从PlacementTarget固定来源VM与hit，不依赖SelectedItem或失效弹窗的继承DataContext。跳转保持窗口/查询/结果/滚动，柔和无描边高亮与原导航规则不变。

- `SearchMessagesAsync(projectId, query, cursor, cancellationToken)`检索当前群/私聊的全部持久化公开Message.Body，包含回复与卡片正文；不读取私有思考过程、附件名/附件内容或关联委托详情。
- 原始Markdown/HTML正文按字面连续子串匹配，不去标签或执行内容。ASCII大小写不敏感，其他Unicode按字面匹配；`%`、`_`、反斜杠不作通配符。关键词不Trim或切词，长度1–200个UTF-16单元，纯空白、NUL、无效代理对拒绝422 VALIDATION_ERROR，错误不回显关键词。
- 结果由独立MessageSearchHitView承载，摘要最多320 UTF-16单元，保留第一次命中的MatchStart/MatchLength（相对摘要的UTF-16偏移，不切断Unicode代理对）。摘要只作为普通文字展示，不能当HTML/Markdown重新解释。没有命中返回空页，不伪造总数。

## 顺序与游标

- 所有消息创建入口同事务记录message.created事件。以该消息创建记录的EventRecord.Seq倒序搜索，首屏固定当前project创建记录上界；后续只取上界内且小于上一边界的记录。排序不依赖同毫秒Guid比较，不用offset，不把后续新消息塞进正在翻的结果。
- 搜索游标独立于普通消息游标，包含版本、project、精确查询词摘要、上界及下一边界；绑定信息不作权限凭据。不包含原查询词，非法/损坏/跨project/换词/不合理边界返回INVALID_CURSOR。各页都重新授权。
- 页大小沿用服务端PageSizeEffective（默认50、最大100），SQL只物化一页加一记录。首版不新增FTS/迁移；用真实SQLite测量扫描开销后决定是否另加索引。

## 独立历史位置

`GetMessageContextAsync(projectId, messageId, openThread, cursor, cancellationToken)`不改主timeline、原分页边、事件游标或未读状态。

Ctrl+F及标题栏入口打开该来源唯一的非模态历史搜索窗口，关键词及结果卡片保持同屏；整条结果不触发预览。卡片右侧图标与上下文菜单提供“查看话题/跳转到会话”，仅有话题时显示topic入口与真实回复数。查看话题显式读取命中MessageId+openThread=true的独立话题窗口，回复保留命中附近上下文。跳转直接导航命中、不预先读取context：重新授权目标，沿普通聊天/话题连续游标加载实际目标，不能插入本接口的孤立窗口。成功保留搜索与话题窗口、关键词/结果/滚动，仅激活并定位来源聊天；不关闭/隐藏/最小化代替保留，必要时解除Owner避免遮挡。源切群/卸载或手动关闭仍取消并清理。上下文分页接口保留但不显示原底部行；关闭仅重置宿主长期VM，允许重开。

- 初始顶层命中显示该主时间线目标及前后最多20条消息；回复命中自动切到所属话题，单独返回Root并在Items返回目标回复及前后最多20条同话题回复。Items按创建记录升序。
- 对顶层命中传openThread=true可进入该话题；Root始终单独固定，Items只包含回复；当目标就是root时先取最新一页回复。没有回复则Items为空且Root可读。
- OlderCursor/NewerCursor分别查询相邻较早/较晚的一页，单页不超过50；游标绑定project、原目标、实际thread/root范围、创建记录上界、方向和边界。返回页面替换独立历史窗口，不能追加进实时聊天制造历史缺口；“回到命中”重新读目标初始窗口。
- 每次请求重查原目标可见性、Root所在project及当前权限；允许返回当前公开附件和准确回复统计，不返回thought。统计在数据库聚合，不先加载整段回复历史。阅读窗口不是模型上下文，不触发消息发送、已读或第二条实时订阅。

## 授权与错误

所有查询先复用LoadProject：管理员也拒绝归档project；Connector须allowlist与当前成员资格同时满足。未知/跨群/不可见/归档project或目标/root统一404 NOT_FOUND，不能泄露其他会话信息。取消停止后续读取/投影，不回填其他会话；错误与测试日志仅含固定代码/字段，不打印查询词或正文。

新增共享接口由集成负责人维护，服务端实现与客户端消费同一DTO。既有查询/HTTP/MCP不改义；本轮仅桌面可达，后续确需远端搜索时独立制定认证POST读入口及日志口径。
