Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"
!include "Win\COM.nsh"

!define APP "MyLink Personal"
!define LOCATION "$LOCALAPPDATA\Programs\MyLink Personal"
!define UNKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\MyLinkPersonal"
!define MUI_ICON "..\windows\MyLink\MyLink.ico"
!define MUI_UNICON "..\windows\MyLink\MyLink.ico"
Name "${APP}"
OutFile "${OUTFILE}"
InstallDir "${LOCATION}"
RequestExecutionLevel user
SetCompressor zlib
BrandingText "MyLink Personal  ${VERSION}  /  Windows x64"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APP}"
VIAddVersionKey "FileDescription" "MyLink Personal 安裝程式"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "MyLink Personal"

Var TestMode
Var DesktopLink
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "安裝 MyLink Personal"
!define MUI_WELCOMEPAGE_TEXT "按「安裝」將 MyLink 安裝在目前的 Windows 使用者帳戶。$\r$\n$\r$\n第一次開啟時，可選擇登入已有的服務、建立個人服務或接受同事邀請。"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TITLE "MyLink 已安裝完成"
!define MUI_FINISHPAGE_TEXT "之後可從桌面或開始功能表開啟 MyLink Personal。最小化後，按一下通知區的 MyLink 圖示就能回到視窗。$\r$\n$\r$\n安裝不會變更 Cloudflare 帳號。"
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_FUNCTION Launch
!define MUI_FINISHPAGE_RUN_TEXT "開啟 MyLink Personal"
!insertmacro MUI_PAGE_FINISH
!define MUI_UNCONFIRMPAGE_TEXT_TOP "將移除 MyLink Personal 與已安裝的部署工具，保留個人設定及 Cloudflare 服務。若要清除本機配對設定，請先在 MyLink 完成登出與清除。"
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "TradChinese"

!macro RequireClosed
  System::Call 'kernel32::OpenMutexW(i 0x100000, i 0, w "Local\MyLink.Personal.Client") p.r0'
  ; When updating from the client, give the initiating process time to exit.
  ${If} $0 != 0
    System::Call 'kernel32::CloseHandle(p r0)'
    StrCpy $1 6
    ${If} $AutoUpdate == "1"
      StrCpy $1 60
    ${EndIf}
    ${Do}
      Sleep 250
      System::Call 'kernel32::OpenMutexW(i 0x100000, i 0, w "Local\MyLink.Personal.Client") p.r0'
      ${If} $0 == 0
        ${ExitDo}
      ${EndIf}
      IntOp $1 $1 - 1
      ${If} $1 == 0
        ${ExitDo}
      ${EndIf}
      System::Call 'kernel32::CloseHandle(p r0)'
    ${Loop}
  ${EndIf}
  ${If} $0 != 0
    System::Call 'kernel32::CloseHandle(p r0)'
    MessageBox MB_OK|MB_ICONEXCLAMATION "請先關閉 MyLink Personal。若已最小化，請在通知區的 MyLink 圖示按右鍵，選「結束 MyLink」。" /SD IDOK
    Abort
  ${EndIf}
!macroend

!macro DesktopLocation
  ${If} $TestMode == "1"
    StrCpy $DesktopLink "$TEMP\Desktop\${APP}.lnk"
  ${Else}
    StrCpy $DesktopLink "$DESKTOP\${APP}.lnk"
  ${EndIf}
!macroend

Var AutoUpdate
Var RemoveWizard
Var PrepareWizard
Var KeepWizard
Var ClientTemp

Section "MyLink Windows 用戶端"
  SetOutPath "$INSTDIR"
  ; An existing runtime keeps its own matching uninstall manifest on upgrade.
  ${If} $KeepWizard != "1"
  ${AndIf} $RemoveWizard != "1"
    SetCompress off
    File "${STAGE}\Deploy.zip"
    SetCompress auto
    File "${STAGE}\Deploy.sha256"
  ${EndIf}
  ; Extract to the same volume first. Never truncate a working client on
  ; a failed download extraction, a full disk or a slow process shutdown.
  ClearErrors
  GetTempFileName $ClientTemp "$INSTDIR"
  IfErrors failed
  File "/oname=$ClientTemp" "${STAGE}\MyLink.exe"
  IfErrors failed
  StrCpy $1 20
  replace:
    System::Call 'kernel32::MoveFileExW(w "$ClientTemp", w "$INSTDIR\MyLink.exe", i 9) i.r0'
    StrCmp $0 0 0 replaced
    IntOp $1 $1 - 1
    StrCmp $1 0 failed
    Sleep 250
    Goto replace
  failed:
    Abort "無法寫入 MyLink Windows 用戶端。"
  replaced:
  StrCpy $ClientTemp ""
  File "${STAGE}\Graphics-LICENSE.txt"
  File "${STAGE}\Audio-LICENSE.txt"
  File "${STAGE}\dotnet-*.txt"
  ${If} $PrepareWizard == "1"
    ClearErrors
    ExecWait '"$INSTDIR\MyLink.exe" --prepare-wizard' $0
    IfErrors prepareFailed
    StrCmp $0 0 prepared
    prepareFailed:
      Abort "無法準備 Cloudflare 部署精靈。"
    prepared:
  ${EndIf}
SectionEnd

Section -Finish
  SetOutPath "$INSTDIR"
  ; Keep the wizard's removal manifest once it understands the login shortcut.
  ; v0.2.47 is the first compatible uninstaller (47 << 16).
  StrCpy $0 0
  StrCpy $1 0
  GetDLLVersion "$INSTDIR\Uninstall-MyLink.exe" $0 $1
  ${If} $KeepWizard != "1"
  ${OrIf} $RemoveWizard == "1"
  ${OrIf} $0 < 2
  ${OrIf} $1 < 3080192
    WriteUninstaller "$INSTDIR\Uninstall-MyLink.exe"
  ${EndIf}
  !insertmacro DesktopLocation
  ${If} $TestMode == "1"
    CreateDirectory "$TEMP\Desktop"
  ${EndIf}
  ${IfNot} ${FileExists} "$DesktopLink"
    CreateShortCut "$DesktopLink" "$INSTDIR\MyLink.exe" "" "$INSTDIR\MyLink.exe" 0
  ${EndIf}
  ${If} $RemoveWizard == "1"
    Delete "$INSTDIR\Deploy.zip"
    Delete "$INSTDIR\Deploy.sha256"
    IfFileExists "$INSTDIR\Deploy\setup\installed.mjs" 0 skipCleanup
    RMDir "$INSTDIR\Deploy\.wrangler\tmp"
    !include "${STAGE}\remove.nsh"
    skipCleanup:
  ${EndIf}
  ${If} $TestMode != "1"
    CreateShortcut "$SMPROGRAMS\${APP}.lnk" "$INSTDIR\MyLink.exe"
    WriteRegStr HKCU "${UNKEY}" "DisplayName" "${APP}"
    WriteRegStr HKCU "${UNKEY}" "DisplayVersion" "${VERSION}"
    WriteRegStr HKCU "${UNKEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${UNKEY}" "DisplayIcon" "$INSTDIR\MyLink.exe"
    WriteRegStr HKCU "${UNKEY}" "UninstallString" '"$INSTDIR\Uninstall-MyLink.exe"'
    WriteRegDWORD HKCU "${UNKEY}" "NoModify" 1
    WriteRegDWORD HKCU "${UNKEY}" "NoRepair" 1
  ${EndIf}
SectionEnd

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "此安裝程式需要 64 位元 Windows。" /SD IDOK
    Abort
  ${EndIf}
  SetShellVarContext current
  StrCpy $INSTDIR "${LOCATION}"
  StrCpy $2 "$LOCALAPPDATA\MyLink\Updates"
  ${GetParameters} $0
  ; Test runs never access the real installation, shortcuts or registry.
  ClearErrors
  ${GetOptions} $0 "/TEST" $1
  ${IfNot} ${Errors}
    ${GetFileName} "$TEMP" $1
    StrCpy $1 $1 12
    ${If} $1 != "MyLink-test-"
      Abort
    ${EndIf}
    StrCpy $TestMode "1"
    StrCpy $INSTDIR "$TEMP\MyLink Personal"
    StrCpy $2 "$TEMP\MyLink\Updates"
  ${EndIf}

  ClearErrors
  ${GetOptions} $0 "/UPDATE" $1
  ${IfNot} ${Errors}
    StrCpy $AutoUpdate "1"
  ${ElseIf} $EXEFILE == "MyLink-Setup-${VERSION}-win-x64.exe"
    ; Through v0.2.21 the verified download was run without arguments.
    ; Match only the client's Updates\<32-character GUID> staging layout.
    ${GetParent} "$EXEDIR" $1
    ${If} $1 == $2
      ${GetFileName} "$EXEDIR" $1
      StrLen $2 $1
      ${If} $2 == 32
        StrCpy $AutoUpdate "1"
      ${EndIf}
    ${EndIf}
  ${EndIf}
  ${If} $TestMode != "1"
    !insertmacro RequireClosed
  ${EndIf}
  IfFileExists "$INSTDIR\Uninstall-MyLink.exe" recognized
  IfFileExists "$INSTDIR\*.*" 0 recognized
    MessageBox MB_OK|MB_ICONSTOP "安裝資料夾已存在且無法辨識，請先檢查 $INSTDIR。" /SD IDOK
    Abort
  recognized:
  ; Match DeploymentWizard.Ready so an incomplete setup still gets a repair bundle.
  ${If} ${FileExists} "$INSTDIR\Deploy\node.exe"
  ${AndIf} ${FileExists} "$INSTDIR\Deploy\setup\installed.mjs"
  ${AndIf} ${FileExists} "$INSTDIR\Deploy\setup\service.mjs"
  ${AndIf} ${FileExists} "$INSTDIR\Deploy\setup\cloudflare.mjs"
  ${AndIf} ${FileExists} "$INSTDIR\Deploy\.wrangler\setup-ui\index.html"
  ${AndIf} ${FileExists} "$INSTDIR\Deploy\.wrangler\personal-app\index.html"
    ${If} ${FileExists} "$INSTDIR\Deploy\setup\authorization.mjs"
      StrCpy $KeepWizard "1"
    ${Else}
      ; Upgrade installed wizards that cannot cancel login. The client saves
      ; the old runtime outside the install tree before swapping in this one.
      StrCpy $PrepareWizard "1"
    ${EndIf}
  ${EndIf}
  ${If} $AutoUpdate == "1"
    SetSilent silent
  ${ElseIf} ${Silent}
    ${GetParameters} $0
    ; Preserve the existing explicit switch for removing the optional tools.
    ClearErrors
    ${GetOptions} $0 "/CLIENTONLY" $1
    ${IfNot} ${Errors}
      StrCpy $RemoveWizard "1"
      StrCpy $PrepareWizard "0"
    ${Else}
      ClearErrors
      ${GetOptions} $0 "/WITHWIZARD" $1
      ${IfNot} ${Errors}
        StrCpy $PrepareWizard "1"
        StrCpy $KeepWizard "0"
      ${EndIf}
    ${EndIf}
  ${ElseIf} $TestMode == "1"
    ; A non-silent test must have taken the automatic path, never show pages.
    Abort
  ${EndIf}
FunctionEnd

Function .onInstSuccess
  ${If} $AutoUpdate == "1"
    Call Launch
  ${EndIf}
FunctionEnd

Function .onInstFailed
  ${If} $ClientTemp != ""
    Delete "$ClientTemp"
  ${EndIf}
  ${If} $AutoUpdate == "1"
  ${AndIf} $TestMode != "1"
    MessageBox MB_OK|MB_ICONSTOP "無法完成更新。請確認 MyLink 已結束，並檢查磁碟空間後再試。"
  ${EndIf}
FunctionEnd

Function Launch
  ${If} $TestMode == "1"
    ; Exercise the packaged restart without reading a real user profile.
    ExecWait '"$INSTDIR\MyLink.exe" --check-package' $0
    FileOpen $1 "$TEMP\restart.txt" w
    FileWrite $1 "$0"
    FileClose $1
  ${Else}
    ClearErrors
    Exec '"$INSTDIR\MyLink.exe"'
    IfErrors 0 +2
      MessageBox MB_OK|MB_ICONEXCLAMATION "安裝已完成。請從桌面捷徑開啟 MyLink Personal。"
  ${EndIf}
FunctionEnd

Function un.onInit
  SetShellVarContext current
  ${If} $INSTDIR == "${LOCATION}"
    !insertmacro RequireClosed
  ${ElseIf} $INSTDIR == "$TEMP\MyLink Personal"
    StrCpy $TestMode "1"
  ${Else}
    Abort
  ${EndIf}
FunctionEnd

!macro RemoveShortcut Args
  ${If} ${FileExists} "$DesktopLink"
    !insertmacro ComHlpr_CreateInProcInstance ${CLSID_ShellLink} ${IID_IShellLink} r0 ""
    ${If} $0 P<> 0
      ${IUnknown::QueryInterface} $0 '("${IID_IPersistFile}",.r1)'
      ${If} $1 P<> 0
        ${IPersistFile::Load} $1 '("$DesktopLink",0).r2'
        ${If} $2 == 0
          ${IShellLink::GetPath} $0 '(.r3,${NSIS_MAX_STRLEN},0,0).r2'
          ${If} $2 == 0
          ${AndIf} $3 == "$INSTDIR\MyLink.exe"
            ${IShellLink::GetArguments} $0 '(.r4,${NSIS_MAX_STRLEN}).r2'
            ${If} $2 == 0
            ${AndIf} $4 S== "${Args}"
              Delete "$DesktopLink"
            ${EndIf}
          ${EndIf}
        ${EndIf}
        ${IUnknown::Release} $1 ""
      ${EndIf}
      ${IUnknown::Release} $0 ""
    ${EndIf}
  ${EndIf}
!macroend

Section "Uninstall"
  ; Only remove shortcuts for our own executable and the expected action.
  !insertmacro DesktopLocation
  !insertmacro RemoveShortcut ""
  ${If} $TestMode == "1"
    StrCpy $DesktopLink "$TEMP\Startup\${APP}.lnk"
    Delete "$TEMP\MyLink\Client\start-in-tray"
  ${Else}
    StrCpy $DesktopLink "$SMSTARTUP\${APP}.lnk"
    Delete "$LOCALAPPDATA\MyLink\Client\start-in-tray"
  ${EndIf}
  !insertmacro RemoveShortcut "--startup"
  ${If} $TestMode != "1"
    Delete "$SMPROGRAMS\${APP}.lnk"
    DeleteRegKey HKCU "${UNKEY}"
  ${EndIf}
  SetOutPath "$TEMP"
  IfFileExists "$INSTDIR\Deploy\*.*" 0 noTools
  RMDir "$INSTDIR\Deploy\.wrangler\tmp"
  !include "legacy-wizard-assets.nsh"
  !include "${STAGE}\remove.nsh"
  noTools:
  Delete "$INSTDIR\Deploy.zip"
  Delete "$INSTDIR\Deploy.sha256"
  Delete "$INSTDIR\dotnet-LICENSE.txt"
  Delete "$INSTDIR\Graphics-LICENSE.txt"
  Delete "$INSTDIR\Audio-LICENSE.txt"
  Delete "$INSTDIR\dotnet-ThirdPartyNotices.txt"
  Delete "$INSTDIR\MyLink.exe"
  Delete "$INSTDIR\Uninstall-MyLink.exe"
  RMDir "$INSTDIR"
SectionEnd
