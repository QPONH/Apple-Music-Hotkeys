Apple Music Hotkeys  |  Windows x64

直接运行 MusicFloat.exe。Windows x64 单文件版已包含 .NET 8 桌面运行时。
可在「当前控制 → 悬浮歌词」调整歌词来源顺序、翻译与排版。详见源码根目录 README.md。

先打开 Apple Music 桌面版并播放音乐。
Ctrl + Shift + 左 / 右    上一曲 / 下一曲
Ctrl + Shift + 空格       播放 / 暂停
Ctrl + Shift + 上 / 下    Apple Music 应用音量 ±5 个百分点

在「当前控制」启用悬浮歌词。修改设置后点「应用」保存。
在「通用设置 → 开机自动播放」选择「鼠标双击第一首」，先捕获歌曲位置。
双击间隔默认 120 毫秒，可设 50–1000 毫秒。请先暂停音乐，再点「检查（运行一次）」。
检查会使用当前输入并实际操作 Apple Music，不会写入设置。测试时请勿操作键鼠。

左键点击托盘图标打开设置，右键退出。
配置、缓存和日志保存在 %LOCALAPPDATA%\AppleMusicOverlay。
使用说明和源码 https://github.com/QPONH/Apple-Music-Hotkeys
上游 https://github.com/Adudumax/MusicFloat
许可 GPL-3.0-only，见 LICENSE。
