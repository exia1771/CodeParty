# 应用内更新托管

2026-11-22。清单与安装包通过公开只读 HTTP 路由分发，业务 `contract_version` 为 `1.0`。

## 1. 路由

| 路由 | 认证 | 语义 |
| --- | --- | --- |
| `GET /updates/latest.json` | 无 | 返回安装版清单。未配置、清单缺失或校验失败一律 404 `UPDATE_NOT_CONFIGURED`。`Cache-Control: no-cache, no-store`。 |
| `GET /updates/portable/latest.json` | 无 | 返回绿色桌面版清单。缺失及缓存行为与安装版一致。 |
| `GET /updates/packages/{file_name}` | 无 | 返回清单当前或历史版本化安装包。支持 `Range`、`If-None-Match` / `ETag`、`Last-Modified`，`Content-Length` 为实际字节数。 |

租户网关从服务程序旁的 `updates/` 目录读取清单与安装包。桌面可以在登录前检查更新，网关直接返回文件。发布脚本将更新源写到应用发布目录之外。

## 2. 清单

```json
{
  "schema_version": 1,
  "product": "Code Party",
  "channel": "stable",
  "version": "1.0.1",
  "released_at": "2026-11-21T16:52:42.716Z",
  "release_notes": "……",
  "minimum_supported_version": "1.0.0",
  "package": {
    "file_name": "HarnessHub-Setup-1.0.1.exe",
    "download_path": "/updates/packages/HarnessHub-Setup-1.0.1.exe",
    "sha256": "64位小写hex",
    "size_bytes": 7644481,
    "content_type": "application/vnd.microsoft.portable-executable",
    "install": {
      "kind": "inno-setup",
      "silent_arguments": "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
      "requires_elevation": true,
      "restart_application": true
    }
  }
}
```

- `download_path` 必须逐字等于 `/updates/packages/{file_name}`，不接受绝对 URL、查询串或重定向；客户端以当前服务端 origin 同源拼接。
- 安装包使用安全的 `.exe` 文件名。绿色包使用 `HarnessHub-Portable-<MAJOR.MINOR.PATCH>-win-x64.zip`，`content_type` 为 `application/zip`。
- `sha256` 为 64 位小写十六进制。`size_bytes` 介于 1 字节和 512 MiB 之间。客户端在完整下载后校验两者。
- `minimum_supported_version` 是可选的建议最低版本，采用 SemVer。
- 安装版使用 `install.kind=inno-setup` 和 `requires_elevation=true`。绿色版使用 `install.kind=portable-zip`、`requires_elevation=false` 和 `restart_application=true`，`silent_arguments` 省略或为 `null`。
- `silent_arguments` 必须与共享常量 `UpdateInstall.DefaultSilentArguments` 逐字相等。安装器会提权，客户端必须使用本地固定常量，不直接执行清单里的任意参数。
- 未知可选字段由客户端忽略；清单校验失败时 Hub 返回 404，而不是把不可信内容透传给客户端。

品牌统一后新清单、安装器和便携包的 `product` 均为 `Code Party`。服务端以及新客户端仍能读取此前发布的合法旧品牌清单和 build-info；不更改 AppId、包文件命名、安装路径或更新路由。原有客户端的产品名校验为旧版本编译时常量，因此首次切换至新品牌客户端需要通过新版完整包（安装器或便携包）升级一次；之后恢复正常应用内更新。

## 3. 能力位 `entries.updates`

`/desktop/v1/connection` 的 `meta.entries.updates` 与 `/api/v1/meta` 的 `data.entries.updates` 都是 JSON 布尔。兼容旧桌面的严格反序列化：

- 只有请求带 `X-HarnessHub-Updates: 1` 时，Hub 才返回 `updates: true`；
- 缺头时整个字段省略（`JsonIgnore(WhenWritingDefault)`），不返回 `false`；
- 该位表示“当前 Hub 构建支持更新入口”，与是否有新版本无关。没有清单仍是 404。

新桌面应在常规 RPC 与连接探测请求头统一带该头，并把字段缺失当作 `false`。

## 4. 发布与部署

```powershell
& ./scripts/Publish-Update.ps1 -Version 1.0.1 -ReleaseNotesFile docs/releases/1.0.1.md
& ./scripts/Publish-PortableUpdate.ps1 -Version 1.0.2 -ReleaseNotesFile docs/releases/1.0.2.md
```

- `-Version` 同时传给 `dotnet publish` 的 `Version` / `InformationalVersion`、安装器 `AppVersion`、`build-info.json` 和 `latest.json`。`-SkipPublish` 复用旧产物时脚本会校验三者一致，不一致直接失败。
- 更新源默认 `artifacts/updates/<channel>`，位于发布目录之外，避免 Inno 把上一次的安装包再打进新安装器。
- 先写 `packages/HarnessHub-Setup-<version>.exe`，再写临时清单并原子替换 `latest.json`。同版本包已存在但字节不同（SHA-256 或大小不一致）时报错，不覆盖，避免破坏断点续传。
- 部署时将版本化安装包写入服务程序旁的 `updates/packages/`，再将临时清单重命名为 `updates/latest.json`。保留已发布的版本包供正在下载的客户端使用。
- 绿色包包含 Windows x64 桌面程序和运行时。使用同一更新源目录发布时，ZIP 写入 `packages/`，绿色清单写入 `portable/latest.json`。部署 ZIP 后再更新 `updates/portable/latest.json`。

## 5. 安装器约定

- 静默安装使用固定参数并保留 `skipifsilent`，不自动拉起客户端；成功后由客户端按卸载键 `InstallLocation` 启动安装目录里的 `HarnessHub.Host.exe`。
- 安装前探测 `HarnessHub` 服务：原本运行则停止并等待，替换文件后恢复；原本停止则保持停止；便携版首次安装不注册、不启动服务。
- 服务停止失败会中止安装并保留旧文件；服务恢复失败时安装仍成功、退出码 0，并在 `{app}\service-restart-failed.txt` 写入原因，客户端可据此提示。

## 6. 绿色版约定

- 绿色版使用独立清单。清单缺失时在设置页显示当前服务未托管绿色更新。
- 更新辅助进程按普通用户权限运行。当前目录可写时，校验并暂存 ZIP，等待桌面退出后仅替换桌面程序文件，再从原目录启动。个人配置和独立的 `service/` 子目录保留。

## 7. 官方 GitHub Releases 渠道（2026-11-29 增补）

- 客户端默认支持从官方仓库 `exia1771/CodeParty` 的 GitHub Releases 检查与下载更新，也可在「全部设置 → 应用更新」切换为「当前连接的 Hub」（`/updates/...`）。
- Tag `vX.Y.Z` 发布工作流生成独立 Windows x64 Server ZIP（`HarnessHub-Server-<version>-win-x64.zip`）、Linux x64 Server tar.gz（`HarnessHub-Server-<version>-linux-x64.tar.gz`）、便携桌面 ZIP（`HarnessHub-Portable-<version>-win-x64.zip`）、`portable-latest.json`（仅稳定版）和 `SHA256SUMS.txt`。不再生成安装器或安装版 `latest.json`；安装版更新契约保留兼容。预发布版仍分发三个包。
- 客户端硬编码官方仓库地址 `https://github.com/exia1771/CodeParty/releases/latest/download/{latest.json|portable-latest.json}` 与版本化资源 `.../download/v<version>/<file_name>`，不读取、不接受任意清单 URL 或外部仓库。
- GitHub 请求使用独立 HTTP 客户端（禁用 Cookie、禁用自动重定向、绝不发送 Hub 令牌/ClientId/Hub 请求头），仅允许 HTTPS 且经固定 GitHub 发布域名白名单（`github.com/exia1771/CodeParty/releases/...`、`objects.githubusercontent.com`、`release-assets.githubusercontent.com`、`github-releases.githubusercontent.com`）校验后的有限次跳转；下载后仍执行完整的大小、SHA-256、安装参数常量与便携 ZIP 白名单校验，并始终提供安全的官方 Release 页面浏览器跳转作为兜底入口。


## 8. 客户端版本识别（2026-12-03 增补）

- `build-info.json` 中的 SemVer 是打包版本的权威值；带 build-info 的 `1.0.0` 仍是真实 `1.0.0`，不会因为官方最新为 `0.1.1` 而被当作开发版或静默降级。
- 未从安装目录运行且缺少 build-info 文件时，SDK 默认的 `1.0.0` / `0.0.0` 不是已发布版本的证据。客户端将其识别为未标定开发/绿色构建（内部比较版本 `0.0.0`，可带提交号），显示真实的开发构建来源，并使用绿色版/便携更新通道，因此可更新到已发布的 `0.1.1`。
- 已安装目录与绿色目录仍通过现有卸载注册表路径和 build-info 区分：已安装的无 build-info 构建保留安装版通道，不会被误判为绿色版。build-info 文件存在但损坏、不可读或字段无效时，保持保守的 Assembly 版本，不按开发构建降级。
- 该识别不改变官方 GitHub Releases 地址、HTTP 主机/重定向白名单、代理设置或 SHA-256/大小校验；开发构建也只请求清单，不会自动下载或覆盖正在运行的客户端。
