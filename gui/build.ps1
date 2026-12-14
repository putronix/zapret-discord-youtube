# Собирает Zapret.exe в корень папки. Нужен только .NET Framework 4.x, который уже есть в Windows 10 и 11.
# Подпись (по желанию): .\build.ps1 -Thumbprint <отпечаток сертификата из хранилища «Личное»>
param(
    [string]$Out = (Join-Path (Split-Path $PSScriptRoot) 'Zapret.exe'),
    [string]$Thumbprint,
    [string]$TimestampServer = 'http://timestamp.digicert.com'
)
$ErrorActionPreference = 'Stop'
$gui = $PSScriptRoot
$net = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'

& "$net\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /warn:4 /codepage:65001 `
    "/out:$Out" "/win32icon:$gui\app.ico" "/win32manifest:$gui\app.manifest" `
    "/resource:$gui\MainWindow.xaml,MainWindow.xaml" "/resource:$gui\app.ico,app.ico" `
    "/lib:$net,$net\WPF" `
    /r:PresentationCore.dll /r:PresentationFramework.dll /r:WindowsBase.dll /r:System.Xaml.dll `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll `
    "$gui\Core.cs" "$gui\Icons.cs" "$gui\App.cs"
if ($LASTEXITCODE -ne 0) { throw "Сборка не удалась. Если Zapret.exe запущен, закройте его." }

if ($Thumbprint) {
    $cert = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -CodeSigningCert |
        Where-Object { $_.Thumbprint -eq $Thumbprint } | Select-Object -First 1
    if (-not $cert) { throw "Сертификат $Thumbprint не найден." }
    $sig = Set-AuthenticodeSignature -FilePath $Out -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $TimestampServer
    if ($sig.Status -ne 'Valid') { throw "Подписать не удалось: $($sig.StatusMessage)" }
}
Write-Output "OK: $Out"
