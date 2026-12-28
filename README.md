# LiteMonitor 胶囊灵动岛

[English](README.en.md) · Windows x64 · .NET 8 · [下载 1.5.0-island](https://github.com/shiknevus/LiteMonitor/releases/tag/v1.5.0-island)

闲置时，胶囊自动收进屏幕上沿。鼠标指向细线查看下载和上传速率，移入胶囊展开 12 个常用指标。单击指标查看最近 60 秒的趋势、平均值和峰值。

![贴边、收起、单行展开、双行展开与趋势图，使用示例读数](resources/screenshots/island.png)

## 开始使用

从托盘退出旧版后，选择一种方式安装。应用使用管理员权限读取硬件传感器。程序和安装包均未签名，请核对发布页的 SHA-256。

| 文件 | 适用场景 | 操作 |
| --- | --- | --- |
| [Windows 安装包 MSI](https://github.com/shiknevus/LiteMonitor/releases/download/v1.5.0-island/LiteMonitor_v1.5.0-island-win-x64.msi) | 自带 .NET 8 运行时 | 双击安装，在「开始」中搜索 LiteMonitor |
| [便携版 ZIP](https://github.com/shiknevus/LiteMonitor/releases/download/v1.5.0-island/LiteMonitor_v1.5.0-island-win-x64.zip) | 已装 .NET Desktop Runtime 8 x64 | 解压到本地可写目录，运行 LiteMonitor.exe |

右键胶囊或托盘图标打开「灵动岛设置」。默认 100 ms、顶部居中、单行、悬停 60 ms 唤出、离开 320 ms 后收回。

| 要做的事 | 操作 |
| --- | --- |
| 调整展开内容 | 在「监控项」中勾选或点击「只选可用」，选中一行后按 Ctrl + ↑ / ↓ 调序 |
| 调整展开字号 | 在「灵动岛」中设置 12–32 px，默认 16。也可以在展开后按住 Ctrl 滚动滚轮。收起时的字号保持不变 |
| 控制贴边隐藏 | 指向顶边细线唤出小胶囊，向下移入可展开，单击细线直接展开。取消勾选「贴边自动隐藏」可常驻小胶囊 |
| 查看趋势 | 单击指标，再点一次或点趋势图关闭。无读数时这里显示原因 |
| 保持展开 | 点击图钉。右侧向上箭头可取消固定并收起 |
| 切换页面 | 超出屏宽时点击页码或滚动鼠标滚轮 |
| 移动胶囊 | 按住并拖动，可跨屏，靠近左侧、中央或右侧时吸附 |
| 找回胶囊 | 双击托盘图标、再次运行同一程序，或右键选择「移回主屏幕顶部居中」 |
| 更换数据源 | 在「硬件来源」手动选择显卡、网卡或磁盘，重连后可点「重新检测硬件」 |
| 调整清晰度 | 设置界面缩放 80% 至 180%，也可改用带名称的双行胶囊 |

设置页顶部的预览使用实测数据。调节展开字号时自动预览，也可悬停查看效果、单击翻页。字号按系统 DPI 和整体缩放换算，窄屏优先分页，空间不足以容纳单个读数时会自动适配。「应用」保存并立即生效，「取消」舍弃尚未应用的改动。

## 读数与刷新

- 100 ms 是数据刷新目标。动画按桌面合成节奏绘制，静止时停止动画时钟。数值变长或单位变化不会移动按钮。
- CPU 使用率按相邻采样间的非空闲时间计算，可能与频率加权读数不同。单处理器组使用 [GetSystemTimes](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-getsystemtimes)，多处理器组优先使用 Windows 汇总计数器。
- CPU 频率、内存、网速、累计流量以及自动模式的磁盘读写通过 Windows 采集。匹配到单张 NVIDIA 显卡时可用 NVML 加速。其他硬件通过 LibreHardwareMonitor 和受支持的固件接口读取。
- 已用内存和内存使用率由同一次物理内存采样计算，可以分别勾选，同时查看 GB 和 %。显存格式可单独选择。
- 总功耗优先读取 Windows 电源计，其次是电池放电功率、平台传感器。**≈ 表示 CPU 封装与独显功耗合计**，未计入屏幕、风扇等部件。电池充电功率和核显功耗不会重复累加。单击读数可查看来源，来源改变时重新统计趋势。
- CPU 封装功耗优先使用 Windows 能耗计。CPU 温度和备用功耗采样根据传感器耗时调整频率。电池和风扇约 2 秒更新，主板约 3 秒，自动模式的磁盘温度约 5 秒。实际间隔还受驱动响应及刷新设置影响。
- 「监控项」列出 27 项及数据来源。设置关闭后按显示需求采集。没有有效读数时显示 —，可通过悬停、点击或「监控项」查看原因。核显温度、主板温度、风扇和电池取决于设备。
- 部分 CPU 传感器需要 [PawnIO](https://github.com/namazso/PawnIO.Setup/releases/tag/2.2.0)。安装包和应用不会自动安装驱动。
- 自动模式统计所有磁盘的读写和活动时间，温度取单块磁盘。指定磁盘后统一使用所选磁盘。网速使用选中网卡的字节增量，SMB 扣除选项只影响每日累计值。
- 流量按本地日期累计。休眠后长时间断档、计数器归零等情况不计入瞬时速率。系统运行时间不含休眠。

## 文件与旧版迁移

`settings.json` 和 `TrafficHistory.json` 保存在程序目录。保存时先写临时文件，保留上一份可读取的 `.bak`。流量有变动时约每分钟保存，正常退出时再保存一次。异常信息写入 `LiteMonitor_Error.log`。

若需迁移，可在两个程序都关闭后，把旧目录中的配置和流量文件复制到**尚无个人数据的新目录**。导入会保留有效的监控项、顺序、自定义名称、设备偏好和原刷新间隔。需要 100 ms 时请在导入后确认刷新选项。

不同目录的副本各自运行。程序启动不会接管旧版自启。主动勾选「开机启动此版本」并保存，会将 `LiteMonitor_AutoStart` 计划任务指向本版本。

卸载前如启用了开机启动，请先取消勾选并应用，再从托盘退出。MSI 卸载会保留程序生成的配置和历史数据。

## 编译与检查

使用 Windows x64 和 .NET 8 SDK，在仓库根目录运行。硬件及单文件启动测试需要本地管理员权限。

```powershell
dotnet build LiteMonitor.sln -c Release -warnaserror
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --render artifacts/renders
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --ui artifacts/renders
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --switch
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --hardware 60
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --soak
dotnet publish LiteMonitor.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/win-x64
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --package artifacts/win-x64/LiteMonitor.exe
```

便携包包含上面生成的程序和 packaging 目录中的 guide.txt、third-party.txt。自带运行时的 MSI 使用 [WiX SDK](https://www.nuget.org/packages/WixToolset.Sdk/5.0.2) 构建。

```powershell
dotnet publish LiteMonitor.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o artifacts/standalone
dotnet run --project tests/LiteMonitor.Tests.csproj -c Release --no-build -- --package artifacts/standalone/LiteMonitor.exe
dotnet build packaging/Installer.wixproj -c Release
```

`--render` 使用示例数据。`--ui` 包含真实硬件名称和实时读数，截图仅用于本地检查。`--package` 用临时副本检查单实例和正常退出。

## 项目来源

本分支基于 [shiknevus/LiteMonitor](https://github.com/shiknevus/LiteMonitor/tree/b6ab0d46ced9a3265c4fbcf0d2c291f3c83f963e)，原项目作者 [Diorser](https://github.com/Diorser/LiteMonitor)。保留上游声明的 MIT 许可。硬件库 [LibreHardwareMonitorLib 0.9.6](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/tree/3d331e3370efb858411f19511373eff65a218701) 使用 MPL-2.0。
