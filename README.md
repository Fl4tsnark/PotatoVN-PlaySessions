# 分段游玩记录（PotatoVN-PlaySessions）

面向 PotatoVN 的纯原生 WinUI 3 插件，记录每次游玩的起止时段，并在原版「游玩时长」页面以分段柱状图展示。零反射实现，纯本地运行，不修改宿主原有时长数据。

![Release](https://img.shields.io/github/v/release/Fl4tsnark/PotatoVN-PlaySessions?style=flat-square&color=436EE8)
![PotatoVN](https://img.shields.io/badge/PotatoVN-v1.10.2%2B-638FFF?style=flat-square)
![.NET](https://img.shields.io/badge/.NET-8.0%20WinUI%203-512BD4?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-D8A94B?style=flat-square)

## 功能

- **原生分段柱状图与悬停提示**：在「游玩时长」页面将每日总时长条替换为按单次游玩切分的原生分段柱，鼠标悬停可查看每段的起止时间、持续时长及结束原因；当日若存在未细分的历史时长，自动以半透明段落补齐。
- **原生风格时段管理弹窗**：在「游玩时长」页顶部命令栏新增「时段」按钮，也可直接点击任意日期的柱状图打开时段管理弹窗；支持全部/单日筛选、补录、双击或按钮编辑与删除，点击确定后统一写入并刷新图表。
- **分段数字与滚轮时间录入**：补录与编辑弹窗使用 `YYYY/MM/DD HH:mm` 分段数字输入控件，支持点击选段、键盘直接输入数字（自动进位切换下一段）、方向键与鼠标滚轮步进调节，以及右侧日历浮层选日期。
- **自动记录与异常恢复**：监听宿主游戏启动与停止消息记录会话（自动忽略不足 1 分钟的记录），无游戏运行时零定时器、零磁盘 I/O；兼容托盘 `/r` 重启续接，系统休眠间隔超过 5 分钟自动分段，异常退出后下次启动按最后心跳时间结算。
- **数据目录快捷入口**：在插件设置页展示当前数据目录路径，并提供「打开目录」按钮。

## 安装

- **插件商店（推荐）**：打开 PotatoVN → `插件` → `插件商店`，搜索 **分段游玩记录** 安装。
- **本地压缩包导入**：前往 [Releases](https://github.com/Fl4tsnark/PotatoVN-PlaySessions/releases) 下载 `PotatoVN-PlaySessions.pvnplugin.zip`，在 `插件` → `添加插件（本地压缩包）` 中导入。

## 数据目录与格式

记录文件保存在 MSIX 沙箱外的用户目录，更新插件或重装宿主不会丢失，便于备份或其他插件只读联动：

```text
%UserProfile%\.potatovn-playsessions\
├── active-sessions.json   # 进行中会话（启动时同步原子落盘，每 60 秒心跳刷新）
└── sessions.jsonl         # 已完成会话日志（UTF-8 无 BOM，每行一条 JSON）
```

`sessions.jsonl` 单行格式（`v = 1`，时间带本地时区偏移 ISO-8601）：

```json
{"v":1,"id":"...","gameUuid":"...","start":"2026-12-24T21:15:00+08:00","end":"2026-12-24T22:40:12+08:00","endReason":"normal"}
```

`endReason` 取值说明：

- `normal`：收到游戏停止消息正常结算
- `recovered`：启动对账或心跳检测发现宿主计时任务已结束，按 `lastSeenAt` 结算
- `sleep_split`：相邻心跳间隔超过 5 分钟（系统休眠/待机），按旧 `lastSeenAt` 截断并开启新段
- `manual`：用户在时段管理弹窗中手动补录

## 说明与限制

- 仅支持 Windows 10 / 11，需 PotatoVN v1.10.2 及以上版本，无 WebView2 依赖。
- 零反射，不修改宿主 `Galgame.PlayedTime`、`TotalPlayTime` 或 `PlayCount`；手动补录、编辑或删除时段仅影响本插件的分段展示，不会改动宿主原有总时长。
- 卸载插件时若勾选删除数据，将清理 `%UserProfile%\.potatovn-playsessions\` 内的记录文件；未勾选则保留历史记录。

## 本地构建

环境要求：Windows 10 / 11、.NET 8+ SDK、PowerShell，以及 PotatoVN 宿主源码（或本地已安装的 PotatoVN）。

```powershell
powershell -ExecutionPolicy Bypass -File .\build-package.ps1 -Configuration Release
```

如本机 .NET 8 SDK 未加入 `PATH`，可通过 `-DotnetPath` 指定路径；构建完成后产物位于：

- `artifacts\PotatoVN-PlaySessions.pvnplugin.zip`（插件商店 / 本地导入包）
- `dist\PotatoVN-PlaySessions.zip`（本地导入包）
- `dist\PotatoVN-PlaySessions\`（开发者模式加载目录）

## 许可

[MIT License](LICENSE)
