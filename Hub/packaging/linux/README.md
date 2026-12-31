# Linux 与 WSL2 独立服务端部署

**简体中文** ｜ [English](README.en.md) ｜ 返回 Hub 文档：[../../README.md](../../README.md) ｜ Windows 部署与更新包：[../README.md](../README.md)

在 Linux 与 WSL2 上仅运行服务端网关 `HarnessHub.Service`。它负责管理按电脑物理隔离的多租户环境：每台注册客户端在私有目录中拥有独立的好友配置、群聊、会话与内部工作进程。WPF 桌面客户端仍运行在 Windows 上，通过「全部设置 → 连接服务」接入此服务端；不同租户之间不进行跨设备聊天同步。

## 使用 Linux 发布包

从 [GitHub Releases](https://github.com/exia1771/CodeParty/releases) 下载 `HarnessHub-Server-<版本>-linux-x64.tar.gz`，解压到 Linux 原生目录。包自带 .NET 运行时，无需安装 SDK（仍需满足 Linux 系统库要求）。

```bash
mkdir -p ~/harnesshub-server
tar -xzf HarnessHub-Server-1.0.3-linux-x64.tar.gz -C ~/harnesshub-server
cd ~/harnesshub-server
./HarnessHub.Service --urls http://127.0.0.1:5617 --data-dir "$HOME/.local/state/harnesshub"
```

前台运行，按 Ctrl+C 停止。包内附带可选 systemd unit；如需注册，请参照下文。开发者仍可从源码构建和更新。

从 Linux / WSL2 的 `Hub/` 目录构建带版本号的发布包（需要 Python 3 和 .NET SDK）：

```bash
python3 scripts/Publish-ServerPackage.py --version 1.0.3 --runtime linux-x64 --output-directory artifacts/release/1.0.3
```

## 直接在 Linux / WSL2 源码目录构建并运行

使用 [.NET SDK 10.0.103+](https://dotnet.microsoft.com/download/dotnet/10.0) 从 `Hub/` 目录构建并以前台方式启动服务，或更新使用同一数据目录的开发服务：

```bash
cd Hub
bash scripts/update-server.sh
```

脚本优先使用 Linux 的 `dotnet`。在 WSL2 中，如果只有 Windows 的 `dotnet.exe`，脚本会使用它发布自包含的 `linux-x64` 产物，并在 WSL 中运行。`--system-service` 更新也支持这个方式。

默认数据目录为 `~/.local/state/harnesshub`，默认监听 `http://127.0.0.1:5617`（可通过环境变量 `HARNESSHUB_DATA_DIR` 与 `HARNESSHUB_SERVER_URL` 自定义）。按 `Ctrl+C` 或向该进程发送 `SIGTERM` 即可优雅停止网关及其所属租户工作进程。

- **权限与进程锁**：新建状态目录权限为 `0700`，生成的 `desktop-access-token` 权限为 `0600`（若已有令牌文件对其他用户开放读写将被拒绝）。独占实例锁保证同一状态目录不会被两个网关进程同时接管。
- **租户隔离与证书**：数据根目录仅保存注册凭证与租户注册表，所有业务数据位于 `tenants/<tenant-id>/`（绝不读取或自动迁移旧版根目录 `harnesshub.db`）。内部工作进程使用临时自签名 HTTPS 证书，网关在内存中严格锁定证书指纹并通过继承环境变量传递临时密钥，不落盘存储私钥。

## systemd 系统服务部署（可选）

同目录提供的 `harnesshub-server.service` 是 `systemd` 单元示例（不会自动安装）。在确认路径与网络配置无误后，可在 Linux / WSL2 源码目录下发布到原生路径 `/opt/harnesshub-server`，再由管理员安装并启用服务：

```sh
cd Hub
dotnet publish app/HarnessHub.Service/HarnessHub.Service.csproj \
  -c Release -r linux-x64 --self-contained true \
  -o /tmp/harnesshub-server-publish \
  -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false \
  -p:NuGetLockFilePath=obj/packages.linux-x64.lock.json
sudo install -d -m 0755 /opt/harnesshub-server
sudo cp -R --remove-destination /tmp/harnesshub-server-publish/. /opt/harnesshub-server/
sudo chmod 0755 /opt/harnesshub-server/HarnessHub.Service
sudo install -m 0644 packaging/linux/harnesshub-server.service /etc/systemd/system/harnesshub-server.service
sudo systemctl daemon-reload
sudo systemctl enable --now harnesshub-server.service
sudo systemctl status harnesshub-server.service
```

该单元采用 `Type=simple`、动态非特权用户（`DynamicUser=yes`）、由 `systemd` 托管的私有状态目录（`StateDirectory=harnesshub`，对应 `/var/lib/harnesshub`）、严格 `umask` 以及故障自动重启。停止时 `systemd` 发送 `SIGTERM` 并等待最多 30 秒完成优雅停机。桌面客户端不控制服务端生命周期，启停请使用 `sudo systemctl stop/restart harnesshub-server`。

后续从源码目录一键发布并重启已安装的 `harnesshub-server.service`：

```bash
# 在 Hub/ 目录下执行，按提示完成 sudo 授权
bash scripts/update-server.sh --system-service
```

管理员需从服务端状态目录安全读取 `desktop-access-token` 并填入已授权的 Windows 客户端；切勿将凭据写入 unit 文件、环境变量文件、命令行参数或公开群聊。非回环地址连接必须通过标准 Kestrel 配置启用 HTTPS 与证书（服务端直接拒绝非回环明文 HTTP）。

## WSL2 与远程连接注意

- **公网固定域名接入**：如需通过 Cloudflare Tunnel 从外网（例如公司电脑）安全连接家中 WSL2 的 Hub，请参考同目录的 [CLOUDFLARE.md](CLOUDFLARE.md) 与 [cloudflared.example.yml](cloudflared.example.yml)。
- **WSL2 原生路径与生命周期**：请将程序与状态目录放在 WSL 发行版原生路径（如 `/home/<user>/.local/state/harnesshub`）。当 WSL2 的 localhost 转发可用时，同机 Windows 客户端可直接连接 `http://127.0.0.1:5617`。注意 WSL 实例会随 WSL 或宿主 Windows 关机/休眠而停止。

## 运行时验证

在 Linux / WSL2 下可从源码目录构建后执行以下隔离测试（使用临时状态目录与动态回环端口，不占用 5617 端口或真实用户目录）：

```bash
cd Hub
dotnet publish app/HarnessHub.Service/HarnessHub.Service.csproj \
  -c Release -r linux-x64 --self-contained true \
  -o /tmp/hub-linux-test -p:NuGetLockFilePath=obj/packages.linux-x64.lock.json
cp packaging/linux/harnesshub-server.service /tmp/hub-linux-test/
python3 scripts/Test-LinuxServer.py /tmp/hub-linux-test
python3 scripts/Test-TenantIsolation.py --executable /tmp/hub-linux-test/HarnessHub.Service --output-dir /tmp/hub-isolation-test
```

同时也可直接运行平台无关的服务端与 ACP 测试：

```bash
cd Hub
dotnet test server/tests/HarnessHub.Server.Tests/HarnessHub.Server.Tests.csproj -c Release
dotnet test connectors/acp/tests/HarnessHub.Acp.Tests/HarnessHub.Acp.Tests.csproj -c Release
```

参考资料：[.NET 发布指南](https://learn.microsoft.com/en-us/dotnet/core/deploying/)、[systemd 状态目录与动态用户文档](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html)。
