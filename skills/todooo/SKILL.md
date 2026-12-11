---
name: todooo
version: 1.11.1
source: https://github.com/yeyt97/ToDooo
description: 通过 td 命令行管理本机 ToDooo 的待办、子任务和日程（含 iCloud 双向同步）。当用户要求查看、添加、修改、完成、删除待办或子任务，或者查看、创建、删除、同步日历日程时使用。
---

# ToDooo (`td`)

用 `td` 命令行与运行中的 ToDooo 桌面应用通信。所有写入都经由命名管道交给常驻进程，**界面立刻可见、提醒照常触发**；不要直接读写 `todo.db`。

- 应用未运行时，`td` 会自动以 `/bg` 静默拉起托盘实例并重试（`td status` 除外）；加 `--no-start` 可关闭自动拉起。
- 输出被重定向时自动返回 UTF-8 JSON；交互终端可显式加 `--json`。
- 完整命令与字段随时可通过 `td schema --json` 自查。

## 常用命令

### 状态与自发现
```powershell
td status --json
td schema --json
```

### 待办（Todo）
```powershell
# 新建（支持 ISO 时间或中文自然语言；建议 Agent 重试时带 --dedupe-key）
td todo add "写周报" --due "明天 9:00" --important --note "附上周数据" --tag 工作 --dedupe-key "agent-20261211-01" --json

# 列表（filter: all | open | done | overdue | today）
td todo list --filter open --limit 50 --json
td todo list --search "周报" --json

# 查看单条（含子任务，从 1 编号）
td todo show 12 --json

# 修改（只改传入的字段；--clear-due 清除截止时间）
td todo update 12 --title "新标题" --due "2026-12-15 18:00" --json

# 完成 / 取消完成
td todo done 12 --json
td todo undone 12 --json

# 删除（不可撤销，必须显式 --force，执行前应先向用户确认）
td todo delete 12 --force --json
```

### 子任务（Subtask）
子任务按父待办内从 `1` 开始的序号定位（与 `td todo show` 显示一致），支持标题、备注、截止时间、完成态全部字段：
```powershell
td todo subtask add 12 "收集数据" --due "明天 10:00" --note "先拉上月报表" --json
td todo subtask list 12 --json
td todo subtask update 12 1 --title "整理数据" --due "后天 12:00" --note "含同比增长" --done false --json
td todo subtask update 12 1 --clear-due --json
td todo subtask done 12 1 --json
td todo subtask undone 12 1 --json
td todo subtask rename 12 1 "整理数据" --json
td todo subtask delete 12 1 --force --json
```

### 日历（Calendar）
```powershell
# 查看日历集合（defaultCalendar 为不传 --calendar 时的默认写入目标）
td cal calendars --json

# 没连 iCloud 时可建本机日历
td cal new "本机" --json

# 查日程（读本地缓存，不联网；默认今天起 30 天）
td cal list --from "2026-12-01" --to "2026-12-31" --json

# 写日程（不传 --end 默认 1 小时；全天用 --all-day --date）
td cal add "产品评审" --start "明天 15:00" --end "明天 16:00" --location "3楼会议室" --url "https://example.com" --json
td cal add "年度体检" --all-day --date "2026-12-15" --json

# 改日程（按 UID，只改传入的字段；--clear-repeat 清除重复）
td cal update "<uid>" --title "产品评审（改期）" --start "后天 14:00" --location "4楼" --json

# 删日程（按 UID，循环日程会删整个系列；必须 --force 且先向用户确认）
td cal delete "<uid>" --force --json

# 立刻与 iCloud 双向同步
td cal sync --json
```

## 关键约定与退出码

- **时间**：输入和输出均为本地时间。输入支持 `2026-12-12 09:00`、`明天 9:00`、`周五`、`3天后`；输出为带时区偏移的 ISO 8601。
- **幂等**：新建待办传 `--dedupe-key <唯一键>`，重复调用不会插第二条，返回 `deduplicated: true`。
- **破坏性操作**：`todo delete`、`todo subtask delete`、`cal delete` 必须带 `--force`；调用前先确认用户意图。
- **退出码**：
  - `0`：成功
  - `2`：参数错误，或缺少 `--force` 确认
  - `3`：找不到目标（待办 / 子任务 / 日程 / 日历）
  - `5`：应用不可用、超时或网络不通（可重试）
  - `6`：日程已存本机但尚未推到云端（网络恢复后自动补传）
  - `7`：需要用户处理 iCloud 账号或应用专用密码（重试无效，提示用户去「设置 › 日历」重登）
  - `8`：`td` 与 ToDooo 协议版本不匹配
