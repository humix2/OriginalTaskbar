#Requires -Version 7
#Requires -RunAsAdministrator
# FanService をインストール（または更新）する。先に通常の権限でビルドしておくこと:
#   dotnet publish FanService -c Release -o FanService/bin/publish
$ErrorActionPreference = 'Stop'

$name = 'OriginalTaskbarFan'
$source = Join-Path $PSScriptRoot 'bin\publish'
# SYSTEM で動く exe なので、一般ユーザーが書き換えられない Program Files に置く。
$target = Join-Path $env:ProgramFiles 'OriginalTaskbar\FanService'
$exe = Join-Path $target 'OriginalTaskbar.FanService.exe'

if (-not (Test-Path (Join-Path $source 'OriginalTaskbar.FanService.exe'))) {
    throw "ビルド結果がありません: $source"
}
if (-not (Test-Path (Join-Path $env:ProgramFiles 'PawnIO\PawnIOLib.dll'))) {
    throw 'PawnIO が入っていません。https://pawnio.eu/ からインストールしてください。'
}

$service = Get-Service $name -ErrorAction SilentlyContinue
if ($service) {
    # 停止時にサービス自身がファンを自動へ戻す。
    Stop-Service $name
    $service.WaitForStatus('Stopped', '00:00:20')
}

New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item (Join-Path $source '*') $target -Recurse -Force

if (-not $service) {
    New-Service -Name $name -BinaryPathName "`"$exe`"" -StartupType Automatic `
        -DisplayName 'OriginalTaskbar Fan Service' `
        -Description 'GPD Win Max 2 のファンを温度に応じて制御します。停止すると本体の自動制御に戻ります。' | Out-Null
}

# 強制終了や異常終了のときは5秒後に起動し直す（起動時にまずファンを自動へ戻す）。
sc.exe failure $name reset= 86400 actions= restart/5000/restart/5000/restart/5000 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'サービスの回復設定に失敗しました。' }

Start-Service $name
Get-Service $name | Format-List Name, Status, StartType
