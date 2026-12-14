# zlib-gui

> Z-Library 图书搜索与下载桌面客户端 —— Windows 绿色版，开箱即用。

![icon](docs/icon.png)

`zlib-gui` 是一个基于 WinForms（.NET 10）的 Windows 桌面程序，为 [heartleo/zlib](https://github.com/heartleo/zlib) 命令行工具提供图形界面：登录、检测域名、检索图书、翻页、收藏、下载一站式完成。

## 功能特性

- **登录 / 退出**：支持邮箱密码登录、Cookie 登录，自动检测可用域名。
- **图书检索**：按书名、作者或 ISBN 搜索；支持格式（epub / pdf / mobi / azw3）、语言、出版年份、排序筛选。
- **分页浏览**：首页 / 上一页 / 下一页 / 末页，支持输入页码直接跳转。
- **右键收藏**：在搜索结果中右键任意书籍即可加入收藏夹；在“收藏”页右键可移除。
- **本地收藏夹**：收藏保存在本地，勾选后批量下载，重启不丢失。
- **下载与进度**：勾选书籍后一键下载到指定目录，状态栏实时显示进度。
- **配额实时刷新**：登录状态栏显示“今日剩余下载 x/10”，每次下载完成及每分钟自动刷新，无需重启。
- **绿色便携**：设置、收藏、登录会话全部保存在程序目录的 `data\` 下，整个文件夹可复制到任意位置（含 U 盘），且自带 .NET 运行时，无需安装。

## 下载与运行

1. 前往 [Releases 页面](https://github.com/jhiae/zlib-gui/releases/latest)，下载最新版 `zlib-gui-portable-win-x64.zip`（当前版本 v1.0.1）。
2. 解压到任意文件夹（例如 `D:\Tools\zlib-gui`）。
3. 双击 `zlib-gui.exe`（或 `启动.bat`）即可运行。

系统要求：Windows 10 / 11 x64。压缩包内已包含 .NET 10 运行时与 `zlib.exe`，无需额外安装。

## 使用说明

1. **检测域名**：首次运行若未登录，程序会自动检测可用域名；也可手动点击“检测域名”。
2. **登录**：点击“登录”，输入 Z-Library 账号邮箱与密码（或在登录框中选择浏览器导出的 cookie 文件）。
3. **搜索**：在“搜索”页输入书名 / 作者 / ISBN，例如 `植物志`，回车或点击“搜索”。
4. **翻页**：结果列表上方有 `首页 / 上一页 / 下一页 / 末页` 按钮及“跳至”页码输入框。
5. **下载**：勾选需要的书籍，点击底部“下载已勾选”。下载目录在窗口顶部设置。
6. **收藏**：在结果列表中右键某本书 → “加入收藏夹”。切换到“收藏”页，勾选后下载；右键“从收藏夹移除”可取消收藏。

## 数据与便携性

所有用户数据都保存在 `zlib-gui.exe` 同目录的 `data\` 文件夹中：

| 路径 | 内容 |
| --- | --- |
| `data\settings.json` | 下载目录、域名、zlib.exe 路径等设置 |
| `data\favorites.json` | 本地收藏夹 |
| `data\home\.config\zlib\` | zlib CLI 的登录会话与配置 |

- 换电脑或换文件夹时连同 `data\` 一起复制，即可保留登录状态与收藏。
- 首次以绿色版运行时，会自动从旧位置（`%APPDATA%\ZlibGui` 与用户目录 `.config\zlib`）迁移原有设置、收藏和登录会话。
- 若程序放在只读位置（如 `Program Files`），会自动改用 `%APPDATA%\ZlibGui` 保存数据。
- `zlib.exe` 需与 `zlib-gui.exe` 位于同一目录，程序会优先使用同目录的 `zlib.exe`。

## 从源码构建

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download)。

```powershell
# 调试构建
dotnet build src\ZlibGui.csproj -c Release

# 发布自包含单文件绿色版（输出到 portable-single\）
dotnet publish src\ZlibGui.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true -o portable-single
```

也可以直接双击 `scripts\发布绿色版.bat`（Windows 下）。发布完成后，把上游的 `zlib.exe` 放到 `portable-single\zlib-gui.exe` 同目录即可。

`zlib.exe` 来自 [heartleo/zlib](https://github.com/heartleo/zlib) 的 Release 页面，本仓库不包含其源码，仅随绿色包一并分发其编译产物（MIT 许可）。

## 项目结构

```
src/
  ZlibGui.csproj      WinForms 项目文件（net10.0-windows）
  Program.cs          入口
  MainForm.cs         主窗口：设置、登录状态、搜索分页、收藏页、定时刷新配额
  LoginForm.cs        登录对话框
  ResultsPanel.cs     结果列表控件：勾选下载、右键收藏、进度回调
  Cli.cs              调用 zlib.exe 并解析 JSON
  FavoritesStore.cs   本地收藏夹持久化
  AppPaths.cs         绿色版数据目录解析与旧数据迁移
  app.ico             应用图标
scripts/
  发布绿色版.bat       一键发布自包含单文件绿色版
docs/
  icon.png            图标预览
```

## 更新日志

### v1.0.1

- 修复在“收藏”页右键“从收藏夹移除”无反应的问题：现在会准确移除所点击的条目，并立即刷新列表和 `data\favorites.json`。
- 改进右键菜单目标绑定，避免收藏 / 取消收藏作用到其他条目。
- 发布包不再附带调试符号（`.pdb`），编译产物不包含本机用户路径。

### v1.0.0

- 首个公开版本：登录 / 退出、域名检测、搜索筛选与分页、右键收藏、本地收藏夹、批量下载、下载配额实时刷新、图书馆图标与绿色便携打包。

## 致谢与许可

- 本程序以 [MIT License](LICENSE) 开源。
- 命令行核心 [heartleo/zlib](https://github.com/heartleo/zlib) 采用 MIT 许可，版权归其作者所有，详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
- 本项目为第三方图形界面封装，与 Z-Library 官方无关。请遵守所在地区法律法规及网站服务条款，仅用于个人学习与合法获取文献。
