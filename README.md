# Quectel 网卡模式切换工具 (`net-mode-change`)

面向移远（Quectel）`EC200A` 等 4G LTE 模组的 Windows 桌面图形工具，用于在 **ECM (`usbnet=1`)** 与 **RNDIS (`usbnet=3`)** 之间一键安全切换。

## 功能特点
- **自动识别 AT 串口**：优先选中 `VID_2C7C` 的 `Quectel USB AT Port`，支持 USB 热插拔自动刷新；空闲时不占用串口句柄。
- **一键双向切换**：
  - **ECM (`AT+QCFG="usbnet",1`)**：适合 Linux / OpenWrt / macOS。
  - **RNDIS (`AT+QCFG="usbnet",3`)**：Windows 原生虚拟网卡，插上即识别并消除 `Mobile ECM Network Adapter`（Code 28）感叹号。
- **写入校验与自动重连**：发送写入指令确认 `OK` 后，自动执行 `AT+CFUN=1,1` 重启模块、追踪重连后的新 `COM` 口并在重启后回读 `AT+QCFG="usbnet"` 核验真正生效（兼容 EC200A 等重启前仅返回运行中模式的固件）。
- **拨号快捷控制**：支持 `AT+QNETDEVCTL=1,1,1`（手动拨号）、`3,1,1`（自动重连拨号）、`0,1`（断开拨号）及软重启。
- **默认上网网卡切换**：通过原生 Win32 IP Helper API 毫秒级枚举具有 IPv4 与默认网关的活动网卡，同步调整 IPv4/IPv6 接口跃点数切换默认出口，不禁用网卡；按网卡 GUID 自动备份并增量合并新插入网卡的原配置（重启后也不会错位），支持一键恢复，操作时需要管理员授权。
- **系统网络显示检测与修复 (`Wcmsvc`)**：自动检测 Windows 连接管理器（`Wcmsvc`）是否跟踪当前有线 / 4G RNDIS 网卡，解决拔网线或热插拔后“实际能上网但 Windows 设置页显示未连接/无法访问 Internet”的问题；支持一键重启 `Wcmsvc` 并清理设置缓存，无需重启电脑。
- **分网卡网络测试**：绑定所选网卡的 IPv4 地址与接口索引（`IP_UNICAST_IF`），采用原生 ICMP Echo（零子进程）与网卡专属 DNS 解析结果直连验证本机配置、网关、公网 Ping、DNS 和 HTTPS，避免误测到其他网卡或系统默认 DNS；测试时不使用系统代理。
- **USB 接口实时看板**：直接展示本机 `VID_2C7C` 各接口（`MI_00`～`MI_04`）状态及 Windows 网卡 IPv4，附带设备管理器 / 网络连接快捷入口。
- **AT 日志与快捷指令栏**：完整记录收发日志，支持手动发送自定义 AT 指令（支持 `↑`/`↓` 历史记录）。

## 直接运行
双击发布后的单文件程序：
```text
G:\code\net-mode-change\dist\NetModeChange.exe
```
（依赖本机已安装的 .NET 10 Desktop Runtime，零第三方 NuGet 依赖。）

## 重新编译 / 测试 / 发布
```powershell
dotnet build -c Release
dotnet test tests/NetModeChange.Tests/NetModeChange.Tests.csproj -c Release
dotnet publish -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o dist

# 本地构建 x64 独立版 MSI 安装包（需安装 WiX v5：`dotnet tool install --global wix --version 5.0.2` 与 `wix extension add -g WixToolset.UI.wixext/5.0.2`）
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish/self-contained
.\scripts\build-msi.ps1 -Version 1.1.0 -PublishDir publish/self-contained -OutputPath dist/NetModeChange-v1.1.0-win-x64.msi
```

## CI 自动打包与自动发版
本项目已配置 GitHub Actions 自动化流水线：
- **自动发版（`.github/workflows/release.yml`）**：每次推送到 `main` / `master` 分支（或手动在 Actions 中点击 `Run workflow`）会自动执行单元测试、计算下一个版本号、打包 **x64 标准安装包（`.msi`，内置运行时免装 .NET）**、**便携独立版（`self-contained.zip`）**、**轻量便携版（`framework-dependent.zip`）** 以及 `SHA256SUMS.txt`，打上 Git Tag 并发布到 GitHub Releases。
  - **版本递进规则**：每 10 个小版本自动进位 1 个大版本（`v1.0.0` → `v1.1.0` → … → `v1.9.0` → `v2.0.0` → …），由 [scripts/next-version.ps1](scripts/next-version.ps1) 统一计算并同步回写 `NetModeChange.csproj` 与 `app.manifest`。
  - 如某次提交仅修改文档、不希望触发发版，可在提交信息中加入 `[skip release]`。
  - 如需回写版本提交后继续本地开发，下次推送前执行 `git pull --rebase` 同步远端版本提交即可。
- **PR / 分支检查（`.github/workflows/ci.yml`）**：Pull Request 与非主分支推送自动执行构建、测试并上传 `win-x64` 测试制品。
