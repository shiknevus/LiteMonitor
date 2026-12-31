# LiteMonitor 胶囊灵动岛

[English](README.en.md) · Windows x64 · .NET 10 · [发布记录](https://github.com/shiknevus/LiteMonitor/releases)

闲置时屏幕上沿只留一条细线。悬停或单击细线，直接展开选中的监控项。移开鼠标后自动收回。单击指标查看最近 60 秒的趋势。

![贴边细线、单行展开、双行展开与趋势图，使用示例读数](resources/screenshots/island.png)

## 开始使用

从托盘退出旧版后选择一种版本。默认以普通权限运行。新构建的版本号以 [Directory.Build.props](Directory.Build.props) 和程序属性为准。发布脚本会生成 SHA256SUMS.txt。本地构建未签名，请先核对来源和校验值。

| 文件 | 运行条件 | 操作 |
| --- | --- | --- |
| 自包含 ZIP，文件名以 `-standalone.zip` 结尾 | 内含 .NET 10 桌面运行时 | 解压到可写目录，运行 LiteMonitor.exe |
| 精简便携 ZIP，文件名以 `-portable.zip` 结尾 | 已安装 [.NET Desktop Runtime 10 x64](https://dotnet.microsoft.com/download/dotnet/10.0) | 同上 |
| 安装包 MSI | 内含 .NET 10 桌面运行时 | 双击安装，在「开始」中搜索 LiteMonitor |

右键胶囊或托盘图标打开「灵动岛设置」。默认 100 ms、顶部居中、单行、悬停 60 ms 唤出、离开 320 ms 后收回。

| 要做的事 | 操作 |
| --- | --- |
| 调整展开内容 | 在「监控项」中勾选或点击「只选可用」，选中一行后按 Ctrl + ↑ / ↓ 调序 |
| 调整展开字号 | 在「灵动岛」中设置 12–32 px，默认 16。也可以在展开后按住 Ctrl 滚动滚轮 |
| 控制贴边隐藏 | 顶边细线悬停即展开。取消勾选「收起为贴边细线」后，细线加粗并与顶边留出间距 |
| 查看趋势 | 单击指标，在曲线或时间轴上左右移动鼠标。圆点标出最近的采样，图下显示本地时间和读数。断采处显示「—」。再点指标或趋势图即可关闭 |
| 保持展开 | 点击图钉。右侧向上箭头可取消固定并收起 |
| 切换页面 | 超出屏宽时点击页码或滚动鼠标滚轮 |
| 移动胶囊 | 按住并拖动，可跨屏，靠近左侧、中央或右侧时吸附 |
| 找回胶囊 | 双击托盘图标、再次运行同一程序，或右键选择「移回主屏幕顶部居中」 |
| 更换数据源 | 在「硬件来源」手动选择显卡、网卡或磁盘，重连后可点「重新检测硬件」 |
| 调整清晰度 | 设置界面缩放 80% 至 180%，也可改用带名称的双行胶囊 |

预览按目标屏幕的工作区与 DPI 计算分页，再等比缩小到设置页。单击预览可翻页。字号按系统 DPI 和整体缩放换算，窄屏优先分页，空间不足以容纳单个读数时会自动适配。「应用」保存并立即生效，「取消」舍弃尚未应用的改动。

## 读数与刷新

- 100 ms 是数据刷新目标。Windows 计数器、硬件库、直接 NVML 查询分开运行。耗时查询不会阻塞 Windows 采样，慢速读数有独立的时间戳和过期限制。动画按桌面合成节奏绘制，静止时停止动画时钟。数值变长或单位变化不会移动按钮。
- CPU 使用率按相邻采样间的非空闲时间计算，可能与频率加权读数不同。单处理器组使用 [GetSystemTimes](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-getsystemtimes)，多处理器组优先使用 Windows 汇总计数器。
- CPU 频率、内存、网速、累计流量以及自动模式的磁盘读写通过 Windows 采集。匹配到单张 NVIDIA 显卡时可用 NVML 加速。其他硬件通过 LibreHardwareMonitor 和受支持的固件接口读取。
- 已用内存和内存使用率由同一次物理内存采样计算，可以分别勾选，同时查看 GB 和 %。显存格式可单独选择。
- 总功耗优先读取 Windows 电源计，其次是电池放电功率、平台传感器。**≈ 表示 CPU 封装与独显功耗合计**，未计入屏幕、风扇等部件。电池充电功率和核显功耗不会重复累加。将鼠标悬停在读数上可查看来源，来源改变时重新统计趋势。均值按读数持续时间加权，缺测区间断线。今日流量显示期间新增值。CPU 和 GPU 的频率、功耗变色表示相对峰值的强度，可在「颜色与阈值」重置。
- CPU 封装功耗优先使用 Windows 能耗计。CPU 温度和备用功耗采样根据传感器耗时调整频率。电池和风扇约 2 秒更新，主板约 3 秒，自动模式的磁盘温度约 5 秒。实际间隔还受驱动响应及刷新设置影响。
- 「监控项」列出 27 项及数据来源。设置关闭后按显示需求采集。没有有效读数时显示 —，可通过悬停、点击或「监控项」查看原因。核显温度、主板温度、风扇和电池取决于设备。
- 缺少硬件读数时，可以在「硬件来源」点「授权增强读取…」。只在用户确认 Windows 权限提示后启动独立的传感器读取进程，退出即停止。部分 CPU 传感器需要 [PawnIO](https://github.com/namazso/PawnIO.Setup/releases/tag/2.2.0)。应用和安装包均不会安装驱动。硬件或固件没有提供的数据仍显示为 —。
- 自动模式优先汇总所有磁盘的读写和活动时间。如汇总缺失，会明确标注单盘回退。温度始终来自单盘。同名设备分开列出。旧名称仅在唯一匹配时自动关联，保存后使用设备标识。没有唯一硬件信息时会退回硬件库的标识，重接设备后请复核。
- 默认持续统计当前选中网卡的流量。隐藏网络项时约每秒读取一次，刷新间隔较长时跟随设置。关闭「持续统计今日流量」后可查看已有累计和实时网速。打开设置不会改变累计开关。SMB 扣除默认关闭，仅在单一在线网络接口且计数器可用时估算扣除。
- 换卡时结清旧接口并重建速率基准。长间隔保留连续计数器的字节差，速率不显示尖峰。正常跨零点区间按时间估算分配，超过 10 秒的断档归入恢复当日。设备离线、计数器重置、应用关闭时不追补未知流量。
- [系统活动时间](https://learn.microsoft.com/windows/win32/api/realtimeapiset/nf-realtimeapiset-queryunbiasedinterrupttime)不含睡眠与休眠，快速启动可能延续上一内核会话。电池放电以传感器的充放电方向为准。多电池设备优先显示系统电量，不使用单块电池推算总功耗。

## 文件、迁移与自启

两种 ZIP 均在程序目录保存 `settings.json` 和 `TrafficHistory.json`。安装版带有 `installed.mode`，数据目录为 `%LocalAppData%\LiteMonitor`。便携版同目录升级时先退出原程序，替换程序和说明文件，保留个人数据。安装版若发现旧目录的共享数据且个人目录尚无这些文件，会询问是否导入，原文件保留。

保存前校验主文件和备份，先写临时文件。两份都无效时保留原件并提示。流量变化约每分钟保存一次，正常退出时再保存。相同目录的不同会话只有一个负责累计，其他会话定期同步。保存失败会提示并重试。若启动时无法读取设置，或其他会话已更改配置，程序会保留磁盘上的内容。请在排除占用或修复文件后重启，以最新设置继续。异常日志为 `LiteMonitor_Error.log`，目录不可写时尝试写到当前用户的数据目录。

新建启动项使用当前用户的 Windows 登录启动项，不要求管理员权限。其他副本的启动项不会被接管。迁移旧的 `LiteMonitor_AutoStart` 计划任务时先在原版取消自启。旧任务可能需要原权限才能移除。卸载程序尝试移除执行卸载的用户指向本安装的启动项，升级时跳过，保留个人文件。其他账户需各自取消自启。

## 编译与验证

使用 Windows x64、.NET 10 SDK 和 PowerShell 7.2 或更高版本。常规构建、硬件验证和包启动测试可用普通权限运行。构建脚本会按项目声明还原 WiX SDK。

```powershell
dotnet build LiteMonitor.sln -c Release -warnaserror
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --render artifacts/renders
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --reader
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --writers
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --ui artifacts/ui
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --switch
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --hardware 60
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --profile 120
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --soak
./packaging/Build-Release.ps1 -TestBundles
./tests/InstallerUpgrade.ps1 -PrepareOnly
```

测试项目是控制台程序。默认套件含可控设备、延迟驱动、恢复、统计和几何回归。`--render` 使用示例数据。`--reader` 用同权限子进程验证读取协议。`--writers` 使用独立进程和临时文件验证流量合并、采集权交接与过期设置保护。`--ui` 包含本机硬件名称，仅用于本地检查。`--profile` 为 13 项、100 ms 对照。`--hardware` 为 27 项全量采集。输出中的 SKIP 表示该环境未覆盖。

发布文件位于 `artifacts/releases/<版本>`。脚本会核对版本、两种 ZIP 的文件清单、MSI 升级与卸载条件以及解包内容，单独保存调试符号、源码标识和 SHA-256。`-TestBundles` 还会在独立临时目录实际启动两种程序，检查重复启动、唤醒、收起和退出，不会安装 MSI。`-PrepareOnly` 仅在临时目录从历史提交构建 1.5.1 测试包。完整升级、卸载及登录启动项测试由 Windows 工作流在一次性托管环境中执行。

## 项目来源

本分支基于 [shiknevus/LiteMonitor](https://github.com/shiknevus/LiteMonitor/tree/b6ab0d46ced9a3265c4fbcf0d2c291f3c83f963e)，原项目作者 [Diorser](https://github.com/Diorser/LiteMonitor)。保留上游声明的 MIT 许可。硬件库 [LibreHardwareMonitorLib 0.9.6](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/tree/3d331e3370efb858411f19511373eff65a218701) 使用 MPL-2.0。
