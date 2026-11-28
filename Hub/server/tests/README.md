# 服务端测试

**简体中文** ｜ [English](README.en.md) ｜ 返回 Hub 文档：[../../README.md](../../README.md)

当前包含真实 SQLite 文件与 HTTP TestServer 的服务端测试，不使用 EF Core InMemory。

## 覆盖范围

- 契约反序列化拒绝未知字段、缺失必填项和数字字符串。
- 运行报告示例通过 Draft 2020-12 Schema 校验，错误版本与非法空值被拒绝。
- Bearer 认证、撤销 Connector、Host / Origin、跨项目 404 与外部伪造管理员操作被拒绝。
- 幂等键重放返回首次结果；相同键不同请求返回 409；同键只写入一个事件。
- 两个并发 claim 最多产生一个 Run。
- 普通消息不改变任务状态或版本；父任务取消与并发委派后不留下未取消的业务后代。
- 完整的 claim → started → finish → artifact → review → complete 生命周期。
- 过期 Review 与必需 check 证据的拒绝路径。
- snapshot cursor / 持久事件重放 / 外部 SSE Last-Event-ID。
- usage-scenarios、report 去重 / 冲突 / 回归 / 校正、usage group、span 深度、context over_limit、429 限速。
- 官方 MCP 客户端初始化、固定 25 工具面、MCP ↔ HTTP 同一服务映射、业务错误码与未认证拒绝。
- 项目（群）成员：建群选好友 / 旧行为回填、邀请移出幂等与事件、allowlist 授权、非成员读写拒绝、在途 Run 收尾、提及 / 委派 / 交接 / 评审目标校验、归档成员与 UpdateProject。

## 运行

```powershell
dotnet test server/tests/HarnessHub.Server.Tests/HarnessHub.Server.Tests.csproj
```

测试数据库写入系统临时目录并在测试结束时删除，不写入仓库。新增测试项目由集成负责人加入解决方案。
