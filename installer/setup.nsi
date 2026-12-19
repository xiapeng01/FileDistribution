;==============================================================================
;  目录分发工具（FileDistribution）—— NSIS 安装脚本（NSIS 3+）
;  文件必须以 UTF-8 BOM 保存（含中文界面）
;  可由 GitHub Actions 通过 /D 传入：
;    /DAPP_VERSION=1.0.9800.12345      安装包版本号（与程序集版本一致）
;    /DPUBLISH_DIR=<dotnet publish 输出目录>
;    /DOUTFILE=<安装包输出路径>
;    /DICON_FILE=<图标 .ico 路径>      可选，缺省用 NSIS 默认图标
;    /DLICENSE_FILE=<许可协议 .txt>    可选，缺省不显示许可页面
;    /DINSTALL_KIND=FD|SC              安装包种类：FD=不含运行时，SC=自带运行时
;  升级安装时会自动备份并还原用户配置 settings.json
;==============================================================================

Unicode true

;---------- 可覆盖的外部参数 ----------
!ifndef APP_VERSION
    !define APP_VERSION "1.0.0.0"
!endif
!ifndef PUBLISH_DIR
    !define PUBLISH_DIR "..\publish"
!endif
!ifndef OUTFILE
    !define OUTFILE "..\FileDistribution-Setup.exe"
!endif
!ifndef INSTALL_KIND
    !define INSTALL_KIND "FD"
!endif

;---------- 基本信息 ----------
!define APP_NAME        "FileDistribution"
!define APP_TITLE       "目录分发工具"
!define APP_EXE         "FileDistribution.exe"
!define INSTALL_SUBDIR  "FileDistribution"
!define UNINST_KEY      "Software\Microsoft\Windows\CurrentVersion\Uninstall\FileDistribution"

Name        "${APP_TITLE} ${APP_VERSION}"
OutFile     "${OUTFILE}"
InstallDir  "$PROGRAMFILES64\${INSTALL_SUBDIR}"
InstallDirRegKey HKLM "${UNINST_KEY}" "InstallLocation"
RequestExecutionLevel admin
SetCompressor /SOLID lzma
SetOverwrite on
ShowInstDetails   show
ShowUnInstDetails show
BrandingText "${APP_TITLE} ${APP_VERSION}"

;---------- 安装包自身的版本信息 ----------
VIProductVersion  "${APP_VERSION}"
VIAddVersionKey   "ProductName"     "${APP_TITLE}"
VIAddVersionKey   "ProductVersion"  "${APP_VERSION}"
VIAddVersionKey   "FileVersion"     "${APP_VERSION}"
VIAddVersionKey   "FileDescription" "${APP_TITLE} 安装程序"
VIAddVersionKey   "LegalCopyright"  "Copyright (c) FileDistribution"

;---------- 界面 ----------
!include "LogicLib.nsh"
!include "MUI2.nsh"
!include "FileFunc.nsh"

!ifdef ICON_FILE
    !define MUI_ICON   "${ICON_FILE}"
    !define MUI_UNICON "${ICON_FILE}"
!endif
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN            "$INSTDIR\${APP_EXE}"
!define MUI_FINISHPAGE_RUN_TEXT       "运行 ${APP_TITLE}"
!define MUI_FINISHPAGE_NOREBOOTSUPPORT

!ifdef LICENSE_FILE
    !insertmacro MUI_PAGE_LICENSE "${LICENSE_FILE}"
!endif
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "SimpChinese"

;==============================================================================
; 安装前：检测旧版本 -> 静默卸载后升级（保留原安装目录）
;==============================================================================
Function .onInit
    SetRegView 64
    ReadRegStr $0 HKLM "${UNINST_KEY}" "InstallLocation"
    ReadRegStr $1 HKLM "${UNINST_KEY}" "DisplayVersion"

    StrCmp $0 "" done
    IfFileExists "$0\uninst.exe" 0 done
    StrCpy $INSTDIR $0
    StrCmp $1 "${APP_VERSION}" done

    ${If} ${Silent}
        Goto do_upgrade
    ${EndIf}
    MessageBox MB_YESNO|MB_ICONQUESTION "检测到已安装的 ${APP_TITLE} $1。$\r$\n是否升级到 ${APP_VERSION}？" IDYES do_upgrade IDNO abort_install

  do_upgrade:
    Call WaitForAppExit

    ; 升级前备份旧配置（旧版本存在程序目录），装完还原。
    IfFileExists "$0\settings.json" 0 +2
    CopyFiles "$0\settings.json" "$TEMP\${APP_NAME}-settings.json"

    DetailPrint "正在移除旧版本 $1 ..."
    ExecWait '"$0\uninst.exe" /S _?=$0' $2
    StrCmp $2 "0" +3
    ${If} ${Silent}
        DetailPrint "卸载旧版本失败（退出码 $2），继续安装。"
        Goto done
    ${EndIf}
    MessageBox MB_OK|MB_ICONSTOP "卸载旧版本失败（退出码 $2），安装已终止。"
    Abort
    DetailPrint "旧版本已移除。"
    Goto done

  abort_install:
    Abort

done:
FunctionEnd

;==============================================================================
; 等待正在运行的旧程序退出（旧程序会锁住 exe/dll，直接删除会失败）
;==============================================================================
Function WaitForAppExit
    StrCpy $3 0
  wait_loop:
    ${If} $3 >= 30
        DetailPrint "等待程序退出超时，继续尝试。"
        Return
    ${EndIf}
    nsExec::ExecToStack 'cmd /c tasklist /FI "IMAGENAME eq ${APP_EXE}" /NH /FO CSV | findstr /C:"${APP_EXE}"'
    Pop $4
    Pop $5
    ${If} $4 != 0
        Return
    ${EndIf}
    ${If} $3 >= 10
        DetailPrint "程序仍在运行，强制结束..."
        nsExec::ExecToStack 'taskkill /IM ${APP_EXE} /F'
        Pop $4
        Pop $5
        Sleep 1000
        Return
    ${EndIf}
    Sleep 1000
    IntOp $3 $3 + 1
    Goto wait_loop
FunctionEnd

;==============================================================================
; 安装成功后：静默模式（自动升级）自动拉起新版本
;==============================================================================
Function .onInstSuccess
    ${If} ${Silent}
        Exec '"$INSTDIR\${APP_EXE}"'
    ${EndIf}
FunctionEnd

;==============================================================================
; 主安装节
;==============================================================================
Section "主程序" SEC_MAIN
    SectionIn RO
    SetOutPath "$INSTDIR"

    Call WaitForAppExit

    ; 发布产物（排除调试符号文件）
    File /r /x "*.pdb" "${PUBLISH_DIR}\*.*"

    ; 还原升级前备份的旧配置
    IfFileExists "$INSTDIR\settings.json" +3 0
    IfFileExists "$TEMP\${APP_NAME}-settings.json" 0 +2
    CopyFiles "$TEMP\${APP_NAME}-settings.json" "$INSTDIR\settings.json"
    Delete "$TEMP\${APP_NAME}-settings.json"

    WriteUninstaller "$INSTDIR\uninst.exe"

    WriteRegStr   HKLM "${UNINST_KEY}" "DisplayName"           "${APP_TITLE}"
    WriteRegStr   HKLM "${UNINST_KEY}" "DisplayVersion"        "${APP_VERSION}"
    WriteRegStr   HKLM "${UNINST_KEY}" "Publisher"             "FileDistribution"
    WriteRegStr   HKLM "${UNINST_KEY}" "InstallLocation"       "$INSTDIR"
    WriteRegStr   HKLM "${UNINST_KEY}" "UninstallString"       '"$INSTDIR\uninst.exe"'
    WriteRegStr   HKLM "${UNINST_KEY}" "QuietUninstallString"  '"$INSTDIR\uninst.exe" /S'
    WriteRegStr   HKLM "${UNINST_KEY}" "DisplayIcon"           "$INSTDIR\${APP_EXE},0"
    ; 安装包种类：FD=不含运行时 / SC=自带运行时。
    ; 自动升级服务据此决定下载哪个便携包（不写则由应用按目录内容自行判断）。
    WriteRegStr   HKLM "${UNINST_KEY}" "InstallKind"           "${INSTALL_KIND}"
    WriteRegDWORD HKLM "${UNINST_KEY}" "NoModify"              1
    WriteRegDWORD HKLM "${UNINST_KEY}" "NoRepair"              1
    ${GetSize} "$INSTDIR" "/S=0K" $3 $4 $5
    IntFmt $3 "0x%08X" $3
    WriteRegDWORD HKLM "${UNINST_KEY}" "EstimatedSize" "$3"

    SetShellVarContext all
    CreateShortCut "$DESKTOP\${APP_TITLE}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
    CreateDirectory "$SMPROGRAMS\${APP_TITLE}"
    CreateShortCut "$SMPROGRAMS\${APP_TITLE}\${APP_TITLE}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
    CreateShortCut "$SMPROGRAMS\${APP_TITLE}\卸载 ${APP_TITLE}.lnk" "$INSTDIR\uninst.exe"
SectionEnd

;==============================================================================
; 卸载前：安全校验（避免 $INSTDIR 异常时误删磁盘内容）
;==============================================================================
Function un.onInit
    SetRegView 64
    StrLen $0 "$INSTDIR"
    ${If} $0 < 4
        MessageBox MB_OK|MB_ICONSTOP "安装目录无效，卸载已终止。"
        Abort
    ${EndIf}
FunctionEnd

;==============================================================================
; 卸载节
;==============================================================================
Section "Uninstall"
    nsExec::Exec 'taskkill /F /T /IM "${APP_EXE}"'
    Pop $0

    SetShellVarContext all
    Delete "$DESKTOP\${APP_TITLE}.lnk"
    Delete "$SMPROGRAMS\${APP_TITLE}\${APP_TITLE}.lnk"
    Delete "$SMPROGRAMS\${APP_TITLE}\卸载 ${APP_TITLE}.lnk"
    RMDir  "$SMPROGRAMS\${APP_TITLE}"

    RMDir /r "$INSTDIR"
    DeleteRegKey HKLM "${UNINST_KEY}"
SectionEnd
