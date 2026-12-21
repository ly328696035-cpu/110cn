$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$refs = @('/nologo', '/noconfig', '/platform:x64', '/optimize+', '/debug-', '/warnaserror+', '/codepage:65001',
          '/reference:System.dll', '/reference:System.Core.dll', '/reference:System.Security.dll',
          '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll')
Push-Location -LiteralPath $PSScriptRoot
try {
    & $compiler @refs /target:exe /main:OfflineTests /out:helper-test.exe helper.cs helper-tests.cs
    if ($LASTEXITCODE -ne 0) { throw 'Offline checks failed to compile.' }
    & "$PSScriptRoot\helper-test.exe"
    if ($LASTEXITCODE -ne 0) { throw 'Offline checks failed.' }
    & $compiler @refs /target:winexe /main:App /out:110CN-GM.exe helper.cs
    if ($LASTEXITCODE -ne 0) { throw 'Helper build failed.' }
    $file = Get-Item -LiteralPath '110CN-GM.exe'
    $bytes = [System.IO.File]::ReadAllBytes($file.FullName)
    $pe = [BitConverter]::ToInt32($bytes, 60)
    if ([BitConverter]::ToUInt16($bytes, $pe+4) -ne 0x8664 -or [BitConverter]::ToUInt16($bytes, $pe+92) -ne 2) {
        throw 'Expected an AMD64 Windows GUI executable.'
    }
    [pscustomobject]@{ Name=$file.Name; Bytes=$file.Length; SHA256=(Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash }
} finally {
    Pop-Location
}
