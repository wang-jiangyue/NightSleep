# NightSleep 强制版

到点自动锁屏，到点自动解锁。锁屏期间挡 Win 键、Alt+Tab、Alt+F4，任务管理器也打不开，进程被杀会自动拉起。

**强制版**：锁屏时段写死在程序里，界面只能查看，没有任何修改或卸载入口——要改时段，只能改源码、重新编译、重新安装。

- 锁屏时段：`13:00 – 14:00`、`22:00 – 次日 06:00`（每天）
- 不提供：卸载按钮、卸载程序、改时段界面、改时段的命令行

![界面](docs/screenshot.png)

## 下载

到 [Releases](../../releases) 下载 `NightSleep-Setup-2.0.0.exe`。

## 安装

1. 双击 `NightSleep-Setup-2.0.0.exe`
2. 点「安装」（会请求管理员权限，点「是」）
3. 装完自动创建桌面快捷方式，锁屏计划任务同时生效

安装位置 `C:\Program Files\NightSleep`，开始菜单也有快捷方式。从 1.x 覆盖安装时，会顺手清理旧版的 `uninstall.exe`、注册表卸载项和 `%LOCALAPPDATA%\NightSleep` 里的旧配置。

> 安装包没有代码签名证书，Windows 可能提示"未知发布者"：点「更多信息」→「仍要运行」即可。

## 用

打开程序只能看，不能改：

- **锁屏时段**：两张时间卡（13:00 → 14:00；22:00 → 06:00，标着"次日"）。右上角写着"固定时段 · 不可修改"。
- **状态卡**：绿字"当前不在时段内 · 下次锁屏时间"或红字"正在锁屏 · 解除时间"；下面显示锁定进程、计划任务是否在。
- **刷新状态** / **关闭**：就这两个按钮。

![安装界面](docs/setup-ui.png)

### 锁屏时

全屏窗口，只有一行提示和一个关机按钮。关机/重启后如果还在时段内，会继续锁。单次锁屏最长 10 小时。

## 改时段 / 卸载（只能由维护者改源码）

界面和 exe 都不提供入口。维护步骤：

1. 改 `src\nightsleep.ps1` 顶部的 `$Windows`：

```powershell
$Windows = @(
    @{ Start = '13:00'; End = '14:00' }
    @{ Start = '22:00'; End = '06:00' }
)
```

2. 重新编译 `NightSleep.exe`（引擎是编进去的）
3. 重新编译 `NightSleep-Setup-2.0.0.exe` 并双击安装（覆盖即可）
4. 卸载：删除这 5 个计划任务与 `C:\Program Files\NightSleep`、`C:\ProgramData\NightSleep`、桌面和开始菜单快捷方式即可——没有一键卸载器

## 系统要求

- Windows 10 / 11（家庭版也行，只用 HKCU 策略 + 计划任务）
- 安装需要管理员权限
- 运行时只需要系统自带的 PowerShell 5.1 和 .NET Framework 4

## 它怎么工作

- **到点锁屏**：两个时段各一对计划任务（Start1/Stop1、Start2/Stop2）+ 一个每 5 分钟巡查的任务，用 VBS 隐藏窗口启动
- **锁屏界面**：全屏置顶窗口，C# 底层键盘钩子吞掉 Win / Alt+Tab / Alt+Shift+Tab / Alt+F4，任务管理器通过 HKCU 策略禁用
- **自愈**：巡查任务发现锁屏进程被杀会重新拉起；时段外发现残留会清理还原
- **配置唯一来源**：时段只写在 `src\nightsleep.ps1` 的 `$Windows` 里，主程序从内嵌引擎文本解析出来只读展示
- **可逆**：引擎 `-Mode restore` / `-Mode uninstall` 仍保留给维护者用，界面不暴露

## 目录

```
nightsleep\
  README.md                     本文件
  LICENSE                       MIT
  src\
    NightSleep.cs               主程序：只读状态界面（C#）
    Setup.cs                    安装程序：释放文件、快捷方式、注册计划任务
    nightsleep.ps1              锁屏引擎（时段写死、锁屏界面、计划任务）
    make-icon.ps1               生成月牙图标
    moon.ico                    程序图标
    app.manifest                DPI 与权限清单
  docs\
    screenshot.png              程序界面截图
    setup-ui.png                安装界面截图
```

## 编译

装 .NET Framework 4 的 csc 就够，不需要 SDK：

```bat
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe

%CSC% /nologo /target:winexe /codepage:65001 /out:NightSleep.exe ^
  /win32icon:src\moon.ico /win32manifest:src\app.manifest ^
  /resource:src\nightsleep.ps1,NightSleep.engine ^
  /resource:src\moon.ico,NightSleep.icon ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll src\NightSleep.cs

%CSC% /nologo /target:winexe /codepage:65001 /out:NightSleep-Setup-2.0.0.exe ^
  /win32icon:src\moon.ico /win32manifest:src\app.manifest ^
  /resource:NightSleep.exe,NightSleep.app ^
  /resource:src\moon.ico,NightSleep.icon ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll src\Setup.cs
```

改 `src\nightsleep.ps1` 之后要重新编 `NightSleep.exe`，再把新的 `NightSleep.exe` 塞进安装包。

维护用命令行（README 对应 2.0.0）：

```bat
NightSleep-Setup-2.0.0.exe --silent        静默安装
NightSleep.exe --apply                     内部：按内置引擎装计划任务（安装程序调用）
```

2.0.0 起 `--set`、`--uninstall` 已移除；带这些参数启动只会打开只读界面。

## 限制

- 安全模式、WinRE、换管理员账户、手删计划任务都能绕过——它是给正常使用时的自己设的坎，不是防破解
- 电脑睡眠/休眠唤醒后不一定立刻锁，巡查任务 5 分钟内会补上
- 锁屏只挡人在电脑前操作，不挡已经在跑的后台程序
- 单次锁屏最长 10 小时，防止跨午夜配置写错锁一整天

## 许可

[MIT](LICENSE)
