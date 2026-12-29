; Установщик EZLITECAM (NSIS 3, Unicode)
Unicode true
SetCompressor /SOLID lzma
SetCompressorDictSize 64
RequestExecutionLevel admin
ManifestDPIAware true

!define APPNAME "EZLITECAM"
!define DISPNAME "EZ Lite Cam"
!define PUBLISHER "ARTEZ WEB Custom"
!ifndef VERSION
  !define VERSION "2.4.0"
!endif
!ifndef SRCDIR
  !define SRCDIR "../dist/app"
!endif
!ifndef OUTFILE
  !define OUTFILE "../dist/EZLITECAM-Setup-${VERSION}.exe"
!endif
!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}"

Name "${DISPNAME}"
OutFile "${OUTFILE}"
InstallDir "$PROGRAMFILES64\${APPNAME}"
InstallDirRegKey HKLM "Software\${APPNAME}" "InstallDir"
BrandingText "${DISPNAME} ${VERSION} · ${PUBLISHER}"

VIProductVersion "${VERSION}.0"
VIAddVersionKey /LANG=1049 "ProductName" "${DISPNAME}"
VIAddVersionKey /LANG=1049 "FileDescription" "Установка ${DISPNAME}"
VIAddVersionKey /LANG=1049 "FileVersion" "${VERSION}"
VIAddVersionKey /LANG=1049 "ProductVersion" "${VERSION}"
VIAddVersionKey /LANG=1049 "LegalCopyright" "© 2026 ${PUBLISHER}"

!include "MUI2.nsh"
!include "x64.nsh"
!include "WinVer.nsh"

!define MUI_ICON "../src/EZLITECAM/Assets/ezlitecam.ico"
!define MUI_UNICON "../src/EZLITECAM/Assets/ezlitecam.ico"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "Установка EZ Lite Cam ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "EZ Lite Cam — простая программа для записи видео с экрана и звука.$\r$\n$\r$\n• запись всего экрана или выбранной области$\r$\n• звук с микрофона и звук компьютера$\r$\n• сохранение в MP4 и MP3$\r$\n• работает без интернета$\r$\n$\r$\nРазработчик: ARTEZ WEB Custom.$\r$\n$\r$\nНажмите «Далее», чтобы продолжить."
!define MUI_FINISHPAGE_RUN "$INSTDIR\EZLITECAM.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Запустить EZ Lite Cam"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "license.txt"
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE DirLeave
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "Russian"

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "EZ Lite Cam работает только в 64-битной Windows 10 или 11."
    Abort
  ${EndIf}
  ${IfNot} ${AtLeastWin10}
    MessageBox MB_ICONSTOP "Для EZ Lite Cam нужна Windows 10 или новее."
    Abort
  ${EndIf}
  SetRegView 64
FunctionEnd

; Папка установки всегда заканчивается на \EZLITECAM — так удаление не затронет чужие файлы.
Function DirLeave
  StrCpy $0 "$INSTDIR" "" -10
  StrCmp $0 "\${APPNAME}" done
  StrCpy $INSTDIR "$INSTDIR\${APPNAME}"
  done:
FunctionEnd

Function un.onInit
  SetRegView 64
FunctionEnd

Section "EZLITECAM (обязательно)" SecMain
  SectionIn RO
  nsExec::Exec 'taskkill /IM EZLITECAM.exe /F'
  Sleep 500
  SetOutPath "$INSTDIR"
  File /r "${SRCDIR}\*.*"

  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKLM "Software\${APPNAME}" "InstallDir" "$INSTDIR"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayName" "${DISPNAME}"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${UNINST_KEY}" "Publisher" "${PUBLISHER}"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\EZLITECAM.exe"
  WriteRegStr HKLM "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKLM "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKLM "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINST_KEY}" "NoRepair" 1

  ; ярлыки старой версии
  Delete "$DESKTOP\${APPNAME}.lnk"
  RMDir /r "$SMPROGRAMS\${APPNAME}"
  CreateDirectory "$SMPROGRAMS\${DISPNAME}"
  CreateShortcut "$SMPROGRAMS\${DISPNAME}\${DISPNAME}.lnk" "$INSTDIR\EZLITECAM.exe"
  CreateShortcut "$SMPROGRAMS\${DISPNAME}\Удалить ${DISPNAME}.lnk" "$INSTDIR\Uninstall.exe"
SectionEnd

Section "Ярлык на рабочем столе" SecDesktop
  CreateShortcut "$DESKTOP\${DISPNAME}.lnk" "$INSTDIR\EZLITECAM.exe"
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SecMain} "Программа EZ Lite Cam и встроенный видеокодер FFmpeg."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecDesktop} "Создать значок EZ Lite Cam на рабочем столе."
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Section "Uninstall"
  nsExec::Exec 'taskkill /IM EZLITECAM.exe /F'
  Sleep 500
  Delete "$DESKTOP\${APPNAME}.lnk"
  Delete "$DESKTOP\${DISPNAME}.lnk"
  RMDir /r "$SMPROGRAMS\${APPNAME}"
  RMDir /r "$SMPROGRAMS\${DISPNAME}"
  RMDir /r "$INSTDIR"
  DeleteRegKey HKLM "${UNINST_KEY}"
  DeleteRegKey HKLM "Software\${APPNAME}"
SectionEnd
