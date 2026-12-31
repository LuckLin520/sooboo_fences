# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## 常用命令

```bash
dotnet build -c Debug                # 调试构建（ApiBaseUrl=http://127.0.0.1:80/sooboo，ProWallUrl=本地 file://.../official_web/paywall.html）
dotnet build -c Release              # 发布构建（ApiBaseUrl=https://fences.sooboo.top/sooboo，ProWallUrl=https://www.baidu.com）
dotnet run -c Debug                  # 调试运行（同上，本地联调）
dotnet run -c Release                # 发布运行
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true  # 自包含单文件发布（约 155MB）
.\installer\build.ps1                # 一键发布+打包安装包（需 Inno Setup 6，产物 installer/output/SooBooFences-Setup-*.exe）
# 或 installer\build.bat
node scripts/release.mjs 1.1.3       # 一条龙发布（改版本号 → build.ps1 → 上传 GitHub Release）；需 GH_TOKEN，
                                     # 发布仓库 LuckLin520/sooboo_fences（≠ 代码仓库）；跑完版本号文件变脏，需补 bump 提交
```

无测试工程、无 lint 配置。构建产物在 `bin/` 和 `obj/`。

环境区分：`Services/AppConfig.cs` 中 `ApiBaseUrl` 与 `ProWallUrl` 使用 `#if DEBUG` 区分，Debug 走本地服务与本地付费墙文件，Release 走线上服务与在线 URL，切换构建配置即可，无需手动改代码。`ProWallUrl` 支持 `https://` / `file://` / 相对路径四种写法，均由 `GetResolvedProWallUrl()` 统一解析。

## 项目概述

SoobooFences — 仿 Stardock Fences 的 Windows 桌面图标整理工具，C# / .NET 8 / WPF，单项目 `SoobooFences.csproj`（`net8.0-windows` + `UseWPF` + `Microsoft.WindowsDesktop.App.WindowsForms` + `MouseKeyHook 5.7.1` + `Microsoft.Web.WebView2`）。

核心设计（v3：文件不动 + 属性隐藏）：文件永远留在桌面原路径，不做物理移动。选区是自绘半透明窗口，条目数据持久化于 `%LOCALAPPDATA%\SoobooFences\settings.json`（仅选区+全局主题；认证信息在 `auth.dat` DPAPI 加密，PRO 状态不持久化）。移入选区时给文件加 `Hidden|System` 属性并通知 Shell 刷新以隐藏桌面原图标；移出/删除选区/托盘退出时还原原属性。系统关机/注销时不还原（`SessionEnding` 先落盘完整数据再抑制逐个 Close 的 `Save`，停泊态靠文件属性过重启，下次启动原样恢复——否则空列表写盘+图标永久隐藏）。

登录与 PRO：免费版限 2 个选区，创建第 3 个选区及保存主题配置时弹出 PRO 付费墙（`Windows/ProWallWindow`，WebView2 承载，Debug 加载本地 `official_web/paywall.html`（位于官网子仓库），Release 加载在线 URL）；托盘菜单按登录态与 `proExpireTime` 动态显示登录/注册、PRO 状态/到期时间/升级续费、退出登录；鉴权走 `Services/ApiClient` + `Services/CryptoService`（AES/CBC/PKCS7 + 随机 IV + RSA/PKCS1，密钥随请求体信封下发）；token 持久化于 `auth.dat`（`Services/AuthStore`，DPAPI CurrentUser 加密，含旧档自动迁移），PRO 状态不持久化（内存态，断网按非 PRO、托盘显示“获取失败”）。

## 架构

```
App.xaml / App.xaml.cs          → 入口，委托 AppBootstrapper
AppBootstrapper.cs              → 单实例互斥 + 托盘（动态 RebuildTrayMenu；显示选区=贴底显示+交还前台，不再激活窗口） + 全局钩子 + 停泊看门狗(15s) + 登录态静默刷新 + 关机 SessionEnding 落盘 + 启动孤儿停泊自愈（恢复前先试 ACL 授权，成功静默、失败气泡具名；不做同名抑制——同名副本也还原显示，宁可见勿丢）
FenceWindow.xaml(.cs)           → 选区窗口（核心，约1300行）：摆放/拖动/重命名/右键/拖入拖出/尺寸调整
SelectionOverlayWindow.xaml(.cs)→ 全屏框选覆盖层（仅显示矩形 + 菜单，SelectionConfirmed 前做 PRO 限额检查）
Models/FenceInfo.cs             → FenceInfo / FenceItem / AppSettings（FenceItem 记录 Path/OrigAttrs/DeskX/Y，AppSettings 含 Auth；PRO 不持久化）
Models/FenceTheme.cs            → FenceTheme（标题文字/背景+透明度、边框粗细/颜色+透明度、选区背景+透明度，MakeBrush/Clone/EqualsTheme）
Models/AuthInfo.cs              → AuthSection / UserInfoData / ApiResponse / ProStatus（NotActive/Active/Expired/Unknown，2099 年为永久）
ThemeConfigWindow.xaml(.cs)     → 主题配置窗口：颜色(WinForms ColorDialog)+透明度/粗细 Slider+实时预览，应用到全局/当前仅预览，保存时做 PRO 检查，取消二次确认，恢复默认
Windows/LoginWindow.xaml(.cs)   → 登录窗口：邮箱+密码，输入校验，成功后写 token 并刷新用户信息
Windows/RegisterWindow.xaml(.cs)→ 注册窗口：邮箱+密码+确认密码+邮箱验证码+发送按钮(60s 倒计时)
Windows/ProWallWindow.xaml(.cs) → PRO 付费墙：WebView2 承载 GetResolvedProWallUrl()，缺运行时降级为外部浏览器打开
Windows/UpdateDownloadWindow.xaml(.cs) → 更新下载进度窗口：流式下载 GitHub Release 安装包，完成后启动安装器并 Exit()
Services/FenceManager.cs        → 单例，settings.json 原子读写（`.tmp` 替换 + `.bak`，主文件损坏回退备份；选区+GlobalTheme；旧档 Auth/Pro 节自动迁移/清除） + 选区重叠/推离/空位查找 + 主题分发(Resolve/PreviewApplyToAll/One/CommitGlobal/One/RestoreAll)；启动加速：Load 期 IsLoading 抑制逐个 Save（末尾一次落盘），FenceWindow.OnLoaded 把 SyncWithDesktop 推迟到首帧后（Background 优先级），图标由 IconHelper.PreloadAsync 在后台 STA 线程预热、就绪后 RaiseIconRefresh 补刷
Services/AuthService.cs         → 鉴权单例：IsPro/ProStatus 推导(基于内存态 proExpireTime，不持久化)、RequireProOrShowWallAsync(带在线复核)、Login/Regist/Logout/RefreshUserInfo、AuthChanged 事件
Services/AuthStore.cs           → 认证信息独立存储：auth.dat = DPAPI(CurrentUser)+附加熵 加密的 Base64(JSON)，防搬运防随手改；解密失败视为未登录并清坏档
Services/ApiClient.cs           → HttpClient 单例（超时 30s）：SendCode/Regist/Login/UserInfo/Logout，含加解密开关与 2001/2002/401 登出处理
Services/CryptoService.cs       → AES/CBC/PKCS7 加解密（随机 IV 前缀）+ RSA/PKCS1 加密（对齐前端 CryptoUtils.ts：key=8 随机字节的 hex 串，请求体信封 = Base64(IV || RSA(key) || 密文)）
Services/AppConfig.cs           → 环境配置：ApiBaseUrl/ProWallUrl/FreeFenceLimit/IsEncryEnabled，#if DEBUG 区分本地与线上
Services/DesktopIconPark.cs     → 停泊核心：Hidden|System 属性 + SHChangeNotify + IFolderView 定位
Services/DesktopIconService.cs  → 桌面路径/显示名解析
Services/ScreenService.cs       → 多屏工作区约束
Services/HotKeyService.cs       → 热键辅助
Services/ShortcutArrowService.cs→ 快捷方式小箭头显隐：HKLM\...\Explorer\Shell Icons 的 "29" 值（shell32.dll,-50 空白图标），提权 cmd 一次执行 reg 写/删 + 重启 explorer
Services/UpdateService.cs       → 检查更新：GitHub Releases（AppConfig.GitHubRepo，tag=vX.Y.Z 对比 AppVersion）+ 安装包流式下载到 %TEMP%\SooBooFences
Helpers/Win32Api.cs             → 全部 P/Invoke（窗口管理/前台/钩子/回收站/图标提取）
Helpers/DpiHelper.cs            → PerMonitorV2 DPI 换算
Helpers/DesktopHitTest.cs       → UIA 判定图标命中
Helpers/DragGhost.cs            → 拖出时的自绘跟随窗口
Helpers/DropTargetHelper.cs     → Shell 原生拖影
Helpers/ShellContextMenu.cs     → IContextMenu 原生右键菜单（与桌面经典菜单对齐：Explorer 同款 flags；打开第一、从选区移出第二、重命名删原生占回原槽位；IContextMenu2/3 转发子菜单；offset 动词失败回退字符串动词；虚拟条目不进此链路） + ShowDesktopBackground 文件夹背景菜单（SHGetDesktopFolder→ParseDisplayName→BindToObject 拿用户桌面文件夹；禁用 SHBindToObject=本机必 AV 闪退、虚拟桌面解析 E_INVALIDARG；选区空白右键用它，只保留新建+属性两项（新建 popup 按展开后首子项动词 NewFolder 识别、文本兜底，属性按动词 properties 识别，其余删除；用户要别的去桌面点），支持选区内新建文件夹/文件，新建落点用户桌面、返回后由 FenceWindow 收养进本选区）
Helpers/Trace.cs                → 诊断日志（%LOCALAPPDATA%\SoobooFences\trace.log）：每次启动截断，会话内超 1MB 轮转出一份 trace.1.log（占用封顶约 2MB）；高频输入事件不无条件记录——每次桌面点击不记、按 Win/Space 限流 30s 一行（附期间被吞次数）、DragEnter 每次拖动只记首次
official_web/paywall.html       → 本地 PRO 付费墙页面（位于官网子仓库，左侧客服二维码 + 右侧价格卡片，Debug 版由 WebView2 以 file:// 加载；构建时复制进输出目录）
official_web/assets/wechat-qr.png → 客服微信二维码（官网与付费墙共用）
installer/SoobooFences.iss      → Inno Setup 安装包（按用户、目录可选、桌面快捷方式、开机自启默认勾选，含 Assets 资源）
installer/build.ps1(.bat)       → 一键发布+打包（publish→ISCC）
```

## 关键约束

- **PerMonitorV2 DPI**：`app.manifest` 声明，坐标分为物理像素与 DIU，需经 `DpiHelper` 换算；`FenceManager.Create` 及 `ForcePhysicalPlacement` 绕过 WPF 缓存直接以物理像素落位。
- **IFolderView COM 链**：`Shell.Application → FindWindowSW(SWC_DESKTOP, Type.Missing!) → SID_STopLevelBrowser → QueryActiveShellView`，vtable 顺序按 SDK 头文件，方法调用必须在 STA/UI 线程，禁止在钩子/OLE 拖放栈内调用。
- **Win+Space 接管**：低级键盘钩子吞 `Space KeyDown`、放行 `KeyUp`（防幻影 Space），吞尾巴 Win 抬起并注入合成键复位；`HotKeyService` 仅作辅助，实际由 `AppBootstrapper` 钩子处理。**会话切换（锁屏/解锁）必须重置手势状态**：锁屏期间键盘事件不再送达低级钩子，Win/Space 的抬起会丢，手势标记（`_winDownAt`/`_winSpaceActive`/`_awaitingWinRelease`）与系统侧 Win 幻影会残留到解锁之后——否则解锁后按 Space 被当成本手势吞掉（空格打不出来）、选区闪一下，要再按一次 Win 才恢复。`AppBootstrapper.SetupSessionWatch` 订阅 `SystemEvents.SessionSwitch`：锁屏时记录 inFlight 并清标记，解锁时若曾 inFlight 再 `ResetWinKeyState()` 清幻影 + `SetFloating(false)` 把浮着的选区收回沉底。
- **停泊能力检查**：`ShowSuperHidden != 0` 时自动禁用，图标保持可见。
- **桌面 = 用户桌面 + 公共桌面**：桌面视图是两处合并显示。公共桌面（`CommonDesktopDirectory`）的快捷方式（"为所有用户安装"的软件）与用户桌面文件同等对待——原地停泊、绝不搬移（`AddDroppedFileItem` 的 `DesktopIconService.IsOnDesktop` 判定两处；`ReconcileAfterShellMenu` 两处扫描孤儿）。
- **管理员运行禁止 OLE 拖放**：Windows 设计上拦截向高完整性窗口的 OLE 拖放，`ChangeWindowMessageFilterEx` 仅对 `WM_DROPFILES` 旧式拖放有效——**主程序必须普通权限运行**（启动检测到管理员时托盘气泡警告）。
- **公共桌面属性修改：一次性 ACL 授权优先**：主进程对公共桌面文件无属性写权限。首次需要改属性时经 `EnsureCommonDesktopWritable` 弹一次 UAC 以 `--grant-public-desktop` 拉起辅助进程，用 icacls 授予当前用户公共桌面目录"写入属性"权限（`(OI)(CI)(WA)`，(OI)(CI) 继承 + /T 子树传播；**icacls 的特定权限必须各自带括号，裸写 `WA` 会以"参数无效"(exit 87) 失败——曾因此一次性授权从未成功、每次启动都气泡且收纳/还原公共桌面图标总弹 UAC**），**此后收纳/还原公共桌面图标普通权限直接完成、永久免提示**；授权被拒则退回按次 `--set-attrs` 提权（`App.OnStartup` 分流，不建互斥体/托盘），再拒则条目不入区（拖入）；拖出/移出还原失败的条目保留在选区继续显示（图标要么在选区要么在桌面，绝不两头不见，不提示，重试时再给授权机会）；仅删除选区无处可留时才按具体图标名提示（`ReleaseAllItems` 返回卡住路径列表）；启动孤儿自愈恢复前先做一次 ACL 授权，成功一律静默、失败才气泡具名提示（成功恢复/自动找回不做任何通知）。每会话最多弹一次授权（`_commonDesktopGrantAttempted`，`FenceWindow.EnsureCommonDesktopWritable` 为 internal 供启动自愈复用配额）。看门狗跳过无权限的公共桌面条目。
- **选区永不重叠**：`FenceManager.WouldOverlap/PushOut` + `FenceWindow.ResolveOverlapAfterDrag/ClampResizeAgainstFences`，松手时推到越过侧外 4px，宽高两维独立判定。**推离方向按「①拖动方向回到来处 → ②反向 → ③重叠最浅方向」逐个试探**：每个候选先 `ConstrainToWorkingArea` 钳回工作区（贴边时目标必然越界，如顶边外的 Y=-2 会被修成 0），**采纳与否只看"钳回后是否还与别的选区相交"**。早期判据是"钳位改动了坐标就放弃"，基准点自身在界外（贴顶边）时会让连 X 轴方向完全合法的推离也被整条丢弃，重叠原样落盘；三方向都无空间才放弃并记 trace。
- **落位网格**：行列口径唯一出处 `FenceWindow.GetGridSize`（半格以上可见即计入）；`HasFreeCells` 只计网格内格子（缩小选区被裁掉的越界条目不占容量，拉大后原坐标回来、key 永不冲突）；批量拖入形状整体跟随松手锚点（包络原点预钳制，不打散顺序）；`FindFreeCell` 同环优先同行（防落点系统性上漂）。
- **边缘吸附**：拖动（`TitleBar_MouseMove→ComputeMoveSnapDelta`）与改尺寸（`ResizeThumb_DragDelta→ApplyResizeSnap`）时，本选区边在 10 物理像素阈值内吸附其它选区的边（GetWindowRect 实测物理矩形）；并排吸附留 4px 与 PushOut/ClampResize 一致（松手不被再推开），同侧边吸附实现等宽/等高对齐；改尺寸只吸附本次拖动的边，方向区间相交时只给相邻边候选（避免吸附出重叠再被松手钳制弹回）。
- **全局钩子**：`Gma.System.MouseKeyHook` 的 `Hook.GlobalEvents()`，选区拖动全程由钩子跟踪，覆盖层只负责显示矩形。
- **视觉主题**：`FenceTheme` + `AppSettings.GlobalTheme` + `FenceInfo.Theme`（空继承全局）；`FenceWindow.ApplyTheme()` code-behind 直设 `OuterBorder`/`TitleBarBorder`/`TitleText` 的 Brush/Thickness；`ThemeConfigWindow` 持原始快照，预览仅调 `PreviewApply*`，保存走 `CommitGlobal/ToOne` 落盘，取消时 `RestoreAll` 回滚并二次确认；右键菜单 `FenceContextMenu` 新增「主题配置」入口。
- **选区图标**：`IconHelper`（提取失败不进缓存）+ `.lnk` 经 `ShortcutResolver`（IShellLink 显式解析目标，再按图标序号 `ExtractIconEx` 提取，与 Explorer 同语义；目标缺失返回 null 等重试）；看门狗每轮对无图标条目 `Invalidate + RaiseIconRefresh` 自愈（15s 内恢复，无需重启）。注意 `IShellLinkW.GetPath` 的 pfd 参数必须传 `IntPtr.Zero`——声明为 `out IntPtr` 会让 Shell 把 600 字节结构体写进 8 字节槽位，直接 AccessViolation 崩进程（曾因此启动即崩）。
- **弹窗不影响选区交互**：本进程的模态弹窗会禁用其它窗口的输入，**被禁用的窗口收不到任何鼠标输入**——表现就是"弹窗一出现，选区点不动、拖不动、图标打不开"。实测（普通权限、同属性窗口矩阵）：`MessageBox.Show`（不传 owner，走 Win32 `MessageBox(NULL)`）禁用**当时活动的那一个**窗口；**WPF 的 `Window.ShowDialog()` 禁用本进程全部其它窗口**（不看 owner）；非模态 `Show()` 不禁用任何窗口。对策 `AppBootstrapper.StartModalInputGuard`（150ms 常驻看守）：发现选区 `IsWindowEnabled == false` 就 `Win32Api.EnableWindow(hwnd, true)` 恢复（实测恢复后系统不会重新禁用，且只需恢复 Win32 enabled 位，WPF 的 `IsEnabled` 无需动；锁定功能走 `IsHitTestVisible`，不受影响）。**弹窗前把 owner 指到专用隐藏窗口只对 `MessageBox` 有效**（实测），对 `ShowDialog` 无效——它一律禁用全部窗口，所以看守是唯一能覆盖所有弹窗的解法。
  覆盖面已实测（同属性窗口矩阵 + 四种模态路径）：WPF `ShowDialog`（无 owner，＝检查更新后的下载窗口 `UpdateDownloadWindow`）、WPF `ShowDialog`（owner＝选区）、WinForms `Form.ShowDialog`（＝主题配置里的颜色对话框）、WPF `MessageBox`（＝"是否更新/已是最新版/下载失败"）——四者都会禁用选区，看守均在 **47~62ms** 内恢复（看守 150ms 周期间隔内的首个 tick），恢复后注入点击立即到达选区，且**弹窗自身输入不受影响**（注入点击仍到达弹窗）。
  **`DispatcherTimer` 在模态嵌套泵里照常 tick**（四种路径实测 tick 计数持续增长）——所以下载窗口开着的那几分钟里，Win+D 同步、回收站刷新等其它轮询同样正常。

- **Win+D/Win+M 免疫**：实测真实机制是——**Win+D 不最小化选区，而是把桌面宿主（Progman/WorkerW）抬到所有普通窗口之上、并把前台交给它**（实测：Progman 的 z 序下标由 ≈533 跳到 ≈25，前台由 Chrome 变 Progman），选区被它盖住；再按一次桌面落回、前台回到原应用，表现为"选区跟着一起隐藏、可反复切换"。对策两层：
  ① **主防线 `FenceWindow.SyncDesktopCover`**（**物理约束**：桌面被抬起时它凌驾于所有普通窗口之上，非 topmost 的窗口必然被盖住，所以"Win+D 期间临时置顶"是唯一可行解；离开显示桌面态后立即取消，用户视角仍是"普通层、被应用盖住"）（`OnLoaded` 起 40ms 轮询，`Closed` 停表防泄漏）：**判据只有一条** —— `Win32Api.IsDesktopRaised()`，O(1)：正常态 Progman 恒为 z 序最后一个顶层窗口，被抬起后 `GetWindow(Progman, GW_HWNDNEXT) != 0`。桌面被抬起 → `Topmost = true`；落回 → `Topmost = false`（状态相同则不重复设置）。
  **置顶下发带三级兜底**：`FenceWindow.SetTopmost` 依次 ①`SetWindowPos(HWND_TOPMOST)` ②直接改 `WS_EX_TOPMOST` 样式位 ③先挪位（`HWND_BOTTOM`）再置顶；正常路径 ① 一次生效。**实测有例外**：① 返回成功（ok=True、err=0）而样式位仍是 false，连 ②③ 都补不上——按下那一刻只设一次的话，该选区整段按住期间都停在应用之下（表现为"刚点过的那个选区这次没置顶"，实测 14 次浮现里出现 3 次，且都是刚被点击过的那个选区）。
  **浮动期间持续看护**：`SyncDesktopCover` 在 `_floating` 时不再直接 return —— 除了手势残留自愈，还要 `!IsTopMostWindow(hwnd)` 时补一次 `SetTopmost(true)`，瞬时失败在下一个 40ms 周期内自愈（补不上则 `SetTopmost` 自己打失败日志）。
  **响应速度靠三条触发路径**（实测：普通权限 + 真实桌面翻转，翻转后置顶只需一次 API，最快 16ms，瓶颈是"发现翻转"）：① 前台变化事件（`foreground watch`）→ `SyncDesktopCover()` + `PulseDesktopSync(250)`，实测 **0ms**；② Win 键按下起 `PulseDesktopSync(2000)`（12ms 档，`GlobalHook_KeyDown` 里异步发起），覆盖 Win+D 进入与退出两个方向，实测 **31ms / 0ms**；③ 40ms 常驻轮询兜底（任务栏"显示桌面"按钮、鼠标手势等不经过键盘/前台的路径），实测 31~78ms。
  **两个已删掉的错误做法**：① 在低级键盘钩子回调内改 z 序——回调期间输入被 hook 卡住，`SetWindowPos` 会"返回成功、err=0，但 `WS_EX_TOPMOST` 位不生效"；② 按"翻转后的状态"预测 + 600ms 静默窗——Shell 何时完成翻转不可知，预测会在翻转前写入相反状态、静默窗又挡住纠正，两者叠加正是"Win+D 时选区隐藏约 0.65s、偶尔仍保持置顶"的原因。改为纯真实状态驱动 + 12ms 档后消失。
  **前台归属只认普通应用窗口**（Win+Space 两个方向都要）：`SetAllFloating` 记录/交还前台前用 `Win32Api.IsUsableForegroundTarget`（存在、可见、未最小化、非桌面宿主、非本进程）校验，失效则退化为 `FindTopApplicationWindow()`（z 序最顶的普通应用窗口）。桌面宿主绝不能接前台——`SetForegroundWindow`/`BringWindowToTop(Progman)` 会把桌面层抬到所有普通窗口之上，表现就是"应用窗口全被盖住、点击应用也没反应"。`RestoreBelowForeground` 的插入参照同理排除桌面宿主。
  **浮现只置顶、不抢前台**：`SetFloating(true)` 只做 `SetTopmost(true)`，不调 `ForceForeground` / `Activate` / `Focus`——抢前台会让当前应用失焦，全屏窗口会退出全屏、部分应用会收走自己的窗口（用户报"Win+Space 后顶层应用窗口被隐藏"）。浮现只需"可见在最上"，topmost 不需要前台权限；用户要操作选区时，点击本身就会把它激活。实测（`dzfs2` 探针）：按住 Win+Space 期间前台保持原应用不变、全屏窗口 visible/iconic 不变，选区照常 topmost 浮现。
  **交还前台用温和请求**：`ForceForeground(target, allowTricks:false)` 只调一次 `SetForegroundWindow`，不做 `AttachThreadInput` + 注入 Alt——后者会让系统进入"等后续输入"状态，用户紧接着的第一次点击被吃掉（"点应用没反应"）。
  **落点一律压到 z 序最底**：`Topmost = false` 只会把窗口放到**普通层最顶**，所以取消置顶后必须显式 `SinkToBottom`（`SetWindowPos(HWND_BOTTOM)`）。**不能只"插到当前前台应用之下"**——多窗口堆叠时那只沉了一层，仍会压住更下层的应用（用户报"第二次 Win+D 后选区在底层应用之上"）。触发点：① 退出显示桌面态（`ApplyDesktopTopmost(false)`）；② 启动（`OnLoaded`）；③ 窗口失活（`OnDeactivated`：用户操作过选区后自动回底）；④ Win+Space 沉底。**除 Win+Space 浮现期间（`Topmost = true`）外，选区必须在所有应用之下，托盘「显示选区」也不例外**。
  **托盘「显示选区」（`BringAllToFront`）必须显式压底**：不能只 `Show()` + `SetTopmost(false)`——`Show()` 会把窗口设为前台窗口，循环里逐个显示会让**最后一个选区一直停在前台**（压在所有应用之上，直到用户点别处才回底；用户报"隐藏后再显示，最后一个选区会置顶"）。做法：逐个 `Show()` + `DropToBottom()`，显示完把前台交还给原应用（`IsUsableForegroundTarget` 校验，退化到 `FindTopApplicationWindow`，`ForceForeground(allowTricks:false)`）。代价：若当前有应用窗口盖住选区区域，显示后看不见（要往里拖文件先按 Win+Space 浮现）。
  **判据踩过的两个坑（都上线过）**：① 不能看前台——第二下 Win+D / 点击其它应用时前台可能落回"选区自己"（用户之前点过选区），会被当成"仍在显示桌面态"而一直保持置顶，表现为"再点一次别处才恢复"；② 不能拿选区的隐藏 owner 当 z 序参照物——设成置顶时 owner 会跟着窗口一起上移，参照物失效。
  **为什么必须用置顶而非抬 z 序**：选区是 `ShowInTaskbar=False` 的 WPF 窗口，被一个隐藏 owner 窗口（`Hidden Window`）钉住 z 序——实测 `SetWindowPos(HWND_TOP)` 对它**返回成功但位置不变**（永远停在 owner 之上、Progman 之下），只有 `HWND_TOPMOST` 有效。置顶只在"显示桌面态"期间存在，切回普通应用即取消，保持既有"普通层、可被应用盖住"的行为；Win+Space 浮现/沉底由手势接管（`_floating` 期间轮询不干预）。
  ② **防最小化**：选区是 `WindowStyle=None` 无边框弹窗 + `WS_EX_TOOLWINDOW`（`HideFromAltTab`），`OnSourceInitialized` 再摘掉 `WS_MINIMIZEBOX`（`RemoveMinimizeBox`）——实测这两类窗口被 Shell 的"显示桌面"整体跳过；万一仍收到最小化（Win+M 等），`WndProcAntiMinimize` 吞 `SC_MINIMIZE`、`SIZE_MINIMIZED` 立即恢复（带 `anti-minimize:` trace 日志）。
  **测量陷阱（踩过）**：① 验证 Shell 行为必须用**普通权限**进程——提权（高完整性）窗口会被 UIPI 挡住 Shell 的操作，测出来"所有窗口都免疫"，会把真正的主路径（桌面抬高）整个漏掉；② 复刻真实按键只能用 `keybd_event`——`SendInput` 注入的按键带 `LLKHF_INJECTED`，会被键盘钩子库过滤（`keybd_event` 不带该标志，实测能到达钩子）；③ `Shell.Application.ToggleDesktop`（COM）不产生前台变化事件，只能测到"纯轮询"路径。
- **PRO 限额与鉴权**：`AuthService.RequireProOrShowWallAsync()` 为统一入口，创建选区（`AppBootstrapper.CreateOverlay.SelectionConfirmed`）与保存主题（`ThemeConfigWindow.Save_Click`）前检查，免费版限 `FreeFenceLimit=2`，超限弹 `ProWallWindow`；**PRO 状态不持久化**——仅存于进程内存，每次启动/周期刷新（`ProRefreshIntervalMinutes`）由服务端重新下发，本地无任何可篡改的权益数据；`HasProInfo=false`（断网/刷新未完成）时门禁仍按非 PRO 处理（弹墙）且托盘显示“获取失败”，但不可逆的超额删除必须确认非 PRO 后才执行（未知状态跳过）；同时 **Pro 状态未知期间冻结全部选区**（`AuthService.IsProStatusUnknown` = 已登录且 `!HasProInfo`，与"跳过裁剪"同一判据）——`EnforceProFenceLimit` 开头调 `FenceManager.SetProLock(IsProStatusUnknown)` 置运行时冻结位 `FenceWindow.ProLocked`（**不落盘**，与用户自己的 `FenceInfo.Locked` 分离，故 Pro 确认后传 `false` 即精确还原用户原设定、无需备份），有效锁定 `IsEffectivelyLocked = Locked || ProLocked` 统管拖动/缩放/菜单文案；三条解锁入口（选区右键「解锁选区」、托盘「解锁选区」、托盘「自动排列选区」内含解锁全部）在冻结态**一律不发解锁、直接 `ShowProWall()`**，其中自动排列的判定放在它自己的确认框之前；冻结位之所以挂在 `EnforceProFenceLimit` 开头，是因为该函数是所有 Pro 状态变化的汇聚点（启动 / 刷新成功 / 刷新失败后周期评估 / 登录 / 登出）；门禁放行前做在线复核（`RevalidateProOnlineAsync`，5s 超时+30s 防抖）；`proExpireTime` 为空/解析失败→未开通，`>Now`或年 `2099`→已开通，`<=Now`→已过期，`2099` 显示“永久”；`AppConfig` 中 `#if DEBUG` 区分本地与线上服务地址。
- **WebView2 付费墙**：`ProWallWindow` 通过 `AppConfig.GetResolvedProWallUrl()` 解析 `ProWallUrl`（支持 `https://`/`file://`/相对路径），Debug 默认加载本地 `official_web/paywall.html`（`file://`），Release 加载在线 URL；运行时缺失时降级为 `Process.Start(UseShellExecute)` 外部打开。
- **首次安装欢迎页**：`Windows/WelcomeWindow`（XAML 静态版式 + code-behind `BuildFeatures()` 的功能文案列表），首次安装自动弹一次，此后仅由托盘菜单「使用帮助」进入（`AppBootstrapper.OpenWelcome`，静态单例引用把已开的窗口前置，不重复开窗）。**判定不能只看标志位**：全新安装时压根没有 `settings.json`（`FenceManager.Load` 在 `!File.Exists` 时早返回），所以 `AppSettings.HasSeenWelcome` 用 `bool?` 区分——**null（老档无此字段）＝ 升级用户，视为已看过、不打扰**，`false` ＝ 已判定的首次安装；`FenceManager.ShouldShowWelcome / MarkWelcomeSeen` 负责读取与落盘，`MarkWelcomeSeen` 在弹窗前先写盘（进程随后异常退出也不重复打扰）。弹窗**不设 Owner**（owned 窗口会被钉在垫底的选区之上）且 `CenterScreen` 居中，与登录/注册/升级弹窗同一约定。窗口**高度按内容自适应**（XAML `SizeToContent="Height"`，ctor 里 `MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 80)` 兜住小屏/高缩放设备），所以增删功能文案不必改高度数字；真触到上限时由 `ScrollViewer` 接管滚动，不会截断。
- **加解密**：`CryptoService` 对齐前端 `CryptoUtils.ts` 与后端 `CryptoUtils.java`（AES-128/CBC/PKCS7，随机 16 字节 IV 前置在密文头部；RSA/PKCS1；AES key = 8 随机字节的 hex 串即 16 ASCII 字节）。**服务端只认请求体里的信封**（`getSecretKey` 从第 16~272 字节取 RSA 块解出 AES key），故 `ApiClient` 对每个 `POST /fencesAuth/*` 一律发 `EncryptPayload` 信封（`Base64(IV(16) || RSA(key) || 密文)`），无业务参数的请求（`sendCode`/`userInfo`/`logout`）也带队空体 `{}` 的信封——否则服务端拿不到 key、加密响应时直接 500；`X-Ysk` 头已废弃。响应为同一 key 的 `Base64(IV(16) || 密文)`，解密失败回落原始响应体；token 走 `Authorization: Bearer` 头，`2001/2002/401` 触发本地登出。
