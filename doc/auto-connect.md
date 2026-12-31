# 自动连接、窗口状态与无密码登录

在“环境与设定 → 高级”中，点击“自动连接窗口与登录设置”右侧的“设置”。也可以运行 `ExHyperV.exe --settings` 直接打开此窗口。增强会话显示缩放和允许虚拟机随宿主机开机启动也在“高级”页。

## 启动 ExHyperV 时的行为

在“虚拟机管理”中为每台目标虚拟机勾选“启动 ExHyperV 时自动连接该虚拟机”。升级后保留原有选择。

- 默认只连接正在运行的目标。关机、已保存、已暂停或正在启动的虚拟机会被跳过。没有可连接的目标时，显示管理界面。
- 勾选“自动连接时允许启动或恢复虚拟机”并保存后，下次打开 ExHyperV 时也会尝试启动已关机的目标或恢复已保存的目标。若“允许虚拟机随宿主机开机启动”已关闭，则仍会阻止自动开机。
- 修改自动连接选项不会更改 Hyper-V 的宿主机开机策略，也不影响手动启动。

同一窗口还可以设置控制台窗口状态、连接成功后是否关闭管理主窗口，以及是否自动登录或解锁无密码 Windows 账户。配置保存在 `%LOCALAPPDATA%\ExHyperV\AutoConnect.json`，日志保存在同目录的 `logs\autoconnect.log`。

## 命令行

- `ExHyperV.exe`：使用保存的设置。
- `ExHyperV.exe --auto-connect "VM NAME"` 本次只连接指定虚拟机，仍遵守自动启动选项和宿主机策略。
- `ExHyperV.exe --no-auto-connect`：本次只打开管理界面。
- `ExHyperV.exe --settings`：打开设置，不进行自动连接。

程序通过 Hyper-V WMI 查询虚拟机状态。对正在运行的目标，优先等待增强会话就绪，60 秒后可回退到普通控制台。默认模式下，若虚拟机在等待期间停止运行，则立即跳过。允许自动启动时，每台目标最多等待 5 分钟，不会强制重启或关机。

## 无密码登录 / 解锁

RDP 连接后延迟 2.5 秒，通过 `IMsRdpClientNonScriptable.SendKeys` 向当前来宾会话发送 Enter，最多两次。收到 `OnLoginComplete` 后立即停止。断开连接或关闭窗口也会取消尚未发送的按键。

这项功能用于连接或重连时显示的无密码登录 / 解锁界面。有密码、账户选择、登录声明等额外步骤仍需人工处理。不会更改来宾密码、注册表、安全策略，也不会尝试猜测密码。登录后在会话内再次锁屏不会持续自动重试；重连可再次触发。

参考：[Microsoft SendKeys API](https://learn.microsoft.com/windows/win32/termserv/imsrdpclientnonscriptable-sendkeys)、[OnLoginComplete](https://learn.microsoft.com/windows/win32/termserv/imstscaxevents-onlogincomplete)。

## 构建与发布

需要 Windows、Visual Studio 的 .NET 桌面开发工具和 Hyper-V / RDP COM 类型库。使用 Visual Studio MSBuild（COM 引用解析需要完整 MSBuild）：

```powershell
MSBuild.exe src\ExHyperV.csproj /restore /t:Publish /p:Configuration=Release /p:RuntimeIdentifier=win-x64 /p:SelfContained=true /p:PublishSingleFile=false /p:DebugType=none /p:DebugSymbols=false /p:PublishDir=publish\
```

部署整个发布文件夹，包括原生运行库；仅复制 exe 可能导致启动失败。自动连接仍需 Hyper-V 管理权限；本项目的管理员运行要求沿用原配置。

## 验证

在本机 Windows 11 增强会话中验证了四种窗口状态、连接后关闭主窗口、无密码登录以及断开后重连解锁。自动登录成功以 RDP 登录完成事件和实际桌面画面确认。没有重启宿主机或改变虚拟机电源 / GPU 设置。
目标虚拟机已有自动连接实例时，再次启动 ExHyperV 会打开管理主界面，不会关闭新实例或重复连接。

设置中可关闭已有连接时打开管理主界面的行为。默认每次连接优先使用增强会话；关闭该选项后沿用手动选择的会话模式。增强会话不可用或连接失败时仍可回退基本会话。
主界面默认进入虚拟机管理页面，可在设置中关闭该开关恢复首页。


## 为每台虚拟机设置启动自动连接

在虚拟机管理页面选择虚拟机，在概览顶部勾选“启动 ExHyperV 时自动连接该虚拟机”。开关立即保存，下次启动生效；可以同时勾选多台，全部取消后只打开管理界面。设置按虚拟机 ID 保存，重命名不影响已有开关。旧版单台自动连接配置会继续生效，并在修改开关时迁移。

已有任意手动或自动连接窗口（或者自动连接正在启动）时，新实例会按全局设置打开管理界面，避免重复自动连接。关闭最后一个连接窗口后可再次自动连接。

Linux 增强会话可以沿用当前 Windows 用户保护的本地凭据，通过单次 loopback 连接转接到 Hyper-V VMBus；不会在来宾网络中新增 RDP 端口。凭据文件、虚拟机配置和个人密码不包含在仓库中。
