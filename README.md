# 分段游玩记录

PotatoVN 纯原生 WinUI 3 插件，记录每次游玩的起止时段，在「游玩时长」页以分段柱状图展示。零反射，纯本地运行，不修改宿主原有时长数据。

![PotatoVN](https://img.shields.io/badge/PotatoVN-v1.10.2%2B-638FFF?style=flat-square)
![.NET](https://img.shields.io/badge/.NET-8.0%20WinUI%203-512BD4?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-D8A94B?style=flat-square)

## 功能

- **分段柱状图**：按单次游玩切分每日柱状图，悬停查看起止时间与持续时长，未细分的历史时长以半透明段补齐
- **时段管理弹窗**：点击「游玩时长」页顶栏「时段」按钮或任意日期柱状图打开，支持全部/单日筛选、补录、编辑与删除
- **分段数字录入**：`YYYY/MM/DD HH:mm` 分段输入，支持直接键入自动跳段、方向键/鼠标滚轮调节及日历选日期
- **自动记录与恢复**：过滤不足 1 分钟会话，无游戏运行时零定时器与磁盘 I/O；支持托盘重启续接、休眠超 5 分钟分段与异常退出结算

## 安装

- **插件商店**：PotatoVN → `插件` → `插件商店`，搜索 **分段游玩记录** 安装
- **本地导入**：下载 `PotatoVN-PlaySessions.pvnplugin.zip`，在 `插件` → `添加插件（本地压缩包）` 导入

## 数据存储

默认保存于 `%UserProfile%\.potatovn-playsessions\`（MSIX 沙箱外，更新或重装不丢失，支持插件设置页一键打开）：

- `active-sessions.json`：进行中会话
- `sessions.jsonl`：已完成会话日志（每行一条 JSON，含 `start` / `end` / `endReason`）

## 构建

需要 Windows 10/11、.NET 8+ SDK 与 PotatoVN 源码或本地安装目录：

```powershell
powershell -ExecutionPolicy Bypass -File .\build-package.ps1 -Configuration Release
```

产物输出至 `artifacts\PotatoVN-PlaySessions.pvnplugin.zip`。

## 许可

[MIT License](LICENSE)
