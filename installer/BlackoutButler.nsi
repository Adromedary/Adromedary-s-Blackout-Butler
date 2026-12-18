; Blackout Butler installer — NSIS 3 (builds on Windows or Linux: makensis installer/BlackoutButler.nsi)
; Made by Adromedary. MIT licence.
;
;   makensis -DVERSION=1.0.0 -DSRCDIR=..\publish -DOUTDIR=..\dist installer\BlackoutButler.nsi

Unicode true
ManifestDPIAware true
SetCompressor /SOLID lzma

!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"
!include "LogicLib.nsh"

!define APPNAME   "Blackout Butler"
!define EXENAME   "BlackoutButler.exe"
!define COMPANY   "Adromedary"
!define REPO      "https://github.com/Adromedary/blackout-butler"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\BlackoutButler"
!define APPKEY    "Software\${COMPANY}\${APPNAME}"
!ifndef VERSION
  !define VERSION "1.0.0"
!endif
!ifndef SRCDIR
  !define SRCDIR "..\publish"
!endif
!ifndef OUTDIR
  !define OUTDIR "..\dist"
!endif

Name "${APPNAME}"
Caption "${APPNAME} ${VERSION} Setup"
OutFile "${OUTDIR}\BlackoutButler-${VERSION}-Setup.exe"
InstallDir "$PROGRAMFILES64\${APPNAME}"
InstallDirRegKey HKLM "${APPKEY}" "InstallDir"
RequestExecutionLevel admin
BrandingText "Made by Adromedary"

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName"     "${APPNAME}"
VIAddVersionKey "CompanyName"     "${COMPANY}"
VIAddVersionKey "LegalCopyright"  "Copyright (c) 2026 ${COMPANY}. MIT licence."
VIAddVersionKey "FileDescription" "${APPNAME} installer"
VIAddVersionKey "FileVersion"     "${VERSION}"
VIAddVersionKey "ProductVersion"  "${VERSION}"

!define MUI_ICON   "..\src\BlackoutButler\Assets\app.ico"
!define MUI_UNICON "..\src\BlackoutButler\Assets\app.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP "wizard.bmp"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "wizard.bmp"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "Welcome to ${APPNAME} ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "Blackout Butler watches your UPS. When the power fails it closes your downloads and games properly and shuts the PC down safely — before the battery runs out.$\r$\n$\r$\nIt installs to Program Files and starts with Windows (with admin rights, without a prompt).$\r$\n$\r$\nIf an older version is running, Setup closes it and keeps your settings."
!define MUI_FINISHPAGE_TITLE "Blackout Butler is installed"
!define MUI_FINISHPAGE_TEXT "It will start with Windows from now on. On first start, a short welcome tour finds your UPS and sets things up."
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXENAME}"
!define MUI_FINISHPAGE_RUN_TEXT "Start Blackout Butler now"
!define MUI_FINISHPAGE_LINK "Project page on GitHub"
!define MUI_FINISHPAGE_LINK_LOCATION "${REPO}"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "..\LICENSE"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "${APPNAME} needs 64-bit Windows 10 or 11."
    Abort
  ${EndIf}
  SetRegView 64
FunctionEnd

Function un.onInit
  SetRegView 64
FunctionEnd

Function StopRunningCopy
  ; Ask a running copy to exit cleanly (it saves settings), then make sure.
  IfFileExists "$INSTDIR\${EXENAME}" 0 +2
    ExecWait '"$INSTDIR\${EXENAME}" --exit'
  nsExec::Exec 'taskkill /F /IM ${EXENAME}'
  Pop $0
  Sleep 600
FunctionEnd

Section "Install"
  Call StopRunningCopy
  SetOutPath "$INSTDIR"
  File "${SRCDIR}\${EXENAME}"
  File /oname=LICENSE.txt "..\LICENSE"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; Start menu
  SetShellVarContext all
  CreateShortcut "$SMPROGRAMS\${APPNAME}.lnk" "$INSTDIR\${EXENAME}" "" "$INSTDIR\${EXENAME}" 0 SW_SHOWNORMAL "" "Blackout Butler — UPS monitor and safe shutdown"
  SetShellVarContext current

  ; Apps & features
  WriteRegStr HKLM "${APPKEY}" "InstallDir" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayName" "${APPNAME}"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${UNINSTKEY}" "Publisher" "${COMPANY}"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\${EXENAME}"
  WriteRegStr HKLM "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKLM "${UNINSTKEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegStr HKLM "${UNINSTKEY}" "URLInfoAbout" "${REPO}"
  WriteRegStr HKLM "${UNINSTKEY}" "HelpLink" "${REPO}/issues"
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKLM "${UNINSTKEY}" "EstimatedSize" "$0"

  ; Start with Windows: a scheduled task for this user, with admin rights, no UAC prompt.
  DetailPrint "Registering the startup task…"
  ExecWait '"$INSTDIR\${EXENAME}" --install-task' $0
  ${If} $0 != 0
    DetailPrint "Could not create the startup task (you can turn it on later in Protection → Start with Windows)."
  ${EndIf}

  ; The window needs the WebView2 runtime (built into Windows 11). Protection works without it.
  ReadRegStr $1 HKLM "SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}" "pv"
  ${If} $1 == ""
    ReadRegStr $1 HKCU "Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}" "pv"
  ${EndIf}
  ${If} $1 == ""
  ${OrIf} $1 == "0.0.0.0"
    MessageBox MB_YESNO|MB_ICONINFORMATION "Blackout Butler's window uses the Microsoft Edge WebView2 Runtime, which isn't installed on this PC.$\r$\n$\r$\nProtection works without it, but you need it to see the dashboard and change settings.$\r$\n$\r$\nOpen Microsoft's download page now?" IDNO +2
      ExecShell "open" "https://go.microsoft.com/fwlink/p/?LinkId=2124703"
  ${EndIf}
SectionEnd

Section "Uninstall"
  ExecWait '"$INSTDIR\${EXENAME}" --uninstall-cleanup'
  nsExec::Exec 'taskkill /F /IM ${EXENAME}'
  Pop $0
  Sleep 500
  Delete "$INSTDIR\${EXENAME}"
  Delete "$INSTDIR\LICENSE.txt"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  SetShellVarContext all
  Delete "$SMPROGRAMS\${APPNAME}.lnk"
  SetShellVarContext current
  DeleteRegKey HKLM "${UNINSTKEY}"
  DeleteRegKey HKLM "${APPKEY}"
  DeleteRegKey /ifempty HKLM "Software\${COMPANY}"
  IfSilent done
  MessageBox MB_YESNO|MB_ICONQUESTION "Also delete your Blackout Butler settings, logs and power-outage history?" IDNO done
    RMDir /r "$LOCALAPPDATA\BlackoutButler"
  done:
SectionEnd
