Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "Sections.nsh"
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
; The client and uninstaller can be extracted without inflating the optional tools.
SetCompressor zlib
BrandingText "MyLink Personal  ${VERSION}  /  Windows x64"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APP}"
VIAddVersionKey "FileDescription" "MyLink Personal 安裝程式"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "MyLink Personal"

Var TestMode
Var FinishAction
Var DesktopLink
!define MUI_ABORTWARNING
!define MUI_PAGE_HEADER_TEXT "選擇這台電腦需要的功能"
!define MUI_PAGE_HEADER_SUBTEXT "MyLink 會安裝在目前的 Windows 使用者帳戶。"
!define MUI_COMPONENTSPAGE_TEXT_TOP "第一次建立或更新服務，請保留兩個選項。已有服務網址或只要接受邀請，可取消勾選部署精靈。"
!define MUI_COMPONENTSPAGE_TEXT_COMPLIST "安裝項目"
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TITLE "MyLink 已安裝完成"
!define MUI_FINISHPAGE_TEXT "之後可從桌面或開始功能表開啟 MyLink Personal。最小化後，按一下通知區的 MyLink 圖示就能回到視窗。$\r$\n$\r$\n安裝不會變更 Cloudflare 帳號。"
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_FUNCTION Launch
!define MUI_FINISHPAGE_RUN_TEXT "$FinishAction"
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
    Sleep 1500
    System::Call 'kernel32::OpenMutexW(i 0x100000, i 0, w "Local\MyLink.Personal.Client") p.r0'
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

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "此安裝程式需要 64 位元 Windows。" /SD IDOK
    Abort
  ${EndIf}
  SetShellVarContext current
  StrCpy $INSTDIR "${LOCATION}"
  ; Silent package tests use an isolated TEMP and no Start Menu or registry writes.
  ${If} ${Silent}
    ${GetParameters} $0
    ClearErrors
    ${GetOptions} $0 "/TEST" $1
    ${IfNot} ${Errors}
      StrCpy $TestMode "1"
      StrCpy $INSTDIR "$TEMP\MyLink Personal"
    ${EndIf}
    ClearErrors
    ${GetOptions} $0 "/CLIENTONLY" $1
    ${IfNot} ${Errors}
      !insertmacro UnselectSection 1
    ${EndIf}
  ${EndIf}
  ${If} $TestMode != "1"
    !insertmacro RequireClosed
  ${EndIf}
  IfFileExists "$INSTDIR\Uninstall-MyLink.exe" done
  IfFileExists "$INSTDIR\*.*" 0 done
    MessageBox MB_OK|MB_ICONSTOP "安裝資料夾已存在且無法辨識，請先檢查 $INSTDIR。" /SD IDOK
    Abort
  done:
FunctionEnd

Section "MyLink Windows 用戶端（必要）" Client
  SectionIn RO
  SetOutPath "$INSTDIR"
  File "${STAGE}\MyLink.exe"
  File "${STAGE}\Graphics-LICENSE.txt"
  File "${STAGE}\Audio-LICENSE.txt"
  File "${STAGE}\dotnet-*.txt"
  WriteUninstaller "$INSTDIR\Uninstall-MyLink.exe"
  StrCpy $FinishAction "開啟 MyLink，填入服務網址或接受邀請"
SectionEnd

Section "Cloudflare 部署精靈" Wizard
  SetOutPath "$INSTDIR\Deploy"
  File /r "${STAGE}\Deploy\*.*"
  StrCpy $FinishAction "開啟 MyLink 並在瀏覽器啟動部署精靈"
SectionEnd

Section -Finish
  SetOutPath "$INSTDIR"
  !insertmacro DesktopLocation
  ${If} $TestMode == "1"
    CreateDirectory "$TEMP\Desktop"
  ${EndIf}
  ${IfNot} ${FileExists} "$DesktopLink"
    CreateShortCut "$DesktopLink" "$INSTDIR\MyLink.exe" "" "$INSTDIR\MyLink.exe" 0
  ${EndIf}
  ${IfNot} ${SectionIsSelected} ${Wizard}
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

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${Client} "每台電腦都要安裝。使用自己的服務網址配對電腦，或接受同事的協作邀請。"
  !insertmacro MUI_DESCRIPTION_TEXT ${Wizard} "只需在管理服務的電腦安裝。內含網站與部署工具，可在本機演練，無須另裝 Node.js。"
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Function Launch
  ${If} ${SectionIsSelected} ${Wizard}
    Exec '"$INSTDIR\MyLink.exe" --setup'
  ${Else}
    Exec '"$INSTDIR\MyLink.exe"'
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

Section "Uninstall"
  ; A user may have replaced the shortcut. Only remove a link to our executable.
  !insertmacro DesktopLocation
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
            Delete "$DesktopLink"
          ${EndIf}
        ${EndIf}
        ${IUnknown::Release} $1 ""
      ${EndIf}
      ${IUnknown::Release} $0 ""
    ${EndIf}
  ${EndIf}
  ${If} $TestMode != "1"
    Delete "$SMPROGRAMS\${APP}.lnk"
    DeleteRegKey HKCU "${UNKEY}"
  ${EndIf}
  SetOutPath "$TEMP"
  IfFileExists "$INSTDIR\Deploy\*.*" 0 noTools
  RMDir "$INSTDIR\Deploy\.wrangler\tmp"
  !include "${STAGE}\remove.nsh"
  noTools:
  Delete "$INSTDIR\dotnet-LICENSE.txt"
  Delete "$INSTDIR\Graphics-LICENSE.txt"
  Delete "$INSTDIR\Audio-LICENSE.txt"
  Delete "$INSTDIR\dotnet-ThirdPartyNotices.txt"
  Delete "$INSTDIR\MyLink.exe"
  Delete "$INSTDIR\Uninstall-MyLink.exe"
  RMDir "$INSTDIR"
SectionEnd
