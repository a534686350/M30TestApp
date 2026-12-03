param(
    [string]$Runtime = "win-x64"
)

# 精简包（framework-dependent）：不内嵌 .NET 运行时，只有 3-5 MB。
# 前提：目标机器装过一次「.NET 8 Desktop Runtime」（55 MB，装一次，以后每版都只下这个小包）。
#
# 现场两种机器都能用：
#   新机器  → 先装 dotnet-runtime-8.x-win-x64.exe，再解压本包
#   老机器  → 直接解压覆盖，只下几 MB

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "src\M30TestApp.Wpf\M30TestApp.Wpf.csproj"

# 版本单一来源：根目录 Directory.Build.props（和完整包同一套规则，取不到就报错不回退）
$version = ""
$propsPath = Join-Path $root "Directory.Build.props"
if (Test-Path -LiteralPath $propsPath) {
    $propsText = Get-Content -LiteralPath $propsPath -Raw -Encoding UTF8
    $verMatch = [regex]::Match($propsText, '<Version>([0-9][^<]*)</Version>')
    if ($verMatch.Success) {
        $version = $verMatch.Groups[1].Value.Trim()
    }
}
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "Cannot resolve version from Directory.Build.props (looked in $root)"
}

$releaseRoot = Join-Path $root "artifacts\release"
$publishDir = Join-Path $releaseRoot "publish-$Runtime-framework"
$zipPath = Join-Path $releaseRoot "M30TestApp.V2-v$version-$Runtime-framework.zip"

if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null

# --self-contained false：不打包运行时，产物只有程序本身 + WebView2 相关文件
dotnet publish $project `
    -c Release `
    -r $Runtime `
    --self-contained false `
    /p:PublishSingleFile=true `
    /p:IncludeNativeLibrariesForSelfExtract=true `
    /p:PublishTrimmed=false `
    /p:PublishDir="$publishDir\"

# 说明：pdb 留着（几百 KB），不删 —— 本机的 safe-delete 钩子会拦管道式 Remove-Item。

if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath -Force

$sizeMb = [math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 1)
Write-Host "Published: $publishDir"
Write-Host "Zip:       $zipPath ($sizeMb MB，需目标机已装 .NET 8 Desktop Runtime)"
