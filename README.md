# NightSleep 夜间锁屏

到设定时间自动锁屏，到点自动解锁。锁屏期间挡 Win 键、Alt+Tab、Alt+F4，任务管理器也打不开，进程被杀会自动拉起。

给"未来的自己"设一道坎——不是防破解软件，是防半夜手贱。

![界面](docs/screenshot.png)

## 下载

到 [Releases](../../releases) 下载 `NightSleep-Setup-1.0.0.exe`。

## 安装

1. 双击 `NightSleep-Setup-1.0.0.exe`
2. 点「安装」（会请求管理员权限，点「是」）
3. 装完自动打开程序，设好时段点「保存并生效」

安装位置 `C:\Program Files\NightSleep`，桌面和开始菜单都会有快捷方式，也会出现在「设置 → 应用 → 应用和功能」里。

> 安装包没有代码签名证书，Windows 可能提示"未知发布者"：点「更多信息」→「仍要运行」即可。

## 用

- 滚轮 / ↑↓ 调分钟，按住 Shift 一次 5 分钟
- 点时间框左半边，一次加一小时
- 「＋ 添加时段」可以加任意多个，叉号删
- 结束时间早于开始时间 = 跨午夜（比如 22:00 → 07:00）
- 超过 3 个时段，列表可以滚

![安装界面](docs/setup-ui.png)

## 卸载

两种方式，效果一样：

- 「设置 → 应用 → 应用和功能」里找到 NightSleep 卸载
- 或者跑 `C:\Program Files\NightSleep\uninstall.exe`

会删掉计划任务、快捷方式、程序文件；时段配置留在 `%LOCALAPPDATA%\NightSleep`，需要的话手动删。

## 系统要求

- Windows 10 / 11（家庭版也行，只用 HKCU 策略 + 计划任务）
- 安装和管理员权限；日常使用不需要
- 运行时只需要系统自带的 PowerShell 5.1 和 .NET Framework 4

## 它怎么工作

- **到点锁屏**：两个计划任务（开始/结束）+ 一个每 5 分钟巡查的任务，用 VBS 隐藏窗口启动
- **锁屏界面**：全屏置顶窗口，C# 底层键盘钩子吞掉 Win / Alt+Tab / Alt+F4，任务管理器通过 HKCU 策略禁用
- **自愈**：巡查任务发现锁屏进程被杀会重新拉起，时段外发现残留会清理还原
- **可逆**：卸载或点「停止并解除」会还原所有改过的注册表值和计划任务

## 目录

```
nightsleep\
  README.md                     本文件
  LICENSE                       MIT
  src\
    NightSleep.cs               主程序：界面 + 安装/卸载逻辑
    Setup.cs                    安装程序：释放文件、快捷方式、卸载项
    nightsleep.ps1              锁屏引擎（时段判定、键盘钩子、计划任务）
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

%CSC% /nologo /target:winexe /codepage:65001 /out:NightSleep-Setup-1.0.0.exe ^
  /win32icon:src\moon.ico ^
  /resource:NightSleep.exe,NightSleep.app ^
  /resource:src\moon.ico,NightSleep.icon ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll src\Setup.cs
```

改 `src\nightsleep.ps1` 之后要重新编 `NightSleep.exe`，引擎是编进去的。

命令行（维护用）：

```bat
NightSleep.exe --set "13:00-15:00,22:00-07:00"   改时段并立即生效
NightSleep.exe --apply                          按当前配置装计划任务
NightSleep.exe --uninstall                      移除计划任务
NightSleep-Setup-1.0.0.exe --silent             静默安装
```

## 限制

- 安全模式、WinRE、换管理员账户都能绕过——它是给正常使用时的自己设的坎
- 电脑睡眠/休眠唤醒后不一定立刻锁，巡查任务 5 分钟内会补上
- 锁屏只挡人在电脑前操作，不挡已经在跑的后台程序
- 单次锁屏最长 10 小时，防止跨午夜配置写错锁一整天

## 许可

[MIT](LICENSE)
