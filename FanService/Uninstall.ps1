#Requires -Version 7
#Requires -RunAsAdministrator
# FanService を取り除く。停止時にサービス自身がファンを本体の自動制御へ戻す。
$ErrorActionPreference = 'Stop'

$name = 'OriginalTaskbarFan'
$target = Join-Path $env:ProgramFiles 'OriginalTaskbar\FanService'

$service = Get-Service $name -ErrorAction SilentlyContinue
if ($service) {
    Stop-Service $name
    $service.WaitForStatus('Stopped', '00:00:20')
    Remove-Service $name
}
if (Test-Path $target) { Remove-Item $target -Recurse -Force }
Write-Host 'FanService を削除しました。PawnIO は残しています。'
