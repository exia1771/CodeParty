# 客户端测试

**简体中文** ｜ [English](README.en.md) ｜ 返回 Hub 文档：[../../README.md](../../README.md)

回复时间线使用 `ChatChrome.Checks -- --flat-replies-only`，检查跨页主楼和回复引用、实时投递、回复去重、查看话题的弹窗、定向回复与阅读位置。加 `--screenshots <绝对目录>` 可导出合成窗口截图。`--thread-blocks-only` 检查时间顺序、晚到回复和话题隔离。`--scroll-regression-folded-only` 保留旧入口名，验证发送确认到达前滚走不会被拉回。

输入框会话总计可单跑 `ChatChrome.Checks -- --composer-usage-only`，检查所查看分支、固定窗口、迟到响应、清空历史、旧网关、币种切换、部分与未知费用、微小金额和发送按钮命中。工具栏宽度低于 410 DIP 时整组隐藏，反复缩放时底栏保持单行。加 `--screenshots <目录>` 可导出 `composer-usage-*.png` 合成图。

输入区体验：`ChatChrome.Checks -- --composer-experience-only` 验证 420 DIP 工具栏边界、每会话草稿隔离、扩展 chip 的 Delete/Backspace 移除、附件移除后的焦点归位、阻挡发送的 Enter 提示与双窗焦点隔离；截图导出 `composer-narrow-420.png`、`composer-extension-keyboard.png`、`composer-attachment-removal.png`、`composer-blocked-send.png`、`composer-two-window-*.png`。

工作面板进度：`ChatChrome.Checks -- --work-only` 验证“已完成 2/8 · 当前第 3 步”、仅保留进度环一套主进度、当前异常/运行操作优先、文件全路径 tooltip、折叠后只留当前步骤与点击浮层；截图导出 `work-panel.png`、`work-narrow.png`、`work-panel-dark.png`、`work-panel-highcontrast.png`、`work-collapsed.png`。

成员实时活动使用 `ChatChrome.Checks -- --member-activity-only`，覆盖主窗成员入口、320 / 420 / 680 DIP 缩放、计划与工具、收起面板后的消息与互动卡定位、最终消息去重和切到空分支。另用 `--turn-controls-only` 核对停止与继续，`--live-activity-perf --with-members` 检查合成多好友输入响应。

并发滚动使用 `ChatChrome.Checks -- --live-activity-perf --scroll`。在 720 条合成消息和 360 条历史活动中，同时更新 12 个成员的状态和工具进度，输入文字并双向滚动。预热 5 次后，统计 40 次从输入排队到外层列表报告位移的耗时和 WPF 渲染回调间隔。实际显示帧率需在桌面另测。`--activity-timer-perf-only` 检查续期不会全量刷新、切换轮次仍能更新，`--navigator-only` 检查窄窗隐藏和恢复后的消息标记、宽窗预览避开正文、固定标题与四行纯文本的纵向滚动。

绘制压力测试将上述 `--scroll` 换为 `--wheel`（每秒 20 个滚轮刻度）或 `--continuous`（每秒 1200 DIP 恒速滚动）。12 位成员每 100 毫秒同时更新上下文和工具进度。预热 1 秒，采样 4 秒。`moving_fps` 统计可见消息实际移动的 WPF 帧，`render_fps` 统计不同渲染时间戳，`present_range` 给出与图形提交记录对齐的性能计数器起止值。比较时保持系统滚轮行数、缩放和刷新率一致，同时核对位移和帧间隔。`--navigator-only` 验证普通滚轮、反向、取消和减少动态效果，`--context-ring-only` 验证上下文圆环。

使用 `--live-activity-perf --wheel --frame-trace` 将采样延长到 20 秒。测试结束后输出每帧的性能计数器时间戳、累计 GC 暂停时间（100 纳秒为单位）、UI 线程累计分配字节数、虚拟行清理次数、布局次数、最长调度操作的耗时与优先级、最长调度间隔和调度耗时总和。时间戳和调度耗时按 `frequency` 换算成秒。`batch` 依次记录更新开始、成员更新完成、工具更新完成的时间戳。`reverse_dip` 记录向上滚动时累计的反向位移。加 `--quiet` 时，成员和工具只在预热阶段更新一次。`--snapshot-refresh-only` 单独验证当前轮次优先、历史详情分批复查、重同步和历史游标。

使用 `ChatChrome.Checks -- --shell-render-perf` 在主窗口的 37 个会话之间往返滚动侧栏，`--friends` 在好友页滚动侧栏，`--details` 在群管理弹窗滚动成员列表。测试通过合成服务每 200 毫秒同时更新 12 个成员的状态、上下文和账号配额，沿用实际的 ProjectConnection 刷新路径。预热 8 批后采集 75 批，`--short` 改为 20 批。对比 `moving_fps`、`dip`、`over25`、`over33` 和 `input_p95_ms`。帧率按滚动位置变化的 WPF 渲染回调计，输入耗时从请求刷新到输入优先级回调执行，均不代表显示器扫描时间。加 `--details --verify` 检查稳定列表、排序和移除，单独运行 `--work-updates-only` 验证工作计划复用和隐藏计划时的文件磁贴。

会话顶栏与群管理检查使用 `ChatChrome.Checks`。运行 `--chat-window-edit-only` 验证从会话列表打开群管理，以及主窗口和独立聊天窗的成员列表加号、邀请目标与焦点恢复。运行 `--side-question-only` 验证主输入框旁问、原草稿隔离、确认后开窗、超时重试、克隆定向、顶栏和气泡入口、双栏切换与窄窗。用 `--staged-attachment-send-only` 检查旁问附件取消与提交重放。

成员菜单用 `--friend-menu-only` 核对查看成员活动的开关与定位、编辑入口收敛，以及只有好友与发现能发起全局删除。用 `--member-sessions-only` 检查重开原生会话与仅支持恢复的兼容路径。用 `--friend-receivers-only` 验证编辑好友里的当前会话接收端、目录选择、锁定只读和跨会话隔离。

设置稳定性：`ChatChrome.Checks -- --flat-shell-only` 包含底部菜单和会话顶栏群编辑按钮移除、提示字体、两种关闭偏好下6次关闭重开、120次连续打开、最小化恢复、12次快捷关闭方式和36次双向主题UIA选择；验证共享主题控件尺寸、各自单选同步、选中字对比度、全部设置无关闭项残留、主题缓存复用及资源数不增长。主题计时仅为合成调度耗时，不代表桌面帧率。

卡片展开：`ChatScroll.Checks/CardExpansionChecks`使用实际ChatList/CardHeaderToggle，检查鼠标/焦点与UIA点击展开首3帧标题Y不变、历史收起保持位置、新消息不强制追底，以及主动回底后恢复正常跟随。

公告板吸顶：`ChatChrome.Checks -- --task-conversations-only`包含`DelegationPinChecks`，验证740/400宽点击展开保持原位置、手动滚动到顶部才吸顶、吸顶栏滚轮、右侧UIA收起只作用当前委托、刷新/筛选清理，以及短末卡连续3次展开/收起不累积留白。`--screenshots`导出`delegation-pinned-740/400.png`和`delegation-short-in-place.png`。

委托列表关闭：`ChatChrome.Checks -- --flat-shell-only`包含`DelegationOwnerChecks`，验证普通关闭和原生系统关闭保留主窗状态，以及关闭后注入意外还原时恢复最大化、用户主动还原/最小化/隐藏时不被强行唤醒。注入场景用于验证状态保护，未将其当作用户环境中原生问题的自然复现。

`FriendModelSettingsChecks.CheckApplyDisablesImmediately`验证真实按钮提交期间立即禁用、待回执/已应用选择不重复提交、改选/失败可重试；`FriendConversationMenuChecks`打开实际ContextMenu并经UIA调用，验证“选中甲、右键乙”目标隔离、最新资料版本与群聊/无身份/演示隐藏。

会话分支弹窗用 `ChatChrome.Checks -- --branch-surfaces-only` 验证预览隔离、切换、搜索、改名、多选、主题与窄窗。用 `--branch-manager-only` 检查真实聊天入口、新建、固定分支和聊天记录，用 `--branch-window-lifetime-only` 检查从侧栏打开、返回焦点与独立窗口生命周期。

克隆好友弹窗用 `--clone-window-only` 从分支弹窗和成员菜单进入，验证独立位置与尺寸记忆、来源草稿、角色与模型选择、长提示词内部滚动、350 DIP 窄窗和提交。用 `--clone-only` 追加克隆生命周期与分支隔离检查。加 `--screenshots <绝对目录>` 可导出合成数据截图。

在 Windows 运行 `ChatChrome.Checks -- --member-detail-only`，验证「全部成员」与消息头像共用详情弹窗、拖动与缩放后跨入口恢复位置和大小、活动区复用、任务和工具浮层及 Esc 焦点。加 `--screenshots <绝对目录>` 可导出合成数据的弹窗和任务列表。

头像详情轮次用 `ChatChrome.Checks -- --member-turn-history-only` 验证真实弹层、分页展开、部分统计、切换好友与分支、清除历史、失败重读和旧服务回退。加 `--screenshots <绝对目录>` 导出合成数据的折叠、展开及中英文弹层截图。`--receiver-cost-only` 另验最近一轮与实时数据的区分和金额格式。

群管理和邀请使用 `ChatChrome.Checks -- --group-management-only` 检查成员搜索、接收端筛选、根外确认、空列表刷新、草稿保留和分栏记忆。群管理、邀请、新建会话、好友与发现、会话分支、克隆好友共用 `PopupPaneSplit`，分别保存左栏比例。拖动分隔线或聚焦后按左右方向键调整，按 Esc 取消拖动，双击恢复默认比例。缩成单栏不改写偏好。

新建会话使用 `ChatChrome.Checks -- --create-popup-only` 从主窗打开，检查双栏与窄窗、好友筛选、工作区草稿、根外确认、拖动和八向拉伸、位置尺寸恢复。该用例也会模拟耗时的首次布局，验证弹窗从首帧开始淡入、只缩放卡片、快速关闭后重播，以及中途开启减少动态效果时立即归位。用 `--remote-picker-only` 检查路径补全、键盘导航、输入防抖、过期结果、拒绝访问及旧接收端兼容。两组均使用合成数据，可加 `--screenshots <绝对目录>` 导出截图。

可拖动弹窗通过 `new PopupCardPlacement(this, Workspace, Card, layout, ...)` 自动入场。每次打开创建一个实例，切换主题重新挂载时不会重播。常驻的内层表单用 `Motion.AttachDialog(遮罩层, 卡片)`，无独立遮罩的卡片用 `behaviors:Motion.PopOnShow="True"`。原生二级窗口沿用 `HubWindow` 或 `MemberPanelWindow`，正文自动淡入，外框由 Windows 处理。这些入口都遵循减少动态效果设置。用 `--create-popup-only` 检查窗口与表单的入场和取消。

用 `--friends-popup-only --measure-entrance` 通过主窗按钮打开合成好友界面，测一次首次打开和五次重开。输出从点击到首个渲染回调、编辑器显示、开始缩放和结束的毫秒数，以及不同缩放值数量和动画期间回调间隔的中位数、最大值。采样按 WPF 渲染时间戳去重，不能据此推算显示器实际帧率。

好友与发现弹层用 `ChatChrome.Checks -- --friends-popup-only` 从主窗打开，验证双栏与窄窗切换、拖动与拉伸后的位置和尺寸恢复、添加弹窗、凭证历史独立滚动、高亮行命中、切换好友时布局稳定与过期回包隔离、原位搜索、角色和模型下拉框、思考档位渐变、草稿保护、保存和 Esc 关闭。加 `--screenshots <绝对目录>` 可导出浅色、深色和不同速度下的合成截图。用 `--friend-receivers-only` 检查接收端配对、默认端切换和仅为新会话保存速度。

好友模型设置用 `ChatChrome.Checks -- --friend-model-only` 检查模型目录缓存命中与手动刷新、加速能力与保存条件、资料保存、取消、部分失败重试、外部改名冲突、接收端选择、空目录、级别联动和延后回执。加 `--screenshots <绝对目录>` 导出合成数据的编辑窗口和模型面板。

会话模型选择器用 `--model-picker-perf-only` 测三人窗口首次点击与 8 次重开的处理时间、分发器空闲时间、返回时可见行数及波形更新频率。渲染回调频率不代表显示器帧率。用 `--model-picker-save-only` 检查多好友自动保存、Esc 放弃本次修改、忙碌延期、失败回退和分支隔离。用 `--model-picker-window-only` 检查复用好友页预热的模型目录、手动刷新、下拉框与面板分层关闭、焦点归位、标题横拖与位置记忆、窗口拉伸与尺寸记忆、好友筛选、拖动取消和键盘操作。`--model-picker-track-only` 验证头像与模型图标、各行刻度、音名和速度文字对齐、加速时整条波形变化、切换模型时滑块与高亮线同步过渡、单音波形、窄窗及主题。`--model-speed-only` 验证快速模式动效、减少动态效果和原生速度回执。均可加 `--screenshots <绝对目录>` 导出合成截图。

客户端 Agent 在此添加 ViewModel、交互与原生 UI 检查；新增项目由集成负责人加入解决方案，依赖版本集中管理。

测试通过共享接口的测试替身验证展示，不引用 server 实现，不把演示数据称为真实 Harness 联调。

以下原生WPF检查程序在Windows上运行，使用合成消息、临时文件和独立测试窗口，不读取用户数据库：

| 检查 | 运行方式 | 覆盖 |
| --- | --- | --- |
| ResourcePaths.Checks | `dotnet.exe run --project client/tests/ResourcePaths.Checks` | 路径解析、资源索引、文件树/拖入、工作区卡片和文件链接焦点 |
| ChatScroll.Checks | `dotnet.exe run --project client/tests/ChatScroll.Checks` | 快速切源首帧、旧定位取消、历史锚点、新消息计数和窗口重载 |
| SelectableMessages.Checks | `dotnet.exe run --project client/tests/SelectableMessages.Checks` | 只读正文选择、资源链接和异步重绘兼容性 |
| ChatChrome.Checks | `dotnet.exe run --project client/tests/ChatChrome.Checks` | 左栏整行命中、私聊真实状态、思考区独立滚轮和实际布局 |
| ConversationResume.Checks | `dotnet.exe run --project client/tests/ConversationResume.Checks` | 最近连接有界休眠、原对象恢复、未读交接、失败重试与取消/删除/退出竞态 |

气泡分组排版：`ChatChrome.Checks -- --bubble-layout-only` 使用真实 ChatView 的连续好友/自己消息，检查第二段起隐藏头像/名字/身份色洗色/色脊、收起重边框、保留第一段身份色和浅/深/高对比/420 窄窗；`--bubble-layout-perf` 用 240 条合成分组消息打印首帧就绪、滚动布局 p95/max 与已实现行数（仅合成 Dispatcher 布局，不代表桌面帧率）。截图导出 `bubble-groups-light/dark/highcontrast/narrow/mine-*.png`。

好友正文底纹：`ChatChrome.Checks -- --bubble-tint-only` 使用真实 ChatView 检查不同好友的淡色底纹可区分、同一好友跨消息与重载稳定，浅深主题下正文/链接/选区对比度，以及高对比度回退系统底色；`--screenshots <绝对目录>` 导出 `bubble-tint-light/dark/highcontrast.png`。

聊天气泡过渡：`ChatChrome.Checks -- --bubble-transition-only` 用真实 ChatView 与合成消息检查新普通气泡/活动气泡入场、活动气泡退场快照、活动转最终消息的视觉衔接、减少动态效果、切会话与翻历史不重播、离屏到达不延迟重播，以及连续到达/退场时滚动锚点、追底和输入不被动画改动；同时测量 4 条可见气泡同时/连续退场的抓图耗时与合成帧间隔，检查退场时立即滚轮滚动或远距离滚动不会在视口留下残影，并验证消息正文/活动轨迹的内层滚动不会移动外层退场残影。动画只作用于透明度与位移，并可在完成、虚拟化回收和减少动态切换时立即归位。

`--ui-phase1-only` 可设 `HARNESSHUB_NAVIGATOR_TIMING=1` 输出 CheckNavigator 标记读取/重试时间与固定 550ms 窗口内的实际内容；仅用于时序诊断，不改变等待或门禁。

`ChatChrome.Checks -- --switch-benchmark`使用真实ChatView与长合成正文/代码连续切换，记录首个可见帧、最大帧间隔、可见错误位置帧数及原生Document引用复用，并检查从历史返回和高于视口的末条；默认检查另含原生列表缓存的LRU/删除/宿主清理。

`ChatChrome.Checks -- --real-switch-benchmark`用真实`MainWindowViewModel.OpenConversation`、`ProjectConnection`和`ChatView`驱动合成群聊/私聊、冷/热返回及快速连点，记录选择同步耗时、Dispatcher恢复、首可见帧和最大帧间隔；分支场景走真实`ConversationBranchesViewModel.RequestSwitchCommand`，并断言快速切换后内容属于最后选中的会话/分支。只使用合成数据。

默认检查中的`ChatSwitchCoverChecks`验证选择前遮罩、目标历史等待、快速切换与旧完成、不同RenderingTime帧后揭罩、三套主题不透明背景和空会话/卸载。`--screenshots <绝对目录>`可导出`switch-loading.png`合成加载界面。ConversationResume另验证初始snapshot/page加载等待、失败结束与取消owner隔离。

`SelectableMessages.Checks/LinkGeometryChecks`比较异步文件链接发现前后及文档脱树重挂接的实际字符坐标、字体和高度；`ChatChrome.Checks/ChatLinkSwitchChecks`比较窄/宽真实ChatView连续三次缓存返回时普通路径及代码路径的位置，防止链接确认后字距/换行偏移。

这些检查不代替真实鼠标拖选、中文IME、屏幕阅读器或多DPI人工验收。

群消息参与开关：`ChatChrome.Checks/GroupNotificationChecks`使用实际群设置模板验证默认关闭、UIA切换、双向草稿与私聊隐藏；`--screenshots <绝对目录>`导出`group-notifications-settings.png`。`ConversationResume.Checks`验证真实提交路径的null/true/false字段、无变化不提交、保存前不修改服务状态、版本冲突回填、旧版本保护，以及后台事件/初次快照/休眠恢复同步。

连接服务（2026-11-08 服务端/客户端拆分；2026-11-26 独立代理页）：`ChatChrome.Checks -- --server-connection-only`（默认检查也包含）用回环假桌面服务（原始 TCP，不需 URL ACL）验证地址规则、令牌 DPAPI 保存与开发启动默认值、不可用代理阻断时打开「全部设置 → 代理」、测试连接不改当前连接、令牌无效不重试、离线自动重试，以及代次切换：每次保存/重连新建 factory、先通知 Switching 再释放旧代次、切换前发起的调用仍指向旧服务器且迟到失败不会把新连接改成离线、切换后调用只到新服务器。只用临时客户端目录，不连接真实服务或用户数据。

Decision API 与独立代理界面（2026-11-26）：`ChatChrome.Checks -- --decision-only`（默认检查也包含）使用 `IAdminService` 内存替身与真实 `AllSettingsWindow`、`DecisionProviderEditWindow`、`DecisionRuleSetEditWindow`、`DecisionProjectRulesWindow`、`DecisionImportWindow` 与 `ActivityOverflowView`，验证旧 Hub 无 `decision-api/1` 能力时的降级提示与群聊按钮隐藏、A 型二级导航展开、Provider 新建/草稿测试/只写密钥/单活切换与全部停用、命名预设只读展开/弹窗编辑/两步删除确认、服务端代理校验保存、主窗与弹出群聊窗的 Decision 按钮/规则窗口/SSE 版本刷新、以及预设导入弹窗对当前群聊不可用好友的预览与替换模式显式确认；`--screenshots <绝对目录>` 导出合成界面截图。不连接真实服务、不读写用户库、不调用真实外部 Provider。
