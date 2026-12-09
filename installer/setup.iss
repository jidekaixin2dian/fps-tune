; fps-tune Inno Setup installer (supports both offline full & lite online flavors)
#define MyAppName "FPS 帧律"
#ifndef MyAppVersion
  #error 请通过 build-installer.ps1 构建，由其注入 /DMyAppVersion（版本唯一来源：Directory.Build.props）
#endif
#ifndef MyAppFlavor
  #define MyAppFlavor "offline"
#endif
#ifndef MyAppPayloadDir
  #if MyAppFlavor == "lite"
    #define MyAppPayloadDir "..\dist\folder-" + MyAppVersion
  #else
    #define MyAppPayloadDir "..\dist\offline-folder-" + MyAppVersion
  #endif
#endif
#ifndef MyAppOutputDir
  #define MyAppOutputDir "..\dist\installer"
#endif
#ifndef MyAppArtDir
  #define MyAppArtDir "..\dist\installer-art"
#endif
#if MyAppFlavor == "lite"
  #ifndef DotNetDesktopMinPatch
    #error DotNetDesktopMinPatch must match the lite runtimeconfig.
  #endif
  #define MyOutputBase "FpsTune-Setup-Lite-" + MyAppVersion
#else
  #define MyOutputBase "FpsTune-Setup-" + MyAppVersion
#endif
#define MyAppPublisher "FPS 帧律"
#define MyAppExeName "FpsTune.exe"

[Setup]
AppId={{8D6E7F3A-4C5B-4D1E-9A2B-7C0F6E1D8B4A}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
LicenseFile=..\LICENSE
DefaultDirName={autopf}\FpsTune
UsePreviousAppDir=yes
DisableDirPage=no
AlwaysShowDirOnReadyPage=yes
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir={#MyAppOutputDir}
OutputBaseFilename={#MyOutputBase}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
WizardSizePercent=115
DisableWelcomePage=no
SetupIconFile=..\FpsTune.Wpf\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
WizardImageFile={#MyAppArtDir}\wizard.bmp
WizardSmallImageFile={#MyAppArtDir}\logo.bmp
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupLogging=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务:"; Flags: unchecked

[Files]
Source: "{#MyAppPayloadDir}\fpstune-install-files.txt"; Flags: dontcopy
; Ordinary directory install (no single-file self-extraction): fast cold start + complete legal texts.
Source: "{#MyAppPayloadDir}\*"; Excludes: "*.pdb,Directory.Build.props,fpstune-install-files.txt"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Keep the old manifest available if removing a stale file fails and Setup needs to be retried.
Source: "{#MyAppPayloadDir}\fpstune-install-files.txt"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: RemoveStalePayload

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; runasoriginaluser：安装器以管理员运行，末尾“立即运行”必须回到原用户权限，
; 避免整个 GUI 在无感知的提权上下文中启动。
Filename: "{app}\{#MyAppExeName}"; Description: "立即运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent runasoriginaluser; Check: NotManagedUpdate

[Messages]
WelcomeLabel1=安装 FPS 帧律
#if MyAppFlavor == "lite"
WelcomeLabel2=系统调校与性能测量，从检测到实测（轻量在线版）。%n%n如本机未安装 .NET 10 桌面运行库，安装程序将自动从微软官方获取。
#else
WelcomeLabel2=系统调校与性能测量，从检测到实测（离线完整版）。%n%n已内置运行环境，断网亦可直接安装使用。
#endif

[Code]
const
  PayloadManifestName = 'fpstune-install-files.txt';

var
#if MyAppFlavor == "lite"
  DownloadPage: TDownloadWizardPage;
#endif
  PreviousPayload: TArrayOfString;
  NextPayload: TArrayOfString;

function WinGetFileAttributes(FileName: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

{ Check reparse points strictly inside AppDir along RelativePath (never rejecting symlinked ancestors above AppDir). }
function HasLinkedSegmentUnderAppDir(AppDir, RelativePath: String): Boolean;
var
  Current, Rest, Segment: String;
  SepPos: Integer;
  Attrs: LongWord;
begin
  Result := False;
  Current := RemoveBackslashUnlessRoot(AppDir);
  Rest := RelativePath;
  while Rest <> '' do
  begin
    SepPos := Pos('\', Rest);
    if SepPos > 0 then
    begin
      Segment := Copy(Rest, 1, SepPos - 1);
      Delete(Rest, 1, SepPos);
    end
    else
    begin
      Segment := Rest;
      Rest := '';
    end;
    if Segment = '' then Continue;
    Current := AddBackslash(Current) + Segment;
    Attrs := WinGetFileAttributes(Current);
    if (Attrs <> $FFFFFFFF) and ((Attrs and $400) <> 0) then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function ReadPayloadEntry(Line: String; var RelativePath: String; var Hash: String): Boolean;
var
  I: Integer;
  C: Char;
  StartOfComponent: Boolean;
begin
  Result := False;
  if (Length(Line) < 67) or (Copy(Line, 65, 2) <> '  ') then Exit;
  Hash := Copy(Line, 1, 64);
  for I := 1 to 64 do
    if Pos(Hash[I], '0123456789ABCDEFabcdef') = 0 then Exit;
  RelativePath := Copy(Line, 67, Length(Line));
  StartOfComponent := True;
  for I := 1 to Length(RelativePath) do
  begin
    C := RelativePath[I];
    if StartOfComponent then
    begin
      if Pos(C, 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_') = 0 then Exit;
    end
    else if Pos(C, 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_./-') = 0 then Exit;
    StartOfComponent := C = '/';
  end;
  if (RelativePath[Length(RelativePath)] = '/') or (RelativePath[Length(RelativePath)] = '.') or
     (Pos('./', RelativePath) > 0) or (CompareText(RelativePath, PayloadManifestName) = 0) or
     (Pos('unins', Lowercase(RelativePath)) = 1) then Exit;
  StringChangeEx(RelativePath, '/', '\', True);
  Result := True;
end;

function LoadPayload(FileName: String; var Lines: TArrayOfString): Boolean;
var
  I: Integer;
  RelativePath, Hash: String;
begin
  Result := False;
  if not LoadStringsFromFile(FileName, Lines) then Exit;
  if GetArrayLength(Lines) = 0 then Exit;
  for I := 0 to GetArrayLength(Lines) - 1 do
    if not ReadPayloadEntry(Lines[I], RelativePath, Hash) then Exit;
  Result := True;
end;

procedure RemoveStalePayload;
var
  I: Integer;
  AppDir, RelativePath, Hash, Path, Parent: String;
  CurrentFiles: TStringList;
begin
  if GetArrayLength(PreviousPayload) = 0 then Exit;
  AppDir := ExpandConstant('{app}');
  CurrentFiles := TStringList.Create;
  try
    CurrentFiles.Sorted := True;
    for I := 0 to GetArrayLength(NextPayload) - 1 do
      if ReadPayloadEntry(NextPayload[I], RelativePath, Hash) then
        CurrentFiles.Add(RelativePath);
    for I := 0 to GetArrayLength(PreviousPayload) - 1 do
      if ReadPayloadEntry(PreviousPayload[I], RelativePath, Hash) and (CurrentFiles.IndexOf(RelativePath) < 0) then
      begin
        Path := AddBackslash(AppDir) + RelativePath;
        if HasLinkedSegmentUnderAppDir(AppDir, RelativePath) then
          Log('Preserved linked path: ' + RelativePath)
        else if FileExists(Path) then
        begin
          if CompareText(GetSHA256OfFile(Path), Hash) <> 0 then
            Log('Preserved modified file: ' + RelativePath)
          else
          begin
            if not DeleteFile(Path) then
              RaiseException('无法移除旧版文件，请关闭正在使用它的程序后重试：' + RelativePath);
            Parent := ExtractFileDir(Path);
            while CompareText(Parent, AppDir) <> 0 do
            begin
              if not RemoveDir(Parent) then Break;
              Parent := ExtractFileDir(Parent);
            end;
          end;
        end;
      end;
  finally
    CurrentFiles.Free;
  end;
end;

#if MyAppFlavor == "lite"
function HasRuntimeFiles(Root, Framework, RequiredFile: String): Boolean;
var
  FindRec: TFindRec;
  FrameworkDir, Patch: String;
  I: Integer;
  Numeric: Boolean;
begin
  Result := False;
  FrameworkDir := AddBackslash(Root) + 'shared\' + Framework;
  if FindFirst(AddBackslash(FrameworkDir) + '10.0.*', FindRec) then
  begin
    try
      repeat
        Patch := Copy(FindRec.Name, 6, Length(FindRec.Name));
        Numeric := Patch <> '';
        for I := 1 to Length(Patch) do
          if Pos(Patch[I], '0123456789') = 0 then Numeric := False;
        if Numeric and (StrToIntDef(Patch, -1) >= {#DotNetDesktopMinPatch}) and
           FileExists(AddBackslash(FrameworkDir) + FindRec.Name + '\' + RequiredFile) then
        begin
          Result := True;
          Exit;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function HasRuntimeAt(Root: String): Boolean;
begin
  Result := (Root <> '') and FileExists(AddBackslash(Root) + 'dotnet.exe') and
    HasRuntimeFiles(Root, 'Microsoft.NETCore.App', 'coreclr.dll') and
    HasRuntimeFiles(Root, 'Microsoft.WindowsDesktop.App', 'PresentationFramework.dll');
end;

function HasDotNetDesktop10: Boolean;
var
  Root: String;
begin
  Result := False;
  if RegQueryStringValue(HKLM64, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64', 'InstallLocation', Root) then
    Result := HasRuntimeAt(Root);
  if not Result then
  begin
    Root := ExpandConstant('{commonpf64}\dotnet');
    if IsArm64 then Root := AddBackslash(Root) + 'x64';
    Result := HasRuntimeAt(Root);
  end;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage('下载 .NET 10 桌面运行库', '轻量版需要 .NET 10 Desktop Runtime (x64)，正在从微软官方获取…', nil);
end;

function PrepareDotNetDesktop10(var NeedsRestart: Boolean): String;
var
  RuntimeInstaller: String;
  ExitCode: Integer;
begin
  Result := '';
  if HasDotNetDesktop10 then Exit;
  DownloadPage.Clear;
  DownloadPage.Add('https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe', 'windowsdesktop-runtime-10-win-x64.exe', '');
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
    except
      if DownloadPage.AbortedByUser then Result := '已取消下载 .NET 桌面运行库。'
      else Result := '无法下载 .NET 桌面运行库：' + GetExceptionMessage;
      Exit;
    end;
  finally
    DownloadPage.Hide;
  end;
  RuntimeInstaller := ExpandConstant('{tmp}\windowsdesktop-runtime-10-win-x64.exe');
  if not Exec(RuntimeInstaller, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
    Result := '无法启动 .NET 桌面运行库安装程序：' + SysErrorMessage(ExitCode)
  else if (ExitCode <> 0) and (ExitCode <> 3010) then
    Result := '安装 .NET 桌面运行库失败，退出码：' + IntToStr(ExitCode)
  else if not HasDotNetDesktop10 then
  begin
    NeedsRestart := ExitCode = 3010;
    Result := '安装后仍找不到需要的 .NET 10 桌面运行库 (x64)。';
  end;
end;
#endif

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  AppDir, PreviousManifest, TempManifest: String;
begin
  Result := '';
  SetArrayLength(PreviousPayload, 0);
  TempManifest := ExpandConstant('{tmp}\') + PayloadManifestName;
  if not FileExists(TempManifest) then ExtractTemporaryFile(PayloadManifestName);
  if not LoadPayload(TempManifest, NextPayload) then
  begin
    Result := '安装包文件清单无效，请重新下载安装包。';
    Exit;
  end;
  AppDir := ExpandConstant('{app}');
  PreviousManifest := AddBackslash(AppDir) + PayloadManifestName;
  if FileExists(PreviousManifest) then
    if not LoadPayload(PreviousManifest, PreviousPayload) then
    begin
      Log('Cannot read the previous payload manifest. Previous files were left in place.');
      SetArrayLength(PreviousPayload, 0);
    end;
#if MyAppFlavor == "lite"
  Result := PrepareDotNetDesktop10(NeedsRestart);
#endif
end;

function NotManagedUpdate: Boolean;
begin
  Result := ExpandConstant('{param:FpsTuneUpdate|0}') <> '1';
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  { An in-app update must replace the running app, rather than installing elsewhere. }
  Result := (PageID = wpSelectDir) and (not NotManagedUpdate);
end;
