# SooBoo Fences — 桌面图标整理工具

> ## 开源产品与仓库导航
>
> | 产品 | 预览地址 | 前端 / 客户端 | 后端 |
> | --- | --- | --- | --- |
> | **SooBoo GeoApi** — IP 归属地与全球行政区划开放 API | [geo.sooboo.top](https://geo.sooboo.top) | [geo-portal](https://github.com/LuckLin520/zzl-cloud/tree/main/geo-portal)（Next.js 门户前端） | [zzl-cloud](https://github.com/LuckLin520/zzl-cloud)（`service-geo` + `service-gateway`） |
> | **SooBoo MySQL Client** — MySQL 桌面客户端 | [mysql.sooboo.top](https://mysql.sooboo.top) | [sooboo_mysql](https://github.com/LuckLin520/sooboo_mysql)（Tauri + React 客户端源码） | [zzl-cloud](https://github.com/LuckLin520/zzl-cloud)（`service-sooboo` + `service-gateway`） |
> | **SooBoo Fences** — Windows 桌面图标整理工具 | [fences.sooboo.top](https://fences.sooboo.top) | [sooboo_fences](https://github.com/LuckLin520/sooboo_fences)（本仓库，C# / WPF 客户端源码） | [zzl-cloud](https://github.com/LuckLin520/zzl-cloud)（`service-sooboo` + `service-gateway`） |
>
> **前后端关系**：三个产品共用后端 [zzl-cloud](https://github.com/LuckLin520/zzl-cloud)（Spring Cloud 微服务 + API 网关）。
> 本仓库是 **SooBoo Fences** 的客户端源码；官网页面（[fences.sooboo.top](https://fences.sooboo.top)）位于 `docs/` 目录（GitHub Pages），安装包通过本仓库 GitHub Releases 发布。
>
> ### 关于发行包后端与自部署
>
> - **基础功能不依赖服务器，下载安装即可使用**：框选创建选区、图标拖入拖出、选区管理、热键 `Win+Space` 浮现、多显示器支持、快捷方式箭头切换等核心功能均可离线使用，无需注册登录（免费版限制 2 个选区）。
> - 当前 GitHub Releases 发布的安装包默认连接维护者的**私有服务器**（`https://api.sooboo.top`），账号登录 / 注册、PRO / VIP 付费墙与订阅状态等**高级功能**依赖该后端（付费墙页面托管于 `fences.sooboo.top`）。
> - 项目现已**全部开源**：后端代码位于 [zzl-cloud](https://github.com/LuckLin520/zzl-cloud)（`service-sooboo` + `service-gateway`）。有条件的可以**自行部署后端**（部署后修改 `Services/AppConfig.cs` 中的 `ApiBaseUrl` / `ProWallUrl` 并重新构建）；也可以 **fork 客户端源码**，去除登录注册、云端接口与 VIP / PRO 付费相关功能，作为纯本地工具使用。

仿 Stardock Fences 的 Windows 桌面图标整理软件，C# / .NET 8 / WPF 实现。

## 核心架构（v3：文件不动 + 属性隐藏）

**文件永远留在桌面原位置，一个字节都不挪动**——这对开发目录/工程文件夹至关重要
（Stardock Fences 同样不移动文件）。

选区是自绘的半透明窗口（真实文件图标 + 名称），条目数据保存在
`settings.json` 中与桌面文件路径一一对应。把文件移入选区时：

1. 选区条目记录文件路径与图标坐标；
2. 给文件加 `Hidden + System` 属性（"受保护的操作系统文件"类）并通知 Shell 刷新，
   桌面原图标立即消失（文件本体、路径、图标位置全部不变）；
3. 移出选区 / 删除选区 / 退出程序时还原原属性，图标回到桌面原位置。
   系统关机/注销时不还原（停泊态过重启，下次启动选区原样恢复）。

> 为什么不用其它方案（均在 Win11 26200 实测验证）：
> - 屏幕外坐标停泊：`IFolderView::SelectAndPositionItems` 会把越界坐标钳回屏幕内，移不出去；
> - 仅 `Hidden` 属性：系统开了"显示隐藏文件"时挡不住；`Hidden|System` 走
>   "受保护的操作系统文件"过滤（`ShowSuperHidden=0` 即默认）才能隐藏；
> - 向桌面列表发 LVM 消息：owner-data 虚拟列表，**必崩 Explorer**（早期教训）。

图标级操作（定位/枚举）走 `IFolderView` COM 接口
（`Shell.Application → IShellWindows.FindWindowSW(SWC_DESKTOP) → SID_STopLevelBrowser →
QueryActiveShellView`，全部 IID 与 vtable 顺序按 Windows SDK 头文件核对）。

## 功能

- **框选创建选区**：桌面空白处拖动框选，松手菜单创建；框到图标时仅触发原生多选，不弹菜单
- **选区内自由交互**：单击/Ctrl/Shift 多选、框选、拖动摆位（网格吸附+占位冲突消解）、
  原地重命名（F2/右键，含扩展名修改确认与 `.lnk` 后缀自动保留）、Delete 删除到回收站、
  原生右键菜单（与桌面经典菜单同序：打开第一、从选区移出第二、重命名占回原生槽位）
- **拖入/拖出**：从桌面/资源管理器拖入（非桌面文件真实移到桌面文件夹，批量整体跟随松手位置）；
  拖出松手落点即所放位置（`IFolderView::SelectAndPositionItems` 定位，含网格吸附）；
  多选整组拖动时保持选区内相对排列（与原生桌面多选拖动一致）
- **拖动跟随**：拖入保留 Shell 原生拖影（IDropTargetHelper）；拖出为自绘拖影窗口
  （SetWindowPos 直移，快拖不滞后）
- **选区管理**：标题栏拖动位置、四边四角调尺寸；**选区之间永不重叠**——
  拖动/调尺寸压到别的选区松手时自动贴到越过那侧的外侧（留 4px 间隙，逐边独立判定）；
  **边缘吸附**——拖动或调尺寸靠近其它选区的边（阈值 10px）时自动吸附对齐：
  并排贴齐（留 4px）、左右/上下边缘对齐、调尺寸时同侧边吸附实现等宽/等高对齐
- **全局热键**：按住 `Win+Space` 所有选区浮现最顶层，松开沉底（低级键盘钩子接管，
  含 Win 幻影键状态复位）；托盘双击/菜单显示隐藏（普通层显示，不永久置顶，点其他程序即被盖住）
- **登录与 PRO**：邮箱+密码登录/注册（注册含邮箱验证码 60s 倒计时），免费版限 2 个选区，
  创建第 3 个选区及保存主题配置时弹出 PRO 付费墙（WebView2 承载）；托盘按登录态动态显示
  登录/注册、PRO 状态/到期时间/升级续费、退出登录；PRO 状态基于 `proExpireTime` 推导
  （`2099` 年为永久），到期展示 `yyyy-MM-dd` 或“永久”
- **看门狗**：每 15s 巡检停泊属性（被外部改动自动重新隐藏）、文件存活性（删除自动清条目）
- **快捷方式小箭头**：托盘一键隐藏/显示桌面快捷方式的小箭头（写 `HKLM\...\Explorer\Shell Icons`
  的 `29` 值指向空白图标，需 UAC 提权并自动重启资源管理器）
- **检查更新**：托盘手动检查 GitHub Releases 最新版本，检测到新版弹窗确认后
  下载安装包（带进度）并自动启动安装、退出应用
- **多显示器**：按屏幕实际 DPI 换算坐标，全屏约束

## 使用说明

| 操作 | 效果 |
|------|------|
| 桌面空白处左键拖动 | 框选新选区（框到图标=原生多选） |
| 桌面图标/文件拖入选区 | 移入选区（文件不动，桌面原图标隐藏） |
| 选区内拖图标到桌面 | 移出，图标落在松手位置 |
| 选区内拖图标到另一选区 | 条目转移（保持隐藏，无闪烁） |
| 选区内单击/Ctrl 单击/Shift 单击/空白框选 | 选择（与原生桌面一致） |
| F2 / 右键 → 重命名 | 原地重命名（下方编辑框，支持扩展名确认） |
| Delete | 删除到回收站 |
| 右键 | 原生文件菜单（打开第一、从选区移出第二、重命名在删除下方） |
| 双击 / Enter 打开 | 用系统默认方式打开 |
| 双击标题栏 / 右键标题栏 → 重命名选区 | 修改选区标题 |
| 右键标题栏 → 删除选区 | 还原全部图标到桌面并删除选区 |
| 按住 `Win+Space` | 选区全部浮现最顶层，松开恢复 |
| 托盘 → 登录/注册 | 邮箱登录或注册新账号 |
| 托盘 → PRO 状态/到期时间/升级续费 | 查看订阅状态，跳转付费墙 |
| 托盘 → 隐藏/显示快捷方式小箭头 | 切换桌面快捷方式箭头（弹 UAC，重启资源管理器） |
| 托盘 → 检查更新 | 对比 GitHub 最新 Release，确认后下载安装并自动退出 |

## 构建与运行

需要 .NET 8 SDK（仅 Windows）。

```bash
# 调试构建与运行（本地联调：ApiBaseUrl=http://127.0.0.1:80/sooboo，付费墙=本地 Assets/paywall.html）
dotnet build -c Debug
dotnet run -c Debug

# 发布构建与运行（线上：ApiBaseUrl=https://fences.sooboo.top/sooboo，付费墙=https://www.baidu.com）
dotnet build -c Release
dotnet run -c Release

# 自包含单文件（无需目标机装运行时，约 155MB，按当前 -c 配置决定线上/本地）
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true

# 安装包（需 Inno Setup 6，需先 publish，产物 installer/output/SooBooFences-Setup-*.exe）
.\installer\build.ps1
# 或 installer\build.bat
```

环境区分由 `Services/AppConfig.cs` 中 `#if DEBUG` 控制，`ApiBaseUrl` 与 `ProWallUrl` 随 `-c Debug/Release` 自动切换，无需手动改代码。`ProWallUrl` 支持 `https://` / `file://` / 相对路径，Debug 默认加载本地 `Assets/paywall.html`（`file://`），Release 加载在线 URL。

安装包特性：按用户安装（`%LOCALAPPDATA%\Programs\SooBoo Fences`，无需管理员，可选目录）、默认创建桌面快捷方式与开始菜单、提供开机自启选项（默认勾选，写 `HKCU\...\Run`，卸载自动清理）。

依赖：[MouseKeyHook](https://www.nuget.org/packages/MouseKeyHook)（全局键鼠钩子）、[Microsoft.Web.WebView2](https://www.nuget.org/packages/Microsoft.Web.WebView2)（PRO 付费墙内嵌浏览器）、[Inno Setup 6](https://jrsoftware.org/isdl.php)（仅打包时）。

## 数据与日志

- 布局与条目：`%LOCALAPPDATA%\SoobooFences\settings.json`（含 `Fences` / `GlobalTheme`）
- 认证信息：`%LOCALAPPDATA%\SoobooFences\auth.dat`（DPAPI 加密，仅 token 与邮箱；PRO 状态不持久化，每次启动由服务端下发）
- 诊断日志：`%LOCALAPPDATA%\SoobooFences\trace.log`（每次启动重置）
- 更新安装包缓存：`%TEMP%\SooBooFences\`（检查更新下载的安装包）

## 已知限制

- 系统开启"显示受保护的操作系统文件"（`ShowSuperHidden≠0`）时停泊自动失效，
  图标保持可见（其余功能不受影响，日志有提示）
- 公共桌面（`C:\Users\Public\Desktop`，"为所有用户安装"的软件快捷方式）的图标收纳/还原
  需要管理员权限：拖入/移出/删除选区时会单独弹出系统授权（提权辅助进程批量处理），拒绝授权则
  这些图标不隐藏或保持隐藏。请勿以管理员身份运行本程序——Windows 设计上禁止向管理员窗口拖放文件
- 程序被强杀（任务管理器）时停泊文件保留 Hidden|System 属性：桌面图标暂不显示，
  下次启动自动接管；也可手动在文件属性里去掉"隐藏+系统"恢复
- 全局鼠标/键盘钩子可能被杀毒软件误报，请加白
- `Win+Space` 按住期间系统输入法切换被抑制（松开即恢复）
- WebView2 付费墙需系统已安装 Evergreen Runtime，未安装时自动降级为外部浏览器打开

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
