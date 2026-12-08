# claude-notify

Claude Code 的 Windows 通知工具：任务完成、API 异常中断、权限请求、提问等待时，按策略播放提示音、中文语音播报，并在屏幕右下角弹出置顶提示窗。

本仓库是**源码仓库**，实际运行的是安装到全局 Claude 配置目录的副本。

## 目录结构

```
claude-notify/
├── ClaudeNotify.cs          # 主程序（C# 5，.NET Framework 4.8）
├── build.ps1                # 编译脚本（使用系统自带 csc.exe，无需 .NET SDK）
├── install.ps1              # 编译并安装到全局目录
├── config.json.example      # 默认配置示例（当前策略）
├── profiles/                # 策略文件
│   ├── standard.json        # 标准：声音 + 弹窗
│   ├── quiet.json           # 安静：只弹窗
│   ├── sound-only.json      # 只发声（静音时改弹窗）
│   └── aggressive.json      # 强制：取消静音 + 音量 70% + TTS
├── README.md
└── .gitignore               # 忽略 exe、logs、config.json
```

安装目标：`~/.claude/scripts/claude-notify/`（exe + profiles + README + config.json + logs）。`~/.claude/scripts` 作为所有脚本工具的总目录，每个工具占一个子目录，避免 `~/.claude` 根下越来越杂乱。

## 构建与安装

```powershell
# 只编译（产物在仓库目录）
powershell -ExecutionPolicy Bypass -File .\build.ps1

# 编译并安装到全局目录（保留已安装的 config.json 和 logs）
powershell -ExecutionPolicy Bypass -File .\install.ps1

# 重置当前策略为 standard
powershell -ExecutionPolicy Bypass -File .\install.ps1 -ResetProfile

# 仅复制不重新编译
powershell -ExecutionPolicy Bypass -File .\install.ps1 -NoBuild
```

**开发流程：先改本仓库源码 → 构建/安装 → 再验证全局副本。** 不要直接修改 `~/.claude/scripts/claude-notify/` 里的 exe 或源码（那是安装产物）。

## hooks 配置

安装脚本不修改 `settings.json`，需手动维护以下配置（当前已配置在 `C:\Users\XFYMT\.claude\settings.json`）：

```json
{
  "hooks": {
    "Stop": [
      { "hooks": [ { "type": "command", "command": "C:/Users/XFYMT/.claude/scripts/claude-notify/ClaudeNotify.exe", "args": ["--event", "done", "--stdin"], "async": true } ] }
    ],
    "StopFailure": [
      { "hooks": [ { "type": "command", "command": "C:/Users/XFYMT/.claude/scripts/claude-notify/ClaudeNotify.exe", "args": ["--event", "api_error", "--stdin"], "async": true } ] }
    ],
    "PermissionRequest": [
      { "matcher": "*", "hooks": [ { "type": "command", "command": "C:/Users/XFYMT/.claude/scripts/claude-notify/ClaudeNotify.exe", "args": ["--event", "permission", "--stdin"], "async": true } ] }
    ],
    "PreToolUse": [
      { "matcher": "AskUserQuestion", "hooks": [ { "type": "command", "command": "C:/Users/XFYMT/.claude/scripts/claude-notify/ClaudeNotify.exe", "args": ["--event", "question", "--stdin"], "async": true } ] }
    ],
    "Notification": [
      { "matcher": "idle_prompt", "hooks": [ { "type": "command", "command": "C:/Users/XFYMT/.claude/scripts/claude-notify/ClaudeNotify.exe", "args": ["--event", "idle", "--stdin"], "async": true } ] }
    ]
  }
}
```

| Claude Code 事件 | 本工具事件 | 触发时机 |
|---|---|---|
| `Stop` | `done` | 每次回合结束（任务完成或文本提问） |
| `StopFailure` | `api_error` | 回合因 API 错误结束（rate_limit / server_error 等） |
| `PermissionRequest` | `permission` | 请求工具授权时（即时） |
| `PreToolUse` (AskUserQuestion) | `question` | 选择型提问时 |
| `Notification` (idle_prompt) | `idle` | 空闲约 60 秒时 |

CLI 与 VS Code 扩展共享 `~/.claude/settings.json`，同一套 hooks 在两边生效。

## 切换策略

编辑安装目录下的 `config.json`，把 `profile` 改为策略名（下一个事件立即生效，无需重启）：

```json
{ "profile": "standard" }
```

可选值：`standard` | `quiet` | `sound-only` | `aggressive`

或：

```
ClaudeNotify.exe --use quiet
ClaudeNotify.exe --list
```

## 内置策略

| 策略 | 声音 | 弹窗 | 说明 |
|---|---|---|---|
| `standard` | ✅ | ✅ | 默认；API 错误附带中文 TTS |
| `quiet` | ❌ | ✅ | 只弹窗不发声，锁屏时不提示 |
| `sound-only` | ✅ | 静音时改为弹窗 | 只发声，适合专注工作 |
| `aggressive` | ✅ + TTS | ✅ | 取消静音、音量调到 70%，结束后恢复原状；默认不启用 |

## 兜底规则

| 系统状态 | 行为 |
|---|---|
| 正常 | 按策略渠道触发（声音 + 弹窗） |
| 系统静音 | 跳过声音，改为弹窗 |
| 锁屏 / 屏保 / 非活动会话 | 跳过弹窗，改用声音 |
| 静音 + 锁屏 | 两者都不触发 |

`quiet` 策略锁屏时不提示（弹窗看不到，且策略本身不发声）。

## 策略文件字段

```json
{
  "name": "standard",
  "fallback": {
    "enabled": true,
    "when_muted": "popup",              // 静音时改为 popup；可选 none / sound / keep
    "when_locked": "sound",             // 锁屏时改为 sound；可选 none / popup / keep
    "when_muted_and_locked": "none"     // 静音且锁屏；可选 none / popup / sound
  },
  "max_alert": {
    "enabled": false,                   // true 时取消静音并调音量
    "unmute": true,
    "volume": 60,                       // 0-100
    "restore": true                     // 提示结束后恢复原静音/音量
  },
  "throttle_ms": 1500,                  // 同一事件的最小间隔，防止连续弹
  "skip_permission_in_bypass": true,     // bypassPermissions 模式下跳过权限通知
  "events": {
    "done": {
      "channels": ["sound", "popup"],   // 可用 sound / popup；空数组 = 不提示
      "sound": {
        "wav": "C:\\Windows\\Media\\Windows Notify System Generic.wav",
        "beeps": [ { "freq": 800, "duration": 150, "gap": 80 } ]
      },
      "tts": { "enabled": false, "text": "任务完成" },
      "popup": {
        "title": "Claude Code ({source}) · {session}",
        "text": "任务完成",
        "subtitle": "{cwd}",
        "duration_ms": 5000,
        "accent": "info"                // info / warning / error / success
      }
    }
  }
}
```

占位符：`{session}`（会话名，如 `singboxgui-23`）、`{source}`（入口类型：CLI / VSCode / Desktop / Web）、`{cwd}`（工作目录完整路径）、`{cwd_name}`（目录名）、`{error}`（中文错误名）、`{error_raw}`、`{tool}`、`{message}`、`{detail}`、`{question}`、`{notification}`。

会话名读取顺序：① transcript 中最后一条 `custom-title`（`/rename` 与 VSCode 面板的 `Rename Session Tab` 写入）；② transcript 中最后一条 `ai-title`（Claude Code 自动生成的标题，VSCode 面板/标签通常显示的就是它）；③ `~/.claude/sessions/<pid>.json` 的 `name`（`/rename` 写入，或派生名如 `missav-9e`）；④ 工作目录名；⑤ session_id 前 8 位。入口类型从 `sessions/<pid>.json` 的 `entrypoint` 读取，读不到时回退为 `CLI`。弹窗标题默认显示 `Claude Code ({source}) · {session}`，副标题显示完整工作目录，便于同时开多个会话时区分。

- 只想要声音：`"channels": ["sound"]`
- 只想要弹窗：`"channels": ["popup"]`
- 某个事件不提示：`"channels": []`
- 关闭"每次回答都提示"：把 `done` 的 `channels` 改成 `[]`
- bypass 模式：`skip_permission_in_bypass` 为 `true`（默认）时，hook 输入 `permission_mode` 为 `bypassPermissions` 的权限事件不提示。注意 VSCode 扩展存在已知问题（状态栏显示 bypass，个别工具仍走权限询问），此开关可避免误报；日志会记录 `permission_mode` 与 `tool_name` 便于确认。

## 测试与排查

```
ClaudeNotify.exe --status                    查看静音/音量/锁屏状态与当前策略
ClaudeNotify.exe --list                      列出策略
ClaudeNotify.exe --test done                 测试"任务完成"通知
ClaudeNotify.exe --test api_error            测试错误提示（含中文 TTS）
ClaudeNotify.exe --dry-run --event done --simulate-state muted
                                             只输出决策不实际提示
```

- 日志：`logs/notify.log`
- 状态快照：`logs/status.txt`

## 实现要点

- **静音检测 / 音量控制**：CoreAudio `IAudioEndpointVolume`（COM interop），无需管理员权限。
- **锁屏检测**：`SHQueryUserNotificationState`（1 = 锁屏/屏保/非活动会话），回退到 `OpenInputDesktop` 桌面名。
- **弹窗**：WinForms 自绘窗口，`TopMost` + `WS_EX_NOACTIVATE`（不抢焦点），右下角；启动时 `SetProcessDPIAware` 声明 DPI 感知，按物理像素绘制，150%/200% 缩放下文字清晰不模糊。
- **提示音**：`System.Media.SoundPlayer` 播放 WAV；`kernel32!Beep` 播放 beep 序列。
- **TTS**：`System.Speech.Synthesis`，自动选择 zh-CN 语音（如 Microsoft Huihui）。
- **节流**：`%TEMP%\ClaudeNotify.throttle.json` 记录各事件上次触发时间。

## 已知限制

1. **手动 Esc / Ctrl+C 中断不会提示**：Claude Code 没有对应的 hook 事件，`Stop` 也明确不因用户中断触发。
2. **Windows Toast 在本机不可用**：实测 WinRT Toast 不显示（企业镜像/Shell 异常），故使用自绘置顶弹窗；BurntToast 底层相同，不保证可用。
3. **hooks 生效时机**：修改 `settings.json` 后需新开会话；当前会话可用 `/hooks` 查看。
4. **VSCode 面板模式**：扩展不是终端，终端铃声/OSC 不可用；本工具通过 hook 调系统 API，不受影响。`idle_prompt` 在面板可能不触发（官方已知问题）。
5. **提示音听不到**：默认输出设备为显示器音频且显示器无扬声器时无声，需在 Windows 声音设置中切换默认输出。
