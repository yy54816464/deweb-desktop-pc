# Development

## Prerequisites

- .NET 8 SDK
- Windows 10/11 x64
- Microsoft Edge WebView2 Runtime
- Node.js 20+（Assets 签名脚本）
- WiX 5（生成 MSI 时需要）

## Build

```powershell
# 可选：显式指定本机工具
$env:DOTNET_EXE = "dotnet"        # 或 dotnet.exe 的绝对路径
$env:WIX_EXE = "wix"              # 或 wix.exe 的绝对路径
$env:DEWEB_SIGNING_KEY = "<外部签名私钥路径>"

dotnet build .\DeWebPcShellPoc.csproj -c Debug
dotnet build .\DeWebPcShellPoc.csproj -c Release
```

Debug 构建跳过发布用 Assets 完整性校验，适合开发。

## Release

官方 Release 构建需要：

- 与 `TrustKeys.UpdatePublicKeyBase64` 匹配的更新签名私钥
- Assets 签名

私钥不得放入项目目录。构建脚本要求：

```powershell
$env:DEWEB_SIGNING_KEY = "<update-private.pem>"
powershell -ExecutionPolicy Bypass -File .\build-release.ps1 -Version 0.1.18
```

签名私钥缺失时，Release 不应用于发布。

## 数据与卸载

运行数据位于 `%LOCALAPPDATA%\DeWEB`。MSI 卸载会在 RemoveFiles 前运行
`DeWebPcShellPoc.exe --cleanup --quiet`，**删除这些运行数据**（钱包 profile、站点会话、
布局、链上水位等）；升级（`UPGRADINGPRODUCTCODE`）不会触发清理。需要保留数据时不要通过
MSI 卸载，改为手动删除程序目录。

## Tests

```powershell
DeWebPcShellPoc.exe --selftest
DeWebPcShellPoc.exe --site-selftest --site https://example.com/ --chain xlayer
DeWebPcShellPoc.exe --reset-chain-watermark   # 关闭应用后运行；清除 updatedAt 回滚水位
DeWebPcShellPoc.exe --cleanup-profiles        # 关闭应用后运行；删除 per-site WebView2 profiles（会登出站点 Cookie）
```

## Main document hash

主容器始终跟随 X Layer 链上当前 `fileInfo.sha256`（2 家独立 RPC 共识），与手机端一致；不再提供严格固定/policy 模式。

## Packaging

```powershell
.\build-release.ps1 -Version 0.1.0
.\build-installer.ps1 -Version 0.1.0
```

`build-installer.ps1` 会调用 `build-checksums.ps1`，生成与 ZIP/MSI/policy
一致的 `SHA256SUMS-<version>.txt`，并清理 `.wixpdb`。

## License

MIT，见 `LICENSE`；第三方组件见 `THIRD_PARTY_NOTICES.md` 和 `licenses/`。
