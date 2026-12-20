# MusicFloat 14.88 · Apple Music Windows 版

在 Windows 上自动播放 Apple Music、使用全局快捷键和显示桌面歌词。支持跨虚拟桌面播放，无需切换窗口、移动鼠标或展开队列。

## 开始使用

1. 从托盘退出旧版 MusicFloat。把新版 `MusicFloat.exe` 放在固定目录，使用与 Apple Music 相同的 Windows 帐户普通双击启动。Windows x64 单文件版已包含 .NET 运行时。
2. 在 Apple Music 里播放一次歌单，保留待播歌曲。以后可在任意虚拟桌面打开 Apple Music。
3. 打开 MusicFloat 的「通用设置 → 开机自动播放」，勾选「没有当前曲目时，播放待播清单第一首」。点击「检查（运行一次）」会实际播放，不保存设置。
4. 勾选「启用」，点「应用」。首次启用会立即检测。以后每次启动 MusicFloat 时自动运行一次。

想登录 Windows 后自动播放，请另外勾选「开机启动」，并让 Apple Music 也随登录启动。MusicFloat 最多等待约两分钟，不会自行打开或移动 Apple Music 窗口。若希望工具也不弹出设置窗口，可勾选「启动时隐藏」。

## 提示“没有注册类”或 0x80040154

1. 从托盘退出 MusicFloat。右键程序 → 属性 → 兼容性，检查“以管理员身份运行此程序”，也检查“更改所有用户的设置”。可以取消勾选，或将新版放到**新的固定目录**并普通双击启动。原路径上的兼容性设置可能在覆盖文件后继续生效。若已启用开机启动，请在最终使用的位置运行程序以同步启动路径。
2. 两个程序都用同一用户普通启动。如果开机自动播放已启用，重新启动会尝试播放。要静默排查，请先在旧版关闭自动播放并点“应用”。然后打开“通用设置 → 开机自动播放 → 仅测试连接”。这个按钮只读取队列，即使队列为空也能确认连接是否正常。
3. 如果连接正常，保留待播歌曲后可点“检查（运行一次）”验证实际播放。若仍提示“激活资料库服务失败”，先重新打开 Apple Music 再测试。持续失败时可尝试 Windows 设置 → 应用 → Apple Music → 高级选项 → 修复。请保留报错步骤和错误码供排查。

## 播放规则

| Apple Music 状态 | MusicFloat 的操作 |
| --- | --- |
| 已在播放 | 跳过，不打断音乐 |
| 已暂停 | 继续当前歌曲 |
| 刚打开，没有当前歌曲 | 勾选首曲选项后播放待播清单第一首 |
| 待播清单为空 | 停止，不播放历史记录 |

例如，你可以留在桌面一，Apple Music 放在桌面二。播放过程中两个窗口都留在原桌面。新版自动播放不需要 Windows 媒体会话。旧版用户如曾关闭队列操作，请重新勾选首曲选项。

**只播放一次**　也可在快捷方式目标的程序路径后加一个空格和 `--play-once`。请先打开 Apple Music。该命令沿用已保存的首曲选项，立即尝试播放后退出，不显示设置页。

**没有声音时**　先确认 Apple Music 已登录、歌曲能正常播放、队列非空。开机时加载较慢可把「执行前等待」从 2 秒调到 5–10 秒，再点「检查」。自动播放依赖 Apple Music 本地服务，客户端更新后可能需要适配。失败时不会改为模拟点击或发送按键。

## 快捷键和歌词

| 操作 | 默认快捷键 |
| --- | --- |
| 上一首 / 下一首 | Ctrl + Shift + ← / → |
| 播放 / 暂停 | Ctrl + Shift + 空格 |
| 播放器音量增加 / 降低 5 个百分点 | Ctrl + Shift + ↑ / ↓ |

五个快捷键都直接控制 Apple Music，不需要 Windows 媒体会话。刚打开播放器时，按播放键可以从待播清单第一首开始。快捷键可在设置中重新绑定，修改后点「应用」。

**游戏中调音量**　每按一次调整 5 个百分点，按住不连发。连续按同方向的间隔小于 100 毫秒时仅响应一次，反方向可以立即生效。调整的是播放器内部音量，Windows 主音量和应用混音器保持不变。

首次调节以 Apple Music 上次保存的音量为起点，之后按已发送的值增减。播放器滑块和手动调整的音量可能未及时同步，请以听感为准。建议先按一次音量减，确认变化后再继续。若提示读不到音量，请在 Apple Music 里调整一次音量并正常退出再打开。

桌面歌词仍使用 Windows 媒体会话读取歌曲信息和进度，关闭歌词不影响快捷键。到「当前控制」启用悬浮歌词，调整后点「应用」。[歌词、翻译与歌单缓存说明](docs/歌词使用说明.md)

关闭窗口默认隐藏到托盘，左键托盘图标打开设置，右键可退出。设置、日志、歌词缓存及从本机 Apple Music 读取的通信组件缓存位于 `%LOCALAPPDATA%\AppleMusicOverlay`。联网查词会发送歌名、艺人等信息。

## 从源码构建

Windows 上安装支持 .NET 8 WPF 的 SDK，在源码根目录执行：

```powershell
dotnet run --project tests/Regression -c Release
dotnet publish src/AppleMusicOverlay -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false -o publish/win-x64
```

基于 [Apple Music Hotkeys](https://github.com/QPONH/Apple-Music-Hotkeys) 和 [MusicFloat](https://github.com/Adudumax/MusicFloat) 修改，沿用 [GPL-3.0-only](LICENSE)。

