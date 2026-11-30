# 第三方组件声明

安装目录中的 `licenses` 包含开源许可正文、VideoLAN 作者列表及依赖包附带的声明。

| 组件 | 来源与许可 |
| --- | --- |
| .NET 10、WPF、Microsoft.Data.Sqlite、ProtectedData | Microsoft 与 .NET 贡献者，MIT 及附带的第三方声明。[.NET](https://github.com/dotnet/runtime) · [WPF](https://github.com/dotnet/wpf) · [EF Core](https://github.com/dotnet/efcore) |
| Windows SDK for .NET、WinRT.Runtime | Microsoft。安装包含系统媒体接口所需的 .NET 投影。[Windows SDK 许可](https://aka.ms/WinSDKLicenseURL) · [C#/WinRT 源码及许可](https://github.com/microsoft/CsWinRT) |
| SQLitePCLRaw 3.0.5 | Copyright 2014–2026 SourceGear, LLC，Apache-2.0。[源码](https://github.com/ericsink/SQLitePCL.raw) |
| SourceGear.sqlite3 3.53.4 | SQLite 公有领域，许可随原包附带。[SQLite](https://www.sqlite.org/copyright.html) |
| QRCoder 1.7.0 | Raffael Herrmann、Shane Krueger 与贡献者，MIT。[源码](https://github.com/Shane32/QRCoder/tree/v1.7.0) |
| LibVLCSharp 3.10.2 | VideoLAN 与贡献者，LGPL-2.1-or-later，动态链接。[绑定源码](https://code.videolan.org/videolan/LibVLCSharp) |
| LibVLC Windows 3.0.24 及插件 | VideoLAN 与各模块贡献者。库采用 LGPL-2.1-or-later，部分插件采用 GPL 或各自的上游许可。安装目录保留独立 DLL 和插件，可替换为兼容构建。[对应源代码](https://download.videolan.org/pub/videolan/vlc/3.0.24/vlc-3.0.24.tar.xz) · [模块与构建依赖](https://github.com/videolan/vlc/tree/3.0.24) |
| Inno Setup 6 | Jordan Russell、Martijn Laan 与贡献者。编译器生成本产品的安装及卸载程序。[许可](https://jrsoftware.org/files/is/license.txt) |

B 站适配器以 C# 独立实现。开发时参考了 BBPlayer 的网页接口调用并使用 yt-dlp 核对公开样本音轨。安装包中的网络请求由播放器自身发送。[BBPlayer 参考版本](https://github.com/bbplayer-app/BBPlayer/blob/f46f99e2d84d47a3fa2a4e48b64027649c763992/apps/mobile/src/lib/api/bilibili/api.ts) · [yt-dlp 解析器](https://github.com/yt-dlp/yt-dlp/blob/master/yt_dlp/extractor/bilibili.py)
