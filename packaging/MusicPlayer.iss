#ifndef PublishDir
  #error Run packaging\Build.ps1 to publish the x64 application first.
#endif
[Setup]
AppId={{87E5D57C-720E-4C97-887D-41487A0495AB}
AppName=Citla 音乐播放器
AppVersion=1.6.0
VersionInfoVersion=1.6.0.0
DefaultDirName={localappdata}\Programs\Citla Music
DefaultGroupName=Citla 音乐播放器
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
OutputDir=..\artifacts
OutputBaseFilename=MusicPlayer-Setup
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\Citla.ico
CloseApplications=yes

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,*.lib"

[Icons]
Name: "{group}\Citla 音乐播放器"; Filename: "{app}\MusicPlayer.Desktop.exe"; IconFilename: "{app}\Citla.ico"; IconIndex: 0
Name: "{userdesktop}\Citla 音乐播放器"; Filename: "{app}\MusicPlayer.Desktop.exe"; IconFilename: "{app}\Citla.ico"; IconIndex: 0; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "在桌面创建播放器快捷方式"; Flags: unchecked

[Run]
Filename: "{app}\MusicPlayer.Desktop.exe"; Description: "打开 Citla 音乐播放器"; Flags: nowait postinstall skipifsilent
