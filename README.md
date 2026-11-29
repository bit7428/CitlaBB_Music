# Citla 音乐播放器

面向 Windows x64 的 B 站桌面音频播放器。打开 [MusicPlayer-Setup.exe](artifacts/MusicPlayer-Setup.exe) 可为当前 Windows 用户安装。安装包自带 .NET、SQLite 和 LibVLC，同一安装标识支持覆盖升级。

## 使用

1. 点「扫码登录」，在哔哩哔哩 App 中确认。账号选择器可以切换已保存的账号。
2. 输入关键词或 BV 号，回车搜索。点「试听」播放第一 P，点「加入歌单」选择目标歌单。试听播完自动停止。
3. 左侧「＋」可创建歌单，默认歌单可编辑且始终保留。歌单播放支持正序、反序和随机循环。
4. 歌单行的「缓存」保存当前账号获准离线使用的原轨。缓存可跨歌单复用。播放优先使用返回的 FLAC，其次使用最高码率的可播 AAC。来源拒绝访问时会提示；网络不可达时可使用该账号已经完成的离线缓存。
5. 底部显示已播时间和音源总时长。拖动或点击进度条可定位，聚焦后也可用方向键微调。音量滑块单独控制播放器，范围为 0%–100%，重启后恢复上次设置。音源尚未提供时长或不支持定位时，进度条暂不可调。
6. 点「悬浮窗」可切换到置顶小窗。小窗支持上／下一首、暂停／继续、返回主窗口和退出。首次关闭主窗口时，可选择隐藏并显示小窗，或直接退出。勾选「记住我的选择」会保存偏好，可在主窗口的「设置」中改回「每次询问」。

账号会话由 Windows DPAPI CurrentUser 加密。数据库和音频缓存位于 `%LOCALAPPDATA%\MusicPlayer`。本机多个 B 站账号共用歌单，各自保有独立的会话及缓存。卸载保留这个目录，以便重装恢复歌单。数据库还包含账号 UID、昵称和歌单，分享项目时只需发送安装包。Git 忽略数据库、缓存、会话导出和网络抓包文件。

## 开发、测试和打包

需要 Windows x64、.NET 10 SDK，打包另需 Inno Setup 6。解决方案包含四个生产项目 Domain、Application、Infrastructure、Desktop，以及独立的 Tests 项目。WPF 装配用例，基础设施提供 SQLite、HTTP、DPAPI 和原生 VLC 播放。

```powershell
dotnet restore MusicPlayer.slnx
dotnet test MusicPlayer.slnx -c Release
dotnet run --project src/MusicPlayer.Desktop
.\packaging\Build.ps1
```

打包脚本使用 `dotnet publish -c Release -r win-x64 --self-contained true`，从新的暂存目录打包，检查原生依赖、排除测试程序集并输出 SHA-256。可用 `-Compiler` 指定 ISCC.exe。输出为 `artifacts\MusicPlayer-Setup.exe`。版本开发在功能分支完成，先写回归测试，通过后合并至 `main`。测试源码随仓库保留；发布包仅包含运行所需文件和许可声明。详见 [第三方组件声明](THIRD-PARTY-NOTICES.md)。

## 首版验收

| 链路 | 结果 |
| --- | --- |
| 登录、重开、搜索 | 用户完成了本机扫码。重开后使用保存的普通账号，关键词「音乐」返回 19 条结果。 |
| 公开样本 | `BV17x411w7KC` 第一 P，CID 279786。该普通账号实测返回 30216 档 AAC（mp4a.40.2），50,806 bit/s。公开查询与 yt-dlp 得出的独立音轨档位一致。 |
| 流和缓存 | CDN Range 请求返回 HTTP 206。缓存文件长 1,265,842 字节。用实际播放器适配器分别打开 CDN 音轨及本地缓存，播放时钟均超过 2 秒。独立静音样本正常触发 VLC 播放结束回调。 |
| 自动化验收 | 首版 36 项通过，包含临时 SQLite、DPAPI、账号和缓存隔离、缓存故障修复、撤销离线权限、队列跨轮、快速切歌、搜索竞态、试听结束及整轮失败。 |
| 验证范围 | 大会员、同视频 FLAC 和独立干净 Windows 虚拟机仍待验收。本机试装包含同版本覆盖。 |

### 内存复测

首版本机普通账号、上述 AAC 样本的安装版结果如下。每个场景每秒采一次，共 8 次。离线场景给该播放器进程设置不可达代理，播放已完成的账号缓存。连续点播场景对同一结果重新试听 5 次。

| 场景 | 最小 MB | 平均 MB | 最大 MB |
| --- | ---: | ---: | ---: |
| 空闲 | 83.28 | 83.33 | 83.37 |
| 在线稳定播放 | 126.46 | 132.68 | 135.30 |
| 离线播放 | 101.29 | 101.32 | 101.38 |
| 连续点播后 | 129.84 | 135.43 | 138.79 |

使用 `scripts\Measure-Memory.ps1` 采样整个进程树的专用工作集。每次固定账号、视频第一 P、音轨与采样时长，分别记录空闲、在线稳定播放、离线播放、连续切歌后的结果。以下示例输出十进制 MB 和二进制 MiB。

```powershell
$playerId = (Get-Process MusicPlayer.Desktop).Id
.\scripts\Measure-Memory.ps1 -RootProcessId $playerId -Scenario online -Samples 15 -IntervalSeconds 2
```

浏览器基线由用户选择延期复测。复测时单开浏览器并用其主进程 PID 运行同一脚本。已有浏览器常驻时，另取打开 B 站标签页前后的进程组差值。降幅按 `(浏览器实测 MB − 播放器实测 MB) / 浏览器实测 MB × 100%` 计算。用户原观察值约 925 MB，稳定播放预算为 200 MB。
