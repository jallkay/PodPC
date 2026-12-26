; The single-file download: dist\PodPCSetup.exe. A standard Inno Setup package that unpacks the setup program and
; its files to a temporary folder, runs it, and returns its exit code. Build with build-setup.cmd.
;
; Unattended:  PodPCSetup.exe /VERYSILENT /ARGS="--install --mic --handover"   (options: see README)

#define Version "0.13.0"

[Setup]
AppId=PodPC-setup
AppName=PodPC
AppVersion={#Version}
AppPublisher=jallkay
AppPublisherURL=https://github.com/jallkay/PodPC
VersionInfoVersion={#Version}
VersionInfoDescription=PodPC setup
VersionInfoProductName=PodPC
VersionInfoCopyright=MIT License
; The setup program does the installing, asks for permission itself if you tick something that needs it, and
; writes the uninstall entry.
PrivilegesRequired=lowest
CreateAppDir=no
Uninstallable=no
DisableWelcomePage=yes
DisableReadyPage=yes
DisableFinishedPage=yes
MinVersion=10.0.22000
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=PodPCSetup
SetupIconFile=podpc.ico
WizardStyle=modern
Compression=lzma2
SolidCompression=yes

[Files]
Source: "..\PodPCSetup.exe"; DestDir: "{tmp}"
Source: "..\PodPC.exe"; DestDir: "{tmp}"
Source: "..\PodPCProxy.exe"; DestDir: "{tmp}"
Source: "..\hfp.exe"; DestDir: "{tmp}"
Source: "..\README.md"; DestDir: "{tmp}"
Source: "..\LICENSE"; DestDir: "{tmp}"
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{tmp}"

[Code]
var
  Code: Integer;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    WizardForm.Hide;
    if not Exec(ExpandConstant('{tmp}\PodPCSetup.exe'), ExpandConstant('{param:ARGS|}'), ExpandConstant('{tmp}'), SW_SHOWNORMAL, ewWaitUntilTerminated, Code) then
      Code := 1;
  end;
end;

function GetCustomSetupExitCode: Integer;
begin
  Result := Code;
end;
