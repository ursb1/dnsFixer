$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -ne 'true'){throw 'Run this script via GitHub Actions.'}
Set-Location $PSScriptRoot
$stage=Join-Path $PSScriptRoot '.ci/stage'
New-Item -ItemType Directory -Path $stage,dist | Out-Null
$env:TMP=$env:TEMP=Join-Path $PSScriptRoot '.ci'
dotnet run --project Tests -c Release
if($LASTEXITCODE){throw 'Core tests failed'}
foreach($project in 'Helper','App'){
 dotnet publish $project -c Release -r win-x64 --self-contained true -o $stage
 if($LASTEXITCODE){throw "Failed to publish $project"}
}
foreach($name in 'DNSFixer.exe','DNSFixer.Helper.exe','coreclr.dll','PresentationFramework.dll'){
 if(!(Test-Path -LiteralPath "$stage/$name")){throw "Missing $name"}
}
$smoke=Join-Path $PSScriptRoot '.ci/smoke'
Copy-Item -LiteralPath $stage -Destination $smoke -Recurse
$p=Start-Process -FilePath "$smoke/DNSFixer.exe" -ArgumentList '--smoke-test' -WindowStyle Hidden -PassThru
if(!$p.WaitForExit(30000)){throw 'Window initialization timeout'}
if($p.ExitCode -ne 0){
 if(Test-Path "$smoke/smoke-error.txt"){Get-Content "$smoke/smoke-error.txt"}
 throw 'WPF smoke test failed'
}
Copy-Item README.md "$stage/README.txt"
$zip="$PSScriptRoot/dist/DNSFixer-win-x64.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($stage,$zip)
$hash=(Get-FileHash $zip).Hash
"$hash  DNSFixer-win-x64.zip"|Set-Content dist/SHA256.txt

