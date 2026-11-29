# 从公司连接家中 WSL 的 Hub

本指南使用 Cloudflare 固定域名 Tunnel：公司 Windows 客户端 → 已有 HTTP 代理（可选）→ `https://hub.example.com` → Cloudflare → 家中 WSL 的 cloudflared → `http://127.0.0.1:5617`。公司端只设置 Hub 自己的连接方式；无需安装 WARP、VPN 或 cloudflared，也不修改 Windows 网络设置。

这是操作指南和配置样例。本次代码验证没有创建真实 Tunnel、购买域名、更改 DNS 或安装服务；公司代理和家中出口的实际连通性仍需在部署时验证。

## 域名与准备

域名可以继续在阿里云注册和续费。将域名添加至 Cloudflare Free，按其 [完整 DNS 接入步骤](https://developers.cloudflare.com/dns/zone-setups/full-setup/setup/) 在注册商处更换为 Cloudflare 分配的权威 NS。迁移前保留已有 DNS 记录，并按官方说明处理原 DNSSEC 配置；这会影响整个域名的解析，操作前核对现有网站和邮件记录。

固定公网主机名使用一级子域名，例如 `hub.example.com`。等待域名状态 Active 和 [Universal SSL](https://developers.cloudflare.com/ssl/edge-certificates/universal-ssl/) 证书可用。公网 HTTPS 证书由 Cloudflare 提供，WSL 仍只监听本机 HTTP；此方案无需另买 ECS 或公网 IP。Tunnel 有免费方案，域名注册和续费单独计费，购买时核对续费价格。[Tunnel 官方说明](https://developers.cloudflare.com/tunnel/)

家中 Windows 必须保持开机、联网，WSL 与 Hub 服务必须持续运行。先按 [Linux/WSL 服务说明](README.md) 从源码构建并启动服务，状态目录放在 Linux 原生文件系统。不要重建或替换现有服务的数据目录。

在 **家中目标 WSL** 检查本机服务，不附带任何令牌：

```sh
curl --noproxy '*' --fail http://127.0.0.1:5617/health/ready
```

## 在家中 WSL 建立固定 Tunnel

按 [官方下载页](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/downloads/) 安装适合发行版和 CPU 的 cloudflared。下面采用本地管理的 named tunnel；登录和 DNS 操作由账户持有人执行。[官方创建流程](https://developers.cloudflare.com/tunnel/features/locally-managed-tunnels/create-local-tunnel/)

```sh
umask 077
mkdir -p "$HOME/.cloudflared"
chmod 0700 "$HOME/.cloudflared"
cloudflared tunnel login
cloudflared tunnel create harnesshub
```

登录需要在浏览器授权目标域名；WSL 未自动打开浏览器时，可在自己的浏览器打开终端给出的链接。创建结果中的 UUID 用于下方配置。`cert.pem` 和 `<UUID>.json` 是私密凭据，不上传仓库、群聊或截图。

复制同目录的 [cloudflared.example.yml](cloudflared.example.yml) 到 `~/.cloudflared/harnesshub.yml`，替换 UUID、Linux 用户路径和 `hub.example.com`。`credentials-file` 填绝对 Linux 路径，文件权限保持仅自己可读。配置中 `httpHostHeader: localhost` 适配服务已有 Host 白名单；保留服务的认证与 Host/Origin 校验。

样例只公开 `/desktop/v1` 及其子路径，覆盖注册、探测、RPC、文件、事件和续租；其他路径返回 404。此入口供原生客户端使用，没有网页界面，也不公开 Harness HTTP/MCP 接口。[ingress 配置和规则验证](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/do-more-with-tunnels/local-management/configuration-file/)、[源站 Host 参数](https://developers.cloudflare.com/tunnel/reference/origin-parameters/)

```sh
chmod 0600 "$HOME/.cloudflared/harnesshub.yml"
cloudflared tunnel --config "$HOME/.cloudflared/harnesshub.yml" ingress validate
cloudflared tunnel --config "$HOME/.cloudflared/harnesshub.yml" ingress rule https://hub.example.com/desktop/v1/connection
cloudflared tunnel --config "$HOME/.cloudflared/harnesshub.yml" ingress rule https://hub.example.com/mcp
```

第一条 URL 应命中桌面规则，第二条应命中末尾 404 规则。核对后创建 DNS 路由并先以前台方式运行：

```sh
cloudflared tunnel route dns harnesshub hub.example.com
cloudflared tunnel --config "$HOME/.cloudflared/harnesshub.yml" run harnesshub
```

Tunnel 从家中主动出站，不要求路由器端口映射。家中出口须允许 cloudflared 到 Cloudflare 的 7844（QUIC 使用 UDP，HTTP/2 使用 TCP）；这与公司客户端通过 HTTPS 443 访问公网是两条不同链路。[网络要求](https://developers.cloudflare.com/tunnel/configuration/)

不要使用临时 `trycloudflare.com` Quick Tunnel 承载 Hub：官方列明其不支持 SSE，而 Hub 的实时事件使用 SSE。[Quick Tunnel 限制](https://developers.cloudflare.com/tunnel/get-started/quick-tunnels/)

## 公司 Windows 客户端

使用包含本次功能的客户端，在“全部设置 → 连接服务”填写：

| 项目 | 值 |
| --- | --- |
| 服务器地址 | `https://hub.example.com`，不带路径 |
| 连接方式 | 公司现有代理可用时选择“HTTP 代理”；可直接访问时选择“直连” |
| 代理地址 | 实际的 `http://主机:端口`，例如 `http://127.0.0.1:7890`；端口必填 |
| 令牌 | 首次连接使用服务初始化令牌；之后留空保留本机已保存的租户令牌 |

代理仅应用于 Hub 到该服务的请求，覆盖注册、测试、RPC、文件、SSE 和续租，不读取系统或环境代理。只支持无需账号密码的 HTTP 代理（HTTPS 目标使用 CONNECT），不支持 SOCKS、代理账号密码和自动 PAC。HTTP 407 会暂停连接并提示处理，不会提示更换租户令牌。证书验证失败也会暂停，不跳过校验。回环目标（localhost、127/8、::1 等）始终直连。

先“测试连接”，成功后“保存并连接”。测试不注册租户，也不保存设置。只改连接方式会重建连接，保持本机 ClientId、租户和令牌。每台电脑仍是独立租户，没有跨电脑同步；不要复制另一台电脑的客户端目录。

该域名不要套交互式 Cloudflare Access 登录页、验证码或浏览器挑战；当前原生客户端没有该登录流程。保留 Hub 自身的 Bearer 认证。不要对 Hub 设置“缓存所有内容”；若已有宽泛缓存规则，为该主机设置 Bypass，避免缓存私有 API。公网 HTTPS 在 Cloudflare 终止，Cloudflare 是这条链路中受信任的服务方。

## 部署核对与故障定位

1. 外网访问 `https://hub.example.com/`、`/mcp` 应为配置末尾的 404。无令牌访问 `/desktop/v1/connection` 应被拒绝；不能返回业务数据。不要把真实令牌放进 curl 命令行、日志或群聊。
2. 在公司客户端完成测试、注册/连接、发送和接收消息、头像/附件传输。让事件连接保持超过 30 秒，确认实时消息仍到达，断网恢复后继续接收。再关闭并打开客户端确认配置与租户保留。
3. 若客户端提示 407，处理公司代理认证要求；若提示 TLS 失败，检查域名、证书和公司代理策略。云端 502/1033 或本机健康检查失败时，分别检查家中 Hub 和 cloudflared 日志。日志分享前检查并移除凭据。
4. 公司可访问域名并不证明家中 Tunnel 可用；家中连通也不证明公司代理支持目标 CONNECT 和长连接。以上核对需在两端实际完成。

手动运行的 cloudflared 用 Ctrl+C 停止；这会中断公网通路，Hub 本机服务继续运行。若不再使用，账户持有人可移除该 DNS 路由。前台验证完成后再另行安排 cloudflared 自动启动；本指南不自动安装 systemd 服务、不启用 WSL systemd、不改防火墙，也不保证 Windows 休眠后仍可访问。
