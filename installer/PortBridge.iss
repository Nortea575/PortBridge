#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#ifndef NumericVersion
  #define NumericVersion AppVersion
#endif

[Setup]
AppId={{A987D88A-9222-4860-A806-6277E3A496FF}
AppName=PortBridge
AppVersion={#AppVersion}
AppVerName=PortBridge {#AppVersion}
AppPublisher=Nortea575
AppPublisherURL=https://github.com/Nortea575/PortBridge
AppSupportURL=https://github.com/Nortea575/PortBridge/issues
AppUpdatesURL=https://github.com/Nortea575/PortBridge/releases/latest
VersionInfoVersion={#NumericVersion}.0
VersionInfoProductVersion={#NumericVersion}.0
VersionInfoTextVersion={#AppVersion}
VersionInfoProductTextVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\PortBridge
UsePreviousAppDir=yes
UsePreviousTasks=no
DisableWelcomePage=no
DisableProgramGroupPage=yes
LicenseFile=LICENSE
SetupIconFile=src\PortBridge\assets\PortBridge.ico
UninstallDisplayName=PortBridge
UninstallDisplayIcon={app}\PortBridge.exe
AppMutex=Local\PortBridge.Desktop
PrivilegesRequired=lowest
SetupArchitecture=x64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern dark
CloseApplications=no
RestartApplications=no
Compression=lzma2
SolidCompression=yes
OutputDir=dist
OutputBaseFilename=PortBridge-{#AppVersion}-Setup-x64
SourceDir=..

[Languages]
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Messages]
SetupAppRunningError=安装程序检测到 %1 仍在运行。请保存终端工作、完成文件传输，然后从系统托盘退出 PortBridge，再点击“确定”重试。
UninstallAppRunningError=卸载程序检测到 %1 仍在运行。请保存终端工作、完成文件传输，然后从系统托盘退出 PortBridge，再点击“确定”重试。

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："; Flags: unchecked
Name: "startup"; Description: "登录 Windows 时启动 PortBridge"; GroupDescription: "登录选项："; Flags: unchecked

[Files]
Source: "dist\setup-staging\win-x64\PortBridge.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "dist\setup-staging\win-x64\ui\*"; DestDir: "{app}\ui"; Flags: ignoreversion recursesubdirs
Source: "dist\setup-staging\win-x64\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "dist\setup-staging\win-x64\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "dist\setup-staging\win-x64\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\PortBridge"; Filename: "{app}\PortBridge.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\PortBridge"; Filename: "{app}\PortBridge.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\PortBridge.exe"; Description: "启动 PortBridge"; Flags: postinstall nowait skipifsilent unchecked

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  RunValueName = 'PortBridge';
  WebViewKey = 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

var
  StartupTaskInitialized: Boolean;

function HasWebViewRuntime(Root: HKEY): Boolean;
var
  Value: String;
  Version: Int64;
begin
  Result := RegQueryStringValue(Root, WebViewKey, 'pv', Value) and
            StrToVersion(Value, Version) and (Version > 0);
end;

function InitializeSetup: Boolean;
begin
  Result := HasWebViewRuntime(HKCU) or HasWebViewRuntime(HKLM32);
  if not Result then
    SuppressibleMsgBox(
      'PortBridge 需要 Microsoft Edge WebView2 Runtime。请安装后重新运行本安装程序。' + #13#10#13#10 +
      '离线安装时，请在联网设备上从以下页面下载 Evergreen Standalone Installer (x64)，复制到本机后运行。' + #13#10 +
      'https://developer.microsoft.com/microsoft-edge/webview2/#download',
      mbCriticalError, MB_OK, IDOK);
end;

function HasExplicitTaskSelection: Boolean;
var
  I: Integer;
  Parameter: string;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    Parameter := Uppercase(ParamStr(I));
    if (Parameter = '/TASKS') or (Copy(Parameter, 1, 7) = '/TASKS=') or
       (Parameter = '/MERGETASKS') or (Copy(Parameter, 1, 12) = '/MERGETASKS=') then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  StartupCommand: string;
begin
  if (CurPageID = wpSelectTasks) and not StartupTaskInitialized then
  begin
    StartupTaskInitialized := True;
    if not HasExplicitTaskSelection then
    begin
      if RegQueryStringValue(HKCU, RunKey, RunValueName, StartupCommand) and
         (StartupCommand <> '') then
        WizardSelectTasks('startup')
      else
        WizardSelectTasks('!startup');
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if WizardIsTaskSelected('startup') then
      RegWriteStringValue(HKCU, RunKey, RunValueName,
        '"' + ExpandConstant('{app}\PortBridge.exe') + '" --startup')
    else
      RegDeleteValue(HKCU, RunKey, RunValueName);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKCU, RunKey, RunValueName);
end;
