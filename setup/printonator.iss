; Printonator — Inno Setup wizard script
; Build: ISCC.exe setup\printonator.iss

#define MyAppName "Printonator"
#define MyAppVersion "0.3.1"
#define MyAppPublisher "Phuc Nguyen"
#define MyAppExeName "Printonator.UI.exe"
#define MyAppURL "https://github.com/nanowind/Printonator"

[Setup]
AppId={{A1B2C3D4-1234-5678-9ABC-DEF012345678}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; Cần quyền admin: install vào Program Files + tự cài .NET Desktop Runtime (runtime installer phải chạy elevated).
PrivilegesRequired=admin
OutputDir=.
OutputBaseFilename=printonator-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\Printonator.UI\app.ico
; Trang "Điều khoản sử dụng" — user bắt buộc bấm "Đồng ý" mới được cài (bảo vệ tác giả khỏi kiện cáo)
LicenseFile=license.txt
UninstallDisplayIcon={app}\{#MyAppExeName}
VersionInfoVersion={#MyAppVersion}
; Bản phân phối CHÍNH THỨC: x64 (Windows 10/11 64-bit — phổ biến; Windows 11 toàn 64-bit).
; Máy x86 32-bit không được hỗ trợ (apphost .NET mặc định x64).
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Yêu cầu Windows 10/11
MinVersion=10.0.17763
; Tự động đóng app đang chạy trước khi ghi đè file (không báo lỗi "file in use").
; KHÔNG dùng AppMutex — Inno sẽ hiện dialog "Setup has detected that Printonator is currently
; running" chờ user bấm OK. Bỏ AppMutex → Inno không detect → không dialog; force tự đóng im
; lặng nếu file bị khóa bởi app đang chạy.
CloseApplications=force

[Languages]
; Vietnamese.isl copy vào repo (setup\Vietnamese.isl) — bản Inno Setup trên CI (choco 6.7.1) KHÔNG ship
; Languages\Vietnamese.isl → tham chiếu `compiler:` fail build. Dùng relative cho hermetic (không phụ
; thuộc thư mục compiler). Default.isl là compiler: (embedded trong ISCC — luôn có).
; ChineseSimplified/Russian/Japanese.isl copy vào repo để hermetic (CI Inno Setup có đủ nhưng không
; phụ thuộc). Name là INTERNAL (tự đặt, không nhất thiết trùng file) — {language} trả về name này,
; nên dùng tên riêng để [Code] GetLangTag map sang culture tag chuẩn.
Name: "vietnamese"; MessagesFile: "Vietnamese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimp"; MessagesFile: "ChineseSimplified.isl"
Name: "russian"; MessagesFile: "Russian.isl"
Name: "japanese"; MessagesFile: "Japanese.isl"

[Registry]
; Ghi ngôn ngữ người dùng chọn lúc cài để app đọc khi khởi động (HKCU — sở thích user).
; {code:GetLangTag} = hàm [Code] map tên ngôn ngữ Inno → culture tag chuẩn (vi-VN/en-US/zh-CN/ru-RU/ja-JP).
; uninsdeletevalue: gỡ cài KHÔNG để lại value cũ ảnh hưởng lần cài sau.
Root: HKCU; Subkey: "Software\Printonator"; ValueType: string; ValueName: "Language"; ValueData: "{code:GetLangTag}"; Flags: uninsdeletevalue

; T2.8: menu chuột phải "In với Printonator" trên MỌI file (HKCU — không cần admin).
; {cm:ShellMenuPrint} = tên menu theo ngôn ngữ lúc cài (khai báo [CustomMessages] bên dưới).
; uninsdeletekey trên cả 2 key: gỡ cài xóa sạch menu (không để lại cụm shell bẩn).
Root: HKCU; Subkey: "Software\Classes\*\shell\Printonator"; ValueType: string; ValueName: ""; ValueData: "{cm:ShellMenuPrint}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\Printonator"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\Printonator\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --print ""%1"""; Flags: uninsdeletekey

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "app\Printonator.UI.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Printonator.UI.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Printonator.UI.pdb"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Printonator.Core.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Printonator.Core.pdb"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Printonator.Spool.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Printonator.Spool.pdb"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Printonator.UI.runtimeconfig.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Printonator.UI.deps.json"; DestDir: "{app}"; Flags: ignoreversion
; MCP server standalone — app AI (Claude, Hermes, Copilot) spawn trực tiếp qua stdio/HTTP
Source: "app\Printonator.Mcp.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Printonator.Mcp.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Printonator.Mcp.runtimeconfig.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Printonator.Mcp.deps.json"; DestDir: "{app}"; Flags: ignoreversion
; Thư viện MCP SDK + Microsoft.Extensions.* — deps.json của MCP đòi chúng; thiếu thì Mcp.exe chết
; ngay khi nạp assembly (cài xong không báo lỗi gì, chỉ "AI in giùm" ngừng hoạt động).
Source: "app\ModelContextProtocol.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\ModelContextProtocol.Core.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\ModelContextProtocol.AspNetCore.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Microsoft.Extensions.AI.Abstractions.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Microsoft.Extensions.Caching.Abstractions.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Microsoft.Extensions.Configuration.Abstractions.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Microsoft.Extensions.DependencyInjection.Abstractions.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Microsoft.Extensions.Diagnostics.Abstractions.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Microsoft.Extensions.FileProviders.Abstractions.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Microsoft.Extensions.Hosting.Abstractions.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Microsoft.Extensions.Logging.Abstractions.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Microsoft.Extensions.Options.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\Microsoft.Extensions.Primitives.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\System.Diagnostics.DiagnosticSource.dll"; DestDir: "{app}"; Flags: ignoreversion
; Các dependency Windows/WinRT — Windows.Data.Pdf (PDF slicing) cần bộ SDK runtime này
Source: "app\Microsoft.Windows.SDK.NET.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "app\WinRT.Runtime.dll"; DestDir: "{app}"; Flags: ignoreversion
; GDI (PrintDocument/Graphics) + System.Drawing.Common nay nằm trong framework .NET 10 — không ship riêng.
; .NET Desktop Runtime KHÔNG gói vào installer (giữ installer NHẸ ~6MB) — download on-demand lúc cài
; khi máy chưa có runtime (xem [Code]). Máy đã có .NET Desktop 8/9/10 → cài thẳng, không cần mạng.

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[CustomMessages]
; Custom message cho 5 ngôn ngữ (mặc định Tiếng Việt — fallback cho các ngôn ngữ không có entry).
; Dùng trong [Code] MsgBox .NET runtime. Các thông báo khác của setup (Next/Browse/Install...) do .isl lo.
DotNetMissing=Không tìm thấy .NET 10 Desktop Runtime
DotNetDownloadQuestion=Máy này chưa có .NET 10 Desktop Runtime
DotNetDownloadDetail=Setup sẽ tải và cài .NET 10 Desktop Runtime (~72MB, cần mạng).
DotNetDownloadDetail2=Bạn sẽ thấy 2 bước hiện tiến trình: (1) tải về (thanh phần trăm), (2) cài đặt (cửa sổ .NET hiện thanh tiến trình). ĐỪNG đóng cửa sổ nào cho tới khi xong.
DotNetContinuePrompt=Bấm OK để tải và cài đặt.
DotNetInstallError=Cài đặt .NET 10 Runtime gặp lỗi (mã %1). Cài thủ công: https://dotnet.microsoft.com/download/dotnet/10.0 rồi chạy lại setup.
DotNetLaunchError=Không khởi động được trình cài đặt .NET 10 Runtime. Cài thủ công: https://dotnet.microsoft.com/download/dotnet/10.0 rồi chạy lại setup.
DotNetDownloadError=Không tải được .NET 10 Desktop Runtime (lỗi mạng hoặc SHA không khớp). Cài thủ công: https://dotnet.microsoft.com/download/dotnet/10.0 rồi chạy lại setup.
AspNetInstallWarning=Không cài được ASP.NET Core Runtime 10 — ứng dụng vẫn cài được và in bình thường, nhưng tính năng "AI in giùm" (MCP) sẽ không chạy. Cài thủ công: https://dotnet.microsoft.com/download/dotnet/10.0 rồi mở lại app.

; ==== Bản dịch theo ngôn ngữ (prefix = internal Name trong [Languages]: english/chinesesimp/russian/japanese).
;      Vi = mặc định ở trên. Inno tự chọn entry đúng ngôn ngữ khi hiển thị CustomMessage. ====
english.DotNetDownloadQuestion=This computer doesn't have .NET 10 Desktop Runtime installed.
english.DotNetDownloadDetail=Setup will download and install .NET 10 Desktop Runtime (~72MB, requires internet).
english.DotNetDownloadDetail2=You will see 2 progress steps: (1) download (percentage bar), (2) install (.NET window shows progress). Do NOT close any window until finished.
english.DotNetContinuePrompt=Press OK to download and install.
english.DotNetInstallError=Failed to install .NET 10 Runtime (code %1). Install manually: https://dotnet.microsoft.com/download/dotnet/10.0 then run setup again.
english.DotNetLaunchError=Could not launch the .NET 10 Runtime installer. Install manually: https://dotnet.microsoft.com/download/dotnet/10.0 then run setup again.
english.DotNetDownloadError=Failed to download .NET 10 Desktop Runtime (network error or SHA mismatch). Install manually: https://dotnet.microsoft.com/download/dotnet/10.0 then run setup again.
english.AspNetInstallWarning=Could not install ASP.NET Core Runtime 10 — the app still installs and prints normally, but "AI prints for you" (MCP) will not work. Install manually: https://dotnet.microsoft.com/download/dotnet/10.0 then reopen the app.
chinesesimp.DotNetDownloadQuestion=此电脑尚未安装 .NET 10 桌面运行时。
chinesesimp.DotNetDownloadDetail=安装程序将下载并安装 .NET 10 桌面运行时（约 72MB，需要联网）。
chinesesimp.DotNetDownloadDetail2=您将看到 2 个进度步骤：(1) 下载（百分比条），(2) 安装（.NET 窗口显示进度）。完成前请不要关闭任何窗口。
chinesesimp.DotNetContinuePrompt=点击“确定”开始下载并安装。
chinesesimp.DotNetInstallError=安装 .NET 10 运行时失败（代码 %1）。请手动安装：https://dotnet.microsoft.com/download/dotnet/10.0 然后重新运行安装程序。
chinesesimp.DotNetLaunchError=无法启动 .NET 10 运行时安装程序。请手动安装：https://dotnet.microsoft.com/download/dotnet/10.0 然后重新运行安装程序。
chinesesimp.DotNetDownloadError=无法下载 .NET 10 桌面运行时（网络错误或校验不一致）。请手动安装：https://dotnet.microsoft.com/download/dotnet/10.0 然后重新运行安装程序。
chinesesimp.AspNetInstallWarning=无法安装 ASP.NET Core 运行时 10——应用仍可正常安装和打印，但“AI 代打”（MCP）功能将不可用。请手动安装：https://dotnet.microsoft.com/download/dotnet/10.0 然后重新打开应用。
russian.DotNetDownloadQuestion=На этом компьютере не установлена среда выполнения .NET 10 Desktop Runtime.
russian.DotNetDownloadDetail=Программа установки загрузит и установит .NET 10 Desktop Runtime (~72 МБ, требуется интернет).
russian.DotNetDownloadDetail2=Вы увидите 2 этапа прогресса: (1) загрузка (полоса процентов), (2) установка (окно .NET показывает прогресс). НЕ закрывайте ни одно окно до завершения.
russian.DotNetContinuePrompt=Нажмите OK, чтобы загрузить и установить.
russian.DotNetInstallError=Не удалось установить .NET 10 Runtime (код %1). Установите вручную: https://dotnet.microsoft.com/download/dotnet/10.0 и запустите установку заново.
russian.DotNetLaunchError=Не удалось запустить установщик .NET 10 Runtime. Установите вручную: https://dotnet.microsoft.com/download/dotnet/10.0 и запустите установку заново.
russian.DotNetDownloadError=Не удалось загрузить .NET 10 Desktop Runtime (ошибка сети или несоответствие SHA). Установите вручную: https://dotnet.microsoft.com/download/dotnet/10.0 и запустите установку заново.
russian.AspNetInstallWarning=Не удалось установить ASP.NET Core Runtime 10 — приложение устанавливается и печатает нормально, но функция «ИИ печатает за вас» (MCP) работать не будет. Установите вручную: https://dotnet.microsoft.com/download/dotnet/10.0 и откройте приложение заново.
japanese.DotNetDownloadQuestion=.NET 10 デスクトップ ランタイムがインストールされていません。
japanese.DotNetDownloadDetail=セットアップが .NET 10 デスクトップ ランタイム（約72MB、インターネット接続が必要）をダウンロードしてインストールします。
japanese.DotNetDownloadDetail2=2つの進捗ステップが表示されます：(1) ダウンロード（パーセントバー）、(2) インストール（.NETウィンドウが進捗を表示）。完了するまでウィンドウを閉じないでください。
japanese.DotNetContinuePrompt=[OK]を押してダウンロードとインストールを開始します。
japanese.DotNetInstallError=.NET 10 ランタイムのインストールに失敗しました（コード %1）。手動でインストールしてください：https://dotnet.microsoft.com/download/dotnet/10.0 の後、セットアップを再実行してください。
japanese.DotNetLaunchError=.NET 10 ランタイムのインストーラーを起動できませんでした。手動でインストールしてください：https://dotnet.microsoft.com/download/dotnet/10.0 の後、セットアップを再実行してください。
japanese.DotNetDownloadError=.NET 10 デスクトップ ランタイムをダウンロードできませんでした（ネットワークエラーまたは SHA 不一致）。手動でインストールしてください：https://dotnet.microsoft.com/download/dotnet/10.0 の後、セットアップを再実行してください。
japanese.AspNetInstallWarning=ASP.NET Core ランタイム 10 をインストールできませんでした — アプリのインストールと印刷は正常に動作しますが、「AI による代行印刷」（MCP）は使用できません。手動でインストールしてください：https://dotnet.microsoft.com/download/dotnet/10.0 その後アプリを開き直してください。

; T2.8: tên menu chuột phải "In với Printonator" (dùng trong [Registry] — theo ngôn ngữ lúc cài).
ShellMenuPrint=In với Printonator
english.ShellMenuPrint=Print with Printonator
chinesesimp.ShellMenuPrint=用 Printonator 打印
russian.ShellMenuPrint=Печать через Printonator
japanese.ShellMenuPrint=Printonatorで印刷

[Code]
// === Map tên ngôn ngữ Inno (Name trong [Languages]) → culture tag chuẩn .NET để app đọc registry.
//     {language} constant trả về Name tự đặt (vd "vietnamese"), KHÔNG phải culture tag → map thủ công. ===
function GetLangTag(Param: String): String;
begin
  if ActiveLanguage = 'vietnamese' then Result := 'vi-VN'
  else if ActiveLanguage = 'chinesesimp' then Result := 'zh-CN'
  else if ActiveLanguage = 'russian' then Result := 'ru-RU'
  else if ActiveLanguage = 'japanese' then Result := 'ja-JP'
  else Result := 'en-US';  // english + fallback
end;

// .NET Desktop Runtime (bản x64) KHÔNG gói trong installer — download on-demand từ dot.net lúc cài,
// chỉ khi máy CHƯA có runtime. Máy đã có .NET Desktop 8/9/10 (app có RollForward=Major) → cài thẳng.
// CẦN HAI GÓI: Desktop cho app UI, ASP.NET Core cho Printonator.Mcp (HTTP transport).
// Bản Desktop KHÔNG chứa ASP.NET Core shared framework ⇒ thiếu gói thứ hai thì MCP chết lúc khởi động.
const
  DotNetRuntimeUrl    = 'https://dotnetcli.blob.core.windows.net/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.exe';
  DotNetRuntimeFile   = 'windowsdesktop-runtime-10.0.16-win-x64.exe';
  // Bắt buộc khớp file thật trên CDN dot.net — release.yml verify hằng số này trước mỗi release.
  DotNetRuntimeSha256 = 'cb64d47d25e65b95d9a33acacabc8742bf432db2cc687e0642765566fc3a3fd3';

  AspNetRuntimeUrl    = 'https://dotnetcli.blob.core.windows.net/dotnet/aspnetcore/Runtime/10.0.16/aspnetcore-runtime-10.0.16-win-x64.exe';
  AspNetRuntimeFile   = 'aspnetcore-runtime-10.0.16-win-x64.exe';
  AspNetRuntimeSha256 = 'd1e9bacc8bd5eed0dc246bc5cb612a5d3251edb0e3ef4cd7c9f5b4f27f6f8903';

// Đọc danh sách version đã cài dưới một shared framework (vd Microsoft.WindowsDesktop.App).
// Trả TRUE nếu có ÍT NHẤT MỘT version >= MinMajor — chỉ kiểm "khoá tồn tại" là SAI: máy chỉ có 6.0/7.0
// vẫn trả true trong khi app không chạy được. MinMajor = 10 (app target net10.0).
function HasRuntimeAtLeast(MinMajor: Integer; SubKey: String): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  Major: Integer;
begin
  Result := False;
  if not RegGetValueNames(HKLM, SubKey, Names) then Exit;
  for I := 0 to GetArrayLength(Names) - 1 do
  begin
    Major := StrToIntDef(Copy(Names[I], 1, Pos('.', Names[I] + '.') - 1), 0);
    if Major >= MinMajor then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

// Hỗ trợ cả view x64 chuẩn lẫn WOW6432Node (máy 32-bit/registry ảo hoá).
function HasSharedFramework(Name: String): Boolean;
begin
  Result := HasRuntimeAtLeast(10, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\' + Name);
  if not Result then
    Result := HasRuntimeAtLeast(10, 'SOFTWARE\WOW6432Node\dotnet\Setup\InstalledVersions\x64\sharedfx\' + Name);
end;

function IsDotNet10Installed(): Boolean;
begin
  Result := HasSharedFramework('Microsoft.WindowsDesktop.App');
end;

function IsAspNet10Installed(): Boolean;
begin
  Result := HasSharedFramework('Microsoft.AspNetCore.App');
end;

// Tải + cài một runtime; trả ResultCode, hoặc -1 nếu không tải/chạy được.
function InstallRuntime(Url, FileName, Sha256: String): Integer;
var
  Exe: String;
begin
  Result := -1;
  DownloadTemporaryFile(Url, FileName, Sha256, nil);
  Exe := ExpandConstant('{tmp}\' + FileName);
  // /passive → cửa sổ .NET installer HIỆN THỊ thanh tiến trình (user thấy đang tải/cài, không tưởng
  // bị kẹt/lỗi). SW_SHOWNORMAL để cửa sổ hiện đúng foreground. /norestart để không khởi động lại máy
  // giữa chừng. Lỗi cài runtime → CẢNH BÁO + link cài tay, KHÔNG abort (user có thể tự cài .NET sau;
  // lỗi này không nên chặn cả quá trình cài app).
  if Exec(Exe, '/install /passive /norestart', '', SW_SHOWNORMAL, ewWaitUntilTerminated, Result) then
  begin
    if Result <> 0 then
      MsgBox(FmtMessage(CustomMessage('DotNetInstallError'), [IntToStr(Result)]), mbError, MB_OK);
  end
  else
  begin
    MsgBox(CustomMessage('DotNetLaunchError'), mbError, MB_OK);
    Result := -1;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  // Cài .NET runtime TRƯỚC khi cài app nếu thiếu. DownloadTemporaryFile tải về {tmp} (có
  // SHA-256 verify + progress bar trong setup); chạy ở ssInstall nên nếu abort thì chưa có file nào
  // được cài — không để lại nửa-cài. /VERYSILENT → skip (không hiện dialog giữa chừng).
  if CurStep <> ssInstall then Exit;

  if IsDotNet10Installed() and IsAspNet10Installed() then Exit;

  if WizardSilent then
  begin
    Log('Printonator: máy thiếu .NET Desktop/ASP.NET Core Runtime — bỏ qua download trong chế độ silent (cần cài sẵn .NET).');
    Exit;
  end;

  if MsgBox(CustomMessage('DotNetDownloadQuestion') + #13#10 +
            CustomMessage('DotNetDownloadDetail') + #13#10 +
            CustomMessage('DotNetDownloadDetail2') + #13#10 +
            CustomMessage('DotNetContinuePrompt'),
            mbInformation, MB_OKCANCEL) <> IDOK then
    Abort();

  try
    if not IsDotNet10Installed() then
    begin
      // Thiếu Desktop Runtime = app UI KHÔNG chạy được → đây là lý do huỷ cài.
      // InstallRuntime tự MsgBox lỗi (mã thoát / không chạy được) → dùng kết quả để quyết huỷ cài.
      if InstallRuntime(DotNetRuntimeUrl, DotNetRuntimeFile, DotNetRuntimeSha256) <> 0 then
        Abort();
    end;

    if not IsAspNet10Installed() then
    begin
      // Thiếu ASP.NET Core CHỈ làm hỏng phần "AI in giùm" (Printonator.Mcp yêu cầu framework này
      // lúc khởi động, kể cả --stdio). App UI vẫn chạy bình thường ⇒ cảnh báo, KHÔNG huỷ cài.
      if InstallRuntime(AspNetRuntimeUrl, AspNetRuntimeFile, AspNetRuntimeSha256) <> 0 then
        MsgBox(CustomMessage('AspNetInstallWarning'), mbError, MB_OK);
    end;
  except
    MsgBox(CustomMessage('DotNetDownloadError'), mbError, MB_OK);
    Abort();
  end;
end;