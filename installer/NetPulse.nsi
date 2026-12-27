; Usage: makensis /DPAYLOAD=<publish folder> /DOUTFILE=<setup.exe> NetPulse.nsi
Unicode true
!include "MUI2.nsh"
!include "x64.nsh"

Name "NetPulse"
OutFile "${OUTFILE}"
InstallDir "$PROGRAMFILES64\NetPulse"
RequestExecutionLevel admin
SetCompressor /SOLID lzma

!define UNINSTALL "Software\Microsoft\Windows\CurrentVersion\Uninstall\NetPulse"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "NetPulse needs 64-bit Windows."
    Abort
  ${EndIf}
  SetRegView 64
FunctionEnd

Section "Install"
  ; The folder is fixed under Program Files so only administrators can change the program.
  nsExec::Exec 'taskkill /IM NetPulse.exe /F'
  SetShellVarContext all
  SetOutPath "$INSTDIR"
  File /r "${PAYLOAD}\*.*"
  WriteUninstaller "$INSTDIR\uninstall.exe"
  CreateShortcut "$SMPROGRAMS\NetPulse.lnk" "$INSTDIR\NetPulse.exe"
  WriteRegStr HKLM "${UNINSTALL}" "DisplayName" "NetPulse"
  WriteRegStr HKLM "${UNINSTALL}" "DisplayVersion" "1.0.0"
  WriteRegStr HKLM "${UNINSTALL}" "DisplayIcon" "$INSTDIR\NetPulse.exe"
  WriteRegStr HKLM "${UNINSTALL}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegDWORD HKLM "${UNINSTALL}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTALL}" "NoRepair" 1
SectionEnd

Function un.onInit
  SetRegView 64
FunctionEnd

Section "Uninstall"
  nsExec::Exec 'taskkill /IM NetPulse.exe /F'
  nsExec::Exec 'schtasks /Delete /TN NetPulse /F'
  ; Programs blocked from inside NetPulse must not stay blocked after it is gone.
  nsExec::Exec '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -Command "Remove-NetFirewallRule -DisplayName \"NetPulse block *\""'
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "NetPulse"
  SetShellVarContext all
  Delete "$SMPROGRAMS\NetPulse.lnk"
  ; $INSTDIR is where uninstall.exe lives; only remove it if it is our own folder.
  ${If} $INSTDIR == "$PROGRAMFILES64\NetPulse"
    RMDir /r "$INSTDIR"
  ${EndIf}
  DeleteRegKey HKLM "${UNINSTALL}"
  ; Usage history in %LOCALAPPDATA%\NetPulse is left in place.
SectionEnd
